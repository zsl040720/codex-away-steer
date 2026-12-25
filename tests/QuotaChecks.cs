using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;

namespace CodexAwaySteer
{
    // 额度：全部用编出来的数据，不运行真的 Orca。邮箱用 example.com。
    static class QuotaChecks
    {
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        static long Ms(DateTime t) { return (long)(t.ToUniversalTime() - Epoch).TotalMilliseconds; }

        static string Win(double used, int minutes, DateTime? reset)
        {
            return "{\"usedPercent\":" + used + ",\"windowMinutes\":" + minutes + ",\"resetsAt\":" + (reset == null ? "null" : Ms(reset.Value).ToString()) + "}";
        }
        static string Limits(string session, string weekly, DateTime at, string more = "")
        {
            return "{\"session\":" + session + ",\"weekly\":" + weekly + ",\"updatedAt\":" + Ms(at) + ",\"status\":\"ok\"" + more + "}";
        }

        static string Sample(DateTime now)
        {
            string gem = "\"buckets\":[{\"name\":\"Gemini Models · Weekly\",\"usedPercent\":16,\"windowMinutes\":10080,\"resetsAt\":null}," +
                "{\"name\":\"Gemini Models · Five Hour\",\"usedPercent\":63,\"windowMinutes\":300,\"resetsAt\":null}," +
                "{\"name\":\"Claude and GPT models · Weekly\",\"usedPercent\":7,\"windowMinutes\":10080,\"resetsAt\":null}]";
            return "{\"ok\":true,\"result\":{" +
                "\"claude\":{\"accounts\":[{\"id\":\"id-one\",\"email\":\"one@example.com\"},{\"id\":\"id-two\",\"email\":\"two@example.com\"}],\"activeAccountId\":\"id-one\",\"systemDefaultEmail\":\"One@example.com\"}," +
                "\"codex\":{\"accounts\":[],\"activeAccountId\":null,\"systemDefault\":{\"email\":\"one@example.com\",\"providerAccountId\":\"p\"}}," +
                "\"antigravity\":{\"accounts\":[],\"currentAccount\":{\"email\":\"one@example.com\"}}," +
                "\"rateLimits\":{" +
                "\"claude\":" + Limits(Win(5, 300, now.AddHours(3)), Win(81, 10080, now.AddDays(2)), now, ",\"planType\":\"pro\"") + "," +
                "\"inactiveClaudeAccounts\":[" +
                "{\"accountId\":\"system-default-login\",\"rateLimits\":" + Limits(Win(4, 300, now.AddHours(3)), Win(81, 10080, now.AddDays(2)), now.AddMinutes(-5)) + "}," +
                "{\"accountId\":\"id-two\",\"rateLimits\":" + Limits(Win(21, 300, now.AddHours(2)), Win(17, 10080, now.AddDays(3)), now.AddMinutes(-3)) + "}]," +
                "\"codex\":" + Limits("null", Win(98, 10080, now.AddDays(4)), now) + ",\"inactiveCodexAccounts\":[]," +
                "\"antigravity\":" + Limits(Win(63, 300, null), Win(16, 10080, null), now, "," + gem) + "}}}";
        }

        static string HudQuota(string vendor, string id, string who, string name, bool all, int seconds, double used, DateTime reset, DateTime at)
        {
            return "{\"vendor\":\"" + vendor + "\",\"accountId\":\"" + id + "\",\"account\":\"" + who + "\",\"name\":\"" + name + "\",\"allModels\":" + (all ? "true" : "false") + ",\"windowDurationSeconds\":" + seconds +
                ",\"usedPercent\":" + used + ",\"resetAt\":\"" + reset.ToUniversalTime().ToString("o") + "\",\"observedAt\":\"" + at.ToUniversalTime().ToString("o") + "\"}";
        }

