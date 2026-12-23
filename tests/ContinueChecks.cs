using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexAwaySteer
{
    static class ContinueChecks
    {
        static readonly DateTime utc = DateTime.UtcNow;
        static readonly string id = Guid.NewGuid().ToString();
        static Action<bool, string> Check;

        public static void Run(string root, Action<bool, string> check)
        {
            Check = check;
            var cfg = Settings.Load(root);
            Check(!cfg.AutoContinue && cfg.WatchSkip.Count == 0, "自动继续默认关闭");
            cfg.AutoContinue = true;
            cfg.WatchSkip.Add(id);
            cfg.WatchSkip.Add(Guid.NewGuid().ToString());
            cfg.Save();
            var copy = Settings.Load(root);
            Check(copy.AutoContinue && copy.WatchSkip.SequenceEqual(cfg.WatchSkip), "开关和增减名单往返");
            File.WriteAllText(Path.Combine(root, "settings.ini"), "AutoContinue=?\nWatchExtra=" + id + "\nWatchSkip=bad," + id + "," + id);
            copy = Settings.Load(root);
            Check(!copy.AutoContinue && copy.WatchSkip.Single() == id, "坏开关、坏编号和去重");
            Database(root);
            Rollout(root);
            Timing();
            Delivery(root);
            Check(!File.ReadAllText(Log.TodayFile).Contains("MOCK_PAYLOAD"), "观察与发送日志没有正文");
        }

        static void Database(string root)
        {
            var db = new WatchSource(root);
            var targets = db.Targets(utc);
            Check(targets.Count == 16 && targets.Take(4).All(t => t.Persistent) &&
                targets.Skip(4).All(t => !t.Persistent) && targets.Any(t => t.Name == "对话1") &&
                !targets.Any(t => new[] { "对话5", "对话6", "对话7", "对话8" }.Contains(t.Name)),
                "只读库：持续模式全列，过滤归档和子代理，其他近一天最多 12 个");
            Check(targets.Single(t => t.Name == "对话10").Ambiguous, "列表以外的同名也阻止切换");
            Func<int, TurnSample> read = i => db.Read(targets.Single(t => t.Name == "对话" + i));
            var s = read(1);
            Check(s != null && !targets.Any(t => t.File.StartsWith(@"\\?\")) && WatchSource.PlainPath(@"\\?\UNC\srv\a") == @"\\srv\a",
                "长路径写法的会话文件也能读");
            Check(s.Overload && !s.Failed && s.CanWait && WatchSource.Delay("60001ms") > 60 &&
                WatchSource.Delay("60s") == 60 && WatchSource.Delay("bad") == 0, "只认当前轮最新重试：delay=368s");
            Check(read(12).CanWait && !read(12).Overload, "重试之后又有进度，旧的繁忙记录作废");
            Check(read(13).Compacting && read(13).Patience == 600 && !read(14).Compacting && read(14).Patience == 90,
                "正在压缩上下文能认出来，压缩完就恢复 90 秒");
            Check(!ContinueTicket.Same(read(14), read(13)), "发送前一刻开始压缩也不发");
            Check(read(2).Failed && read(2).Retryable && read(2).Overload && read(4).Retryable, "失败库：负载高字符串和断线对象");
            Check(!read(3).CanWait && !read(9).CanWait && !read(10).CanWait && !read(11).CanWait, "额度、内容拦截、未知失败和登录失效不发");
            bool overloaded;
            foreach (var key in new[] { "responseStreamConnectionFailed", "responseStreamDisconnected", "httpConnectionFailed", "responseTooManyFailedAttempts" })
            {
                string prefix = "{\"" + key + "\":{\"httpStatusCode\":";
                Check(WatchSource.RetryError(prefix + "503}}", out overloaded) &&
                    !WatchSource.RetryError(prefix + "401}}", out overloaded) &&
                    !WatchSource.RetryError(prefix + "429}}", out overloaded), "连接错误白名单及状态码：" + key);
            }
            string absent = Path.Combine(root, "absent.sqlite");
            try { using (var bad = new WatchDb(root, "absent.sqlite")) { } throw new Exception("不该建库"); }
            catch (IOException) { Check(!File.Exists(absent), "只读模式不会新建缺失的数据库"); }
        }

        static void Rollout(string root)
        {
            var path = Path.Combine(root, "tail.jsonl");
            const string start = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\",\"turn_id\":\"one\"}}\n";
            const string call = "{\"type\":\"response_item\",\"payload\":{\"type\":\"function_call\",\"call_id\":\"a\"}}\n";
            const string done = "{\"type\":\"response_item\",\"payload\":{\"type\":\"function_call_output\",\"call_id\":\"a\"}}\n";
            const string end = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}\n";
            Func<string, TurnSample> sample = tail =>
            {
                File.WriteAllText(path, start + end + start.Replace("one", "two") + tail);
                return TurnSample.Read(path);
            };
            var s = sample(call);
            var c = new WatchClock();
            c.Observe(s, 0, utc, false);
            c.Observe(s, 900, utc, false);
            Check(c.State == WatchState.Working && !c.Due, "15 分钟长编译不发");
            Check(sample(call.Replace("\"call_id\"", "\"status\":\"completed\",\"call_id\"")).Busy,
                "模型写完调用参数但还没有工具结果，依然等待");
            Check(sample(call.Replace("function_call", "custom_tool_call") + done.Replace("\"a\"", "\"b\"")).Busy,
                "等待权限确认或回答，不同调用编号不抵消");
            s = sample(call + done + "{\"type\":\"event_msg\"");
            Check(s.CanWait && s.Turn == "two" && !s.Ended, "匹配工具结果，只读末轮，忽略尾部半行");
            Check(sample(end).Ended && sample(end.Replace("task_complete", "turn_aborted")).Ended, "正常结束、用户停止不发");
            string limit = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"rate_limits\":{\"secondary\":{\"used_percent\":100}}}}\n";
            Check(sample(limit).Limited && !sample(limit + limit.Replace("100", "19")).Limited, "最近额度达上限不发，以最新一次为准");
            Check(sample(call + done.Replace("\"call_id\"", "\"output\":\"" + new string('x', 160000) + "\",\"call_id\"")).CanWait,
                "跨多个读取块的工具结果配对");
            string full = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{\"total_tokens\":359000},\"model_context_window\":380000}}}\n";
            string empty = full.Replace("359000", "30000");
            Check(sample(call + done + full).NearFull && !sample(call + done + full + empty).NearFull, "上下文快满以最近一次用量为准");
            string packed = "{\"type\":\"compacted\",\"payload\":{\"message\":\"MOCK_PAYLOAD\"}}\n";
            Check(sample(call + done + packed).Progress > sample(call + done).Progress, "压缩完成算新进度，重新计时");
        }

        static TurnSample Wait()
        {
            return new TurnSample { Turn = "a", Utc = utc.AddSeconds(-91), Progress = 5, Output = 3 };
        }

        static void Timing()
        {
            var s = Wait();
            var c = new WatchClock();
            c.Observe(s, 0, utc, false);
            c.Observe(s, 60, utc.AddDays(1), false);
            Check(!c.Due && c.Seconds == 60, "正常思考 60 秒，系统时间前跳一天不误发");
            c.Observe(s, 90, utc.AddDays(-1), false);
            Check(c.Due && c.Seconds == 90, "系统时间后跳一天，单调时钟 90 秒判卡");
            c.Sent(90, s.Reason);
            c.Observe(s, 149, utc, false);
            Check(c.State == WatchState.Sent, "发送后先等 60 秒");
            c.Observe(s, 329, utc, false);
            Check(!c.Due, "第一次无效，再等满 3 分钟");
            c.Observe(s, 330, utc, false);
            Check(c.Due, "第二次到点");
            c.Sent(330, s.Reason);
            c.Observe(s, 749, utc, false);
            Check(!c.Due, "第二次无效，再等满 6 分钟");
            c.Observe(s, 750, utc, false);
            Check(c.Due, "第三次到点");
            c.Sent(750, s.Reason);
            c.Observe(s, 810, utc, false);
            Check(c.StoppedNow && c.State == WatchState.GaveUp, "连续三次无效停下");
            c.Observe(s, 1200, utc, false);
            Check(!c.StoppedNow && !c.Due, "停下只提醒一次");
            s.Output = s.Progress = 6;
            c.Observe(s, 1201, utc, false);
            Check(c.RecoveredNow && c.Attempts == 0 && c.SentCount == 3, "新模型输出恢复，重置连试次数，保留累计数");
            foreach (bool known in new[] { true, false })
            {
                var w = Wait();
                w.Compacting = known;
                w.NearFull = true;
                int wait = known ? 600 : 300;
                var k = new WatchClock();
                k.Observe(w, 0, utc, false);
                k.Observe(w, wait - 1, utc, false);
                Check(k.State == WatchState.Waiting, known ? "压缩中不满 10 分钟不发" : "上下文快满时不满 5 分钟不发");
                k.Observe(w, wait, utc, false);
                Check(k.Due, known ? "压缩超过 10 分钟仍判卡" : "上下文快满时超过 5 分钟仍判卡");
            }
            s.Overload = true;
            c.Observe(s, 1220, utc, false);
            Check(!c.Due, "负载高等满 20 秒前不发");
            c.Observe(s, 1221, utc, false);
            Check(c.Due, "负载高 20 秒即判卡");
            foreach (var offset in new[] { 1, -1801, -91 })
            {
                c = new WatchClock();
                s.Utc = utc.AddSeconds(offset);
                c.Observe(s, 0, utc, true);
                Check(c.Due == (offset == -91), "启动补算只接受过去半小时：" + offset);
            }
        }

        sealed class Fake : IWatchSource, IContinueQueue
        {
            public WatchTarget Target = new WatchTarget { Id = id, Name = "合成对话", Persistent = true };
            public TurnSample Sample = Wait();
            public long Time;
            public bool Active, RefuseDelete;
            public int Adds, Clicks, Alerts, Reads, Connects;
            public Action AfterAdd, BeforeClick, OnRead;
            public readonly List<AppServerQueue.Entry> Items = new List<AppServerQueue.Entry>();
            public readonly List<string> Deleted = new List<string>();
            public List<WatchTarget> Targets(DateTime at) { return new List<WatchTarget> { Target }; }
            public TurnSample Read(WatchTarget target, bool fresh = true)
            {
                Reads++;
                if (OnRead != null) OnRead();
                return Sample.Copy();
            }
            public AppServerQueue.Entry[] List(string thread) { return Items.ToArray(); }
            public void User(string key) { Items.Add(new AppServerQueue.Entry { id = key, clientUserMessageId = key }); }
            public AppServerQueue.Entry Add(string thread, string client)
            {
                var entry = new AppServerQueue.Entry { id = "own" + (++Adds), clientUserMessageId = client };
                Items.Add(entry);
                if (AfterAdd != null) AfterAdd();
                return entry;
            }
            public bool Delete(string thread, string queued)
            {
                if (RefuseDelete) return false;
                Deleted.Add(queued);
                return Items.RemoveAll(x => x.id == queued) == 1;
            }
            public void Dispose() { }
            public bool Click(string name, int count, Func<bool> check, Func<bool> ok, CancellationToken token)
            {
                if (BeforeClick != null) BeforeClick();
                if (!ok() || !check() || count != Items.Count || name != Target.Name) return false;
                Clicks++;
                Items.RemoveAt(count - 1);
                return true;
            }
            public AutoContinue Service(string root, Settings cfg)
            {
                var watcher = new AutoContinue(root, cfg, this, token => { Connects++; return this; }, () => Active, () => Time, Click);
                watcher.Alert += msg => Alerts++;
                return watcher;
            }
        }

        static void Delivery(string root)
        {
            var cfg = Settings.Load(root);
            cfg.WatchSkip.Clear();
            var f = new Fake();
            var svc = f.Service(root, cfg);
            var first = svc.Poll(utc).Single();
            var next = svc.Poll(utc).Single();
            Check(first.Watched && f.Alerts == 1 && f.Adds == 0 && first != next, "总开关关着，同一轮只提醒一次，刷新用新对象");
            cfg.WatchSkip.Add(id);
            cfg.AutoContinue = true;
            svc.Configure(cfg);
            Check(!svc.Poll(utc).Single().Watched && f.Adds == 0, "单独关掉的不盯");
            cfg.WatchSkip.Clear();
            f.Target.Persistent = false;
            svc.Configure(cfg);
            f.Active = true;
            Check(svc.Poll(utc).Single().Watched && f.Adds == 0, "没开持续模式也盯；用户正在使用前台 Codex 时不抢");
            f.Active = false;
            f.User("user");
            string counted = "";
            svc.Counted += back => counted += back ? "恢" : "继";
            svc.Poll(utc);
            Check(f.Clicks == 1 && f.Items.Single().id == "user" && f.Deleted.Count == 0, "单独运行只引导自己的末项，用户原有项保留");
            f.Time = 6;
            f.Sample.Progress = f.Sample.Output = 7;
            Check(svc.Poll(utc).Single().State == WatchState.Waiting && f.Adds == 1, "6 秒内出现模型输出，停止重试");
            Check(counted == "继恢" && LockScreen.Counts(3, 0, 0) == "已送出 3 条" &&
                LockScreen.Counts(3, 2, 1) == "已送出 3 条 · 继续 2 次 · 恢复 1 次", "托管面板单独数继续和恢复，没发过就不显示");

            f = new Fake();
            cfg.SaverOnly = true;
            svc = f.Service(root, cfg);
            Check(svc.Poll(utc).Count == 0 && f.Reads == 0 && f.Connects == 0 && f.Adds == 0 && f.Alerts == 0,
                "只当屏保：自动继续开着也不读记录、不连 Codex、不提醒");
            cfg.SaverOnly = false;
            svc.Configure(cfg);
            svc.Poll(utc);
            Check(f.Adds == 1 && f.Clicks == 1, "关掉只当屏保，自动继续照原来的设置恢复");
            f = new Fake();
            svc = f.Service(root, cfg);
            svc.Hosting(true);
            svc.Poll(utc);
            cfg.SaverOnly = true;
            svc.Configure(cfg);
            svc.Poll(utc);
            int links = f.Connects;
            svc.Poll(utc);
            Check(f.Adds == 1 && f.Deleted.Single() == "own1" && f.Clicks == 0 && f.Connects == links, "切成只当屏保时撤回自己没送完的，之后不再连接");
            cfg.SaverOnly = false;

            f = new Fake();
            f.OnRead = () => { if (f.Reads == 2) f.Sample.Progress++; };
            f.Service(root, cfg).Poll(utc);
            Check(f.Adds == 0, "发前复查有新进度，放弃排队");
            f = new Fake();
            f.AfterAdd = () => f.Sample.Output++;
            f.Service(root, cfg).Poll(utc);
            Check(f.Clicks == 0 && f.Deleted.Single() == "own1", "排队后恢复，不点并撤回");
            f = new Fake();
            f.User("one");
            f.BeforeClick = () => f.User("two");
            f.Service(root, cfg).Poll(utc);
            Check(f.Clicks == 0 && f.Deleted.Single() == "own1" && f.Items.Select(x => x.id).SequenceEqual(new[] { "one", "two" }),
                "点击前用户又排了一条，保留用户前后两条");
            f = new Fake();
            f.User("one");
            f.BeforeClick = () => f.Items.Reverse();
            f.Service(root, cfg).Poll(utc);
            Check(f.Clicks == 0 && f.Items.Single().id == "one", "同样数量但队尾已换，撤回不引导");
            f = new Fake();
            svc = f.Service(root, cfg);
            foreach (var moment in new[] { 0, 60, 240, 300, 660, 720, 1000 })
            {
                f.Time = moment;
                svc.Poll(utc);
            }
            f.User("queued");
            Check(f.Adds == 3 && f.Clicks == 3 && f.Alerts == 1 && svc.Poll(utc).Single().State == WatchState.GaveUp &&
                !svc.Reserved(new QueuedThread { Id = id, Entries = f.List(id) }), "三次无效只提醒一次，后续用户队列照常处理");
            f.Sample.Turn = "new";
            Check(svc.Poll(utc).Single().State == WatchState.Waiting, "换轮后继续观察");
            f = new Fake();
            svc = f.Service(root, cfg);
            bool deny = true;
            f.BeforeClick = () => { if (deny) f.Active = true; };
            svc.Poll(utc);
            f.Active = false;
            var miss = svc.Poll(utc).Single();
            bool quiet = f.Adds == 1 && f.Clicks == 0 && miss.SentCount == 0 && miss.State == WatchState.Waiting;
            deny = false;
            f.Time = 15;
            svc.Poll(utc);
            Check(quiet && f.Clicks == 1 && svc.Poll(utc).Single().SentCount == 1, "没送到不算试过，15 秒后再送");
            var gate = new WatchClock();
            gate.Observe(Wait(), 0, utc, true);
            for (int i = 0; i < 3; i++) gate.Missed(0);
            gate.Observe(Wait(), 179, utc, false);
            bool slow = !gate.Due;
            gate.Observe(Wait(), 180, utc, false);
            Check(slow && gate.Due, "连着三次没送到，隔 3 分钟再试");
            f = new Fake();
            f.Target.Ambiguous = true;
            f.Service(root, cfg).Poll(utc);
            Check(f.Adds == 0, "重名对话不切换");
            f = new Fake();
            f.Sample.Failed = f.Sample.Retryable = f.Sample.Overload = true;
            svc = f.Service(root, cfg);
            svc.Poll(utc);
            Check(f.Adds == 1 && f.Clicks == 0 && f.Items.Count == 1, "失败结束只排队，不点引导");
            f.Items.Clear();
            f.Sample = Wait();
            f.Sample.Turn = "next";
            svc.Poll(utc);
            Check(!ContinueTicket.Load(root).Any() && f.Deleted.Count == 0, "进入新一轮，清掉已消费项的凭据");

            f = new Fake();
            f.User("one");
            svc = f.Service(root, cfg);
            svc.Hosting(true);
            svc.Poll(utc);
            Check(f.Adds == 0 && !svc.Reserved(new QueuedThread { Id = id, Entries = f.List(id) }), "托管中用户队列交原循环处理");
            f.Items.Clear();
            svc.UserSteered(id);
            f.Time = 89;
            svc.Poll(utc);
            Check(f.Adds == 0, "托管送出用户消息后重新等模型");
            f.Time = 90;
            svc.Poll(utc);
            Check(f.Adds == 1 && f.Clicks == 0 && svc.Reserved(new QueuedThread { Id = id, Entries = f.List(id) }),
                "托管中观察线程只排队，普通扫描不接管自动项");
            svc.RunHosted(f.Click, CancellationToken.None);
            Check(f.Clicks == 1 && f.Items.Count == 0, "由托管循环核对并点自己的引导");
            foreach (bool quit in new[] { false, true })
            {
                f = new Fake();
                cfg.AutoContinue = true;
                svc = f.Service(root, cfg);
                svc.Hosting(true);
                svc.Poll(utc);
                f.User("one");
                if (quit) svc.Stop();
                else { cfg.AutoContinue = false; svc.Configure(cfg); svc.Poll(utc); }
                Check(f.Items.Single().id == "one" && f.Deleted.Single() == "own1" && !ContinueTicket.Load(root).Any(),
                    (quit ? "退出程序" : "关闭开关") + "只清自己排的");
            }

            f = new Fake();
            cfg.AutoContinue = true;
            svc = f.Service(root, cfg);
            svc.Hosting(true);
            svc.Poll(utc);
            cfg.AutoContinue = false;
            svc.Configure(cfg);
            cfg.AutoContinue = true;
            svc.Configure(cfg);
            svc.RunHosted(f.Click, CancellationToken.None);
            Check(f.Clicks == 0 && f.Deleted.Single() == "own1", "关闭后立即打开，旧请求失效");

            f = new Fake();
            var job = ContinueTicket.Create(root, f.Target, f.Sample, 0, f.List(id));
            f.Add(id, job.ClientId); // 模拟收到队列号之前异常退出。
            f.User("two");
            cfg.AutoContinue = false;
            f.RefuseDelete = true;
            svc = f.Service(root, cfg);
            svc.Poll(utc);
            Check(ContinueTicket.Load(root).Any() && f.Items.Count == 2, "撤回未确认，保留凭据");
            Check(svc.Reserved(new QueuedThread { Id = id, Entries = f.List(id) }) &&
                !svc.Reserved(new QueuedThread { Id = id, Entries = f.Items.Skip(1).ToArray() }),
                "撤回失败只隔离含遗留编号的队列");
            f.RefuseDelete = false;
            svc.Poll(utc);
            Check(f.Items.Single().id == "two" && f.Deleted.Single() == "own1" && !ContinueTicket.Load(root).Any(),
                "异常退出后按客户端编号清理，不动别人的项");
            var json = new JavaScriptSerializer().Serialize(AppServerQueue.Session.AddArgs("thread", "client"));
            Check(json.Contains("\"text\":\"继续\"") && json.Contains("\"clientUserMessageId\":\"client\""), "排队请求内容固定、带本次客户端编号");
            var r = AppServerQueue.ReadResult<AppServerQueue.Entry>(new StringReader(
                "{\"id\":1,\"result\":{\"queuedSubmission\":{\"id\":\"q\",\"clientUserMessageId\":\"c\",\"input\":\"MOCK_PAYLOAD\"}}}"),
                1, CancellationToken.None);
            Check(r.queuedSubmission.id == "q" && r.queuedSubmission.clientUserMessageId == "c", "队列回包取两个编号，不取正文");
        }

        public static void SimWindow(string tag, Action<bool, string> check)
        {
            Guid value;
            if (!Guid.TryParseExact(tag, "N", out value)) throw new ArgumentException();
            var ui = new CodexUi(new TargetSpec { ProcessName = "chrome", PathMustContain = null, TitleMustContain = "模拟 Codex" + tag });
            check(!ui.SteerOwn("自动测试", 3, () => true, () => true, CancellationToken.None), "引导数和队列数不符时不点");
            check(ui.SteerOwn("自动测试", 2, () => true, () => true, CancellationToken.None), "自动继续只点画面最下面那一条");
        }
    }
}
