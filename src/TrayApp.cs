using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // NotifyIcon 的第一次 MouseClick 先挂起；若随后收到 MouseDoubleClick，
    // 取消挂起的动作。两条路径都只处理左键，托管开始后也不能补开旧菜单。
    sealed class TrayClicks : IDisposable
    {
        readonly Timer single = new Timer();
        readonly Action openMain;
        bool enabled = true;

        public TrayClicks(Action openMenu, Action openMain)
        {
            this.openMain = openMain;
            single.Tick += (o, e) =>
            {
                single.Stop();
                if (enabled) openMenu();
            };
        }

        public bool Enabled
        {
            set { enabled = value; if (!enabled) Cancel(); }
        }

        public void Cancel() { single.Stop(); }

        public void Click(object sender, MouseEventArgs e)
        {
            Cancel();
            if (!enabled || e.Button != MouseButtons.Left) return;
            single.Interval = SystemInformation.DoubleClickTime;
            single.Start();
        }

        public void DoubleClick(object sender, MouseEventArgs e)
        {
            Cancel();
            if (enabled && e.Button == MouseButtons.Left) openMain();
        }

        public void Dispose() { single.Dispose(); }
    }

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
        readonly MainWindow mainWindow = new MainWindow();
        readonly TrayClicks trayClicks;
        string summary = "";
        readonly MsgWindow msg = new MsgWindow();
        readonly Control invoker = new Control();
        readonly InputGuard guard;
        readonly Timer idleTimer = new Timer { Interval = 5000 };
        Icon iconOff, iconOn;

        LockScreen lockScreen, fadingOut;
        readonly PinGate pin;
        Timer pinRelease; // 密码对了，等手指离开数字键再撤掉拦截
        bool automaticEntry;
        bool saver; // 这一次托管只当屏保：不碰 Codex，也不对外说「不在」
        readonly AutoContinue auto;
        readonly QuotaStore quota;
        readonly CloseStore close;
        Closer closer;
        readonly QuotaSource quotaSource;
        Worker worker;
        bool pendingWorker;
        int sent, continued, recovered; // 都只算这一次托管里的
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
        ToolStripMenuItem miStart, miGlow, miDark, miMain;

        public TrayApp(AppOptions opts)
        {
            this.opts = opts;
            invoker.CreateControl();
            settings = Settings.Load(opts.DataDir);
            pin = new PinGate(opts.DataDir);
            AwayState.Init(opts.DataDir);
            if (settings.Sleep) AwayState.Presence = Presence.Restore(AwayState.StateFile, DateTime.Now);
            AwayState.Clear(); // 上次异常退出留下的「托管中」，启动时先清掉
            bool first = settings.FirstRun;
            if (first)
            {
                settings.Save();
                if (!opts.Sim && settings.AutoStart) TryAutoStart(true);
            }

            guard = new InputGuard(msg.Handle, settings.GlowKey, settings.DarkKey);
            msg.OnMsg = m => { var mm = m; guard.OnWndProc(ref mm); };
            guard.Hotkey += style => OnHotkey(style);
            guard.PinKey += PressPin;
            guard.MouseActivity += () => { if (lockScreen != null) lockScreen.Wake(); };

            BuildIcons();
            miStart = new ToolStripMenuItem("开始托管", null, (o, e) => StartAutomatic());
            miMain = new ToolStripMenuItem("打开主窗口", null, (o, e) => OpenMain());
            miGlow = new ToolStripMenuItem("蓝光托管", null, (o, e) => Lock(LockStyle.Glow)) { ShortcutKeyDisplayString = KeyText(settings.GlowKey) };
            miDark = new ToolStripMenuItem("暗屏托管", null, (o, e) => Lock(LockStyle.Dark)) { ShortcutKeyDisplayString = KeyText(settings.DarkKey) };
            menu.Items.Add(miStart);
            menu.Items.Add(miGlow);
            menu.Items.Add(miDark);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miMain);
            menu.Items.Add(new ToolStripMenuItem("退出", null, (o, e) => ExitApp()));
            tray.ContextMenuStrip = menu;
            trayClicks = new TrayClicks(OpenMenu, OpenMain);
            tray.MouseClick += trayClicks.Click;
            tray.MouseDoubleClick += trayClicks.DoubleClick;
            menu.Opening += (o, e) => { trayClicks.Cancel(); menuWindow.Close01(); };
            tray.BalloonTipClicked += (o, e) =>
            {
                var f = summaryFile;
                if (f == null || !System.IO.File.Exists(f)) return;
                try { Process.Start("notepad.exe", "\"" + f + "\""); } catch { }
            };
            UpdateTray();
            tray.Visible = true;

            menuWindow.StartLock += style => Lock(style);
            menuWindow.OpenMain += OpenMain;
            menuWindow.ExitApp += ExitApp;
            mainWindow.StartLock += style => Lock(style);
            mainWindow.SettingsChanged += text => { settings.Save(); Log.Write(text); ApplySleep(); };
            mainWindow.IdleAutoChanged += on => { settings.IdleAuto = on; settings.Save(); Log.Write(on ? "设置：空闲自动托管 打开" : "设置：空闲自动托管 关闭"); };
            mainWindow.AutoStartChanged += on => { settings.AutoStart = on; settings.Save(); if (!opts.Sim) TryAutoStart(on); };
            mainWindow.Pin = pin;
            quota = new QuotaStore(opts.DataDir);
            quotaSource = new QuotaSource(quota.Salt, Settings.Simulating ? () => null : (Func<string>)null); // 模拟时不碰真的程序
            quotaSource.Read += (got, installed) => Ui(() => OnQuota(got, installed));
            mainWindow.Quota = quota;
            close = new CloseStore(opts.DataDir, Application.ExecutablePath);
            mainWindow.CloseApps = close.Apps;
            mainWindow.CloseShown += LookApps;
            mainWindow.CloseRemoved += path => { var a = close.Apps.Find(x => x.Path == path); close.Remove(path); if (a != null) Log.Write("设置：自动关闭 移除 " + a.Name); };
            mainWindow.Apps.Picked += picked =>
            {
                close.Add(picked);
                foreach (var a in picked) Log.Write("设置：自动关闭 添加 " + a.Name);
                mainWindow.CloseChanged();
            };
            mainWindow.ListApps += () => System.Threading.ThreadPool.QueueUserWorkItem(x =>
            {
                var all = Settings.Simulating ? new System.Collections.Generic.List<RunningApp>() : Procs.Pickable(Application.ExecutablePath);
                Ui(() => { all.RemoveAll(a => close.Apps.Exists(c => Procs.Same(c.Path, a.Path))); mainWindow.Apps.Apps = all; mainWindow.CloseChanged(); });
            });
            mainWindow.QuotaWanted += () =>
            {
                if (settings.Quota == QuotaMode.Off) return;
                if (quota.Accounts.Count == 0) quota.State = QuotaStore.Fetch.Reading;
                quotaSource.ReadOnce();
            };
            mainWindow.RecordKey += BeginRecord;
            mainWindow.CancelRecord += EndRecord;
            mainWindow.ExitApp += ExitApp;

            menuWindow.AutoContinueChanged += SetAutoContinue;
            mainWindow.AutoContinueChanged += SetAutoContinue;
            menuWindow.SaverChanged += SetSaver;
            mainWindow.SaverChanged += SetSaver;
            mainWindow.WatchChanged += SetWatch;
            if (!opts.Sim)
            {
                auto = new AutoContinue(opts.DataDir, opts.Target, settings);
                auto.Updated += rows => Ui(() =>
                {
                    menuWindow.Threads = mainWindow.Threads = rows;
                    menuWindow.ThreadsChanged();
                    mainWindow.ThreadsChanged();
                });
                auto.Counted += back => Ui(() =>
                {
                    if (lockScreen == null || saver) return;
                    // 托管前发的、进来才恢复的不算，免得恢复比继续还多
                    if (!back) continued++; else if (recovered < continued) recovered++;
                    lockScreen.SetCount(CountText(), null);
                    UpdateTray();
                });
                auto.Alert += message => Ui(() =>
                {
                    summaryFile = null;
                    tray.ShowBalloonTip(6000, "自动继续", message, ToolTipIcon.Info);
                });
                auto.Start();
            }

            idleTimer.Tick += (o, e) => CheckIdle();
            idleTimer.Start();

            if (!guard.HotkeysOk)
                tray.ShowBalloonTip(5000, "托管", guard.HotkeyError, ToolTipIcon.Warning);

            if (opts.StartLocked.HasValue) Lock(opts.StartLocked.Value);
            else if (first && !opts.Sim && !HudGuide.Installed()) OpenMain(); // 新用户：直接打开主窗口，里面会说明要配合 Agent HUD
            if (opts.ExitAfterSec > 0)
            {
                var t = new Timer { Interval = opts.ExitAfterSec * 1000 };
                t.Tick += (o, e) => { t.Stop(); Unlock("到了测试设定的时间"); ExitAfterUnlock(); };
                t.Start();
            }
        }

        void OnQuota(System.Collections.Generic.List<QuotaReading> got, bool installed)
        {
            quota.State = got != null ? QuotaStore.Fetch.Ok : installed ? QuotaStore.Fetch.Failed : QuotaStore.Fetch.Missing;
            if (got != null) { quota.Merge(got, DateTime.Now); quota.Save(); }
            mainWindow.QuotaChanged();
            if (lockScreen != null) ShowQuota(lockScreen);
        }

        // 看看名单里的程序眼下占多少
        void LookApps()
        {
            var apps = close.Apps.ToArray();
            System.Threading.ThreadPool.QueueUserWorkItem(x =>
            {
                var size = new long[apps.Length]; var on = new bool[apps.Length];
                for (int i = 0; i < apps.Length; i++) { var ps = Procs.At(apps[i].Path); on[i] = ps.Count > 0; foreach (var p in ps) size[i] += p.Bytes; Procs.Free(ps); }
                Ui(() => { for (int i = 0; i < apps.Length; i++) { apps[i].Running = on[i]; apps[i].Bytes = size[i]; } mainWindow.CloseChanged(); });
            });
        }

        // 停手并记下结果，返回通知里要写的几行
        System.Collections.Generic.List<string> EndClosing(int most)
        {
            if (closer == null) return new System.Collections.Generic.List<string>();
            var items = closer.Stop();
            closer = null;
            foreach (var i in items) { var t = CloseText.Result(i); if (t != "") i.App.Last = t; }
            var lines = CloseText.Lines(items, most);
            if (lines.Count > 0) close.Save();
            return lines;
        }

        void ShowQuota(LockScreen screen)
        {
            var now = DateTime.Now;
            screen.Night = AutoStyle.Night(settings, now);
            screen.SetQuota(settings.Quota, quota.Views(now), quota.Updated(now));
        }

        void SetAutoContinue(bool on)
        {
            settings.AutoContinue = on;
            SaveWatch("设置：卡住自动继续 " + (on ? "打开" : "关闭"));
        }

        void SetSaver(bool on)
        {
            settings.SaverOnly = on;
            SaveWatch("设置：只当屏保 " + (on ? "打开" : "关闭"));
        }

        void SetWatch(string id, bool on)
        {
            var row = mainWindow.Threads == null ? null : mainWindow.Threads.Find(t => t.Id == id);
            if (row == null) return;
            settings.WatchSkip.RemoveAll(key => key == id);
            if (!on) settings.WatchSkip.Add(id);
            SaveWatch("设置：自动继续 " + (on ? "盯着 " : "不盯 ") + row.Name);
        }

        void SaveWatch(string text)
        {
            if (auto != null) auto.Configure(settings);
            settings.Save();
            Log.Write(text);
            mainWindow.ThreadsChanged();
            menuWindow.ThreadsChanged();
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

        string CountText() { return LockScreen.Counts(sent, continued, recovered); }

        void UpdateTray()
        {
            bool on = lockScreen != null;
            tray.Icon = on ? iconOn : iconOff;
            string t = on ? saver ? "屏保中" : "托管中 · " + CountText() : "托管：单击打开快捷菜单，双击打开主窗口";
            tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
            miStart.Enabled = miGlow.Enabled = miDark.Enabled = miMain.Enabled = !on;
            trayClicks.Enabled = !on;
        }

        void SyncWindows()
        {
            menuWindow.Cfg = mainWindow.Cfg = settings;
            menuWindow.IdleAuto = mainWindow.IdleAuto = settings.IdleAuto;
            mainWindow.AutoStart = settings.AutoStart;
            menuWindow.GlowKeyText = mainWindow.GlowKeyText = KeyText(settings.GlowKey);
            menuWindow.DarkKeyText = mainWindow.DarkKeyText = KeyText(settings.DarkKey);
            menuWindow.Summary = mainWindow.Summary = summary;
            menuWindow.Warning = mainWindow.Warning = guard.HotkeysOk ? "" : guard.HotkeyError;
        }

        void OpenMenu()
        {
            if (lockScreen != null) return;
            SyncWindows();
            menuWindow.Open(MenuWindow.IconRect(tray)); // 按图标位置放，不跟鼠标走
        }

        void OpenMain()
        {
            if (lockScreen != null) return;
            trayClicks.Cancel();
            menuWindow.Close01();
            SyncWindows();
            mainWindow.Open();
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

        // ---- 改快捷键：主窗口里点键帽录制 ----
        void BeginRecord(LockStyle slot)
        {
            mainWindow.Recording = slot;
            mainWindow.KeyError = "";
            mainWindow.RecordingChanged();
            try { guard.BeginCapture(spec => OnCaptured(slot, spec), EndRecord, () => ApplyKey(slot, new HotkeySpec())); }
            catch (InvalidOperationException)
            {
                mainWindow.Recording = null;
                mainWindow.KeyError = "无法开始录制，请重试";
                mainWindow.RecordingChanged();
            }
        }

        void OnCaptured(LockStyle slot, HotkeySpec spec)
        {
            string err = HotkeySpec.Validate(spec);
            var other = slot == LockStyle.Glow ? settings.DarkKey : settings.GlowKey;
            if (err == null && !other.IsEmpty && other.Mods == spec.Mods && other.Vk == spec.Vk)
                err = "蓝光和暗屏不能用同一个快捷键";
            if (err != null) { mainWindow.KeyError = err; mainWindow.RecordingChanged(); return; } // 继续等你按
            ApplyKey(slot, spec);
        }

        void ApplyKey(LockStyle slot, HotkeySpec spec)
        {
            string err;
            if (!guard.TrySetHotkey(slot, spec, out err))
            {
                mainWindow.KeyError = string.IsNullOrEmpty(err) ? spec.Display + " 设置失败，换一个吧" : err;
                mainWindow.RecordingChanged();
                return; // 继续等你按
            }
            if (slot == LockStyle.Glow) settings.GlowKey = spec; else settings.DarkKey = spec;
            settings.Save();
            Log.Write((slot == LockStyle.Glow ? "蓝光托管" : "暗屏托管") + "的快捷键改为：" + (spec.IsEmpty ? "未设置" : spec.Display));
            miGlow.ShortcutKeyDisplayString = KeyText(settings.GlowKey);
            miDark.ShortcutKeyDisplayString = KeyText(settings.DarkKey);
            SyncWindows();
            EndRecord();
        }

        void EndRecord()
        {
            guard.EndCapture();
            mainWindow.Recording = null;
            mainWindow.KeyError = "";
            mainWindow.RecordingChanged();
        }

        void OnHotkey(LockStyle style)
        {
            if (lockScreen != null)
            {
                if (pin.Required) { lockScreen.Wake(); return; } // 有密码：快捷键只叫出面板
                Unlock("按了快捷键");
                if (opts.Sim && opts.ExitAfterSec > 0) ExitAfterUnlock(); // 测试：热键解锁后就退出
            }
            else if ((DateTime.Now - unlockedAt).TotalSeconds > 1) Lock(style);
        }

        void PressPin(int key)
        {
            if (lockScreen == null || !pin.Enabled || pinRelease != null) return;
            var r = pin.Press(key);
            lockScreen.PinPressed(r);
            if (r != PinResult.Ok) return;
            var watch = Stopwatch.StartNew();
            pinRelease = new Timer { Interval = 15 };
            pinRelease.Tick += (o, e) =>
            {
                if (guard.PinKeyDown && watch.ElapsedMilliseconds < 2000) return;
                Unlock("输对了密码");
            };
            pinRelease.Start();
        }

        void StartAutomatic()
        {
            Lock(AutoStyle.Now(settings, DateTime.Now), true);
        }

        void CheckIdle()
        {
            var now = DateTime.Now;
            if (lockScreen != null)
            {
                var target = AutoStyle.AtHeartbeat(settings, now, automaticEntry, lockStyle);
                // 不打断已经开始的长按解锁或输密码；松手后下一次心跳再换。
                if (target != lockStyle && fadingOut == null && pin.Entry.Length == 0 && pinRelease == null && (Control.MouseButtons & MouseButtons.Left) == 0)
                    SwitchStyle(target);
                ShowQuota(lockScreen); // 「X 分钟前」和过了恢复时间，不等新数据也要变
                CheckSleep(now);
                if (saver) { SaverState(); return; }
                // 托管中：刷新心跳，顺手把 Claude/Codex 替你做的选择数显示到面板上
                AwayState.Write(true, lockStyle, lockedAt);
                lockScreen.SetDecisions(AwayState.CountText(AwayState.Read(lockedAt)));
                return;
            }
            if (CheckSleep(now)) AwayState.Clear();
            if (!settings.IdleAuto) return;
            if ((now - unlockedAt).TotalSeconds < 30) return;
            if (Native.IdleSeconds() >= settings.IdleMinutes * 60) StartAutomatic();
        }

        LockScreen CreateScreen(LockStyle style)
        {
            var screen = new LockScreen(style, UnlockHint(), pin) { Saver = saver };
            screen.PinKey += PressPin;
            ShowQuota(screen);
            screen.Unlocked += () => { if (screen == lockScreen) Unlock("按住了解锁按钮"); };
            return screen;
        }

        // 只交接画面。输入保护、后台循环、起始时间和本轮计数始终属于同一次托管。
        void SwitchStyle(LockStyle target)
        {
            var previous = lockScreen;
            LockScreen next = null;
            try
            {
                next = CreateScreen(target);
                next.EnterSeconds = 3;
                next.QuietStart = true;
                next.CopyFrom(previous);
                lockScreen = next;
                next.Show();
            }
            catch (Exception ex)
            {
                lockScreen = previous;
                if (next != null) next.Dispose();
                Log.Write("切换托管画面失败，保留原形态：" + ex.GetType().Name);
                return;
            }

            fadingOut = previous;
            previous.LeaveSeconds = 3;
            previous.Leave(() =>
            {
                if (fadingOut == previous) fadingOut = null;
                previous.Dispose();
            });
            lockStyle = target;
            Log.Write(target == LockStyle.Dark ? "自动切换为暗屏托管" : "自动切换为蓝光托管");
        }

        public void Lock(LockStyle style, bool automatic = false)
        {
            if (lockScreen != null) return;
            trayClicks.Cancel();
            menuWindow.Close01();
            var recording = mainWindow.Recording;
            if (recording.HasValue) EndRecord();
            mainWindow.Hide();
            sent = continued = recovered = 0; lastSent = null;
            lockedAt = DateTime.Now;
            saver = settings.SaverOnly;
            pin.Begin(settings.PinGrace);
            lockScreen = CreateScreen(style);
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
            automaticEntry = automatic;
            quotaSource.Hosting = settings.Quota != QuotaMode.Off;
            if (settings.AutoClose && close.Apps.Count > 0 && !Settings.Simulating) closer = new Closer(new System.Collections.Generic.List<CloseApp>(close.Apps));
            Log.Write((automatic ? "自动进入" : "手动进入") + (style == LockStyle.Glow ? "蓝光托管" : "暗屏托管") + (saver ? "（只当屏保）" : ""));
            UpdateTray();
            if (AwayState.Presence != null) AwayState.Presence.Lock(lockedAt);
            if (saver) { SaverState(); return; }
            AwayState.Write(true, style, lockedAt);
            if (auto != null) auto.Hosting(true);
            StartWorker();
        }

        // 只当屏保：对外仍是「没在托管」，只在打开识别睡眠时公布人在不在
        void SaverState() { if (AwayState.Presence != null) AwayState.Write(false, lockStyle, lockedAt); }

        // 看看是不是睡着了、醒了
        bool CheckSleep(DateTime now)
        {
            var p = AwayState.Presence;
            if (p == null || !p.Tick(now, settings.SleepFrom, settings.SleepTo, Native.IdleSeconds())) return false;
            Log.Write(p.Now == Presence.Is.Asleep ? "识别睡眠：睡着了" : "识别睡眠：醒了，这一觉 " + p.LastFrom.Value.ToString("HH:mm") + " 到 " + p.LastTo.Value.ToString("HH:mm"));
            return true;
        }

        // 在主窗口里开关了识别睡眠
        void ApplySleep()
        {
            if (settings.Sleep == (AwayState.Presence != null)) return;
            AwayState.Presence = settings.Sleep ? new Presence(DateTime.Now) : null;
            AwayState.Clear();
        }

        void StartWorker()
        {
            if (worker != null && worker.Running) { pendingWorker = true; return; } // 上一个还在收尾，等它结束
            pendingWorker = false;
            IQueueSource q = opts.Sim ? (IQueueSource)new FileQueue(opts.SimQueueFile) : new AppServerQueue();
            var w = new Worker(q, opts.Target, opts.IntervalMs, auto);
            w.Status += st => Ui(() => { if (lockScreen != null && worker == w && !saver) lockScreen.SetStatus(st); });
            w.WaitingForApproval += names => Ui(() =>
            {
                if (worker != w || saver) return;
                waiting = names == null ? new System.Collections.Generic.List<string>() : new System.Collections.Generic.List<string>(names);
                if (lockScreen != null) lockScreen.SetWaiting(WaitingText());
            });
            w.Sent += name => Ui(() =>
            {
                if (worker != w || saver) return;
                sent++;
                lastSent = name + " " + DateTime.Now.ToString("HH:mm");
                if (lockScreen != null) lockScreen.SetCount(CountText(), lastSent);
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

        string ContinuedText() { return continued == 0 ? "" : "，自动继续 " + continued + " 次，恢复 " + recovered + " 次"; }

        public void Unlock(string why)
        {
            if (pinRelease != null) { pinRelease.Dispose(); pinRelease = null; }
            if (lockScreen == null) return;
            pin.ClearEntry();
            // 先停手：后台循环马上取消，正在等的点击不会再发出去。
            if (worker != null) worker.Stop();
            if (auto != null) auto.Hosting(false);
            quotaSource.Hosting = false;
            pendingWorker = false;
            guard.Locked = false;
            SetThreadExecutionState(ES_CONTINUOUS);
            unlockedAt = DateTime.Now;
            if (AwayState.Presence != null) AwayState.Presence.Unlock(unlockedAt);
            AwayState.Clear();
            var ls = lockScreen;
            lockScreen = null;
            automaticEntry = false;
            // 中途解锁时，旧画面不能再拦鼠标三秒。
            if (fadingOut != null)
            {
                fadingOut.Dispose();
                fadingOut = null;
            }
            ls.Leave(() => ls.Dispose());
            var mins = (int)Math.Round((DateTime.Now - lockedAt).TotalMinutes);
            var closed = EndClosing(3);
            if (saver)
            {
                // 屏保平时没有要汇报的，不弹气泡；关过程序才说一声
                if (closed.Count > 0) tray.ShowBalloonTip(6000, "屏保已解除", string.Join("\n", closed), ToolTipIcon.None);
                Log.Write("解锁（" + why + "），这次屏保 " + mins + " 分钟");
                summary = "上次屏保：" + lockedAt.ToString("M月d日 HH:mm") + "，共 " + mins + " 分钟";
                UpdateTray();
                return;
            }
            Log.Write("解锁（" + why + "），这次托管 " + mins + " 分钟，送出 " + sent + " 条" + ContinuedText());
            summary = "上次托管：" + lockedAt.ToString("M月d日 HH:mm") + "，共 " + mins + " 分钟，送出 " + sent + " 条" + ContinuedText();
            UpdateTray();
            string tip = sent > 0 ? "托管期间送出了 " + sent + " 条消息。" : "托管期间没有要送的消息。";
            if (continued > 0) tip += "\n自动继续 " + continued + " 次，恢复 " + recovered + " 次。";
            if (waiting.Count > 0) tip += "\n" + WaitingText() + "。";
            if (closed.Count > 0) tip += "\n" + string.Join("\n", closed);
            var decisions = AwayState.Read(lockedAt);
            summaryFile = null;
            if (decisions.Count > 0)
            {
                summaryFile = AwayState.WriteSummary(lockedAt, decisions);
                tip += "\n托管期间" + AwayState.CountText(decisions) + (summaryFile != null ? "，点这里查看。" : "。");
                summary += "，" + AwayState.CountText(decisions);
                Log.Write("托管期间" + AwayState.CountText(decisions));
            }
            tray.ShowBalloonTip(decisions.Count > 0 ? 10000 : 4000, "托管已解除", tip, ToolTipIcon.None);
            waiting.Clear();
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
            if (AwayState.Presence != null && AwayState.Presence.Open.HasValue) { AwayState.Presence.Finish(); AwayState.Clear(); } // 能点退出，说明人在
            if (worker != null) worker.Stop();
            if (auto != null) auto.Stop();
            quotaSource.Dispose();
            if (closer != null) closer.Stop();
            trayClicks.Dispose();
            guard.Dispose();
            tray.Visible = false;
            tray.Dispose();
            idleTimer.Stop();
            Log.Write("退出");
            ExitThread();
        }
    }
}