        static object HudSample(DateTime now, string more = "")
        {
            string json = "{\"structuredContent\":{\"accounts\":[{\"id\":\"h1\",\"plan\":\"pro\"},{\"id\":\"h2\",\"plan\":\"max_5x\"},{\"id\":\"h3\",\"plan\":\"pro\"}],\"quotas\":[" + string.Join(",", new[] {
                HudQuota("claude", "h1", "one@example.com", "Current session", true, 18000, 6, now.AddHours(3), now),
                HudQuota("claude", "h1", "one@example.com", "Weekly", true, 604800, 82, now.AddDays(2), now),
                HudQuota("claude", "h2", "Two@example.com", "Current session", true, 18000, 22, now.AddHours(2), now),
                HudQuota("claude", "h2", "Two@example.com", "Weekly", true, 604800, 18, now.AddDays(3), now),
                HudQuota("claude", "h2", "Two@example.com", "Weekly Fable", false, 604800, 0, now.AddDays(3), now),
                HudQuota("codex", "h3", "one@example.com", "Weekly", true, 604800, 99, now.AddDays(4), now),
                HudQuota("antigravity", "h4", "someone", "Gemini Models Five Hour", false, 18000, 21.7, now.AddHours(1), now),
                HudQuota("antigravity", "h4", "someone", "Claude and GPT models Weekly", false, 604800, 50, now.AddDays(1), now),
                HudQuota("cursor", "h5", "x", "Monthly", true, 604800, 1, now.AddDays(1), now) }) + more + "]}}";
            return new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(json);
        }

        // 没装 Orca 时的两个来源，以及换来源时认得出同一个账号
        static void CheckSources(Action<bool, string> check, string dir, DateTime now)
        {
            Func<string, object> obj = s => new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(s);
            var hud = QuotaMore.ParseHud(HudSample(now), "salt");
            check(hud != null && hud.Count == 4 && hud[0].Five.Used == 6 && hud[0].Week.Used == 82 && hud[1].Week.Used == 18 && hud[2].Five == null && hud[2].Week.Used == 99 && hud[3].Five.Used == 21.7 && hud[3].Week == null,
                "Agent HUD：只取总额度和 Gemini 那组，别的软件不列");
            check(Math.Abs((hud[0].Five.Reset.Value - now.AddHours(3)).TotalSeconds) < 1 && Math.Abs((hud[0].At - now).TotalSeconds) < 1, "Agent HUD：恢复时间和读取时间换成本地时间");
            check(QuotaMore.ParseHud(null, "s") == null && QuotaMore.ParseHud(obj("{\"content\":[{\"text\":\"坏的\"}]}"), "s") == null && QuotaMore.ParseHud(obj("{\"structuredContent\":{\"quotas\":[3,{}]}}"), "s") == null, "Agent HUD：认不出的内容当作读不到");
            var twins = QuotaMore.ParseHud(HudSample(now, "," + HudQuota("claude", "h9", "one@example.com", "Weekly", true, 604800, 3, now.AddDays(1), now)), "salt");
            check(twins.Count == 5 && twins[0].Mail == null && twins[4].Mail == null && twins[0].Key != twins[4].Key && twins[1].Mail != null, "Agent HUD：同一邮箱下两个账号分开列");

            var acc = obj("{\"account\":{\"type\":\"chatgpt\",\"email\":\"one@example.com\"}}");
            var cx = QuotaMore.ParseCodex(acc, obj("{\"rateLimits\":{\"planType\":\"plus\",\"primary\":{\"usedPercent\":12,\"windowDurationMins\":300,\"resetsAt\":" + Ms(now.AddHours(2)) / 1000 + "},\"secondary\":{\"usedPercent\":34,\"windowDurationMins\":10080,\"resetsAt\":null}}}"), "salt", now);
            check(cx.Count == 1 && cx[0].Five.Used == 12 && cx[0].Week.Used == 34 && cx[0].Plan == "plus" && Math.Abs((cx[0].Five.Reset.Value - now.AddHours(2)).TotalSeconds) < 2, "Codex：只有当前登录的 GPT 账号");
            check(QuotaMore.ParseCodex(null, null, "s", now) == null && QuotaMore.ParseCodex(null, obj("{\"rateLimits\":{}}"), "s", now) == null, "Codex：没登录当作读不到");

            foreach (bool orcaFirst in new[] { true, false })
            {
                var st = new QuotaStore(dir + orcaFirst);
                var orca = QuotaParser.Parse(Sample(now), "salt"); hud = QuotaMore.ParseHud(HudSample(now), "salt");
                st.Merge(orcaFirst ? orca : hud, now);
                st.Rename(st.Accounts[1], "工作号"); st.Accounts[3].Show = false; st.Save();
                st = new QuotaStore(dir + orcaFirst);
                st.Merge(orcaFirst ? hud : orca, now.AddMinutes(1)); st.Merge(orcaFirst ? orca : hud, now.AddMinutes(2)); st.Merge(cx, now.AddMinutes(3));
                check(st.Accounts.Count == 4 && st.Accounts[1].Name == "工作号" && !st.Accounts[3].Show, (orcaFirst ? "Orca 换到 Agent HUD" : "Agent HUD 换到 Orca") + "再换回来：还是那几个账号，名称和开关都在");
                check(st.Accounts[1].Plan == "max_5x" && st.Accounts[0].Plan == "pro", "Orca 说是 Pro、Agent HUD 说是 Max 时，听 Agent HUD 的");
                if (orcaFirst) { st.Merge(QuotaParser.Parse(Sample(now), "salt"), now.AddDays(15)); check(st.Accounts[0].Plan == "pro" && st.Accounts.Count == 4, "停用 Agent HUD 两周后改听 Orca"); }
                string saved = File.ReadAllText(Path.Combine(dir + orcaFirst, "quota.json"));
                check(!saved.Contains("@") && !saved.Contains("example"), "存盘的文件里仍然没有邮箱");
            }

            // 真的起一个会照格式回答的小程序：能问到、不回答会超时、提前退出不卡
            string ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var ask = new[] { "{\"id\":1}", "{\"method\":\"x\"}", "{\"id\":2}" };
            var clock = Stopwatch.StartNew();
            var r = QuotaMore.Ask(ps, "-NoProfile -Command \"$i=0; while(($l=[Console]::In.ReadLine()) -ne $null){ if($l -match 'id'){ $i++; '杂音'; '{\\\"method\\\":\\\"note\\\"}'; '{\\\"id\\\":'+$i+',\\\"result\\\":{\\\"n\\\":'+$i+'}}' } }\"", 15000, ask, 2);
            check(r != null && QuotaParser.Num(r[1], "n") == 1 && QuotaParser.Num(r[2], "n") == 2, "一问一答：夹着别的内容也对得上");
            clock.Restart();
            check(QuotaMore.Ask(ps, "-NoProfile -Command \"Start-Sleep 30\"", 1500, ask, 2) == null && clock.ElapsedMilliseconds < 9000, "对方不回答会超时结束");
            check(QuotaMore.Ask(ps, "-NoProfile -Command \"exit 3\"", 15000, ask, 2) == null, "对方提前退出当作读不到");
        }

