using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexAwaySteer
{
    // 没装 Orca 时额度从哪儿来：先问 Agent HUD，再问 Codex 自己。都只读，不切账号、不登录。
    static class QuotaMore
    {
        static readonly DateTimeStyles Utc = DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal;

        // 没在运行就当没有：不替用户把它打开
        public static string FindHud()
        {
            string exe = null;
            foreach (var p in Process.GetProcessesByName("Agent HUD"))
                using (p)
                    try { exe = exe ?? p.MainModule.FileName; }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
            return exe;
        }

        public static List<QuotaReading> Hud(string exe, string salt, int timeoutMs)
        {
            var r = Ask(exe, "--mcp", timeoutMs, new[] {
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"codex-away-steer\",\"version\":\"1\"}}}",
                "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"hud_snapshot\",\"arguments\":{}}}" }, 2);
            return r == null ? null : ParseHud(r[2], salt);
        }

        public static List<QuotaReading> Codex(string exe, string salt, int timeoutMs)
        {
            var r = Ask(exe, "app-server --stdio", timeoutMs, new[] {
                "{\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"codex_away_steer\",\"version\":\"1.0\"}}}",
                "{\"method\":\"initialized\",\"params\":{}}",
                "{\"id\":2,\"method\":\"account/read\",\"params\":{\"refreshToken\":false}}",
                "{\"id\":3,\"method\":\"account/rateLimits/read\"}" }, 3);
            return r == null ? null : ParseCodex(r[2], r[3], salt, DateTime.Now);
        }

        // 逐条发，带编号的等到回答再发下一条。答案里有对话标题和邮箱，只留在内存里，不进记录
        internal static Dictionary<int, object> Ask(string exe, string args, int timeoutMs, string[] lines, int last)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            var got = new Dictionary<int, object>();
            using (var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false), WorkingDirectory = Path.GetDirectoryName(exe)
            }))
            using (var killer = new Timer(_ => QuotaSource.Kill(p), null, timeoutMs, Timeout.Infinite))
            {
                try
                {
                    p.ErrorDataReceived += (o, e) => { };
                    p.BeginErrorReadLine();
                    var input = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
                    foreach (var line in lines)
                    {
                        input.Write(line + "\n");
                        object id;
                        if (!((Dictionary<string, object>)json.DeserializeObject(line)).TryGetValue("id", out id)) continue;
                        while (!got.ContainsKey((int)id))
                        {
                            string s = p.StandardOutput.ReadLine();
                            if (s == null) return null; // 提前退出或超时
                            Dictionary<string, object> m;
                            try { m = json.DeserializeObject(s) as Dictionary<string, object>; }
                            catch (ArgumentException) { continue; }
                            object mid;
                            if (m == null || m.ContainsKey("method") || !m.TryGetValue("id", out mid) || !object.Equals(mid, id)) continue;
                            object result;
                            got[(int)id] = m.TryGetValue("result", out result) ? result : null;
                        }
                    }
                    input.Close();
                    return got.ContainsKey(last) ? got : null;
                }
                catch (IOException) { return null; }
                finally { if (!p.WaitForExit(1000)) QuotaSource.Kill(p); }
            }
        }

        static DateTime? Date(string s)
        {
            DateTime t;
            return s != null && DateTime.TryParse(s, CultureInfo.InvariantCulture, Utc, out t) ? t.ToLocalTime() : (DateTime?)null;
        }

        internal static List<QuotaReading> ParseHud(object result, string salt)
        {
            var snap = QuotaParser.Obj(result, "structuredContent");
            if (snap == null)
            {
                foreach (var c in QuotaParser.List(result, "content"))
                    try { snap = snap ?? new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }.DeserializeObject(QuotaParser.Str(c, "text") ?? "") as Dictionary<string, object>; }
                    catch (ArgumentException) { }
            }
            if (snap == null || !snap.ContainsKey("quotas")) return null;
            var all = new Dictionary<string, QuotaReading>();
            foreach (var q in QuotaParser.List(snap, "quotas"))
            {
                string provider = QuotaParser.Str(q, "vendor"), id = QuotaParser.Str(q, "accountId"), who = QuotaParser.Str(q, "account");
                double? used = QuotaParser.Num(q, "usedPercent"), len = QuotaParser.Num(q, "windowDurationSeconds");
                if (provider != "claude" && provider != "codex" && provider != "antigravity" || used == null || (id ?? who) == null) continue;
                // 只要总的那份；反重力没有总的，只要 Gemini 那组
                object any;
                bool whole = !((Dictionary<string, object>)q).TryGetValue("allModels", out any) || !(any is bool) || (bool)any;
                if (provider == "antigravity" ? (QuotaParser.Str(q, "name") ?? "").IndexOf("Gemini", StringComparison.OrdinalIgnoreCase) < 0 : !whole) continue;
                QuotaReading r;
                if (!all.TryGetValue(provider + "|" + (id ?? who), out r))
                {
                    r = new QuotaReading { Provider = provider, Key = "~" + QuotaParser.Hash(salt, provider + "|hud|" + (id ?? who)), Mail = QuotaParser.MailOf(salt, provider, who), At = DateTime.MinValue };
                    foreach (var a in QuotaParser.List(snap, "accounts"))
                        if (id != null && QuotaParser.Str(a, "id") == id) { r.Plan = QuotaParser.PlanOf(a, "plan"); r.PlanSure = r.Plan != ""; }
                    all[provider + "|" + (id ?? who)] = r;
                }
                var w = new QuotaWindow { Used = used.Value, Reset = Date(QuotaParser.Str(q, "resetAt")) };
                if (len == 18000) r.Five = w; else if (len == 604800) r.Week = w;
                var at = Date(QuotaParser.Str(q, "observedAt"));
                if (at != null && at.Value > r.At) r.At = at.Value;
            }
            var list = new List<QuotaReading>();
            foreach (var r in all.Values)
            {
                if (!r.Any) continue;
                // 一个邮箱下有两个账号（个人和团队）：邮箱分不出是哪个，就不靠邮箱认
                foreach (var o in all.Values) if (o != r && o.Mail != null && o.Mail == r.Mail) { r.Twin = o.Twin = true; }
                list.Add(r);
            }
            foreach (var r in list) if (r.Twin) r.Mail = null;
            return list.Count == 0 ? null : list;
        }

        internal static List<QuotaReading> ParseCodex(object account, object limits, string salt, DateTime now)
        {
            var acc = QuotaParser.Obj(account, "account");
            var lim = QuotaParser.Obj(limits, "rateLimits");
            if (lim == null) return null;
            string who = QuotaParser.Str(acc, "email");
            var r = new QuotaReading { Provider = "codex", At = now, Mail = QuotaParser.MailOf(salt, "codex", who), Key = "~" + QuotaParser.Hash(salt, "codex|own|" + (who ?? "").Trim().ToLowerInvariant()) };
            r.Plan = QuotaParser.PlanOf(lim, "planType");
            foreach (var name in new[] { "primary", "secondary" })
            {
                var w = QuotaParser.Obj(lim, name);
                double? used = QuotaParser.Num(w, "usedPercent"), len = QuotaParser.Num(w, "windowDurationMins"), at = QuotaParser.Num(w, "resetsAt");
                if (used == null) continue;
                var q = new QuotaWindow { Used = used.Value, Reset = QuotaParser.Time(at * 1000) };
                if (len == 300) r.Five = q; else if (len == 10080) r.Week = q;
            }
            return r.Any ? new List<QuotaReading> { r } : null;
        }
    }
}
