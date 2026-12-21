using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace CodexAwaySteer
{
    // 离开模式打开期间的后台循环。每一步之前都检查「是否已关」，一关就停手。
    class Worker
    {
        readonly IQueueSource queue;
        readonly AutoContinue auto;
        readonly object gate;
        readonly TargetSpec spec;
        readonly int intervalMs;
        readonly CancellationTokenSource cts = new CancellationTokenSource();
        Thread thread;
        volatile bool finished;

        public event Action<string> Status;    // 角标第二行
        public event Action<string> Sent;      // 送出一条
        public event Action<List<string>> WaitingForApproval;
        public event Action Finished;          // 循环已退出（含善后）

        public bool RestoredWindow { get; private set; }

        // 同一个对话失败后先歇一会儿，免得每 5 秒来回切窗口。
        readonly Dictionary<string, DateTime> coolDown = new Dictionary<string, DateTime>();
        readonly Dictionary<string, string> lastNote = new Dictionary<string, string>();

        public Worker(IQueueSource queue, TargetSpec spec, int intervalMs, AutoContinue auto = null)
        {
            this.auto = auto;
            gate = auto == null ? new object() : auto.Gate;
            this.queue = queue; this.spec = spec; this.intervalMs = intervalMs;
        }

        public void Start()
        {
            thread = new Thread(Run) { IsBackground = true, Name = "away-worker" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Stop() { cts.Cancel(); }
        public bool Running { get { return thread != null && !finished; } }

        void Note(string key, string text)
        {
            string old;
            if (lastNote.TryGetValue(key, out old) && old == text) return; // 同样的情况只记一次
            lastNote[key] = text;
            Log.Write(text);
        }

        void Say(string s) { var h = Status; if (h != null) h(s); }

        void Run()
        {
            var token = cts.Token;
            var ui = new CodexUi(spec);
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        lock (gate)
                        {
                            token.ThrowIfCancellationRequested();
                            if (auto != null) auto.RunHosted(ui.SteerOwn, token);
                            Cycle(ui, token);
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex) { Note("cycle", "出错：" + ex.GetType().Name); }
                    if (token.WaitHandle.WaitOne(intervalMs)) break;
                }
            }
            finally
            {
                // 只做窗口善后：之前是我们把它从最小化还原的，就再最小化回去。不点任何东西。
                try { lock (gate) if (RestoredWindow && ui.Hwnd != IntPtr.Zero && !ui.Minimized) ui.MinimizeNoActivate(); } catch { }
                finished = true;
                var f = Finished; if (f != null) f();
            }
        }

        void ReportApprovals(List<QueuedThread> threads, CancellationToken token)
        {
            var notify = WaitingForApproval;
            if (notify == null) return;
            var names = new List<string>();
            foreach (var t in threads)
                if (t.WaitingForApproval) names.Add(t.Name);
            if (threads.Exists(t => t.ApprovalUnknown && !t.NameShared))
            {
                // 只读探测不能抢占或改变负责点击的窗口绑定。
                try
                {
                    var visible = new CodexUi(spec);
                    string name = visible.Attach() ? visible.VisibleApproval() : null;
                    if (name != null && threads.Exists(t => t.ApprovalUnknown && !t.NameShared && t.Name == name))
                        names.Add(name);
                }
                catch (Exception ex) { Note("approval", "未能读取当前确认状态：" + ex.GetType().Name); }
            }
            token.ThrowIfCancellationRequested();
            notify(names);
        }

        void Cycle(CodexUi ui, CancellationToken token)
        {
            List<QueuedThread> pending;
            try { pending = queue.Scan(token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                token.ThrowIfCancellationRequested();
                Note("scan", "查队列失败：" + ex.GetType().Name);
                Say("查队列失败，稍后重试");
                return;
            }
            lastNote.Remove("scan");
            token.ThrowIfCancellationRequested();
            ReportApprovals(pending, token);
            var now = DateTime.Now;
            pending.RemoveAll(t =>
            {
                if (t.Count <= 0 || (auto != null && auto.Reserved(t))) return true;
                DateTime until;
                return coolDown.TryGetValue(t.Name + "#" + t.Count, out until) && until > now;
            });
            if (pending.Count == 0) { Say("等着排队消息"); return; }
            // 先排进去的先送：按每个对话最早那条排队消息的时间从早到晚。时间相同或读不出的保持原来的顺序。
            pending = pending.Select((t, i) => new { t, i }).OrderBy(x => x.t.Oldest).ThenBy(x => x.i).Select(x => x.t).ToList();

            token.ThrowIfCancellationRequested();
            if (!ui.Attach()) { Note("win", "没找到 " + spec.Label + " 窗口，没点"); Say("没找到 " + spec.Label + " 窗口"); return; }
            lastNote.Remove("win");
            if (ui.Minimized)
            {
                token.ThrowIfCancellationRequested();
                ui.RestoreNoActivate();
                RestoredWindow = true;
                Log.Write(spec.Label + " 窗口原来是最小化的，已还原（关掉离开模式时会再最小化）");
                if (token.WaitHandle.WaitOne(1200)) token.ThrowIfCancellationRequested();
            }

            string original = ui.CurrentThreadName();
            if (original == null)
            {
                Note("title", "没认出当前对话，本轮没点");
                return;
            }
            lastNote.Remove("title");
            bool canReturn = ui.CanReturnTo(original);
            try
            {
                foreach (var t in pending)
                {
                    token.ThrowIfCancellationRequested();
                    var key = t.Name + "#" + t.Count;
                    if (t.NameShared)
                    {
                        Note("dup:" + t.Name, t.Name + "  跳过：有同名的对话，分不清是哪个");
                        coolDown[key] = DateTime.Now.AddMinutes(10);
                        continue;
                    }
                    Say("正在送：" + t.Name);
                    if (ui.CurrentThreadName() != t.Name && (!canReturn || !ui.OpenThread(t.Name, token)))
                    {
                        Note("open:" + t.Name, t.Name + "  跳过：无法确认侧栏对话或无法切回原对话");
                        coolDown[key] = DateTime.Now.AddSeconds(60);
                        continue;
                    }
                    int pressed = 0;
                    bool unconfirmed = false;
                    while (pressed < Math.Min(10, t.Count))
                    {
                        token.ThrowIfCancellationRequested();
                        var buttons = ui.SteerButtons();
                        if (buttons.Count == 0) break;
                        if (ui.PressSteer(buttons[0], t.Name, buttons.Count, token))
                        {
                            pressed++;
                            if (auto != null) auto.UserSteered(t.Id);
                            Log.Write(t.Name + "  已送出 1 条");
                            var s = Sent; if (s != null) s(t.Name);
                        }
                        else
                        {
                            unconfirmed = true;
                            coolDown[key] = DateTime.Now.AddSeconds(60);
                            Note("press:" + t.Name, t.Name + "  无法确认「引导」结果，暂停重试");
                            break;
                        }
                    }
                    if (pressed == 0 && !unconfirmed)
                    {
                        Note("none:" + t.Name, t.Name + "  有 " + t.Count + " 条排队，但没看到「引导」按钮（这一轮可能刚结束，消息会自己送出）");
                        coolDown[key] = DateTime.Now.AddSeconds(60);
                    }
                    else lastNote.Remove("none:" + t.Name);
                }
            }
            finally
            {
                // 界面刷新造成异常也尽量切回；一旦解锁，不再发任何点击。
                if (!token.IsCancellationRequested && ui.CurrentThreadName() != original)
                {
                    if (!ui.OpenThread(original, token)) Note("back", "没能切回原来的对话：" + original);
                    else lastNote.Remove("back");
                }
            }
            Say("等着排队消息");
        }
    }
}