        // 模拟连续 8 小时、每分钟换一处，数每个像素亮了多久
        static void CheckBurn(Action<bool, string> check)
        {
            var now = DateTime.Now;
            float worst = 0; string where = "", all = "";
            double least = double.MaxValue;
            foreach (bool ring in new[] { false, true })
                foreach (int n in new[] { 1, 5, 6, 12 })
                    foreach (float s in new[] { 1f, 1.5f })
                    {
                        var views = new List<QuotaView>();
                        for (int i = 0; i < n; i++)
                            views.Add(QuotaText.View(new QuotaAccount { Five = new QuotaWindow { Used = 88, Reset = now.AddHours(3) }, Week = new QuotaWindow { Used = 95, Reset = now.AddDays(3) }, At = now }, "示例账号 " + i, now));
                        var screen = new Size(1920, 1080);
                        using (var bmp = QuotaDraw.Strip(views, ring, s, 1920 / s * QuotaStrip.MaxW, 1080 / s * QuotaStrip.MaxH(ring), "托管中 · 已送出 0 条"))
                        {
                            var data = bmp.LockBits(new Rectangle(Point.Empty, bmp.Size), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                            var px = new byte[data.Stride * bmp.Height];
                            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, px, 0, px.Length);
                            bmp.UnlockBits(data);
                            var lit = new List<int>();
                            for (int y = 0; y < bmp.Height; y++)
                                for (int x = 0; x < bmp.Width; x++)
                                {
                                    int o = y * data.Stride + x * 4;
                                    if (Math.Max(px[o], Math.Max(px[o + 1], px[o + 2])) * QuotaStrip.Glow >= 16) lit.Add(y * 1920 + x);
                                }
                            var area = Wander.Area(screen, bmp.Size, ring);
                            var w = new Wander(new Random(7));
                            var heat = new ushort[1920 * 1080];
                            var last = PointF.Empty;
                            for (int m = 0; m < 480; m++)
                            {
                                var p = w.Next(area);
                                if (p.X < 0 || p.Y < 0 || p.X + bmp.Width > 1920 || p.Y + bmp.Height > 1080) throw new InvalidDataException("出屏了");
                                if (m > 0) least = Math.Min(least, Math.Sqrt((p.X - last.X) * (p.X - last.X) + (p.Y - last.Y) * (p.Y - last.Y)) / s);
                                last = p;
                                int off = (int)p.Y * 1920 + (int)p.X;
                                foreach (int i in lit) heat[off + i]++;
                            }
                            int max = 0;
                            foreach (var h in heat) max = Math.Max(max, h);
                            float share = max / 480f;
                            string name = (ring ? "圆环" : "文字") + " " + n + " 个 " + s * 100 + "%";
                            all += "  " + name + "：" + (share * 100).ToString("0") + "%（活动范围 " + (int)area.Width + "×" + (int)area.Height + "）\n";
                            if (share > worst) { worst = share; where = name; }
                        }
                    }
            Console.WriteLine("8 小时里同一像素最多亮多久：\n" + all + "  最高 " + (worst * 100).ToString("0") + "%（" + where + "），相邻两处最近 " + least.ToString("0") + " 逻辑像素");
            check(worst <= 0.35f, "连续 8 小时，同一个像素亮着的时间不超过 35%");
            check(least >= 29, "每次至少挪开一个圆环粗细加一行字");
        }

