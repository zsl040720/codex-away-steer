using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexAwaySteer
{
    // 对外公布「正在托管」，并读回 Claude/Codex 托管期间替用户做的选择。
    // state.json：{hosting, style, since, heartbeat(毫秒), pid}。托管中每 5 秒刷新一次心跳，
    // 钩子超过 30 秒没看到新心跳就当没在托管，所以程序崩了也不会一直挂着「托管中」。
    // decisions\yyyy-MM-dd.jsonl：由 hooks\away_hook.py record 写，这里只读。
    static class AwayState
    {
        static string dir;
        public static Presence Presence;   // 打开「识别睡眠」时才有；state.json 多写 presence、sleep、lastSleep
        public static string StateFile { get { return Path.Combine(dir, "state.json"); } }
        public static string Dir { get { return dir; } }
        public static string DecisionsDir { get { return Path.Combine(dir, "decisions"); } }
        public static string SummaryFile { get { return Path.Combine(DecisionsDir, "托管期间的选择.txt"); } }

        public static void Init(string dataDir) { dir = dataDir; }

        static long Ms(DateTime utc) { return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }

        public static void Write(bool hosting, LockStyle style, DateTime since)
        {
            if (dir == null) return;
            try
            {
                Directory.CreateDirectory(dir);
                var json = "{\"hosting\":" + (hosting ? "true" : "false") +
                    ",\"style\":\"" + (style == LockStyle.Dark ? "dark" : "glow") + "\"" +
                    ",\"since\":\"" + since.ToString("s", CultureInfo.InvariantCulture) + "\"" +
                    ",\"heartbeat\":" + Ms(DateTime.UtcNow).ToString(CultureInfo.InvariantCulture) +
                    ",\"pid\":" + System.Diagnostics.Process.GetCurrentProcess().Id + (Presence != null ? Presence.Json() : "") + "}";
                var file = Path.Combine(dir, "state.json");
                var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                try
                {
                    if (File.Exists(file)) File.Replace(tmp, file, null);
                    else File.Move(tmp, file);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
            catch { } // 写不了就当没公布：钩子会按「不在托管」放行，不影响托管本身
        }

        public static void Clear() { Write(false, LockStyle.Glow, DateTime.Now); }

        public sealed class Item
        {
            public DateTime Time;
            public bool Pending;
            public string Project = "", Session = "", Question = "", Chosen = "", Reason = "", Undo = "";
            public List<string> Options = new List<string>();
        }

        // since 之后（含）记下的全部记录，按时间排。坏行跳过。
        public static List<Item> Read(DateTime since)
        {
            var list = new List<Item>();
            if (dir == null) return list;
            var json = new JavaScriptSerializer();
            for (var day = since.Date; day <= DateTime.Now.Date; day = day.AddDays(1))
            {
                var file = Path.Combine(DecisionsDir, day.ToString("yyyy-MM-dd") + ".jsonl");
                string[] lines;
                try
                {
                    if (!File.Exists(file)) continue;
                    using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                        lines = sr.ReadToEnd().Split('\n');
                }
                catch { continue; }
                foreach (var line in lines)
                {
                    if (line.Trim().Length == 0) continue;
                    try
                    {
                        var d = json.DeserializeObject(line) as Dictionary<string, object>;
                        if (d == null) continue;
                        DateTime t;
                        if (!DateTime.TryParse(Str(d, "time"), CultureInfo.InvariantCulture, DateTimeStyles.None, out t) || t < since) continue;
                        var kind = Str(d, "kind");
                        if (kind != "chosen" && kind != "pending") continue;
                        var it = new Item
                        {
                            Time = t, Pending = kind == "pending",
                            Project = Str(d, "project"), Session = Str(d, "session"), Question = Str(d, "question"),
                            Chosen = Str(d, "chosen"), Reason = Str(d, "reason"), Undo = Str(d, "undo")
                        };
                        object o;
                        if (d.TryGetValue("options", out o) && o is object[])
                            foreach (var x in (object[])o) if (x != null) it.Options.Add(x.ToString());
                        list.Add(it);
                    }
                    catch { }
                }
            }
            list.Sort((a, b) => a.Time.CompareTo(b.Time));
            return list;
        }

        static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v != null ? v.ToString().Trim() : "";
        }

        public static string CountText(List<Item> items)
        {
            int pending = 0;
            foreach (var i in items) if (i.Pending) pending++;
            int chosen = items.Count - pending;
            if (items.Count == 0) return "";
            if (pending == 0) return "替你做了 " + chosen + " 个选择";
            if (chosen == 0) return "有 " + pending + " 件事等你";
            return "替你做了 " + chosen + " 个选择，有 " + pending + " 件事等你";
        }

        // 写一份大白话的汇总，返回路径；写不了返回 null。
        public static string WriteSummary(DateTime since, List<Item> items)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("托管 " + since.ToString("MM-dd HH:mm") + " 起，替你做的选择和等你做的事");
                sb.AppendLine("（不同意哪个选择，到对应的对话里说一句改回去就行）");
                Section(sb, "等你回来做", items, true);
                Section(sb, "已替你选", items, false);
                Directory.CreateDirectory(DecisionsDir);
                File.WriteAllText(SummaryFile, sb.ToString().Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"), new UTF8Encoding(true));
                return SummaryFile;
            }
            catch { return null; }
        }

        static void Section(StringBuilder sb, string title, List<Item> items, bool pending)
        {
            var part = items.FindAll(i => i.Pending == pending);
            if (part.Count == 0) return;
            sb.AppendLine();
            sb.AppendLine("【" + title + "（" + part.Count + "）】");
            foreach (var i in part)
            {
                var where = (i.Project + (i.Session.Length > 0 ? " · " + i.Session : "")).Trim();
                sb.AppendLine("· " + i.Time.ToString("HH:mm") + (where.Length > 0 ? "  [" + where + "]" : "") + "  " + i.Question);
                if (i.Options.Count > 0)
                    sb.AppendLine("    选项：" + string.Join(" / ", i.Options.ToArray()) + (pending || i.Chosen.Length == 0 ? "" : "　→ 选了：" + i.Chosen));
                else if (!pending && i.Chosen.Length > 0) sb.AppendLine("    选了：" + i.Chosen);
                if (i.Reason.Length > 0) sb.AppendLine("    理由：" + i.Reason);
                if (i.Undo.Length > 0) sb.AppendLine((pending ? "    说明：" : "    想改回去：") + i.Undo);
            }
        }
    }
}
