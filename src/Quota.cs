using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexAwaySteer
{
    enum QuotaMode { Off, Text, Ring, Panel }

    // 一个额度窗口：用了百分之几、什么时候恢复
    sealed class QuotaWindow { public double Used; public DateTime? Reset; }

    // 读来的一条。Key 和 Mail 都是加盐后的摘要，邮箱和账号编号不出解析这一步。
    // Orca 的 Key 按邮箱加组织算；别的来源没有组织，Key 以 ~ 开头，靠 Mail 对上同一个账号
    sealed class QuotaReading
    {
        public string Key, Provider, Plan = "", Mail;
        public QuotaWindow Five, Week;
        public DateTime At;
        public bool Failed, PlanSure, Twin; // PlanSure：套餐来自 Agent HUD；Twin：同一邮箱下不止一个账号
        public bool Any { get { return Five != null || Week != null; } }
    }

    sealed class QuotaAccount
    {
        public string Key, Provider, Plan = "", Name = "", Mail;
        public bool Show = true;
        public int Added;
        public QuotaWindow Five, Week;
        public DateTime At, Seen, PlanAt; // PlanAt：Agent HUD 最近一次说明套餐的时间
        public bool Any { get { return Five != null || Week != null; } }
    }

    // 画面用的一行和一个账号：全是算好的字，界面只管画
    sealed class QuotaLine
    {
        public string Label, Percent, When;
        public float Frac;
        public int Level;      // 0 平常，1 到 75%，2 到 90%
        public bool Week;
    }
    sealed class QuotaView
    {
        public string Name, Age = "";
        public List<QuotaLine> Lines = new List<QuotaLine>();
    }

    static class QuotaText
    {
        public const int StaleMinutes = 10;

        static string Clock(DateTime t, DateTime now)
        {
            int days = (t.Date - now.Date).Days;
            string hm = t.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (days <= 0) return hm;
            if (days == 1) return "明天 " + hm;
            if (days < 7) return "周" + "日一二三四五六"[(int)t.DayOfWeek] + " " + hm;
            return t.Month + "月" + t.Day + "日 " + hm;
        }

        public static string Age(DateTime at, DateTime now)
        {
            double m = (now - at).TotalMinutes;
            if (m < StaleMinutes) return "";
            if (m < 60) return (int)m + " 分钟前";
            int days = (now.Date - at.Date).Days;
            if (m < 12 * 60 || days == 0) return (int)(m / 60) + " 小时前";
            return days == 1 ? "昨天的数据" : days + " 天前";
        }

        static QuotaLine Line(string label, QuotaWindow w, DateTime at, DateTime now)
        {
            var r = new QuotaLine { Label = label };
            // 过了恢复时间还没有新数据：旧数字已经不作数，不拿来当新的
            if (w.Reset != null && now >= w.Reset.Value && at < w.Reset.Value)
            {
                r.Percent = ""; r.When = "已恢复，等更新";
                return r;
            }
            double u = Math.Max(0, Math.Min(100, w.Used));
            r.Frac = (float)(u / 100);
            r.Level = u >= 90 ? 2 : u >= 75 ? 1 : 0;
            r.Percent = Math.Floor(u) + "%";
            r.When = w.Reset == null || now >= w.Reset.Value ? "" : Clock(w.Reset.Value, now) + " 恢复";
            return r;
        }

        public static QuotaView View(QuotaAccount a, string name, DateTime now)
        {
            var v = new QuotaView { Name = name };
            if (!a.Any) { v.Age = "读不到"; return v; }
            if (a.Five != null) v.Lines.Add(Line("5 小时", a.Five, a.At, now));
            if (a.Week != null) { var l = Line("本周", a.Week, a.At, now); l.Week = true; v.Lines.Add(l); }
            v.Age = Age(a.At, now);
            return v;
        }

        // 字没变就不用重画
        public static string Signature(List<QuotaView> views)
        {
            var sb = new StringBuilder();
            foreach (var v in views)
            {
                sb.Append(v.Name).Append('|').Append(v.Age);
                foreach (var l in v.Lines) sb.Append('|').Append(l.Label).Append(l.Percent).Append(l.When);
                sb.Append('\n');
            }
            return sb.ToString();
        }
    }

    static class QuotaParser
    {
        internal static Dictionary<string, object> Obj(object o, string key)
        {
            var d = o as Dictionary<string, object>; object v;
            return d != null && d.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
        }
        internal static object[] List(object o, string key)
        {
            var d = o as Dictionary<string, object>; object v;
            return (d != null && d.TryGetValue(key, out v) ? v as object[] : null) ?? new object[0];
        }
        internal static string Str(object o, string key)
        {
            var d = o as Dictionary<string, object>; object v;
            return d != null && d.TryGetValue(key, out v) ? v as string : null;
        }
        internal static double? Num(object o, string key)
        {
            var d = o as Dictionary<string, object>; object v;
            if (d == null || !d.TryGetValue(key, out v) || !(v is int || v is long || v is decimal || v is double)) return null;
            double n = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            return double.IsNaN(n) || double.IsInfinity(n) ? (double?)null : n;
        }
        internal static DateTime? Time(double? ms)
        {
            if (ms == null || ms <= 0 || ms > 4102444800000.0) return null;
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms.Value).ToLocalTime();
        }

        static QuotaWindow Window(object o)
        {
            var u = Num(o, "usedPercent");
            return u == null ? null : new QuotaWindow { Used = u.Value, Reset = Time(Num(o, "resetsAt")) };
        }

        internal static string MailOf(string salt, string provider, string who)
        {
            who = (who ?? "").Split('|')[0].Trim().ToLowerInvariant();
            return who.Contains("@") ? Hash(salt, provider + "|mail|" + who) : null;
        }

        internal static string PlanOf(object o, string key)
        {
            string p = Str(o, key) ?? "";
            return p.Length > 40 || p.Contains("@") ? "" : p;
        }

        internal static string Hash(string salt, string text)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(salt + "|" + text)), 0, 8).Replace("-", "").ToLowerInvariant();
        }

        // 同一个人在「正在用的」和「没在用的」里会各出现一次，编号还不一样，所以按登录身份认
        static string Identity(string provider, Dictionary<string, object> section, string id)
        {
            foreach (var a in List(section, "accounts"))
                if (id != null && Str(a, "id") == id)
                    return Person(Str(a, "email"), Str(a, provider == "codex" ? "providerAccountId" : "organizationUuid")) ?? id;
            if (provider == "claude") return Person(Str(section, "systemDefaultEmail"), Str(section, "systemDefaultOrganizationUuid")) ?? id;
            if (provider == "codex")
            {
                var d = Obj(section, "systemDefault");
                return Person(Str(d, "email"), Str(d, "providerAccountId")) ?? id;
            }
            return id ?? Person(Str(Obj(section, "currentAccount"), "email"), null);
        }
        static string Person(string email, string org) { return string.IsNullOrEmpty(email) ? null : email.Trim().ToLowerInvariant() + "|" + org; }

        static void Add(List<QuotaReading> all, string salt, string provider, string who, object limits, double? at)
        {
            if (who == null || limits == null) return;
            string status = Str(limits, "status");
            var r = new QuotaReading
            {
                Provider = provider, Key = Hash(salt, provider + "|" + who), Mail = MailOf(salt, provider, who), Plan = PlanOf(limits, "planType"),
                Five = Window(Obj(limits, "session")), Week = Window(Obj(limits, "weekly")),
                At = Time(Num(limits, "updatedAt") ?? at) ?? DateTime.MinValue, Failed = status != null && status != "ok"
            };
            if (provider == "antigravity")
            {
                // 反重力有两组额度，只要 Gemini 那组；另一组（Claude 和 GPT）基本用不到，不列
                QuotaWindow gf = null, gw = null;
                foreach (var b in List(limits, "buckets"))
                {
                    var w = Window(b);
                    var len = Num(b, "windowMinutes");
                    if (w == null || len == null) continue;
                    bool gemini = ((Str(b, "group") ?? "") + (Str(b, "name") ?? "")).IndexOf("Gemini", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (gemini && len == 300) gf = w;
                    if (gemini && len == 10080) gw = w;
                }
                if (gf != null || gw != null) { r.Five = gf; r.Week = gw; }
            }
            Keep(all, r);
        }

        static void Keep(List<QuotaReading> all, QuotaReading r)
        {
            int i = all.FindIndex(x => x.Key == r.Key);
            if (i < 0) { all.Add(r); return; }
            var o = all[i];
            // 重复的留有数的、没出错的、更新的那份
            int a = (r.Any ? 2 : 0) + (r.Failed ? 0 : 1), b = (o.Any ? 2 : 0) + (o.Failed ? 0 : 1);
            if (a > b || (a == b && r.At > o.At)) { if (r.Plan == "") r.Plan = o.Plan; all[i] = r; }
        }

        // 认不出整体结构返回 null；哪一项读不到只少哪一项
        public static List<QuotaReading> Parse(string json, string salt)
        {
            Dictionary<string, object> root;
            try { root = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 }.DeserializeObject(json) as Dictionary<string, object>; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            var result = Obj(root, "result");
            var limits = Obj(result, "rateLimits");
            if (limits == null) return null;
            var all = new List<QuotaReading>();
            foreach (var p in new[] { "claude", "codex", "antigravity" })
            {
                var section = Obj(result, p);
                var now = Obj(limits, p);
                string id = Str(Obj(Obj(now, "usageMetadata"), "readingAccount"), "accountId") ?? Str(section, "activeAccountId");
                Add(all, salt, p, Identity(p, section, id), now, null);
                foreach (var o in List(limits, p == "claude" ? "inactiveClaudeAccounts" : p == "codex" ? "inactiveCodexAccounts" : "inactiveAntigravityReads"))
                {
                    string other = Str(o, "accountId") ?? Str(o, "id");
                    if (other != null) Add(all, salt, p, Identity(p, section, other), Obj(o, "rateLimits"), Num(o, "updatedAt"));
                }
            }
            return all;
        }
    }

    // 账号列表：昵称、显不显示、先后顺序和最近一次的数。只在界面线程用。
    sealed class QuotaStore
    {
        public enum Fetch { None, Reading, Ok, Failed, Missing }
        public Fetch State = Fetch.None;
        public string Salt { get; private set; }
        public readonly List<QuotaAccount> Accounts = new List<QuotaAccount>();
        const int KeepDays = 14, MaxName = 16;
        readonly string file;

        public QuotaStore(string dataDir) { file = Path.Combine(dataDir, "quota.json"); Load(); }

        static string Iso(DateTime? t) { return t == null ? null : t.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture); }
        static DateTime? Date(object o)
        {
            DateTime t;
            return o is string && DateTime.TryParse((string)o, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t) ? t.ToLocalTime() : (DateTime?)null;
        }

        void Load()
        {
            try
            {
                if (File.Exists(file))
                {
                    var d = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(file, Encoding.UTF8));
                    Salt = (string)d["salt"];
                    foreach (Dictionary<string, object> a in (object[])d["accounts"])
                    {
                        Func<string, object> get = k => { object v; return a.TryGetValue(k, out v) ? v : null; };
                        Func<string, QuotaWindow> win = k => get(k) == null ? null : new QuotaWindow { Used = Convert.ToDouble(get(k), CultureInfo.InvariantCulture), Reset = Date(get(k + "Reset")) };
                        Accounts.Add(new QuotaAccount
                        {
                            Key = (string)get("key"), Provider = (string)get("provider"), Plan = get("plan") as string ?? "", Name = Clean(get("name") as string),
                            Mail = get("mail") as string, PlanAt = Date(get("planAt")) ?? DateTime.MinValue,
                            Show = !(get("show") is bool) || (bool)get("show"), Added = Convert.ToInt32(get("added") ?? 0), Five = win("five"), Week = win("week"),
                            At = Date(get("at")) ?? DateTime.MinValue, Seen = Date(get("seen")) ?? DateTime.Now
                        });
                    }
                    Accounts.RemoveAll(a => string.IsNullOrEmpty(a.Key) || a.Provider == null);
                }
            }
            catch (Exception ex)
            {
                // 坏了就重来：下次读到数据会重新列出来，留一份坏的备查
                Accounts.Clear(); Salt = null;
                Log.Write("额度账号列表读不出来，已重新建立：" + ex.GetType().Name);
                try { File.Copy(file, file + ".bad", true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            if (string.IsNullOrEmpty(Salt)) Salt = Guid.NewGuid().ToString("N");
        }

        public void Save()
        {
            var list = new List<object>();
            foreach (var a in Accounts)
            {
                var d = new Dictionary<string, object> { { "key", a.Key }, { "provider", a.Provider }, { "plan", a.Plan }, { "name", a.Name }, { "show", a.Show }, { "added", a.Added }, { "seen", Iso(a.Seen) } };
                if (a.Mail != null) d["mail"] = a.Mail;
                if (a.PlanAt != DateTime.MinValue) d["planAt"] = Iso(a.PlanAt);
                if (a.At != DateTime.MinValue) d["at"] = Iso(a.At);
                if (a.Five != null) { d["five"] = a.Five.Used; d["fiveReset"] = Iso(a.Five.Reset); }
                if (a.Week != null) { d["week"] = a.Week.Used; d["weekReset"] = Iso(a.Week.Reset); }
                list.Add(d);
            }
            string tmp = file + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "salt", Salt }, { "accounts", list } }), new UTF8Encoding(false));
                if (File.Exists(file)) File.Replace(tmp, file, null); else File.Move(tmp, file);
            }
            catch (IOException ex) { Log.Write("额度账号列表没存上：" + ex.GetType().Name); }
            catch (UnauthorizedAccessException ex) { Log.Write("额度账号列表没存上：" + ex.GetType().Name); }
        }

        static string Clean(string s)
        {
            s = (s ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            return s.Length > MaxName ? s.Substring(0, MaxName) : s;
        }

        static int Rank(string provider) { return provider == "claude" ? 0 : provider == "codex" ? 1 : 2; }

        // 换了来源也要认出是同一个账号，名称、顺序和开关才不会丢
        QuotaAccount Find(QuotaReading r)
        {
            var a = Accounts.Find(x => x.Key == r.Key);
            if (a != null) return a;
            bool weak = r.Key.StartsWith("~", StringComparison.Ordinal);
            var like = Accounts.FindAll(x => x.Provider == r.Provider && (weak || x.Key.StartsWith("~", StringComparison.Ordinal)) &&
                (r.Mail != null && x.Mail != null ? x.Mail == r.Mail : r.Provider == "antigravity")); // Agent HUD 不给反重力的邮箱，只有一个就是它
            if (like.Count != 1) return null;
            if (!weak) like[0].Key = r.Key;
            return like[0];
        }

        // 没轮到的账号留着上次的数（换号后还看得到），两周没再出现才拿掉
        public void Merge(List<QuotaReading> readings, DateTime now)
        {
            foreach (var r in readings)
            {
                var a = Find(r);
                if (a == null)
                {
                    int n = 0;
                    foreach (var x in Accounts) n = Math.Max(n, x.Added + 1);
                    a = new QuotaAccount { Key = r.Key, Provider = r.Provider, Added = n };
                    int at = Accounts.FindLastIndex(x => Rank(x.Provider) <= Rank(r.Provider));
                    Accounts.Insert(at + 1, a);
                }
                a.Seen = now;
                if (r.Mail != null) a.Mail = r.Mail;
                // 套餐以 Agent HUD 说的为准：Orca 分不出 Max，会一直报登录时的 Pro。它两周没再说过才用别处的
                if (r.PlanSure) a.PlanAt = now;
                if (r.Plan != "" && (r.PlanSure || (now - a.PlanAt).TotalDays > KeepDays)) a.Plan = r.Plan;
                // 出错时带回来的数只在手上没有数时才用，免得把旧数当成刚更新的
                if (r.Any && (!a.Any || (!r.Failed && r.At >= a.At))) { a.Five = r.Five; a.Week = r.Week; a.At = r.At; }
            }
            Accounts.RemoveAll(a => (now - a.Seen).TotalDays > KeepDays);
        }

        // 套餐代号换成平常的写法：max_20x → Max 20x。没见过的按原词写，太长或说不清的不写
        internal static string PlanText(string plan)
        {
            string p = (plan ?? "").Trim().ToLowerInvariant();
            if (p.Contains("business")) return "Business";
            if (p.Contains("enterprise")) return "Enterprise";
            if (p.StartsWith("edu")) return "Edu";
            if (p == "prolite") return "Pro Lite";
            var words = new List<string>();
            foreach (var w in p.Split(new[] { '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                if (w != "claude" && w != "chatgpt") words.Add(char.ToUpperInvariant(w[0]) + w.Substring(1));
            string r = string.Join(" ", words);
            return r.Length > 14 || r == "Unknown" || r == "None" ? "" : r;
        }

        static string Base(QuotaAccount a)
        {
            switch (a.Provider)
            {
                case "claude": return ("Claude " + PlanText(a.Plan)).TrimEnd();
                case "codex": return ("GPT " + PlanText(a.Plan)).TrimEnd();
                default: return "反重力";
            }
        }

        // 没起昵称的按来源叫；同名的按发现先后编号，换顺序不会换名字
        public string NameOf(QuotaAccount a)
        {
            if (a.Name != "") return a.Name;
            int same = 0, before = 0;
            foreach (var x in Accounts) if (Base(x) == Base(a)) { same++; if (x.Added < a.Added) before++; }
            return same > 1 ? Base(a) + " " + (before + 1) : Base(a);
        }

        public void Rename(QuotaAccount a, string name)
        {
            a.Name = "";
            name = Clean(name);
            if (name != NameOf(a)) a.Name = name;
        }

        public bool Move(string key, int by)
        {
            int i = Accounts.FindIndex(a => a.Key == key), j = i + by;
            if (i < 0 || j < 0 || j >= Accounts.Count) return false;
            var t = Accounts[i]; Accounts[i] = Accounts[j]; Accounts[j] = t;
            return true;
        }

        public List<QuotaView> Views(DateTime now)
        {
            var r = new List<QuotaView>();
            foreach (var a in Accounts) if (a.Show) r.Add(QuotaText.View(a, NameOf(a), now));
            if (Accounts.Count == 0 && (State == Fetch.Failed || State == Fetch.Missing)) r.Add(new QuotaView { Name = "额度", Age = "读不到" });
            return r;
        }

        // 面板抬头：最新的一份是什么时候的
        public string Updated(DateTime now)
        {
            DateTime at = DateTime.MinValue;
            foreach (var a in Accounts) if (a.Show && a.At > at) at = a.At;
            if (at == DateTime.MinValue) return "";
            int m = (int)Math.Max(0, (now - at).TotalMinutes);
            return m < 1 ? "刚刚更新" : m < 60 ? m + " 分钟前更新" : "";
        }
    }

    // 定时要额度，按 Orca、Agent HUD、Codex 的先后，前面的读不到才问下一个。只读，不切账号、不登录。
    sealed class QuotaSource : IDisposable
    {
        public const int Every = 60000, Timeout = 20000;
        public event Action<List<QuotaReading>, bool> Read; // 读到的（失败为 null）、有没有能问的来源。在后台线程触发
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly string salt;
        readonly Func<string> find, findHud, findCodex;
        const int PlanEvery = 30; // 用 Orca 时，隔多少分钟向 Agent HUD 核对一次套餐
        DateTime planAt = DateTime.MinValue;
        List<QuotaReading> plans;
        volatile bool hosting, once, dead;
        string lastError = "", lastFrom = "Orca";
        Thread thread;

        // 测试和模拟时传进来的查找方法说了算，不碰真的程序
        public QuotaSource(string salt, Func<string> orca = null, Func<string> hud = null, Func<string> codex = null)
        {
            this.salt = salt;
            bool real = orca == null && hud == null && codex == null;
            Func<string> none = () => null;
            find = orca ?? (real ? FindOrca : none); findHud = hud ?? (real ? QuotaMore.FindHud : none); findCodex = codex ?? (real ? AppServerQueue.FindCodex : none);
        }

        public static string FindOrca()
        {
            string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\orca\resources\bin\orca.exe");
            if (File.Exists(home)) return home;
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try { var f = Path.Combine(dir.Trim().Trim('"'), "orca.exe"); if (Path.IsPathRooted(f) && File.Exists(f)) return f; }
                catch (ArgumentException) { }
            }
            return null;
        }

        void Wake()
        {
            if (thread == null) { thread = new Thread(Loop) { IsBackground = true, Name = "Quota", Priority = ThreadPriority.BelowNormal }; thread.Start(); }
            wake.Set();
        }

        public bool Hosting { set { if (hosting == value) return; hosting = value; if (value) Wake(); } }
        public void ReadOnce() { once = true; Wake(); }

        void Loop()
        {
            while (!dead)
            {
                wake.WaitOne(hosting ? Every : -1);
                if (dead) return;
                if (!hosting && !once) continue;
                once = false;
                string error, from; bool any;
                var got = Get(out from, out error, out any);
                if (error != lastError) { lastError = error; Log.Write(error == "" ? "额度：读取恢复正常" : "额度：读不到（" + error + "）"); }
                if (got != null && from != lastFrom) { lastFrom = from; Log.Write("额度：现在从 " + from + " 读取"); }
                var h = Read; if (h != null && !dead) h(got, any);
            }
        }

        List<QuotaReading> Get(out string from, out string error, out bool any)
        {
            List<QuotaReading> got = null;
            string why = "", exe = null;
            any = false; from = "Orca";
            try
            {
                exe = find();
                if (exe != null)
                {
                    any = true;
                    string text = Run(exe, "account list --json", Timeout, out why);
                    if (text != null && (got = QuotaParser.Parse(text, salt)) == null) why = "内容认不出来";
                }
            }
            catch (Exception ex) { why = ex.GetType().Name; }
            if (got != null && got.Count > 0)
            {
                if ((DateTime.Now - planAt).TotalMinutes >= PlanEvery) { planAt = DateTime.Now; bool has = false; string no = ""; plans = Try(findHud, QuotaMore.Hud, ref has, ref no) ?? plans; }
                foreach (var r in got)
                    foreach (var p in plans ?? new List<QuotaReading>())
                        if (p.PlanSure && p.Mail != null && p.Provider == r.Provider && p.Mail == r.Mail && got.FindAll(x => x.Mail == r.Mail).Count == 1) { r.Plan = p.Plan; r.PlanSure = true; }
                error = ""; return got;
            }
            string first = why == "" ? "" : "Orca " + why;
            var other = Try(findHud, QuotaMore.Hud, ref any, ref first);
            if (other != null) { from = "Agent HUD"; error = ""; return other; }
            other = Try(findCodex, QuotaMore.Codex, ref any, ref first);
            if (other != null) { from = "Codex"; error = ""; return other; }
            error = got != null ? "" : first != "" ? first : any ? "没有返回额度" : "没有装 Orca、Agent HUD 或 Codex";
            return got;
        }

        delegate List<QuotaReading> Reader(string exe, string salt, int timeoutMs);
        List<QuotaReading> Try(Func<string> where, Reader read, ref bool any, ref string why)
        {
            try
            {
                string exe = where();
                if (exe == null) return null;
                any = true;
                return read(exe, salt, Timeout);
            }
            catch (Exception ex) { if (why == "") why = ex.GetType().Name; return null; }
        }

        // 不看错误输出的内容，免得把账号信息带进记录
        internal static string Run(string exe, string args, int timeoutMs, out string error)
        {
            error = "";
            var info = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(exe)
            };
            using (var p = Process.Start(info))
            {
                var sb = new StringBuilder();
                var done = new ManualResetEvent(false);
                p.OutputDataReceived += (o, e) => { if (e.Data == null) done.Set(); else lock (sb) if (sb.Length < 4 * 1024 * 1024) sb.AppendLine(e.Data); };
                p.ErrorDataReceived += (o, e) => { };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(timeoutMs))
                {
                    error = "超时";
                    Kill(p);
                    return null;
                }
                done.WaitOne(2000);
                if (p.ExitCode != 0) { error = "退出码 " + p.ExitCode; return null; }
                lock (sb) return sb.ToString();
            }
        }

        // 只结束自己刚启动的那条命令和它带起来的子进程
        internal static void Kill(Process p)
        {
            try
            {
                var k = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"), "/PID " + p.Id + " /T /F") { UseShellExecute = false, CreateNoWindow = true });
                using (k) k.WaitForExit(5000);
            }
            catch (System.ComponentModel.Win32Exception) { }
            try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        }

        public void Dispose() { dead = true; hosting = false; wake.Set(); }
    }
}