        public static void Run(string dir, Action<bool, string> check)
        {
            var now = DateTime.Now;
            var got = QuotaParser.Parse(Sample(now), "salt");
            check(got != null && got.FindAll(r => r.Provider == "claude").Count == 2, "正在用的账号在两处出现，只算一个");
            var one = got.Find(r => r.Provider == "claude" && r.Five.Used == 5);
            check(one != null && one.Week.Used == 81, "重复的留更新的那份");
            var gpt = got.Find(r => r.Provider == "codex");
            check(gpt != null && gpt.Five == null && gpt.Week.Used == 98, "没有 5 小时窗口的只有本周");
            var ag = got.Find(r => r.Provider == "antigravity");
            check(ag.Five.Used == 63 && ag.Week.Used == 16 && got.Count == 4, "反重力只列 Gemini 的 5 小时和本周，另一组不列");
            check(QuotaParser.Parse(Sample(now), "salt")[0].Key == got[0].Key && QuotaParser.Parse(Sample(now), "other")[0].Key != got[0].Key, "账号记号：同一台不变，换盐就不同");
            check(QuotaParser.Parse("", "s") == null && QuotaParser.Parse("[1]", "s") == null && QuotaParser.Parse("{\"result\":{}}", "s") == null && QuotaParser.Parse("不是 JSON", "s") == null, "认不出的内容当作读不到，不出错");
            check(QuotaParser.Parse("{\"result\":{\"rateLimits\":{\"claude\":{\"session\":\"x\",\"weekly\":{\"usedPercent\":\"9\"}},\"inactiveClaudeAccounts\":[3,null,{}]}}}", "s") != null, "哪一项不对只少哪一项");

            var store = new QuotaStore(dir);
            store.Merge(got, now);
            check(store.Views(now).Count == 4 && store.Accounts.Count == 4, "读到的账号都列出来，默认都显示");
            var names = new List<string>();
            foreach (var v in store.Views(now)) names.Add(v.Name);
            check(string.Join("|", names) == "Claude Pro|Claude|GPT|反重力", "没起昵称时按来源叫");
            var plans = new QuotaStore(dir + "-plans");
            Action<string, string, string> plan = (id, who, p) => plans.Merge(new List<QuotaReading> { new QuotaReading { Key = id, Provider = who, Plan = p, Week = new QuotaWindow { Used = 1, Reset = now.AddDays(1) }, At = now } }, now);
            plan("1", "claude", "pro"); plan("2", "claude", "max_5x"); plan("3", "claude", "max_20x"); plan("4", "codex", "pro"); plan("5", "codex", "plus"); plan("6", "codex", "self_serve_business_usage_based");
            Func<string, string> nm = id => plans.NameOf(plans.Accounts.Find(x => x.Key == id));
            check(nm("1") == "Claude Pro" && nm("2") == "Claude Max 5x" && nm("3") == "Claude Max 20x" && nm("4") == "GPT Pro" && nm("5") == "GPT Plus" && nm("6") == "GPT Business", "自动认出套餐：Claude 和 GPT 都写上，Max 分 5x 和 20x");
            plan("1", "claude", "max_20x"); plan("5", "codex", "");
            check(nm("1") == "Claude Max 20x 1" && nm("3") == "Claude Max 20x 2" && nm("5") == "GPT Plus", "升级套餐后名字跟着变；这次没读到套餐就留着上次的");
            plans.Rename(plans.Accounts.Find(x => x.Key == "1"), "工作号"); plan("1", "claude", "pro");
            check(nm("1") == "工作号" && QuotaStore.PlanText("some_very_long_unknown_plan") == "" && QuotaStore.PlanText(null) == "" && QuotaStore.PlanText("unknown") == "", "自己起过名的不改；认不出的套餐不乱写");
            store.Rename(store.Accounts[1], "  工作\r\n号  ");
            store.Accounts[2].Show = false;
            check(store.Move(store.Accounts[3].Key, -1) && !store.Move(store.Accounts[0].Key, -1), "账号能上移，到头不动");
            store.Save();
            string saved = File.ReadAllText(Path.Combine(dir, "quota.json"));
            check(!saved.Contains("@") && !saved.Contains("example") && !saved.Contains("id-one") && !saved.Contains("id-two") && !saved.Contains("system-default"), "存盘的文件里没有邮箱和账号编号");
            var again = new QuotaStore(dir);
            check(again.Accounts.Count == 4 && again.Accounts[1].Name == "工作  号" && !again.Accounts[3].Show && again.Accounts[2].Provider == "antigravity" &&
                again.Accounts[0].Five.Used == 5 && again.Salt == store.Salt, "昵称、显示、先后顺序和上次的数都存得住");
            again.Merge(got, now);
            check(again.Accounts.Count == 4 && again.Accounts[1].Name == "工作  号", "再读一次不会多出账号，也不改昵称");

            // 失败的读数不能盖掉手上的
            string key = again.Accounts[0].Key;
            again.Merge(new List<QuotaReading> { new QuotaReading { Key = key, Provider = "claude", Failed = true, At = now.AddMinutes(1), Week = new QuotaWindow { Used = 1 } } }, now);
            check(again.Accounts[0].Week.Used == 81, "出错时带回来的数不顶掉原来的");
            again.Merge(new List<QuotaReading>(), now.AddDays(15));
            check(again.Accounts.Count == 0, "两周没再出现的账号才拿掉");
            File.WriteAllText(Path.Combine(dir, "quota.json"), "{坏的");
            check(new QuotaStore(dir).Accounts.Count == 0 && File.Exists(Path.Combine(dir, "quota.json.bad")), "列表文件坏了就重建，留一份坏的");

            // 显示的字
            var noon = new DateTime(2026, 1, 7, 12, 0, 0);
            Func<double, double, double, QuotaView> view = (used, resetH, ageMin) => QuotaText.View(new QuotaAccount { Provider = "claude", Five = new QuotaWindow { Used = used, Reset = noon.AddHours(resetH) }, At = noon.AddMinutes(-ageMin) }, "甲", noon);
            check(view(74.9, 1, 0).Lines[0].Level == 0 && view(75, 1, 0).Lines[0].Level == 1 && view(90, 1, 0).Lines[0].Level == 2, "75% 起变黄，90% 起变红");
            check(view(5, 4, 9).Age == "" && view(5, 4, 25).Age == "25 分钟前" && view(5, 4, 180).Age == "3 小时前", "超过 10 分钟才标多久以前");
            var gone = view(95, -0.1, 25).Lines[0];
            check(gone.Percent == "" && gone.When == "已恢复，等更新" && gone.Frac == 0 && gone.Level == 0, "过了恢复时间不再拿旧数字当真");
            check(view(5, 4, 0).Lines[0].When == "16:00 恢复" && view(5, 13, 0).Lines[0].When == "明天 01:00 恢复" && view(5, 72, 0).Lines[0].When == "周六 12:00 恢复", "恢复时间：今天、明天、周几");
            check(QuotaText.View(new QuotaAccount(), "甲", noon).Age == "读不到", "没有数的账号写读不到");
            check(view(150, 1, 0).Lines[0].Percent == "100%" && view(-3, 1, 0).Lines[0].Percent == "0%", "超出范围的数收在 0 到 100");

            // 多少个账号都放得下
            foreach (bool ring in new[] { false, true })
                for (int n = 1; n <= 24; n++)
                    foreach (float s in new[] { 1f, 1.25f, 1.5f, 2f })
                    {
                        float w = 1920 / s * QuotaStrip.MaxW, h = 1080 / s * QuotaStrip.MaxH(ring) - 34;
                        var f = QuotaDraw.Fit(n, ring, w, h);
                        if (f.W > w + 1 || f.H > h + 1 || f.Cols * f.Rows < n) throw new InvalidDataException("放不下：" + n + " 个，缩放 " + s);
                    }
            check(true, "1 到 24 个账号、四种缩放都不出屏幕");

            // 后台读取
            string error, cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var t = Stopwatch.StartNew();
            check(QuotaSource.Run(cmd, "/c ping -n 30 127.0.0.1", 600, out error) == null && error == "超时" && t.ElapsedMilliseconds < 8000, "取额度的命令卡住会超时结束");
            check(QuotaSource.Run(cmd, "/c exit 3", 5000, out error) == null && error == "退出码 3", "命令失败当作读不到");
            var done = new AutoResetEvent(false);
            int reads = 0; bool installed = true; List<QuotaReading> last = null;
            using (var src = new QuotaSource("s", () => null))
            {
                src.Read += (r, ok) => { reads++; installed = ok; last = r; done.Set(); };
                src.ReadOnce();
                check(done.WaitOne(3000) && !installed && last == null, "什么都没装：报没有来源，不出错");
                src.Hosting = true;
                check(done.WaitOne(3000), "开始托管马上读一次");
                src.Hosting = false;
                int was = reads;
                Thread.Sleep(300);
                check(reads == was, "不托管就不读");
            }

            CheckSources(check, Path.Combine(dir, "sources"), now);

            CheckBurn(check);

            // 字没变不重画
            using (var strip = new QuotaStrip(new Rectangle(0, 0, 1280, 720), 1, true))
            {
                LayeredWindow.CaptureHook = (w, b) => { };
                try
                {
                    var v = store.Views(now);
                    strip.Set(v); strip.Set(store.Views(now.AddSeconds(20)));
                    check(strip.Painted == 1, "数字没变就不重画");
                    strip.Set(store.Views(now.AddMinutes(25)));
                    check(strip.Painted == 2, "旧了要重画，写上多久以前");
                    var p0 = strip.Location;
                    for (int i = 0; i < 100; i++) strip.Step(true, 0.1f);
                    for (int i = 0; i < 3000; i++) strip.Step(false, 0.1f);
                    check(strip.Moved == 0 && strip.Location == p0 && strip.Visibility == 0, "解锁面板在的时候让开，也不挪");
                    float lowest = 1; bool jumped = false;
                    for (int i = 0; i < 700 && strip.Moved == 0; i++) { var q = strip.Location; strip.Step(true, 0.1f); lowest = Math.Min(lowest, strip.Visibility); if (strip.Location != q && strip.Visibility > 0.11f) jumped = true; }
                    check(strip.Moved == 1 && strip.Location != p0 && !jumped, "面板收起后接着挪：先淡出，看不见时才换位置");
                    for (int i = 0; i < 15; i++) strip.Step(true, 0.1f);
                    check(strip.Visibility == 1 && strip.Painted == 2, "在新位置淡入，换位置不重画");
                    strip.Set(new List<QuotaView>());
                    check(strip.Empty, "没有要显示的就收掉");
                }
                finally { LayeredWindow.CaptureHook = null; }
            }

            var cfg = Settings.Load(Path.Combine(dir, "cfg"));
            check(cfg.Quota == QuotaMode.Off, "显示额度默认关");
            cfg.Quota = QuotaMode.Ring; cfg.Save();
            check(Settings.Load(Path.Combine(dir, "cfg")).Quota == QuotaMode.Ring, "显示方式存得住");
        }
    }
}
