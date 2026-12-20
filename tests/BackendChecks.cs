using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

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

        [STAThread]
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

        static int Main(string[] args)
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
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
            b.Save();
            Check(!Settings.Load(dir).AutoStart, "替换已有设置");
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
            return 0;
        }
    }
}
