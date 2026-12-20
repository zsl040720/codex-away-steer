using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 托盘程序：托盘图标、菜单窗口、托管（锁屏 + 后台点「引导」）、空闲自动进入。
    class TrayApp : ApplicationContext
    {
        class MsgWindow : NativeWindow
        {
            public Action<Message> OnMsg;
            public MsgWindow() { CreateHandle(new CreateParams()); }
            protected override void WndProc(ref Message m)
            {
                if (OnMsg != null) OnMsg(m);
                base.WndProc(ref m);
            }
        }

        readonly AppOptions opts;
        readonly Settings settings;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly MenuWindow menuWindow = new MenuWindow();
        readonly MsgWindow msg = new MsgWindow();
        readonly Control invoker = new Control();
        readonly InputGuard guard;
        readonly Timer idleTimer = new Timer { Interval = 5000 };
        Icon iconOff, iconOn;

        LockScreen lockScreen;
        Worker worker;
        bool pendingWorker;
        int sent;
        string lastSent;
        DateTime lockedAt;
        LockStyle lockStyle;
        string summaryFile; // 上次解锁时写的「托管期间的选择」汇总，点气泡打开
        System.Collections.Generic.List<string> waiting = new System.Collections.Generic.List<string>();

        string WaitingText()
        {
            if (waiting.Count == 0) return "";
            var first = waiting[0];
            if (first.Length > 14) first = first.Substring(0, 14) + "…";
            return "有 " + waiting.Count + " 个对话在等你确认：" + first + (waiting.Count > 1 ? " 等" : "");
        }

        // 托管期间不让电脑睡着（显示器照系统设置关），解锁后恢复。不改电源设置。
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x1;
        DateTime unlockedAt = DateTime.MinValue;
        ToolStripMenuItem miGlow, miDark;

        public TrayApp(AppOptions opts)
        {
            this.opts = opts;
            invoker.CreateControl();
            settings = Settings.Load(opts.DataDir);
            AwayState.Init(opts.DataDir);
            AwayState.Clear(); // 上次异常退出留下的「托管中」，启动时先清掉
            if (settings.FirstRun)
            {
                settings.Save();
                if (!opts.Sim && settings.AutoStart) TryAutoStart(true);
            }

            guard = new InputGuard(msg.Handle, settings.GlowKey, settings.DarkKey);
            msg.OnMsg = m => { var mm = m; guard.OnWndProc(ref mm); };
            guard.Hotkey += style => OnHotkey(style);
            guard.MouseActivity += () => { if (lockScreen != null) lockScreen.Wake(); };

            BuildIcons();
            var open = new ToolStripMenuItem("打开菜单", null, (o, e) => OpenMenu());
            open.Font = new Font(open.Font, FontStyle.Bold);
            miGlow = new ToolStripMenuItem("蓝光托管", null, (o, e) => Lock(LockStyle.Glow)) { ShortcutKeyDisplayString = KeyText(settings.GlowKey) };
            miDark = new ToolStripMenuItem("暗屏托管", null, (o, e) => Lock(LockStyle.Dark)) { ShortcutKeyDisplayString = KeyText(settings.DarkKey) };
            menu.Items.Add(open);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miGlow);
            menu.Items.Add(miDark);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("退出", null, (o, e) => ExitApp()));
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (o, e) => OpenMenu();
            tray.BalloonTipClicked += (o, e) =>
            {
                var f = summaryFile;
                if (f == null || !System.IO.File.Exists(f)) return;
                try { Process.Start("notepad.exe", "\"" + f + "\""); } catch { }
            };
            tray.MouseClick += (o, e) => { };
            UpdateTray();
            tray.Visible = true;

            menuWindow.StartLock += style => Lock(style);
            menuWindow.IdleAutoChanged += on => { settings.IdleAuto = on; settings.Save(); Log.Write(on ? "设置：空闲自动托管 打开" : "设置：空闲自动托管 关闭"); };
            menuWindow.AutoStartChanged += on => { settings.AutoStart = on; settings.Save(); if (!opts.Sim) TryAutoStart(on); };
            menuWindow.OpenLog += OpenLog;
            menuWindow.RecordKey += BeginRecord;
            menuWindow.CancelRecord += EndRecord;
            menuWindow.ExitApp += ExitApp;

            idleTimer.Tick += (o, e) => CheckIdle();
            idleTimer.Start();

            if (!guard.HotkeysOk)
                tray.ShowBalloonTip(5000, "托管", guard.HotkeyError, ToolTipIcon.Warning);

            if (opts.StartLocked.HasValue) Lock(opts.StartLocked.Value);
            if (opts.ExitAfterSec > 0)
            {
                var t = new Timer { Interval = opts.ExitAfterSec * 1000 };
                t.Tick += (o, e) => { t.Stop(); Unlock("到了测试设定的时间"); ExitAfterUnlock(); };
                t.Start();
            }
        }

        void TryAutoStart(bool on)
        {
            try { Settings.ApplyAutoStart(on); }
            catch (Exception ex) { Log.Write("设置开机自启失败：" + ex.Message); }
        }

        void BuildIcons()
        {
            iconOff = MakeIcon(false);
            iconOn = MakeIcon(true);
        }

        // 托盘图标：一个小屏幕。没托管时是空心灰框；托管中是蓝框、里面亮一点。
        static Icon MakeIcon(bool on)
        {
            float sc = LayeredWindow.ScaleAt(Cursor.Position);
            int n = sc >= 1.75f ? 32 : (sc >= 1.25f ? 24 : 16);
            using (var bmp = new Bitmap(n, n))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float u = n / 16f;
                bool light = Native.SystemLight();
                Color ink = light ? Color.FromArgb(70, 76, 86) : Color.FromArgb(222, 226, 232);
                var r = new RectangleF(1.5f * u, 2.5f * u, 13 * u, 9.5f * u);
                if (on)
                {
                    Draw.Fill(g, r, 2.2f * u, Draw.Alpha(Theme.Blue, 0.28f));
                    Draw.Stroke(g, r, 2.2f * u, Theme.Blue, 1.6f * u);
                }
                else Draw.Stroke(g, r, 2.2f * u, ink, 1.3f * u);
                using (var pen = new Pen(on ? Theme.Blue : ink, 1.3f * u))
                    g.DrawLine(pen, 5 * u, 14 * u, 11 * u, 14 * u);
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        void UpdateTray()
        {
            bool on = lockScreen != null;
            tray.Icon = on ? iconOn : iconOff;
            string t = on ? "托管中 · 已送出 " + sent + " 条" : "托管：没开（双击打开菜单）";
            tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
            miGlow.Enabled = miDark.Enabled = !on;
        }

        void OpenMenu()
        {
            if (lockScreen != null) return;
            menuWindow.IdleAuto = settings.IdleAuto;
            menuWindow.AutoStart = settings.AutoStart;
            menuWindow.Warning = guard.HotkeysOk ? "" : guard.HotkeyError;
            menuWindow.GlowKeyText = KeyText(settings.GlowKey);
            menuWindow.DarkKeyText = KeyText(settings.DarkKey);
            menuWindow.Open();
        }

        static string KeyText(HotkeySpec k) { return k.IsEmpty ? "" : k.Display; }

        // 解锁面板最下面那行：组合键按一下，单键要按住 1 秒
        string UnlockHint()
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (var k in new[] { settings.GlowKey, settings.DarkKey })
            {
                if (k.IsEmpty) continue;
                string t = k.IsSingle ? "按住 " + k.Display + " 1 秒" : "按 " + k.Display;
                if (!parts.Contains(t)) parts.Add(t);
            }
            if (parts.Count == 0) return "";
            return "也可以" + string.Join(" 或", parts) + "解锁";
        }

        // ---- 改快捷键：菜单里点键帽录制 ----
        void BeginRecord(LockStyle slot)
        {
            menuWindow.Recording = slot;
            menuWindow.KeyError = "";
            menuWindow.RecordingChanged();
            guard.BeginCapture(spec => OnCaptured(slot, spec), EndRecord, () => ApplyKey(slot, new HotkeySpec()));
        }

        void OnCaptured(LockStyle slot, HotkeySpec spec)
        {
            string err = HotkeySpec.Validate(spec);
            var other = slot == LockStyle.Glow ? settings.DarkKey : settings.GlowKey;
            if (err == null && !other.IsEmpty && other.Mods == spec.Mods && other.Vk == spec.Vk)
                err = spec.Display + " 已经给另一种托管用了，换一个吧";
            if (err != null) { menuWindow.KeyError = err; menuWindow.RecordingChanged(); return; } // 继续等你按
            ApplyKey(slot, spec);
        }

        void ApplyKey(LockStyle slot, HotkeySpec spec)
        {
            string err;
            if (!guard.TrySetHotkey(slot, spec, out err))
            {
                menuWindow.KeyError = string.IsNullOrEmpty(err) ? spec.Display + " 设置失败，换一个吧" : err;
                menuWindow.RecordingChanged();
                return; // 继续等你按
            }
            if (slot == LockStyle.Glow) settings.GlowKey = spec; else settings.DarkKey = spec;
            settings.Save();
            Log.Write((slot == LockStyle.Glow ? "蓝光托管" : "暗屏托管") + "的快捷键改为：" + (spec.IsEmpty ? "未设置" : spec.Display));
            miGlow.ShortcutKeyDisplayString = KeyText(settings.GlowKey);
            miDark.ShortcutKeyDisplayString = KeyText(settings.DarkKey);
            menuWindow.GlowKeyText = KeyText(settings.GlowKey);
            menuWindow.DarkKeyText = KeyText(settings.DarkKey);
            menuWindow.Warning = guard.HotkeysOk ? "" : guard.HotkeyError;
            EndRecord();
        }

        void EndRecord()
        {
            guard.EndCapture();
            menuWindow.Recording = null;
            menuWindow.KeyError = "";
            menuWindow.RecordingChanged();
        }

        void OnHotkey(LockStyle style)
        {
            if (lockScreen != null)
            {
                Unlock("按了快捷键");
                if (opts.Sim && opts.ExitAfterSec > 0) ExitAfterUnlock(); // 测试：热键解锁后就退出
            }
            else if ((DateTime.Now - unlockedAt).TotalSeconds > 1) Lock(style);
        }

        void CheckIdle()
        {
            if (lockScreen != null)
            {
                // 托管中：刷新心跳，顺手把 Claude/Codex 替你做的选择数显示到面板上
                AwayState.Write(true, lockStyle, lockedAt);
                lockScreen.SetDecisions(AwayState.CountText(AwayState.Read(lockedAt)));
                return;
            }
            if (!settings.IdleAuto) return;
            if ((DateTime.Now - unlockedAt).TotalSeconds < 30) return;
            if (Native.IdleSeconds() >= 600) { Log.Write("电脑空闲 10 分钟，自动进入暗屏托管"); Lock(LockStyle.Dark); }
        }

        public void Lock(LockStyle style)
        {
            if (lockScreen != null) return;
            menuWindow.Close01();
            sent = 0; lastSent = null;
            lockedAt = DateTime.Now;
            Log.Write(style == LockStyle.Glow ? "进入蓝光托管" : "进入暗屏托管");
            lockScreen = new LockScreen(style, UnlockHint());
            lockScreen.Unlocked += () => Unlock("按住了解锁按钮");
            lockScreen.Show();
            SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
            try { guard.Locked = true; }
            catch (Exception ex)
            {
                // 拦不住键盘就不算锁屏：撤掉遮罩，告诉用户。
                Log.Write("进入托管失败：" + ex.Message);
                SetThreadExecutionState(ES_CONTINUOUS);
                var ls = lockScreen; lockScreen = null; ls.Dispose();
                UpdateTray();
                tray.ShowBalloonTip(5000, "托管没打开", "没能拦住键盘（" + ex.Message + "），请再试一次。", ToolTipIcon.Warning);
                return;
            }
            lockStyle = style;
            AwayState.Write(true, style, lockedAt);
            UpdateTray();
            StartWorker();
        }

        void StartWorker()
        {
            if (worker != null && worker.Running) { pendingWorker = true; return; } // 上一个还在收尾，等它结束
            pendingWorker = false;
            IQueueSource q = opts.Sim ? (IQueueSource)new FileQueue(opts.SimQueueFile) : new AppServerQueue();
            var w = new Worker(q, opts.Target, opts.IntervalMs);
            w.Status += st => Ui(() => { if (lockScreen != null && worker == w) lockScreen.SetStatus(st); });
            w.WaitingForApproval += names => Ui(() =>
            {
                if (worker != w) return;
                waiting = names == null ? new System.Collections.Generic.List<string>() : new System.Collections.Generic.List<string>(names);
                if (lockScreen != null) lockScreen.SetWaiting(WaitingText());
            });
            w.Sent += name => Ui(() =>
            {
                if (worker != w) return;
                sent++;
                lastSent = name + " " + DateTime.Now.ToString("HH:mm");
                if (lockScreen != null) lockScreen.SetCount(sent, lastSent);
                UpdateTray();
            });
            w.Finished += () => Ui(() => { if (pendingWorker && lockScreen != null) StartWorker(); });
            worker = w;
            w.Start();
        }

        void Ui(Action a)
        {
            try { if (invoker.IsHandleCreated) invoker.BeginInvoke(a); } catch { }
        }

        public void Unlock(string why)
        {
            if (lockScreen == null) return;
            // 先停手：后台循环马上取消，正在等的点击不会再发出去。
            if (worker != null) worker.Stop();
            pendingWorker = false;
            guard.Locked = false;
            SetThreadExecutionState(ES_CONTINUOUS);
            AwayState.Clear();
            unlockedAt = DateTime.Now;
            var ls = lockScreen;
            lockScreen = null;
            ls.Leave(() => ls.Dispose());
            var mins = (int)Math.Round((DateTime.Now - lockedAt).TotalMinutes);
            Log.Write("解锁（" + why + "），这次托管 " + mins + " 分钟，送出 " + sent + " 条");
            menuWindow.Summary = "上次托管 " + lockedAt.ToString("HH:mm") + " 起 " + mins + " 分钟，送出 " + sent + " 条";
            UpdateTray();
            string tip = sent > 0 ? "托管期间送出了 " + sent + " 条消息。" : "托管期间没有要送的消息。";
            if (waiting.Count > 0) tip += "\n" + WaitingText() + "。";
            var decisions = AwayState.Read(lockedAt);
            summaryFile = null;
            if (decisions.Count > 0)
            {
                summaryFile = AwayState.WriteSummary(lockedAt, decisions);
                tip += "\n托管期间" + AwayState.CountText(decisions) + (summaryFile != null ? "，点这里查看。" : "。");
                menuWindow.Summary += "，" + AwayState.CountText(decisions);
                Log.Write("托管期间" + AwayState.CountText(decisions));
            }
            tray.ShowBalloonTip(decisions.Count > 0 ? 10000 : 4000, "托管已解除", tip, ToolTipIcon.None);
            waiting.Clear();
        }

        void OpenLog()
        {
            try
            {
                var f = Log.TodayFile;
                if (!System.IO.File.Exists(f)) Log.Write("打开记录");
                Process.Start("notepad.exe", "\"" + f + "\"");
            }
            catch { }
        }

        void ExitAfterUnlock()
        {
            // 等后台循环真正停下（最多 5 秒）再退出。
            var t = new Timer { Interval = 100 };
            var until = DateTime.Now.AddSeconds(5);
            t.Tick += (o, e) =>
            {
                if (worker != null && worker.Running && DateTime.Now < until) return;
                t.Stop(); ExitApp();
            };
            t.Start();
        }

        void ExitApp()
        {
            Unlock("退出程序");
            if (worker != null) worker.Stop();
            guard.Dispose();
            tray.Visible = false;
            tray.Dispose();
            idleTimer.Stop();
            Log.Write("退出");
            ExitThread();
        }
    }
}
