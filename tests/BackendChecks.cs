using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 在隔离目录运行。只用合成队列和指定的模拟窗口，无实际 app-server、托盘或注册表操作。
    static class BackendChecks
    {
        static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidDataException(label);
            Console.WriteLine("PASS " + label);
        }

        static void CheckPin(string dir)
        {
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "unlock.pin");
            double t = 100;
            Func<double> clock = () => t;
            var p = new PinGate(dir, clock);
            Func<string, PinResult> type = s => { var r = PinResult.Typing; foreach (char c in s) r = p.Press(c - '0'); return r; };
            p.Begin(10);
            Check(!p.Enabled && !p.Required && p.FreeSeconds == 0 && type("2580") == PinResult.Typing && p.Entry == "", "没设密码：不要求、不收数字");
            Check(!PinGate.Valid("123") && !PinGate.Valid("1234567") && !PinGate.Valid("12a4") && PinGate.Valid("1234") && PinGate.Valid("123456"), "只收 4～6 位数字");
            p.Set("25803");
            Check(!File.ReadAllText(file).Contains("25803"), "文件里没有密码原文");
            p = new PinGate(dir, clock);
            Check(p.Enabled && p.Len == 5, "重开后密码还在");
            p.Begin(10);
            Check(!p.Required && p.FreeSeconds == 10, "刚进托管不用密码");
            t += 9.9; bool free = !p.Required; t += 0.2;
            Check(free && p.Required && p.FreeSeconds == 0, "过了 10 秒才要密码");
            type("258"); p.Press(PinGate.Back); bool back = p.Entry == "25"; p.Press(PinGate.Clear);
            Check(back && p.Entry == "", "退格和清空");
            Check(type("2580") == PinResult.Typing && p.Press(3) == PinResult.Ok && p.Entry == "", "输够位数、输对了马上通过");
            for (int i = 0; i < 4; i++) if (type("11111") != PinResult.Wrong) throw new InvalidDataException("错密码没判错");
            Check(p.FailsLeft == 1 && p.WaitSeconds == 0, "连错 4 次还能再试");
            Check(type("11111") == PinResult.Wrong && p.WaitSeconds == 30 && type("25803") == PinResult.Blocked && p.Entry == "", "连错 5 次要等 30 秒，这时输对也不行");
            t += 30.1;
            Check(p.WaitSeconds == 0 && p.FailsLeft == 5 && type("25803") == PinResult.Ok, "等完 30 秒恢复");
            p.Set("1234");
            Check(p.Len == 4 && p.Try("25803") == PinResult.Wrong && p.Try("1234") == PinResult.Ok, "改密码后旧的不能用");
            p.Remove();
            Check(!p.Enabled && !File.Exists(file) && !new PinGate(dir, clock).Enabled, "关掉后不再要密码");
            foreach (var junk in new[] { "", "1|9|50000|AAAA|BBBB", "乱写" })
            {
                File.WriteAllText(file, junk);
                if (new PinGate(dir, clock).Enabled) throw new InvalidDataException("坏文件被当成密码");
            }
            Check(true, "密码文件坏了当作没设，不会把人关在外面");
            File.Delete(file);
        }

        sealed class StatusQueue : IQueueSource
        {
            int round;
            public List<QueuedThread> Scan(CancellationToken token)
            {
                if (++round > 1) return new List<QueuedThread>();
                var data = new StringReader(@"{""id"":2,""result"":{""data"":[
                    {""id"":""1"",""name"":""甲"",""status"":{""type"":""active"",""activeFlags"":[""waitingOnApproval""]}},
                    {""id"":""2"",""name"":""乙"",""status"":{""type"":""active"",""activeFlags"":[""waitingOnUserInput""]}},
                    {""id"":""3"",""name"":""丙"",""status"":{""type"":""active"",""activeFlags"":[""waitingOnUserInput"",""waitingOnApproval""]}},
                    {""id"":""4"",""name"":""子任务"",""parentThreadId"":""1"",""status"":{""type"":""active"",""activeFlags"":[""waitingOnApproval""]}},
                    {""id"":""5"",""name"":""原对话"",""status"":{""type"":""notLoaded""}}
                ]}}".Replace("\r", "").Replace("\n", ""));
                return AppServerQueue.MapThreads(AppServerQueue.ReadReply<AppServerQueue.ThreadInfo>(data, 2, token));
            }
        }

        static void CheckWaiting(string tag, string mode)
        {
            var spec = new TargetSpec {
                ProcessName = tag == null ? "NoSuchAwaySimProcess" : "chrome",
                PathMustContain = null, TitleMustContain = "模拟 Codex" + tag
            };
            var worker = new Worker(new StatusQueue(), spec, 50);
            var reports = new List<string>();
            using (var done = new ManualResetEvent(false))
            {
                worker.WaitingForApproval += names => {
                    reports.Add(string.Join(",", names));
                    if (reports.Count == 2) worker.Stop();
                };
                worker.Finished += () => done.Set();
                worker.Start();
                if (!done.WaitOne(8000)) { worker.Stop(); throw new TimeoutException("等待名单超时"); }
            }
            var expected = mode == "visible" ? "甲,丙,原对话" : "甲,丙";
            Check(!worker.RestoredWindow && reports.Count == 2 && reports[0] == expected && reports[1] == "",
                mode == "visible" ? "未加载状态只读补查当前对话" :
                mode == "minimized" ? "最小化时不还原、不推断当前对话" :
                "零队列上报批准名单，排除普通提问和子任务，下一轮清空");
        }

        // 托管状态和代选记录：格式要和 hooks\away_hook.py 对得上
        static void CheckAwayState(string dir)
        {
            AwayState.Init(dir);
            var since = DateTime.Now.AddMinutes(-5);
            AwayState.Write(true, LockStyle.Dark, since);
            var st = new System.Web.Script.Serialization.JavaScriptSerializer()
                .DeserializeObject(File.ReadAllText(Path.Combine(dir, "state.json"))) as Dictionary<string, object>;
            long beat = Convert.ToInt64(st["heartbeat"]);
            long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            Check(st["hosting"] is bool && (bool)st["hosting"] && (string)st["style"] == "dark" && Math.Abs(now - beat) < 5000,
                "托管状态文件：hosting=true、毫秒心跳是现在");
            AwayState.Clear();
            st = new System.Web.Script.Serialization.JavaScriptSerializer()
                .DeserializeObject(File.ReadAllText(Path.Combine(dir, "state.json"))) as Dictionary<string, object>;
            Check(st["hosting"] is bool && !(bool)st["hosting"], "解锁后状态改回没在托管");

            Directory.CreateDirectory(AwayState.DecisionsDir);
            Func<DateTime, string> iso = t => t.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            File.WriteAllText(Path.Combine(AwayState.DecisionsDir, DateTime.Now.ToString("yyyy-MM-dd") + ".jsonl"),
                "{\"time\":\"" + iso(since.AddMinutes(-10)) + "\",\"kind\":\"chosen\",\"question\":\"托管前的旧记录\",\"chosen\":\"甲\"}\n" +
                "坏行\n" +
                "{\"time\":\"" + iso(since.AddMinutes(1)) + "\",\"kind\":\"chosen\",\"project\":\"D:\\\\X\",\"session\":\"会话\",\"question\":\"选哪个\",\"options\":[\"甲\",\"乙\"],\"chosen\":\"甲\",\"reason\":\"好撤回\",\"undo\":\"改成乙\"}\n" +
                "{\"time\":\"" + iso(since.AddMinutes(2)) + "\",\"kind\":\"pending\",\"question\":\"进游戏实测\",\"undo\":\"等用户回来做\"}\n",
                new System.Text.UTF8Encoding(false));
            var items = AwayState.Read(since);
            Check(items.Count == 2 && !items[0].Pending && items[0].Options.Count == 2 && items[0].Project == "D:\\X" && items[1].Pending,
                "读回代选记录：托管前的旧记录和坏行都跳过");
            Check(AwayState.CountText(items) == "替你做了 1 个选择，有 1 件事等你" && AwayState.CountText(new List<AwayState.Item>()) == "",
                "面板上的计数文字");
            var file = AwayState.WriteSummary(since, items);
            var text = File.ReadAllText(file);
            Check(text.Contains("【等你回来做（1）】") && text.Contains("进游戏实测") && text.Contains("选项：甲 / 乙　→ 选了：甲") &&
                text.Contains("想改回去：改成乙") && !text.Contains("托管前的旧记录"), "汇总文件写清选项、选了哪个、怎么改回去");
        }

        // 对照 timeanddate.com/sun/china/{beijing,harbin,haikou} 的 2026 年 6、12 月表。
        // 表中时刻为东八区，比较完整时间（含日期、秒），不先取整到分钟。
        static void CheckSun(string name, DateTime day, int riseHour, int riseMinute, int setHour, int setMinute)
        {
            var city = Sun.Cities[Sun.IndexOf(name)];
            var midnight = new DateTimeOffset(day, TimeSpan.FromHours(8));
            DateTime rise, set;
            bool ok = Sun.Times(day, city.Lat, city.Lon, out rise, out set);
            double morning = Math.Abs((rise.ToUniversalTime() - midnight.AddMinutes(riseHour * 60 + riseMinute).UtcDateTime).TotalMinutes);
            double evening = Math.Abs((set.ToUniversalTime() - midnight.AddMinutes(setHour * 60 + setMinute).UtcDateTime).TotalMinutes);
            Check(city.Name == name && ok && morning <= 3 && evening <= 3,
                string.Format(CultureInfo.InvariantCulture, "{0} {1:yyyy-MM-dd} 日出/日落偏差 {2:F2}/{3:F2} 分钟",
                    name, day, morning, evening));
        }

        static void CheckAutomatic(string dir)
        {
            var summer = new DateTime(2026, 6, 21);
            var winter = new DateTime(2026, 12, 22);
            CheckSun("北京", summer, 4, 45, 19, 46);
            CheckSun("北京", winter, 7, 32, 16, 52);
            CheckSun("哈尔滨", summer, 3, 43, 19, 26);
            CheckSun("哈尔滨", winter, 7, 11, 15, 52);
            CheckSun("海口", summer, 6, 0, 19, 20);
            CheckSun("海口", winter, 7, 9, 18, 4);

            var s = Settings.Load(dir);
            Check(s.IdleMinutes == 10 && s.Mode == AutoMode.Schedule && s.DarkFrom == 1380 &&
                s.DarkTo == 420 && s.SunDelay == 0 && s.City == "北京", "自动托管默认值");
            var day = summer;
            var night = day.AddHours(23);
            var morning = day.AddHours(7);
            Check(AutoStyle.Now(s, night.AddSeconds(-1)) == LockStyle.Glow &&
                AutoStyle.Now(s, night) == LockStyle.Dark && AutoStyle.Now(s, day) == LockStyle.Dark &&
                AutoStyle.Now(s, morning.AddSeconds(-1)) == LockStyle.Dark && AutoStyle.Now(s, morning) == LockStyle.Glow,
                "23:00～07:00 跨午夜，包含开始、不含结束");
            Check(AutoStyle.AtHeartbeat(s, night, true, LockStyle.Glow) == LockStyle.Dark &&
                AutoStyle.AtHeartbeat(s, morning, true, LockStyle.Dark) == LockStyle.Glow &&
                AutoStyle.AtHeartbeat(s, night, false, LockStyle.Glow) == LockStyle.Glow &&
                AutoStyle.AtHeartbeat(s, morning, false, LockStyle.Dark) == LockStyle.Dark,
                "按时间：自动进入双向切换，手动进入保持原形态");
            s.DarkFrom = 420; s.DarkTo = 1380;
            Check(AutoStyle.Now(s, day) == LockStyle.Glow && AutoStyle.Now(s, morning) == LockStyle.Dark &&
                AutoStyle.Now(s, night.AddSeconds(-1)) == LockStyle.Dark && AutoStyle.Now(s, night) == LockStyle.Glow,
                "07:00～23:00 同日边界");
            s.DarkTo = s.DarkFrom;
            Check(AutoStyle.Now(s, morning) == LockStyle.Glow && AutoStyle.Now(s, night) == LockStyle.Glow &&
                AutoStyle.Now(s, day) == LockStyle.Glow, "开始等于结束时全天蓝光");
            s.Mode = AutoMode.Dark;
            Check(AutoStyle.Now(s, day) == LockStyle.Dark && AutoStyle.AtHeartbeat(s, day, true, LockStyle.Glow) == LockStyle.Glow,
                "总是暗屏只在进入时选形态");
            s.Mode = AutoMode.Glow;
            Check(AutoStyle.Now(s, night) == LockStyle.Glow && AutoStyle.AtHeartbeat(s, night, true, LockStyle.Dark) == LockStyle.Dark,
                "总是蓝光只在进入时选形态");

            s.Mode = AutoMode.Sun; s.City = "乌鲁木齐"; s.SunDelay = 180;
            var city = Sun.Cities[Sun.IndexOf(s.City)];
            DateTime rise, set, unused;
            Sun.Times(summer, city.Lat, city.Lon, out unused, out set);
            Sun.Times(summer.AddDays(1), city.Lat, city.Lon, out rise, out unused);
            var delayed = set.AddMinutes(180);
            var midnight = new DateTimeOffset(summer.AddDays(1), TimeSpan.FromHours(8)).LocalDateTime;
            Check(delayed > midnight && delayed < rise && AutoStyle.Now(s, midnight) == LockStyle.Glow &&
                AutoStyle.Now(s, delayed.AddSeconds(-1)) == LockStyle.Glow && AutoStyle.Now(s, delayed) == LockStyle.Dark &&
                AutoStyle.Now(s, rise.AddSeconds(-1)) == LockStyle.Dark && AutoStyle.Now(s, rise) == LockStyle.Glow,
                "乌鲁木齐夏至日落推迟 180 分钟，次日凌晨才暗屏、日出结束");
            Check(AutoStyle.AtHeartbeat(s, delayed, true, LockStyle.Glow) == LockStyle.Dark &&
                AutoStyle.AtHeartbeat(s, rise, true, LockStyle.Dark) == LockStyle.Glow &&
                AutoStyle.AtHeartbeat(s, delayed, false, LockStyle.Glow) == LockStyle.Glow &&
                AutoStyle.AtHeartbeat(s, rise, false, LockStyle.Dark) == LockStyle.Dark,
                "日出日落：自动进入双向切换，手动进入保持原形态");
            var z = Settings.Load(Path.Combine(dir, "night"));
            z.Sleep = true; z.SleepFrom = 1410; z.SleepTo = 510; z.Mode = AutoMode.Sun; z.City = "北京";
            var late = summer.AddHours(23.5); var dawn = summer.AddHours(7.5); var up = summer.AddHours(8.5);
            Check(!AutoStyle.Night(z, late.AddSeconds(-1)) && AutoStyle.Night(z, late) && AutoStyle.Night(z, dawn) && !AutoStyle.Night(z, up),
                "睡眠时段：包含开始、不含结束，跨午夜");
            Check(AutoStyle.AtHeartbeat(z, dawn, true, LockStyle.Dark) == LockStyle.Dark && AutoStyle.AtHeartbeat(z, up, true, LockStyle.Dark) == LockStyle.Glow,
                "天亮了还在睡眠时段：不换蓝光，时段过了才换");
            Check(AutoStyle.Describe(z, dawn) == "睡眠时段使用暗屏，08:30 后恢复自动切换", "睡眠时段的说明");
            z.Mode = AutoMode.Glow;
            Check(AutoStyle.Now(z, dawn) == LockStyle.Glow, "指定始终蓝光的，睡眠时段照旧");
            z.Mode = AutoMode.Sun; z.Sleep = false;
            Check(!AutoStyle.Night(z, late) && AutoStyle.Now(z, dawn) == LockStyle.Glow, "没开识别睡眠：和原来一样");
            var before = delayed.Date.AddSeconds(-1);
            if (before >= set && delayed.Date == rise.Date)
                Check(AutoStyle.Describe(s, before).StartsWith("明晚 " + delayed.ToString("HH:mm")) &&
                    AutoStyle.Describe(s, delayed.Date).StartsWith("今晚 " + delayed.ToString("HH:mm")),
                    "推迟跨午夜后菜单显示正确日期");

            s.IdleMinutes = 20; s.DarkFrom = 1410; s.DarkTo = 0;
            s.Save();
            var loaded = Settings.Load(dir);
            Check(loaded.Mode == AutoMode.Sun && loaded.IdleMinutes == 20 && loaded.DarkFrom == 1410 &&
                loaded.DarkTo == 0 && loaded.City == "乌鲁木齐" && loaded.SunDelay == 180, "自动托管设置保存和重载");
            var path = Path.Combine(dir, "settings.ini");
            File.WriteAllText(path, "City=无此城市\nAutoMode=unknown\nIdleMinutes=15\nDarkFrom=-1\nDarkTo=1440\nSunDelay=181\n");
            loaded = Settings.Load(dir);
            Check(loaded.City == "北京" && loaded.Mode == AutoMode.Schedule && loaded.IdleMinutes == 10 &&
                loaded.DarkFrom == 1380 && loaded.DarkTo == 420 && loaded.SunDelay == 0, "非法城市、未知模式和越界分钟回到默认值");
            File.WriteAllText(path, "AutoMode=1\nDarkFrom=31\nDarkTo=59\nSunDelay=95\nIdleMinutes=5\nCity=哈尔滨\n");
            loaded = Settings.Load(dir);
            Check(loaded.Mode == AutoMode.Schedule && loaded.DarkFrom == 1380 && loaded.DarkTo == 420 &&
                loaded.SunDelay == 0 && loaded.IdleMinutes == 5 && loaded.City == "哈尔滨",
                "非半小时档、数字模式不生效，其他合法项不受影响");
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool WaitMessage();
        static void Pump(int ms)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < ms)
            {
                Application.DoEvents();
                Thread.Sleep(5);
            }
            Application.DoEvents();
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct CursorInfo { public int Size, Flags; public IntPtr Cursor; public Point At; }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetCursorInfo(ref CursorInfo info);
        static IntPtr RealCursor()
        {
            var i = new CursorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf(typeof(CursorInfo)) };
            return GetCursorInfo(ref i) ? i.Cursor : IntPtr.Zero;
        }

        // 选中块只在鼠标贴近时往旁边探：竖着的侧栏和横着的分段，100% 和 150%
        internal static void CheckLean()
        {
            var cfg = Settings.Load(Path.Combine(Path.GetTempPath(), "away-lean-" + Guid.NewGuid().ToString("N")));
            cfg.Quota = QuotaMode.Text;
            foreach (float s in new[] { 1f, 1.5f })
            using (var m = new MainWindow { Cfg = cfg, Pin = new PinGate(Path.GetTempPath() + "away-none"), IdleAuto = true })
                foreach (bool down in new[] { true, false })
                {
                    m.PreviewGuide(false, true);
                    int cur = down ? 2 : 1;
                    m.Preview(false, s, MainWindow.QuotaPage, null, false).Dispose();
                    string pre = down ? "nav" : "qseg", tag = (down ? "侧栏 " : "分段 ") + s * 100 + "%：";
                    var f = down ? m.NavBlock : m.QuotaBlock;
                    RectangleF c = m.RectOf(pre + cur), n = m.RectOf(pre + (cur + 1)), p = m.RectOf(pre + (cur - 1)), far = m.RectOf(pre + (down ? 0 : 3));
                    float a0 = f.A, b0 = f.B;
                    // 停到某处，等它稳下来
                    Action<float, float> rest = (x, y) => { m.PointAt(new PointF(x, y)); for (int i = 0; i < 400; i++) m.Tick(0.008f); };
                    Action<float> after = d => { if (down) rest(c.Left + c.Width / 2, c.Bottom + d * s); else rest(c.Right + d * s, c.Top + c.Height / 2); };
                    Action<float> prev = d => { if (down) rest(c.Left + c.Width / 2, c.Top - d * s); else rest(c.Left - d * s, c.Top + c.Height / 2); };
                    Func<bool> still = () => f.A == a0 && f.B == b0;

                    rest(far.Left + far.Width / 2, far.Top + far.Height / 2);
                    Check(still(), tag + "隔一项不动");
                    rest(c.Left + c.Width / 2, c.Top + c.Height / 2); bool inside = still();
                    rest(5 * s, 5 * s); bool corner = still();
                    if (down) rest(c.Right + 40 * s, n.Top + 1); else rest(n.Left + 2, c.Bottom + 40 * s);
                    Check(inside && corner && still(), tag + "指着自己、在窗口别处、在旁边空白处都不动");
                    after(0.2f); bool near = f.B - b0 > 3.9f && f.B - b0 <= 4.05f && f.A == a0;
                    prev(0.2f);
                    Check(near && a0 - f.A > 3.9f && a0 - f.A <= 4.05f && f.B == b0, tag + "贴边探满 4 像素，另一边不动");
                    float last = 99, jump = 0, start = 0; bool falling = true;
                    for (float d = 0.2f; d <= 20; d += 0.4f)
                    {
                        after(d);
                        float v = f.B - b0;
                        if (last == 99) start = v; else { jump = Math.Max(jump, last - v); falling &= v <= last + 0.02f; }
                        last = v;
                    }
                    Check(start > 3.9f && falling && jump < 0.25f && last == 0, tag + "越远探得越少，到 16 像素收回，没有突然弹一下");
                    after(17); bool text = still();
                    m.PointAt(new PointF(n.Left + n.Width / 2, n.Bottom - 2)); // 旁边那一项的远端：字仍渐亮
                    for (int i = 0; i < 100; i++) m.Tick(0.008f);
                    Check(text && m.Lit(pre + (cur + 1)) == 1, tag + "离得远时块不动，那一项的字照样亮");
                    // 进出边缘：每一帧都不大跳
                    float big = 0, was = f.B;
                    foreach (float d in new[] { 0.2f, 40f, 0.2f, -4f, 0.2f, 15.9f, 16.1f })
                    {
                        m.PointAt(down ? new PointF(c.Left + c.Width / 2, c.Bottom + d * s) : new PointF(c.Right + d * s, c.Top + c.Height / 2));
                        for (int i = 0; i < 40; i++) { m.Tick(0.008f); big = Math.Max(big, Math.Abs(f.B - was)); was = f.B; }
                    }
                    for (int i = 0; i < 200; i++) m.Tick(0.008f);
                    Check(big < 1 && still(), tag + "鼠标快速进出，边缘平滑移动（单帧最多 " + big.ToString("0.00") + " 像素），最后回原位");
                    after(6);
                    Check(!m.Tick(0.016f) && !m.Tick(0.016f), tag + "鼠标停住后不再重画");
                }
        }

        // 真的盖上屏幕看指针（约 15 秒），不移动用户的鼠标
        // 睡眠时段全黑，约 25 秒，会盖住整个屏幕；不碰键鼠，进程一停画面就没了
        static void CheckNight(PinGate pin, List<QuotaView> views)
        {
            var dim = new LockScreen(LockStyle.Dark, "", pin) { Saver = true, QuietStart = true };
            try
            {
                dim.SetQuota(QuotaMode.Ring, views, "刚刚更新");
                dim.Show();
                Pump(2200);
                bool lit = dim.Strip.Visibility == 1 && dim.Cover < 0.96;
                dim.Night = true;
                Pump(1000);
                bool mid = dim.QuietK > 0.2f && dim.QuietK < 0.8f;
                Pump(1800);
                Check(lit && mid && dim.Strip.Visibility == 0 && dim.QuietK == 0 && dim.Cover > 0.99, "到了睡眠时段：额度和小字慢慢淡掉，全黑");
                dim.Wake();
                Pump(600);
                Check(dim.PanelShown && dim.Strip.Visibility == 0, "全黑时动鼠标：解锁面板照样出来");
                Pump(8000);
                Check(!dim.PanelShown && dim.Strip.Visibility == 0 && dim.Cover > 0.99, "面板收起后还是全黑");
                dim.Night = false;
                Pump(2800);
                Check(dim.Strip.Visibility == 1 && dim.QuietK == 1 && dim.Cover < 0.96, "时段过了：额度回来");
                dim.Night = true;
                Pump(2800);
                bool black = dim.Cover > 0.99, gone = false;
                dim.Leave(() => gone = true);
                Pump(700);
                Check(black && gone && dim.Cover < 0.01, "全黑时解锁：半秒内淡出，屏幕恢复");
            }
            finally { dim.Dispose(); }
            dim = new LockScreen(LockStyle.Dark, "", pin) { Night = true, QuietStart = true };
            try { dim.Show(); Pump(100); Check(dim.QuietK == 0, "夜里进托管：一开始就没有小字"); }
            finally { dim.Dispose(); }
        }

        static void CheckPointer(string dir)
        {
            var pin = new PinGate(dir);
            foreach (bool saver in new[] { false, true })
            {
                var dark = new LockScreen(LockStyle.Dark, "", pin) { Saver = saver };
                string tag = saver ? "只当屏保" : "托管";
                try
                {
                    dark.Show();
                    Pump(1500);
                    Check(dark.PanelShown && dark.PointerShown && RealCursor() != Catcher.Blank.Handle, tag + "暗屏刚打开还灰着：面板和指针都在");
                    Pump(5500);
                    Check(!dark.PanelShown && dark.PointerHidden && RealCursor() == Catcher.Blank.Handle, tag + "暗屏黑下来：面板收起，屏幕上的指针真的没了");
                    dark.Wake();
                    Check(dark.PointerShown && RealCursor() != Catcher.Blank.Handle, tag + "暗屏动一下鼠标：指针马上出现");
                    bool gone = false;
                    dark.Leave(() => gone = true);
                    Pump(700);
                    Check(gone && dark.PointerShown, tag + "解锁淡出时指针看得见");
                }
                finally { dark.Dispose(); }
                Pump(100);
                Check(RealCursor() != Catcher.Blank.Handle, tag + "解锁后指针恢复正常");
            }
            // 额度常驻显示：面板出来就让开，收了再回来
            var views = new List<QuotaView> { new QuotaView { Name = "示例", Lines = { new QuotaLine { Label = "本周", Percent = "40%", When = "", Frac = 0.4f, Week = true } } } };
            var show = new LockScreen(LockStyle.Dark, "", pin) { Saver = true, QuietStart = true };
            try
            {
                show.SetQuota(QuotaMode.Ring, views, "刚刚更新");
                show.Show();
                Pump(2200);
                Check(show.Strip.Visibility == 1 && !show.PanelShown, "暗屏黑下来：额度常驻显示");
                show.Wake();
                Pump(600);
                Check(show.PanelShown && show.Strip.Visibility == 0, "动鼠标：解锁面板出来，常驻额度让开");
                Pump(8000);
                Check(!show.PanelShown && show.Strip.Visibility == 1, "面板收起后常驻额度回来");
                Check(show.Strip.Painted == 1, "淡入淡出不重画额度");
            }
            finally { show.Dispose(); }
            CheckNight(pin, views);
            var next = new LockScreen(LockStyle.Dark, "", pin) { QuietStart = true };
            try { next.Show(); Pump(300); Check(next.PointerHidden, "到点自动换成暗屏：指针一开始就藏着"); }
            finally { next.Dispose(); }
            var glow = new LockScreen(LockStyle.Glow, "", pin) { QuietStart = true };
            try { glow.Show(); Pump(300); Check(glow.PointerShown && !glow.PanelShown, "蓝光托管不藏指针"); }
            finally { glow.Dispose(); }
        }

        static void CheckWindows(string dir)
        {
            // 预览不会执行 Open 里的背景色、图标和 Show。让消息循环里的异常也使检查失败。
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Settings.Simulating = true;
            Log.Init(dir);
            var settings = Settings.Load(dir);
            using (var main = new MainWindow { Cfg = settings, IdleAuto = settings.IdleAuto, AutoStart = settings.AutoStart })
            {
                main.Open();
                Pump(100);
                Check(main.Visible && main.IsHandleCreated && main.BackColor.A == 255, "真实打开主窗口，背景不透明");
                foreach (string page in MainWindow.Pages)
                {
                    main.Open(page);
                    main.Refresh();
                    Pump(100);
                    Check(main.Visible && main.IsHandleCreated, "主窗口切页：" + page);
                }
                Check(settings.HudTip == !HudGuide.Installed(), "没装 Agent HUD 时，说明只自动弹一次并记下");
                Check(Sun.Pinyin.Length == Sun.Cities.Length && Picker.Match("he fei", "hf") && Picker.Match("he fei", "hefe") && !Picker.Match("he fei", "bj"), "城市可按拼音或首字母查找");
                var flow = new Flow();
                flow.Snap(0, 38);
                for (int i = 0; i < 30; i++) flow.Step(126, 164, 0, 0, 164, 0.016f);
                for (int i = 0; i < 200; i++) flow.Step(42, 80, 0, 0, 164, 0.016f);
                Check(flow.A == 42 && flow.B == 80, "选中块中途改去别处，最后停在新位置");
                // 真窗口、真鼠标消息：不动用户的鼠标
                Action<PointF> tap = pt =>
                {
                    var lp = new IntPtr((int)pt.Y << 16 | (int)pt.X & 0xffff);
                    SendMessage(main.Handle, 0x201, new IntPtr(1), lp);
                    SendMessage(main.Handle, 0x202, IntPtr.Zero, lp);
                    Pump(420);
                };
                Func<string, PointF> mid = key => { var r = main.RectOf(key); return new PointF(r.Left + r.Width / 2, r.Top + r.Height / 2); };
                int saves = 0;
                main.SettingsChanged += text => saves++;
                main.IdleAuto = true;
                settings.Mode = AutoMode.Sun; settings.City = "北京"; settings.IdleMinutes = 10;
                main.Open("托管");
                Pump(500);
                tap(mid("nav5"));
                Check(main.PageName == "设置" && main.RectOf("wait").Width == 0, "点侧栏切页，旧页的控件不再能点");
                tap(mid("nav0"));
                tap(mid("wait"));
                Check(main.ListOpen && main.RectOf("nav1").Width == 0, "等待时间点开是列表，下面的控件点不到");
                tap(mid("pop:2"));
                Check(!main.ListOpen && settings.IdleMinutes == 20 && saves == 1, "列表里选一项，值改好并收起");
                tap(mid("rowA"));
                tap(mid("pop:18"));
                Check(settings.City == "合肥" && saves == 2, "城市列表直接选到合肥");
                tap(mid("rowB"));
                tap(new PointF(main.Width * 0.45f, main.Height * 0.9f));
                Check(!main.ListOpen && saves == 2, "点列表外面只收起，不改值");
                tap(mid("seg2"));
                Check(settings.Mode == AutoMode.Dark && main.RectOf("rowA").Width == 0, "始终暗屏时，城市和时间两行收起");
                tap(mid("guide"));
                Check(main.RectOf("hud:close").Width > 0 && main.RectOf("glow").Width == 0, "侧栏能打开 Agent HUD 说明");
                tap(mid("hud:close"));
                Check(main.RectOf("hud:close").Width == 0 && main.RectOf("glow").Width > 0, "说明关掉后，下面的控件能点了");
                // 连着切页时的帧间隔：跟着屏幕刷新走，不能还停在约 16 毫秒一跳
                main.Gaps = new List<float>();
                int turn = 0;
                using (var flip = new System.Windows.Forms.Timer { Interval = 330 })
                {
                    flip.Tick += (o, e) =>
                    {
                        if (turn == 8) { turn++; flip.Stop(); return; }
                        var pt = mid("nav" + new[] { 1, 3, 2, 0 }[turn++ % 4]);
                        var lp = new IntPtr((int)pt.Y << 16 | (int)pt.X & 0xffff);
                        SendMessage(main.Handle, 0x201, new IntPtr(1), lp);
                        SendMessage(main.Handle, 0x202, IntPtr.Zero, lp);
                    };
                    flip.Start();
                    while (turn <= 8) { WaitMessage(); Application.DoEvents(); } // 不能用 ExitThread 收尾，那会把主窗口一起关掉
                }
                var gaps = main.Gaps; main.Gaps = null; gaps.Sort();
                Console.WriteLine("切页帧间隔（毫秒）：" + gaps.Count + " 帧，中位 " + gaps[gaps.Count / 2].ToString("0.0") + "，95% " + gaps[gaps.Count * 95 / 100].ToString("0.0") + "，最长 " + gaps[gaps.Count - 1].ToString("0.0"));
                Check(gaps[gaps.Count * 95 / 100] <= 18, "切页动画 95% 的帧间隔不超过 18 毫秒");
                tap(mid("close"));
                Check(!main.Visible && !main.IsDisposed, "点关闭只收起窗口，程序还在");
                main.Open();
                Pump(300);
                Check(main.Visible, "收起后能再打开");
                main.Hide();
                Pump(30);
                Check(!main.Visible, "主窗口隐藏");
            }
            CheckPointer(dir);

            using (var menu = new MenuWindow { Cfg = settings })
            {
                // Place 未调用 Open 时缩放为 1。直接构造点击点，不移动真实鼠标或任务栏。
                var screen = Screen.PrimaryScreen;
                var wa = screen.WorkingArea;
                const int margin = 24, width = 300, height = 240, gap = 8;
                Func<Point, Rectangle> cardAt = point => Rectangle.Inflate(
                    menu.Place(point, screen, width + 2 * margin, height + 2 * margin), -margin, -margin);
                int center = wa.Left + wa.Width / 2;
                foreach (int x in new[] { wa.Left + 1, center, wa.Right - 2 })
                {
                    var card = cardAt(new Point(x, wa.Bottom));
                    int expected = Math.Max(wa.Left + gap + width / 2, Math.Min(x, wa.Right - gap - width / 2));
                    Check(card.Left + card.Width / 2 == expected && card.Bottom == wa.Bottom - gap && wa.Contains(card),
                        "底部任务栏：点击横坐标 " + x + "，卡片居中或贴边，底部留 8 像素");
                }
                var popup = new Point(center, wa.Bottom - 50);
                var above = cardAt(popup);
                Check(wa.Contains(above) && above.Bottom < popup.Y && above.Left + above.Width / 2 == popup.X,
                    "隐藏图标弹层：卡片位于点击位置正上方");
            }
        }

        // 走托盘实际使用的 WinForms 定时器，模拟 NotifyIcon 消息，不操作桌面或用户托盘。
        static void CheckTrayClicks()
        {
            var left = new MouseEventArgs(MouseButtons.Left, 1, 0, 0, 0);
            var twice = new MouseEventArgs(MouseButtons.Left, 2, 0, 0, 0);
            var right = new MouseEventArgs(MouseButtons.Right, 1, 0, 0, 0);
            int menus = 0, windows = 0;
            int delay = SystemInformation.DoubleClickTime;
            using (var clicks = new TrayClicks(() => menus++, () => windows++))
            {
                clicks.Click(null, left);
                Pump(delay / 3);
                Check(menus == 0 && windows == 0, "托盘第一次单击先等双击，不抢先弹菜单");
                clicks.DoubleClick(null, twice);
                Check(menus == 0 && windows == 1, "双击直接打开一次主窗口");
                Pump(delay + 100);
                Check(menus == 0 && windows == 1, "双击后没有迟到的小菜单");
                clicks.Click(null, left);
                Pump(delay + 100);
                Check(menus == 1 && windows == 1, "单击超时后只弹一次小菜单");
                clicks.Click(null, left);
                clicks.Enabled = false;
                clicks.Click(null, left);
                clicks.DoubleClick(null, twice);
                clicks.Click(null, left);
                clicks.Enabled = true;
                Pump(delay + 100);
                Check(menus == 1 && windows == 1, "托管取消挂起单击，锁定中单击双击无效，解锁不补弹");
                clicks.Click(null, right);
                clicks.DoubleClick(null, right);
                Pump(delay + 100);
                Check(menus == 1 && windows == 1, "右键不触发左键的两种操作");
            }
        }

        [STAThread]
        static int Main(string[] args)
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            if (args[0] == "--own") { ContinueChecks.SimWindow(args[1], Check); return 0; }
            if (args[0] == "--night")
            {
                Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
                Settings.Simulating = true;
                CheckNight(new PinGate(args[1]), new List<QuotaView> { new QuotaView { Name = "示例", Lines = { new QuotaLine { Label = "本周", Percent = "40%", When = "", Frac = 0.4f, Week = true } } } });
                return 0;
            }
            if (args[0] == "--windows") { CheckWindows(args[1]); return 0; }
            if (args[0] == "--pin") { HotkeyChecks.PinRun(args[1], args[2], Check); return 0; }
            if (args[0] == "--keys") { new HotkeyChecks().Run(Check); return 0; }
            if (args.Length == 2) { CheckWaiting(args[0], args[1]); return 0; }
            CheckWaiting(null, null);
            string dir = args[0];
            var token = CancellationToken.None;
            var threads = new StringReader(
                "{\"method\":\"event\",\"params\":{}}\n{\"id\":1,\"result\":{}}\n" +
                "{\"id\":2,\"result\":{\"data\":[{\"id\":\"a\",\"name\":\"甲\",\"preview\":\"MOCK_PAYLOAD\"}," +
                "{\"id\":\"b\",\"name\":\"乙\",\"parentThreadId\":\"a\"}]}}\n");
            var list = AppServerQueue.ReadReply<AppServerQueue.ThreadInfo>(threads, 2, token);
            Check(list.Length == 2 && list[0].name == "甲" && list[1].parentThreadId == "a", "对话列表与异步通知");
            // 三个按时间先后生成的 UUIDv7 排队编号（编的，格式和真实 Codex 一致）
            long t1 = AppServerQueue.UuidV7Millis("01900000-0001-7000-8000-000000000001"),
                 t2 = AppServerQueue.UuidV7Millis("01900000-0f00-7000-8000-000000000002"),
                 t3 = AppServerQueue.UuidV7Millis("01900001-0000-7000-8000-000000000003");
            Check(t1 < t2 && t2 < t3 && t3 != long.MaxValue, "排队编号能读出先后");
            Check(AppServerQueue.UuidV7Millis("8f6a3c1e-0000-4000-8000-000000000000") == long.MaxValue &&
                AppServerQueue.UuidV7Millis(null) == long.MaxValue && AppServerQueue.UuidV7Millis("x") == long.MaxValue,
                "不是带时间的编号就排到最后，不出错");
            var queue = new StringReader("{\"id\":3,\"result\":{\"data\":[{\"input\":[{\"text\":\"MOCK_PAYLOAD\"}]},{}]}}");
            Check(AppServerQueue.ReadReply<AppServerQueue.Entry>(queue, 3, token).Length == 2, "排队条数与嵌套正文隔离");

            Settings.Simulating = true;
            CheckTrayClicks();
            CheckPin(Path.Combine(dir, "pin"));
            CheckAutomatic(Path.Combine(dir, "automatic"));
            var a = Settings.Load(dir);
            Check(a.FirstRun && a.AutoStart && a.IdleAuto, "首次运行默认值");
            Check(a.GlowKey.Display == "Ctrl+Alt+L" && a.DarkKey.Display == "Ctrl+Alt+K", "默认快捷键");
            foreach (uint vk in new uint[] { 'A', '1', 32, 13, 9, 27, 8, 0x11 })
                if (HotkeySpec.Validate(new HotkeySpec { Vk = vk }) == null) throw new Exception("单键验证失效");
            foreach (var key in new[] { "F1", "F24", "Pause", "ScrollLock", "Insert", "NumPad2", "Ctrl+Alt+Shift+Win+9" })
                if (HotkeySpec.Parse(key).Display != key) throw new Exception("解析失败：" + key);
            Check(HotkeySpec.Parse("Ctrl+Ctrl+K").IsEmpty, "功能键、组合键、重复修饰键与常用单键规则");
            a.GlowKey = HotkeySpec.Parse("F9");
            a.DarkKey = new HotkeySpec();
            a.IdleAuto = false;
            a.Save();
            var b = Settings.Load(dir);
            Check(!a.FirstRun && !b.FirstRun && b.AutoStart && !b.IdleAuto, "设置保存与重载");
            Check(b.GlowKey.Display == "F9" && b.DarkKey.IsEmpty, "自定义快捷键与未设置状态重载");
            b.AutoStart = false;
            bool ten = b.PinGrace == 10; b.PinGrace = 30;
            b.Save();
            Check(!Settings.Load(dir).AutoStart, "替换已有设置");
            Check(!b.SaverOnly, "旧设置里没有「只当屏保」时默认关");
            b.SaverOnly = b.AutoContinue = true; b.Save();
            b = Settings.Load(dir);
            Check(b.SaverOnly && b.AutoContinue, "只当屏保能存住，不改自动继续原来的设置");
            b.SaverOnly = b.AutoContinue = false; b.Save();
            Check(ten && Settings.Load(dir).PinGrace == 30, "不用密码的秒数默认 10，改了能存住");
            Settings.ApplyAutoStart(true);
            Settings.ApplyAutoStart(false);

            var logs = Path.Combine(dir, "logs");
            Directory.CreateDirectory(logs);
            Func<int, string> name = n => Path.Combine(logs, DateTime.Today.AddDays(-n).ToString(
                "yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
            var other = Path.Combine(logs, "other.log");
            File.WriteAllText(name(7), "");
            File.WriteAllText(name(6), "");
            File.WriteAllText(other, "");
            File.SetLastWriteTime(other, DateTime.Now.AddDays(-10));
            Log.Init(dir);
            Log.Write("合成对话\r\n第二行  已送出 1 条");
            Check(!File.Exists(name(7)) && File.Exists(name(6)) && File.Exists(other) &&
                File.ReadAllLines(Log.TodayFile).Length == 1, "七天边界、保留非本程序日志、单行写入");
            CheckAwayState(Path.Combine(dir, "away"));
            CheckLean();
            ContinueChecks.Run(Path.Combine(dir, "continue"), Check);
            QuotaChecks.Run(Path.Combine(dir, "quota"), Check);
            CloserChecks.Run(Path.Combine(dir, "close"), Check);
            PresenceChecks.Run(Path.Combine(dir, "presence"), Check);
            return 0;
        }
    }
}
