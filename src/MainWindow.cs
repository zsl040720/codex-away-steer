using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 双击托盘图标打开的主窗口：自己画外框，左边四个分类，右边是设置。点关闭只是收起，程序还在托盘里。
    class MainWindow : LayeredWindow
    {
        public const string Version = "1.2.0";

        public event Action<LockStyle> StartLock;
        public event Action<string> SettingsChanged;   // 改了设置；参数是写进日志的一句话
        public event Action<bool> IdleAutoChanged;
        public event Action<bool> AutoStartChanged;
        public event Action<LockStyle> RecordKey;      // 点了键帽：开始录制这个形态的快捷键
        public event Action CancelRecord;              // 录制中点了别处、再点一次键帽或窗口失去焦点
        public event Action ExitApp;
        public event Action<bool> SaverChanged;
        public event Action<bool> AutoContinueChanged;   // 「自动继续」总开关
        public event Action<string, bool> WatchChanged;  // 对话编号、应不应用

        public Settings Cfg;
        public PinGate Pin;
        public List<WatchedThread> Threads;
        public bool IdleAuto, AutoStart;
        public string GlowKeyText = "Ctrl+Alt+L", DarkKeyText = "Ctrl+Alt+K";
        public LockStyle? Recording;
        public string KeyError = "";
        public string Summary = "";
        public string Warning = "";

        internal static readonly string[] Pages = { "托管", "自动继续", "额度", "自动关闭", "记录", "设置" };
        static readonly string[] Subs = {
            "锁定键盘和鼠标，排队的消息照常发送",
            "Codex 因服务繁忙停住时，自动发送「继续」",
            "托管时显示各账号的已用额度和恢复时间",
            "离开后关掉用不上的程序，把内存空出来",
            "仅保存时间、对话名和结果，保留 7 天",
            "启动、解锁和版本信息" };
        static readonly string[] NavIcons = { "home", "again", "gauge", "power", "list", "gear" };
        internal const int QuotaPage = 2, ClosePage = 3, LogPage = 4;
        static readonly string[] QuotaNames = { "关闭", "文字", "圆环", "解锁面板" };
        static readonly string[] QuotaNotes = {
            "托管时不显示额度",
            "暗屏底部显示一排文字",
            "暗屏中间显示圆环，外圈 5 小时，内圈本周",
            "移动鼠标后，在解锁面板中显示" };
        public QuotaStore Quota;
        public event Action QuotaWanted;   // 打开额度页或换了样式：读一次
        readonly Flow qseg = new Flow();
        readonly Dictionary<string, float> quotaKnobs = new Dictionary<string, float>(), quotaY = new Dictionary<string, float>();
        float quotaScroll, quotaTo, quotaMax;
        NameEdit naming;
        static readonly string[] SegNames = { "按时间", "日出日落", "始终暗屏", "始终蓝光" };
        const int LW = 840, LH = 640, Pad = 28;   // 逻辑尺寸；Pad 是四周留给投影的边
        const float NavStep = 42, NavH = 38, SegW = 72, RowH = 46, RowH2 = 50, RowQ = 54;

        readonly Kit kit = new Kit();
        readonly PinSheet sheet = new PinSheet();
        readonly AppSheet apps = new AppSheet();
        public List<CloseApp> CloseApps = new List<CloseApp>();
        public event Action ListApps;       // 点了「添加程序」：读正在运行的程序
        public event Action<string> CloseRemoved;
        float sleepKnob, closeKnob, closeScroll, closeTo, closeMax;
        internal AppSheet Apps { get { return apps; } }
        public event Action CloseShown;     // 打开自动关闭页：看看各程序眼下的占用
        public void CloseChanged() { if (Visible && page == ClosePage) Kick(); }
        void WantClose() { var h = CloseShown; if (h != null) h(); }
        readonly Picker picker = new Picker();
        readonly HudGuide guide = new HudGuide();
        bool hudInstalled;
        readonly Swaps swaps = new Swaps();
        readonly Flow nav = new Flow(), seg = new Flow();
        readonly FramePump anim;
        static readonly PointF Nowhere = new PointF(-9999, -9999);
        PointF mouse = Nowhere;            // 鼠标在窗口里的位置
        float s = 1, vis;
        bool leaving, dirty;
        int page;
        float pageT = 1;                // 切页 0..1
        Bitmap back, bg, before, after; // 画布；不变的底（投影、极光、侧栏）；切页时的旧内容和新内容，各画一次，之后只混合
        bool bgDark;
        float idleKnob, autoKnob, contKnob, saverKnob, pinKnob, extraT, recT;
        AutoMode extraMode = AutoMode.Sun; // 「显示方式」下面那两行眼下是哪一种的
        LockStyle lastSlot;
        Point? savedPos;
        Keys heldKey;
        List<string> logLines = new List<string>();
        float logScroll, logTo, logMax, watchScroll, watchTo, watchMax;
        RectangleF listBox;
        readonly Dictionary<string, float> watchKnobs = new Dictionary<string, float>();

        public MainWindow() : base(false, false, true)
        {
            Text = "托管";
            KeyPreview = true;
            kit.Click += Fire;
            ImeMode = ImeMode.Disable; // 只收数字和拼音字母，免得输入法把它们截走
            sheet.Finished += text => Changed(text);
            KeyDown += (o, e) =>
            {
                if (!sheet.Open && !picker.Open && !guide.Open) return;
                e.Handled = e.SuppressKeyPress = true;
                if (e.KeyCode == heldKey && e.KeyCode != Keys.Back) return; // 按住不放只算一次
                heldKey = e.KeyCode;
                if (e.Modifiers == Keys.None) { if (sheet.Open) sheet.Key(e.KeyCode); else if (guide.Open) guide.Key(e.KeyCode); else picker.Key(e.KeyCode); }
                Kick();
            };
            KeyUp += (o, e) => { if (e.KeyCode == heldKey) heldKey = Keys.None; };
            anim = new FramePump(this, Step);
            MouseMove += (o, e) => { mouse = e.Location; kit.Mouse(e.Location, false, false); Wake(); };
            MouseLeave += (o, e) => { mouse = Nowhere; kit.Leave(); Wake(); };
            MouseDown += (o, e) => { if (e.Button == MouseButtons.Left) Press(e.Location); };
            MouseUp += (o, e) => { if (e.Button == MouseButtons.Left) { kit.Mouse(e.Location, false, true); Kick(); } };
            MouseWheel += (o, e) => Wheel(e.Location, e.Delta);
            Activated += (o, e) => { if (kit.T != null && kit.T.Dark == Native.AppsLight()) { kit.T = Theme.Window(!Native.AppsLight()); Kick(); } };
            Deactivate += (o, e) => { StopRecording(); picker.Close(); Kick(); };
            VisibleChanged += (o, e) =>
            {
                if (Visible) return;
                mouse = Nowhere;
                sheet.CloseNow(); picker.CloseNow(); guide.CloseNow(); heldKey = Keys.None; vis = 0; leaving = false;
                if (WindowState == FormWindowState.Normal) savedPos = Location; // 不管怎么收起，下次都开在原位置
            };
            FormClosing += (o, e) =>
            {
                if (e.CloseReason != CloseReason.UserClosing) return;
                e.Cancel = true; // 关掉只是收起，程序还在托盘里
                Leave01();
            };
        }

        RectangleF Win { get { return new RectangleF(Pad * s, Pad * s, LW * s, LH * s); } }

        void Leave01()
        {
            StopRecording();
            picker.Close();
            leaving = true;
            Kick();
        }

        void Press(Point p)
        {
            if (Recording != null && !kit["glowKey"].R.Contains(p) && !kit["darkKey"].R.Contains(p)) StopRecording();
            if (picker.Open && !picker.Inside(p)) { picker.Close(); Kick(); return; }
            var w = Win;
            if (!sheet.Open && !picker.Open && !guide.Open && kit.At(p) == null && w.Contains(p) && (p.Y < w.Top + 64 * s || p.X < w.Left + 190 * s))
            {
                ReleaseCapture();
                SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero); // 抓着空白处拖动窗口
                float ns = ScaleAt(new Point(Left + Width / 2, Top + Height / 2));
                if (Math.Abs(ns - s) > 0.01f) { s = ns; Fit(); } // 拖到缩放不同的屏幕上，按那块屏的大小重画
                Kick();
                return;
            }
            kit.Mouse(p, true, false);
            // 切页和分段选项按下就换，不等松手
            var at = kit.At(p);
            if (at != null && at.Down && (at.Key.StartsWith("nav") || at.Key.StartsWith("seg") || at.Key.StartsWith("qseg"))) { at.Down = false; Fire(at.Key); }
            Kick();
        }

        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        void Fit() { Size = new Size((int)((LW + Pad * 2) * s), (int)((LH + Pad * 2) * s)); }

        // 打开（或拉到前面），page 为空就停在上次那一页
        public void Open(string toPage = null)
        {
            kit.T = Theme.Window(!Native.AppsLight());
            if (appIcon == null) { appIcon = MakeIcon(); Icon = appIcon; }
            leaving = false;
            hudInstalled = HudGuide.Installed();
            if (!hudInstalled && Cfg != null && !Cfg.HudTip)
            {
                // 没装 Agent HUD 的人，第一次打开时先说清楚这个程序是配合它用的；只弹一次
                guide.Show();
                Cfg.HudTip = true;
                Try(Cfg.Save);
            }
            if (!Visible)
            {
                if (toPage != null) { int i = Array.IndexOf(Pages, toPage); if (i >= 0) { page = i; pageT = 1; } }
                var scr = Screen.FromPoint(savedPos.HasValue ? new Point(savedPos.Value.X + Width / 2, savedPos.Value.Y + Height / 2) : Cursor.Position);
                s = ScaleAt(new Point(scr.Bounds.Left + 10, scr.Bounds.Top + 10));
                Fit();
                var wa = scr.WorkingArea;
                var at = savedPos ?? new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + (wa.Height - Height) / 2);
                // 屏幕换了或变小了，也要留在看得见的地方
                Location = new Point(Math.Max(wa.Left - Width / 2, Math.Min(at.X, wa.Right - Width / 2)), Math.Max(wa.Top - (int)(Pad * s), Math.Min(at.Y, wa.Bottom - Height / 2)));
                Settle();
                if (page == LogPage) LoadLog();
                if (page == QuotaPage) WantQuota();
                if (page == ClosePage) WantClose();
                vis = 0;
                Show();
                Render();
            }
            else if (toPage != null) { int i = Array.IndexOf(Pages, toPage); if (i >= 0) GoPage(i); }
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            Kick();
        }

        // 所有过渡直接到位：刚打开和出预览图时用
        void Settle()
        {
            idleKnob = IdleAuto ? 1 : 0; autoKnob = AutoStart ? 1 : 0; contKnob = ContOn ? 1 : 0; saverKnob = SaverOn ? 1 : 0; pinKnob = PinOn ? 1 : 0; recT = Recording != null ? 1 : 0;
            closeKnob = Cfg != null && Cfg.AutoClose ? 1 : 0;
            sleepKnob = Cfg != null && Cfg.Sleep ? 1 : 0;
            watchKnobs.Clear(); swaps.Reset(); quotaKnobs.Clear(); quotaY.Clear();
            int qm = Cfg != null ? (int)Cfg.Quota : 0;
            qseg.Snap(qm * SegW, (qm + 1) * SegW);
            nav.Snap(page * NavStep, page * NavStep + NavH);
            int m = Cfg != null ? (int)Cfg.Mode : 0;
            seg.Snap(m * SegW, (m + 1) * SegW);
            extraT = m <= 1 ? 1 : 0;
            if (m <= 1) extraMode = (AutoMode)m;
        }

        // 录制状态变了（开始、收到键、结束），由托盘程序调用
        public void RecordingChanged() { Kick(); }

        // 对话状态变了，托盘调用；托管页顶上那行和自动继续页要重画
        public void ThreadsChanged() { if (Visible && page <= 1) Kick(); }

        // 读到了新的额度，托盘调用
        public void QuotaChanged() { if (Visible && page == QuotaPage) Kick(); }
        void WantQuota() { var h = QuotaWanted; if (h != null) h(); }

        bool PinOn { get { return Pin != null && Pin.Enabled; } }
        bool SaverOn { get { return Cfg != null && Cfg.SaverOnly; } }
        bool ContOn { get { return Cfg != null && Cfg.AutoContinue && !SaverOn; } } // 当屏保时跟着停，原来的设置还在

        Icon appIcon;
        // 任务栏用的图标：和侧栏左上角一样的小屏幕（蓝边）
        Icon MakeIcon()
        {
            using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    var k = new Kit { T = kit.T, S = 1.1f };
                    k.ModeIcon(g, new RectangleF(1, 4, 30, 24), false);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        void Wake() { if (IsHandleCreated) anim.Start(); }
        void Kick() { dirty = true; Wake(); }

        void StopRecording()
        {
            if (Recording == null) return;
            var h = CancelRecord; if (h != null) h();
        }

        void GoPage(int i)
        {
            if (i == page) return;
            StopRecording();
            picker.CloseNow();
            // 留一张眼下的内容，和新的一页交叉淡化；连点时从看到的画面接着变
            DropFade();
            if (back != null) before = back.Clone(ContentRect(), back.PixelFormat);
            page = i;
            pageT = 0;
            if (i == QuotaPage) { quotaScroll = quotaTo = 0; quotaY.Clear(); WantQuota(); }
            if (i == ClosePage) { closeScroll = closeTo = 0; WantClose(); }
            if (i == LogPage) { logScroll = logTo = 0; LoadLog(); }
            Kick();
        }

        void Changed(string log) { var h = SettingsChanged; if (h != null) h(log); Kick(); }

        void Fire(string key)
        {
            if (after != null) { after.Dispose(); after = null; } // 淡化途中点了东西，新内容要重画
            if (sheet.Click(key) || apps.Click(key) || picker.Click(key) || guide.Click(key)) { Kick(); return; }
            if (key.StartsWith("nav")) { GoPage(key[3] - '0'); return; }
            if (key.StartsWith("seg"))
            {
                int m = key[3] - '0';
                if (Cfg != null && (int)Cfg.Mode != m) { Cfg.Mode = (AutoMode)m; Changed("设置：自动托管的显示方式改为「" + SegNames[m] + "」"); }
                return;
            }
            if (key.StartsWith("qseg"))
            {
                int m = key[4] - '0';
                if (Cfg != null && (int)Cfg.Quota != m) { Cfg.Quota = (QuotaMode)m; Changed("设置：显示额度改为「" + QuotaNames[m] + "」"); WantQuota(); }
                return;
            }
            if (key.StartsWith("c:"))
            {
                var h = CloseRemoved; if (h != null) h(key.Substring(2));
                Kick(); return;
            }
            if (key.StartsWith("q:")) { QuotaClick(key[2], key.Substring(4)); return; }
            if (key.StartsWith("w:"))
            {
                var t = Threads == null ? null : Threads.Find(x => x.Id == key.Substring(2));
                if (t != null) { t.Watched = !t.Watched; var h = WatchChanged; if (h != null) h(t.Id, t.Watched); }
                Kick();
                return;
            }
            switch (key)
            {
                case "min": WindowState = FormWindowState.Minimized; break;
                case "close": Leave01(); break;
                case "glow": { var h = StartLock; if (h != null) h(LockStyle.Glow); } break;
                case "dark": { var h = StartLock; if (h != null) h(LockStyle.Dark); } break;
                case "glowKey":
                case "darkKey":
                    {
                        var slot = key == "glowKey" ? LockStyle.Glow : LockStyle.Dark;
                        if (Recording == slot) { StopRecording(); break; }
                        StopRecording();
                        KeyError = "";
                        lastSlot = slot;
                        var h = RecordKey; if (h != null) h(slot);
                    }
                    break;
                case "close:on": Cfg.AutoClose = !Cfg.AutoClose; Changed("设置：托管后自动关闭 " + (Cfg.AutoClose ? "打开" : "关闭")); break;
                case "sleep": Cfg.Sleep = !Cfg.Sleep; Changed("设置：识别睡眠 " + (Cfg.Sleep ? "打开" : "关闭")); break;
                case "sleepA": Pick(key, Clock, null, ClockIndex(Cfg.SleepFrom), 6, 60, i => { Cfg.SleepFrom = i * 30; Changed("设置：睡眠时段从 " + Clock[i] + " 开始"); }); break;
                case "sleepB": Pick(key, Clock, null, ClockIndex(Cfg.SleepTo), 6, 60, i => { Cfg.SleepTo = i * 30; Changed("设置：睡眠时段到 " + Clock[i] + " 结束"); }); break;
                case "close:add": apps.Start(); { var h = ListApps; if (h != null) h(); } break;
                case "toCont": GoPage(1); break;
                case "guide": guide.Show(); break;
                case "idle": IdleAuto = !IdleAuto; { var h = IdleAutoChanged; if (h != null) h(IdleAuto); } break;
                case "auto": AutoStart = !AutoStart; { var h = AutoStartChanged; if (h != null) h(AutoStart); } break;
                case "saver": { var h = SaverChanged; if (h != null) h(!SaverOn); } break;
                case "cont": { var h = AutoContinueChanged; if (h != null) h(!ContOn); } break;
                case "pin": if (Pin != null) sheet.Start(Pin, Pin.Enabled ? PinSheet.Goal.Off : PinSheet.Goal.Set); break;
                case "pinChange": if (Pin != null) sheet.Start(Pin, PinSheet.Goal.Change); break;
                case "wait":
                    Pick(key, Array.ConvertAll(Settings.IdleChoices, x => x + " 分钟"), null, Array.IndexOf(Settings.IdleChoices, Cfg.IdleMinutes), 1, 138,
                        i => { Cfg.IdleMinutes = Settings.IdleChoices[i]; Changed("设置：空闲 " + Cfg.IdleMinutes + " 分钟后自动托管"); });
                    break;
                case "grace":
                    Pick(key, Array.ConvertAll(Settings.GraceChoices, GraceText), null, Array.IndexOf(Settings.GraceChoices, Cfg.PinGrace), 1, 138,
                        i => { Cfg.PinGrace = Settings.GraceChoices[i]; Changed("设置：免密时间改为 " + Cfg.PinGrace + " 秒"); });
                    break;
                case "rowA":
                    if (Cfg.Mode == AutoMode.Sun)
                        Pick(key, Array.ConvertAll(Sun.Cities, c => c.Name), Sun.Pinyin, Sun.IndexOf(Cfg.City), 4, 74,
                            i => { Cfg.City = Sun.Cities[i].Name; Changed("设置：城市改为 " + Cfg.City); });
                    else
                        Pick(key, Clock, null, ClockIndex(Cfg.DarkFrom), 6, 60, i => { Cfg.DarkFrom = i * 30; Changed("设置：暗屏从 " + Clock[i] + " 开始"); });
                    break;
                case "rowB":
                    if (Cfg.Mode == AutoMode.Sun)
                        Pick(key, Array.ConvertAll(Delays, AutoStyle.DelayText), null, Array.IndexOf(Delays, Cfg.SunDelay), 1, 138,
                            i => { Cfg.SunDelay = Delays[i]; Changed("设置：暗屏开始时间改为" + AutoStyle.DelayText(Cfg.SunDelay)); });
                    else
                        Pick(key, Clock, null, ClockIndex(Cfg.DarkTo), 6, 60, i => { Cfg.DarkTo = i * 30; Changed("设置：暗屏到 " + Clock[i] + " 结束"); });
                    break;
                case "logOpen": Try(() => { var f = Log.TodayFile; if (File.Exists(f)) Process.Start("notepad.exe", "\"" + f + "\""); }); break;
                case "logDir": Try(() => { if (Log.Dir != null) Process.Start("explorer.exe", "\"" + Log.Dir + "\""); }); break;
                case "repo": Try(() => Process.Start("https://github.com/zsl040720/codex-away-steer")); break;
                case "exit": { var h = ExitApp; if (h != null) h(); } break;
            }
            Kick();
        }

        static readonly int[] Delays = { 0, 30, 60, 90, 120, 150, 180 };
        static readonly string[] Clock = MakeClock();
        static string[] MakeClock() { var r = new string[48]; for (int i = 0; i < 48; i++) r[i] = AutoStyle.Hm(i * 30); return r; }
        static int ClockIndex(int minutes) { return minutes % 30 == 0 ? minutes / 30 : -1; }
        static string GraceText(int sec) { return sec == 0 ? "不使用" : sec + " 秒"; }

        void Pick(string key, string[] names, string[] pinyin, int sel, int cols, float cell, Action<int> done)
        {
            if (Cfg != null) picker.Start(key, kit[key].R, names, pinyin, sel, cols, cell, done);
        }

        static void Try(Action a) { try { a(); } catch { } }

        void Wheel(Point p, int delta)
        {
            if (apps.Open) { apps.Wheel(delta, s); Kick(); return; }
            if (picker.Open || sheet.Open || guide.Open || !listBox.Contains(p)) return;
            if (page == 1) watchTo = Math.Max(0, Math.Min(watchMax, watchTo - delta / 120f * RowH * s));
            if (page == QuotaPage) quotaTo = Math.Max(0, Math.Min(quotaMax, quotaTo - delta / 120f * RowQ * s));
            if (page == ClosePage) closeTo = Math.Max(0, Math.Min(closeMax, closeTo - delta / 120f * RowQ * s));
            if (page == LogPage) logTo = Math.Max(0, Math.Min(logMax, logTo - delta / 120f * 3 * 24 * s));
            Kick();
        }

        void LoadLog()
        {
            var lines = new List<string>();
            try
            {
                if (Log.Dir != null && Directory.Exists(Log.Dir))
                {
                    var files = Directory.GetFiles(Log.Dir, "????-??-??.log");
                    Array.Sort(files);
                    for (int i = files.Length - 1; i >= 0 && lines.Count < 300; i--)
                    {
                        string[] all;
                        try { all = File.ReadAllLines(files[i], Encoding.UTF8); } catch { continue; }
                        for (int j = all.Length - 1; j >= 0 && lines.Count < 300; j--) if (all[j].Trim().Length > 0) lines.Add(all[j]);
                    }
                }
            }
            catch { }
            logLines = lines;
        }

        internal void PointAt(PointF p) { mouse = p; kit.Mouse(Point.Round(p), false, false); }
        internal float Lit(string key) { return kit[key].HoverT; }
        internal bool Tick(float dt) { return Advance(dt); }
        internal Flow NavBlock { get { return nav; } }
        internal Flow QuotaBlock { get { return qseg; } }
        internal RectangleF RectOf(string key) { return kit[key].R; }
        internal bool ListOpen { get { return picker.Open; } }
        internal string PageName { get { return Pages[page]; } }
        internal PinSheet Sheet { get { return sheet; } }
        internal void PreviewLog(List<string> lines) { logLines = lines; }
        internal void PreviewFire(string key) { Fire(key); picker.ShowNow(); }
        internal void PreviewGuide(bool open, bool installed) { hudInstalled = installed; if (open) guide.ShowNow(); else guide.CloseNow(); }

        internal List<float> Gaps; // 测试用：记下每帧间隔

        void Step(float dt)
        {
            if (Gaps != null) Gaps.Add(dt * 1000);
            bool moving = Advance(dt);
            if (leaving && vis <= 0) { anim.Stop(); Hide(); return; }
            if (moving || dirty) { dirty = false; Render(); }
            if (!moving) anim.Stop();
        }

        // 推进所有过渡；返回 true 表示还在动
        bool Advance(float dt)
        {
            bool moving = kit.Step(dt) | swaps.Step(dt) | picker.Step(dt) | sheet.Step(dt) | apps.Step(dt) | guide.Step(dt);
            Action<float, float, float, Action<float>> to = (v, t, sec, set) => { float nv = Kit.Toward(v, t, dt / sec); if (nv != v) { moving = true; set(nv); } };
            to(vis, leaving ? 0 : 1, leaving ? 0.12f : 0.18f, v => vis = v);
            to(pageT, 1, 0.2f, v => pageT = v);
            if (pageT >= 1) DropFade();
            to(idleKnob, IdleAuto ? 1 : 0, 0.2f, v => idleKnob = v);
            to(autoKnob, AutoStart ? 1 : 0, 0.2f, v => autoKnob = v);
            to(contKnob, ContOn ? 1 : 0, 0.2f, v => contKnob = v);
            to(saverKnob, SaverOn ? 1 : 0, 0.2f, v => saverKnob = v);
            to(pinKnob, PinOn ? 1 : 0, 0.2f, v => pinKnob = v);
            to(recT, Recording != null ? 1 : 0, 0.15f, v => recT = v);
            if (Threads != null)
                foreach (var t in Threads)
                {
                    float k;
                    if (watchKnobs.TryGetValue(t.Id, out k)) to(k, t.Watched ? 1 : 0, 0.2f, v => watchKnobs[t.Id] = v);
                }
            moving |= nav.Step(page * NavStep, page * NavStep + NavH, Lean("nav", Pages.Length, page), 0, (Pages.Length - 1) * NavStep + NavH, dt);
            if (Cfg != null)
            {
                int m = (int)Cfg.Mode;
                if (m <= 1) extraMode = Cfg.Mode;
                to(extraT, m <= 1 ? 1 : 0, 0.2f, v => extraT = v);
                moving |= seg.Step(m * SegW, (m + 1) * SegW, IdleAuto ? Lean("seg", SegNames.Length, m) : 0, 0, SegNames.Length * SegW, dt);
            }
            if (Cfg != null)
            {
                int m = (int)Cfg.Quota;
                moving |= qseg.Step(m * SegW, (m + 1) * SegW, Lean("qseg", QuotaNames.Length, m), 0, QuotaNames.Length * SegW, dt);
            }
            if (Quota != null && page == QuotaPage)
                for (int i = 0; i < Quota.Accounts.Count; i++)
                {
                    var a = Quota.Accounts[i];
                    float k, v = 0;
                    if (quotaKnobs.TryGetValue(a.Key, out k)) to(k, a.Show ? 1 : 0, 0.2f, x => quotaKnobs[a.Key] = x);
                    float goal = i * RowQ;
                    if (quotaY.TryGetValue(a.Key, out v) && Glide(ref v, ref goal, float.MaxValue, dt)) { quotaY[a.Key] = v; moving = true; }
                }
            to(sleepKnob, Cfg != null && Cfg.Sleep ? 1 : 0, 0.2f, v => sleepKnob = v);
            to(closeKnob, Cfg != null && Cfg.AutoClose ? 1 : 0, 0.2f, v => closeKnob = v);
            moving |= Glide(ref closeScroll, ref closeTo, closeMax, dt);
            moving |= Glide(ref quotaScroll, ref quotaTo, quotaMax, dt);
            moving |= Glide(ref logScroll, ref logTo, logMax, dt) | Glide(ref watchScroll, ref watchTo, watchMax, dt);
            return moving || Recording != null; // 录制中键帽边框在呼吸
        }

        void DropFade()
        {
            if (before != null) { before.Dispose(); before = null; }
            if (after != null) { after.Dispose(); after = null; }
        }

        // 鼠标贴近选中块旁边那一项时，选中块往那边探出一点；隔着一项不动
        float Lean(string prefix, int n, int cur)
        {
            var it = kit[prefix + cur];
            if (!it.Enabled) return 0;
            float a = cur > 0 ? Flow.Near(it.R, kit[prefix + (cur - 1)].R, mouse, s) : 0;
            return a != 0 || cur + 1 >= n ? a : Flow.Near(it.R, kit[prefix + (cur + 1)].R, mouse, s);
        }

        static bool Glide(ref float v, ref float to, float max, float dt)
        {
            to = Math.Min(to, max);
            if (v == to) return false;
            v += (to - v) * (1 - (float)Math.Exp(-dt * 20));
            if (Math.Abs(to - v) < 0.5f) v = to;
            return true;
        }

        void Render()
        {
            if (!IsHandleCreated || !Visible || WindowState == FormWindowState.Minimized || kit.T == null) return;
            if (back == null || back.Width != Width || back.Height != Height)
            {
                if (back != null) back.Dispose();
                back = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
            }
            using (var g = Graphics.FromImage(back)) PaintAll(g, Width, Height);
            Push(back, (byte)(255 * Draw.Ease(vis)));
        }

        // 预览：不显示窗口，按指定主题、缩放、页面和悬停状态画一张。
        internal Bitmap Preview(bool dark, float scale, int toPage, string hoverKey, bool down)
        {
            kit.T = Theme.Window(dark);
            s = scale; page = toPage; pageT = 1;
            Settle();
            int w = (int)((LW + Pad * 2) * s), h = (int)((LH + Pad * 2) * s);
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp)) PaintAll(g, w, h);
            foreach (var it in kit.Items.Values) { it.HoverT = it.Key == hoverKey ? 1 : 0; it.DownT = it.Key == hoverKey && down ? 1 : 0; }
            using (var g = Graphics.FromImage(bmp)) PaintAll(g, w, h);
            return bmp;
        }

        // 预览动画：先按 Preview 摆好，触发一个键，再走 seconds 秒，画出那一刻
        internal Bitmap PreviewAfter(string key, float seconds)
        {
            int w = (int)((LW + Pad * 2) * s), h = (int)((LH + Pad * 2) * s);
            if (back == null || back.Width != w || back.Height != h) back = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(back)) PaintAll(g, w, h);
            if (key != null) Fire(key);
            using (var g = Graphics.FromImage(back)) PaintAll(g, w, h);
            for (float t = 0; t < seconds; t += 0.016f) Advance(0.016f);
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp)) PaintAll(g, w, h);
            return bmp;
        }

        Font F(float px, bool bold = false, string face = "Microsoft YaHei UI") { return new Font(face, px * s, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel); }

        static void Quality(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        }

        // 底色加两团很淡的极光。逐点算并加一点抖动，免得大片渐变出现一道道色阶
        static Bitmap Backdrop(int w, int h, float s, Color b, Color blue, Color violet)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, bmp.PixelFormat);
            var row = new int[w];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float p = Fall(x / (430 * s), y / (310 * s)) * blue.A / 255f;
                    float q = Fall((x - 20 * s) / (400 * s), (h - y) / (330 * s)) * violet.A / 255f;
                    uint n = (uint)(x * 374761393 + y * 668265263);
                    n = (n ^ (n >> 13)) * 1274126177; n ^= n >> 16;
                    float d = (n & 1023) / 1024f; // 0..1：取整前加上，色阶边界就化开了
                    int r = (int)((b.R + (blue.R - b.R) * p) * (1 - q) + violet.R * q + d);
                    int g = (int)((b.G + (blue.G - b.G) * p) * (1 - q) + violet.G * q + d);
                    int l = (int)((b.B + (blue.B - b.B) * p) * (1 - q) + violet.B * q + d);
                    row[x] = Math.Min(255, r) << 16 | Math.Min(255, g) << 8 | Math.Min(255, l);
                }
                Marshal.Copy(row, 0, new IntPtr(data.Scan0.ToInt64() + y * (long)data.Stride), w);
            }
            bmp.UnlockBits(data);
            return bmp;
        }

        static float Fall(float x, float y) { float t = Math.Max(0, 1 - (float)Math.Sqrt(x * x + y * y)); return t * t * (3 - 2 * t); }

        // 玻璃：淡淡一层底、上沿一线高光、描出轮廓
        static void Glass(Graphics g, RectangleF r, float rad, Color fill, Color edge, Color top)
        {
            Draw.Fill(g, r, rad, fill);
            var i = RectangleF.Inflate(r, -0.5f, -0.5f);
            using (var p = Draw.Round(i, rad))
            using (var b = new LinearGradientBrush(new RectangleF(i.Left, i.Top - 1, i.Width, Math.Min(i.Height, rad * 2) + 2), top, edge, 90f) { WrapMode = WrapMode.TileFlipXY })
            using (var pen = new Pen(b, 1)) 
            {
                var st = g.Save();
                float cut = i.Top + Math.Min(i.Height, rad * 2) * 0.5f;
                g.SetClip(new RectangleF(r.Left - 1, r.Top - 1, r.Width + 2, cut - r.Top + 1), CombineMode.Intersect);
                g.DrawPath(pen, p);
                g.Restore(st);
                st = g.Save();
                g.SetClip(new RectangleF(r.Left - 1, cut, r.Width + 2, r.Bottom - cut + 1), CombineMode.Intersect);
                using (var low = new Pen(edge, 1)) g.DrawPath(low, p);
                g.Restore(st);
            }
        }

        RectangleF SideRect { get { var w = Win; return new RectangleF(w.Left + 12 * s, w.Top + 12 * s, 178 * s, w.Height - 24 * s); } }
        Rectangle ContentRect() { var w = Win; int x = (int)(w.Left + 200 * s); return new Rectangle(x, (int)w.Top, (int)(w.Right - x), (int)w.Height); }

        // 投影、底色、极光、侧栏玻璃和招牌都不会动，画一次存着
        void EnsureBack(int w, int h)
        {
            var T = kit.T;
            if (bg != null && bg.Width == w && bg.Height == h && bgDark == T.Dark) return;
            if (bg != null) bg.Dispose();
            bg = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            bgDark = T.Dark;
            var r = Win;
            using (var g = Graphics.FromImage(bg))
            using (var shape = Draw.Smooth(r, 24 * s))
            using (var title = F(17, true))
            using (var tag = F(12))
            {
                Quality(g);
                Draw.Shadow(g, r, 26 * s, 20 * s, T.Dark ? 0.55f : 0.26f, 5 * s);
                using (var back = Backdrop((int)Math.Ceiling(r.Width) + 1, (int)Math.Ceiling(r.Height) + 1, s, T.Panel,
                    T.Dark ? Color.FromArgb(92, 53, 87, 168) : Color.FromArgb(165, 188, 210, 255), T.Dark ? Color.FromArgb(84, 91, 63, 154) : Color.FromArgb(165, 220, 207, 255)))
                using (var b = new TextureBrush(back, WrapMode.TileFlipXY)) { b.TranslateTransform(r.Left, r.Top); g.FillPath(b, shape); }
                using (var pen = new Pen(T.PanelBorder, 1)) using (var edge = Draw.Smooth(RectangleF.Inflate(r, -0.5f, -0.5f), 24 * s)) g.DrawPath(pen, edge);
                var sd = SideRect;
                Glass(g, sd, 16 * s, T.Dark ? Color.FromArgb(14, 255, 255, 255) : Color.FromArgb(140, 255, 255, 255),
                    T.Dark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(18, 20, 26, 44), T.Dark ? Color.FromArgb(56, 255, 255, 255) : Color.White);
                var k = new Kit { T = T, S = s };
                k.ModeIcon(g, new RectangleF(sd.Left + 18 * s, sd.Top + 19 * s, 27 * s, 21 * s), false);
                Draw.Text(g, "托管", title, T.Text, new RectangleF(sd.Left + 55 * s, sd.Top + 17 * s, 100 * s, 25 * s), StringAlignment.Near);
                Draw.Text(g, "离开时，电脑继续工作", tag, T.Sub, new RectangleF(sd.Left + 18 * s, sd.Top + 46 * s, 156 * s, 18 * s), StringAlignment.Near);
                Draw.Text(g, "版本 " + Version, tag, T.Sub, new RectangleF(sd.Left + 18 * s, sd.Bottom - 34 * s, 140 * s, 18 * s), StringAlignment.Near);
            }
        }

        void PaintAll(Graphics g, int w, int h)
        {
            var T = kit.T;
            kit.S = s; kit.Rise = 0; kit.DimK = 1;
            if (pageT >= 1 || after == null) kit.BeginFrame(); // 淡化途中不重画内容，控件位置沿用
            EnsureBack(w, h);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImageUnscaled(bg, 0, 0);
            g.CompositingMode = CompositingMode.SourceOver;
            Quality(g);
            PaintNav(g);
            PaintHud(g);

            var win = Win;
            var c = ContentRect();
            if (pageT >= 1) PaintPage(g, c);
            else
            {
                // 前一半旧页退完，后一半新页再进：两页的字不叠在一起，每帧也只混合一张图
                float k = Draw.Ease(pageT * 2 - 1);
                if (pageT < 0.5f && before != null) Faded(g, before, c, 1 - pageT * 2, 0);
                if (after == null)
                {
                    after = new Bitmap(c.Width, c.Height, PixelFormat.Format32bppPArgb);
                    using (var lg = Graphics.FromImage(after)) { Quality(lg); lg.TranslateTransform(-c.Left, -c.Top); PaintPage(lg, c); }
                }
                if (k > 0) Faded(g, after, c, k, (1 - k) * 6 * s);
            }
            for (int i = 0; i < 2; i++)
            {
                var it = kit[i == 0 ? "min" : "close"];
                var r = new RectangleF(win.Right - (i == 0 ? 78 : 44) * s, win.Top + 14 * s, 28 * s, 28 * s);
                kit.Place(it, r);
                float a = Math.Max(it.HoverT, it.DownT);
                if (a > 0) Draw.Fill(g, r, 14 * s, Draw.Alpha(i == 0 ? Draw.Mix(T.KeyCap, T.CardDown, it.DownT) : Draw.Mix(Color.FromArgb(226, 68, 62), Color.FromArgb(188, 50, 46), it.DownT), a));
                Icons.Paint(g, i == 0 ? "min" : "close", new RectangleF(r.Left + 8 * s, r.Top + 8 * s, 12 * s, 12 * s), Draw.Mix(T.Sub, i == 0 ? T.Text : Color.White, a), 1.1f);
            }
            using (var body = F(13)) picker.Paint(g, kit, win, body);
            using (var shape = Draw.Smooth(win, 24 * s)) { sheet.Paint(g, kit, win, shape); apps.Paint(g, kit, win, shape); guide.Paint(g, kit, win, shape, hudInstalled); }
        }

        static void Faded(Graphics g, Bitmap bmp, Rectangle at, float a, float dy)
        {
            if (a <= 0) return;
            using (var ia = new ImageAttributes())
            {
                ia.SetColorMatrix(new ColorMatrix { Matrix33 = a });
                g.DrawImage(bmp, new Rectangle(at.Left, at.Top + (int)Math.Round(dy), bmp.Width, bmp.Height), 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
            }
        }

        // 液态选中块，侧栏和分段选项共用。暗色：很淡的玻璃加一圈带蓝的亮边；亮色：干净的白色凸起
        void Chosen(Graphics g, RectangleF r, float rad)
        {
            var T = kit.T;
            if (!T.Dark) Draw.Shadow(g, r, rad, 5 * s, 0.17f * kit.DimK, 1.5f * s);
            Glass(g, r, rad, kit.Dm(T.Dark ? Color.FromArgb(34, 150, 185, 255) : Color.White),
                kit.Dm(T.Dark ? Color.FromArgb(62, 140, 178, 255) : Color.FromArgb(24, 20, 26, 44)), kit.Dm(T.Dark ? Color.FromArgb(120, 190, 212, 255) : Color.White));
        }

        void PaintNav(Graphics g)
        {
            var T = kit.T;
            var sd = SideRect;
            float x = sd.Left + 10 * s, w = sd.Width - 20 * s, y = sd.Top + 80 * s;
            float th = nav.Thick;
            var pill = new RectangleF(x + w * (1 - th) / 2, y + nav.A * s, w * th, (nav.B - nav.A) * s);
            float rad = Math.Min(19 * s, pill.Height / 2);
            Chosen(g, pill, rad);
            using (var f = F(13.5f))
            using (var fb = F(13.5f, true))
                for (int i = 0; i < Pages.Length; i++)
                {
                    var it = kit["nav" + i];
                    var r = new RectangleF(x, y + i * NavStep * s, w, NavH * s);
                    kit.Place(it, r);
                    float mid = (nav.A + nav.B) / 2, on = Math.Max(0, 1 - Math.Abs(mid - (i * NavStep + NavH / 2)) / (NavStep * 0.6f));
                    Color tc = Draw.Mix(Draw.Mix(T.Sub, T.Text, 0.45f + it.HoverT * 0.45f), T.Text, on);
                    Icons.Paint(g, NavIcons[i], new RectangleF(r.Left + 13 * s, r.Top + (r.Height - 17 * s) / 2, 17 * s, 17 * s), Draw.Mix(tc, T.Accent, on), 1.6f);
                    Draw.Text(g, Pages[i], i == page ? fb : f, tc, new RectangleF(r.Left + 41 * s, r.Top, r.Width - 45 * s, r.Height), StringAlignment.Near);
                }
        }

        // 侧栏底部：本程序是配合 Agent HUD 用的，每一页都看得到
        void PaintHud(Graphics g)
        {
            var T = kit.T;
            var sd = SideRect;
            var it = kit["guide"];
            var r = new RectangleF(sd.Left + 10 * s, sd.Bottom - 98 * s, sd.Width - 20 * s, 54 * s);
            kit.Place(it, r);
            Color fill = T.Dark ? Color.FromArgb(18, 255, 255, 255) : Color.FromArgb(150, 255, 255, 255);
            fill = Draw.Mix(Draw.Mix(fill, T.Dark ? Color.FromArgb(38, 255, 255, 255) : Color.White, it.HoverT), T.Dark ? Color.FromArgb(10, 255, 255, 255) : Color.FromArgb(255, 226, 230, 240), it.DownT);
            Glass(g, r, 12 * s, fill, T.Dark ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(18, 20, 26, 44), T.Dark ? Color.FromArgb(56, 255, 255, 255) : Color.White);
            using (var f = F(13, true))
            using (var small = F(12))
            {
                Draw.Text(g, "配合 Agent HUD 使用", f, T.Text, new RectangleF(r.Left + 11 * s, r.Top + 9 * s, r.Width - 24 * s, 18 * s), StringAlignment.Near);
                Dot(g, r.Left + 11 * s, r.Top + 37 * s, hudInstalled ? T.Good : T.Warn);
                Draw.Text(g, hudInstalled ? "已安装" : "未安装，查看说明", small, T.Sub, new RectangleF(r.Left + 23 * s, r.Top + 28 * s, r.Width - 40 * s, 18 * s), StringAlignment.Near);
                kit.Chevron(g, new RectangleF(r.Right - 18 * s, r.Top + 28 * s, 10 * s, 18 * s), 1, Draw.Mix(T.Sub, T.Text, it.HoverT));
            }
        }

        void PaintPage(Graphics g, RectangleF c)
        {
            var T = kit.T;
            float x0 = Win.Left + 216 * s, x1 = Win.Right - 26 * s, y = c.Top + 24 * s;
            listBox = RectangleF.Empty;
            using (var h1 = F(20, true))
            using (var body = F(13))
            using (var bold = F(14, true))
            using (var small = F(13))
            {
                Draw.Text(g, Pages[page], h1, T.Text, new RectangleF(x0, y, 300 * s, 28 * s), StringAlignment.Near);
                var sub = new RectangleF(x0, y + 31 * s, x1 - x0, 18 * s);
                if (page == 0) swaps.Text(g, kit, "sub0", SaverOn ? "锁定键盘和鼠标，不操作 Codex" : Subs[0], small, T.Sub, sub, StringAlignment.Near);
                else Draw.Text(g, Subs[page], small, T.Sub, sub, StringAlignment.Near);
                y += 63 * s;
                float bottom = Win.Bottom - 24 * s;
                switch (page)
                {
                    case 0: PageHome(g, x0, x1, y, body, bold, small); break;
                    case 1: PageContinue(g, x0, x1, y, bottom, body, small); break;
                    case QuotaPage: PageQuota(g, x0, x1, y, bottom, body, small); break;
                    case LogPage: PageLog(g, x0, x1, y, bottom, body, bold, small); break;
                    case ClosePage: PageClose(g, x0, x1, y, bottom, body, small); break;
                    case 5: PageSettings(g, x0, x1, y, body, small); break;
                }
            }
        }

        // ---- 公用的几样控件 ----

        void Card(Graphics g, RectangleF r, float rad = 14)
        {
            Draw.Fill(g, r, rad * s, kit.T.Card);
            Draw.Stroke(g, RectangleF.Inflate(r, -0.5f, -0.5f), rad * s, kit.T.Divider, 1);
        }

        // 一行设置：左边名字（下面可带一句说明），右边留给控件
        RectangleF Row(Graphics g, float x0, float x1, float y, float h, string name, string note, bool line, Font body, Font small, string swapKey = null)
        {
            var T = kit.T;
            var r = new RectangleF(x0 + 14 * s, y, x1 - x0 - 28 * s, h * s);
            if (line) using (var pen = new Pen(kit.Dm(T.Divider), 1)) g.DrawLine(pen, r.Left, (int)y + 0.5f, r.Right, (int)y + 0.5f);
            var nr = note == null ? r : new RectangleF(r.Left, r.Top + 6 * s, r.Width, 19 * s);
            if (swapKey != null) swaps.Text(g, kit, swapKey, name, body, kit.Dm(T.Text), nr, StringAlignment.Near);
            else Draw.Text(g, name, body, kit.Dm(T.Text), nr, StringAlignment.Near);
            if (note != null) Draw.Text(g, note, small, kit.Dm(T.Sub), new RectangleF(r.Left, r.Top + 25 * s, r.Width - 60 * s, 18 * s), StringAlignment.Near);
            return r;
        }

        void Toggle(Graphics g, string key, RectangleF row, float knob, bool en = true)
        {
            var T = kit.T;
            var it = kit[key];
            var tr = new RectangleF(row.Right - 38 * s, row.Top + (row.Height - 22 * s) / 2, 38 * s, 22 * s);
            kit.Place(it, new RectangleF(tr.Left - 8 * s, row.Top + 1, tr.Width + 16 * s, row.Height - 2), en);
            float k = knob * knob * (3 - 2 * knob);
            Color c = Draw.Mix(T.Track, T.Accent, k);
            Draw.Fill(g, tr, 11 * s, kit.Dm(Draw.Mix(c, T.Dark ? Color.White : Color.Black, it.HoverT * 0.08f)));
            float d = 16 * s, wide = (it.DownT * 3 + (float)Math.Sin(k * Math.PI) * 4) * s; // 按下和滑动时拉长一点
            var kr = new RectangleF(tr.Left + 3 * s + (16 * s - wide) * k, tr.Top + 3 * s, d + wide, d);
            Draw.Shadow(g, kr, d / 2, 2 * s, 0.3f * kit.DimK, 0.6f * s);
            Draw.Fill(g, kr, d / 2, kit.Dm(Color.White));
        }

        // 点开是列表的选择框
        void Select(Graphics g, string key, RectangleF row, string value, Font body, bool en)
        {
            var T = kit.T;
            var it = kit[key];
            var r = new RectangleF(row.Right - 138 * s, row.Top + (row.Height - 30 * s) / 2, 138 * s, 30 * s);
            kit.Place(it, r, en);
            float hot = picker.Owner == key ? Math.Max(it.HoverT, picker.T) : it.HoverT;
            Draw.Fill(g, r, 9 * s, kit.Dm(Draw.Mix(Draw.Mix(T.KeyCap, T.CardHover, hot), T.CardDown, it.DownT)));
            swaps.Text(g, kit, key, value, body, kit.Dm(T.Text), new RectangleF(r.Left + 11 * s, r.Top, r.Width - 34 * s, r.Height), StringAlignment.Near);
            Icons.Paint(g, "down", new RectangleF(r.Right - 22 * s, r.Top + 9.5f * s, 11 * s, 11 * s), kit.Dm(T.Sub), 1.3f);
        }

        // 胶囊按钮。primary：指着时变成强调色
        void Pill(Graphics g, string key, RectangleF r, string text, Font f, bool primary, bool en = true, bool onBase = false)
        {
            var T = kit.T;
            var it = kit[key];
            kit.Place(it, r, en);
            var st = g.Save();
            float z = 1 - 0.04f * it.DownT, cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
            g.TranslateTransform(cx, cy); g.ScaleTransform(z, z); g.TranslateTransform(-cx, -cy);
            Color c = Draw.Mix(onBase && !T.Dark ? Color.White : T.KeyCap, primary ? T.Accent : T.CardHover, it.HoverT);
            c = Draw.Mix(c, primary ? Draw.Mix(T.Accent, Color.Black, 0.18f) : T.CardDown, it.DownT);
            Draw.Fill(g, r, r.Height / 2, kit.Dm(c));
            if (onBase && !T.Dark) Draw.Stroke(g, RectangleF.Inflate(r, -0.5f, -0.5f), r.Height / 2, kit.Dm(T.PanelBorder), 1); // 直接放在底色上，描一圈边才看得出是按钮
            Draw.Text(g, text, f, kit.Dm(primary ? Draw.Mix(T.Text, T.AccentText, it.HoverT) : T.Text), r, StringAlignment.Center);
            g.Restore(st);
        }

        void Dot(Graphics g, float x, float cy, Color c) { Draw.Fill(g, new RectangleF(x, cy - 3.5f * s, 7 * s, 7 * s), 3.5f * s, kit.Dm(c)); }

        void Bar(Graphics g, RectangleF box, float scroll, float max)
        {
            if (max <= 0) return;
            float th = Math.Max(30 * s, box.Height * box.Height / (box.Height + max));
            float ty = box.Top + 6 * s + (box.Height - 12 * s - th) * (scroll / max);
            Draw.Fill(g, new RectangleF(box.Right - 7 * s, ty, 3 * s, th), 1.5f * s, Draw.Alpha(kit.T.Sub, 0.5f));
        }

        // ---- 四页 ----

        void PageHome(Graphics g, float x0, float x1, float y, Font body, Font bold, Font small)
        {
            var T = kit.T;
            var now = DateTime.Now;
            // 顶上一行：眼下会不会自动托管、对话在不在工作
            var sr = new RectangleF(x0, y, x1 - x0, 36 * s);
            Card(g, sr, 12);
            float cy = sr.Top + sr.Height / 2;
            bool auto = IdleAuto && Cfg != null;
            Dot(g, sr.Left + 14 * s, cy, auto ? T.Good : T.Sub);
            swaps.Text(g, kit, "status", auto ? "空闲 " + Cfg.IdleMinutes + " 分钟后自动托管，现在使用" + (AutoStyle.Now(Cfg, now) == LockStyle.Dark ? "暗屏" : "蓝光") : "自动托管已关闭",
                small, T.Text, new RectangleF(sr.Left + 28 * s, sr.Top, 320 * s, sr.Height), StringAlignment.Near);
            Color dc;
            string ts = ThreadsText(out dc);
            float tw = Draw.Measure(g, ts, small);
            var tr = new RectangleF(sr.Right - tw - 52 * s, sr.Top + 4 * s, tw + 48 * s, sr.Height - 8 * s);
            var ti = kit["toCont"];
            kit.Place(ti, tr);
            if (ti.HoverT > 0) Draw.Fill(g, tr, 8 * s, Draw.Alpha(Draw.Mix(T.KeyCap, T.CardDown, ti.DownT), ti.HoverT));
            Dot(g, tr.Left + 10 * s, cy, dc);
            Draw.Text(g, ts, small, T.Text, new RectangleF(tr.Left + 24 * s, tr.Top, tw + 4 * s, tr.Height), StringAlignment.Near);
            kit.Chevron(g, new RectangleF(tr.Right - 18 * s, tr.Top, 12 * s, tr.Height), 1, T.Sub);
            y += 48 * s;

            float gap = 12 * s, cw = (x1 - x0 - gap) / 2, ch = 106 * s;
            for (int i = 0; i < 2; i++) ModeCard(g, new RectangleF(x0 + i * (cw + gap), y, cw, ch), i == 1, bold, body, small);
            y += ch + 12 * s;

            Card(g, new RectangleF(x0, y, x1 - x0, RowH2 * s));
            Toggle(g, "saver", Row(g, x0, x1, y, RowH2, "只当屏保", "只锁屏，暂停自动引导和自动继续；关闭后恢复原来的设置", false, body, small), saverKnob);
            y += (RowH2 + 12) * s;

            Draw.Text(g, "自动托管", small, T.Sub, new RectangleF(x0 + 4 * s, y, 200 * s, 18 * s), StringAlignment.Near);
            y += 24 * s;
            float ik = Draw.Ease(idleKnob), ek = Draw.Ease(extraT);
            float below = (RowH * 2 + RowH * 2 * ek) * s;
            var card = new RectangleF(x0, y, x1 - x0, RowH * s + below * ik);
            Card(g, card);
            Toggle(g, "idle", Row(g, x0, x1, y, RowH, "空闲时自动托管", null, false, body, small), idleKnob);
            if (ik > 0 && Cfg != null)
            {
                bool en = IdleAuto;
                var st = g.Save();
                g.SetClip(new RectangleF(x0, y + RowH * s, x1 - x0, below * ik), CombineMode.Intersect);
                kit.DimK = ik;
                float ry = y + RowH * s;
                Select(g, "wait", Row(g, x0, x1, ry, RowH, "等待时间", null, true, body, small), Cfg.IdleMinutes + " 分钟", body, en);
                ry += RowH * s;
                Segments(g, Row(g, x0, x1, ry, RowH, "显示方式", null, true, body, small), small, en, "seg", SegNames, seg, (int)Cfg.Mode);
                ry += RowH * s;
                if (ek > 0)
                {
                    kit.DimK = ik * ek;
                    bool sun = extraMode == AutoMode.Sun, on = en && (int)Cfg.Mode <= 1;
                    Select(g, "rowA", Row(g, x0, x1, ry, RowH, sun ? "城市" : "暗屏开始时间", null, true, body, small, "nameA"), sun ? Cfg.City : AutoStyle.Hm(Cfg.DarkFrom), body, on);
                    ry += RowH * s;
                    Select(g, "rowB", Row(g, x0, x1, ry, RowH, sun ? "暗屏开始时间" : "暗屏结束时间", null, true, body, small, "nameB"), sun ? AutoStyle.DelayText(Cfg.SunDelay) : AutoStyle.Hm(Cfg.DarkTo), body, on);
                }
                kit.DimK = 1;
                g.Restore(st);
            }
            y = card.Bottom + 9 * s;
            if (ik > 0 && Cfg != null)
            {
                swaps.Text(g, kit, "when", AutoStyle.Describe(Cfg, now) + "；手动开始的托管不会切换", small, Draw.Alpha(T.Sub, ik), new RectangleF(x0 + 4 * s, y, x1 - x0 - 8 * s, 18 * s), StringAlignment.Near);
                y += 20 * s * ik;
            }
            bool warn = !string.IsNullOrEmpty(Warning);
            string foot = warn ? Warning : !string.IsNullOrEmpty(Summary) ? Summary : PinOn ? "解锁：移动鼠标后输入密码" : "解锁：长按屏幕中央按钮 1 秒，或按快捷键";
            Draw.Text(g, foot, small, warn ? T.Danger : T.Sub, new RectangleF(x0 + 4 * s, y, x1 - x0 - 8 * s, 18 * s), StringAlignment.Near);
        }

        // 有停住的先说停住的
        string ThreadsText(out Color c)
        {
            var T = kit.T;
            c = T.Sub;
            if (SaverOn) return "Codex 功能已暂停";
            if (Threads == null) return "正在读取对话";
            int work = 0, stop = 0;
            foreach (var t in Threads)
            {
                if (t.State == WatchState.Working || t.State == WatchState.Waiting) work++;
                if (t.State == WatchState.Stuck || t.State == WatchState.Sent || t.State == WatchState.GaveUp) stop++;
            }
            if (stop > 0) { c = T.Warn; return stop + " 个对话已停住" + (work > 0 ? "，" + work + " 个工作中" : ""); }
            if (work > 0) { c = T.Good; return work + " 个对话工作中"; }
            return "没有对话在工作";
        }

        void ModeCard(Graphics g, RectangleF r, bool dark, Font bold, Font body, Font small)
        {
            var T = kit.T;
            var slot = dark ? LockStyle.Dark : LockStyle.Glow;
            Card(g, r);
            var ic = new RectangleF(r.Left + 14 * s, r.Top + 14 * s, 52 * s, 38 * s);
            kit.ModeIcon(g, ic, dark);
            if (dark && T.Dark) Draw.Stroke(g, RectangleF.Inflate(ic, -0.5f, -0.5f), 7 * s, T.PanelBorder, 1);
            float tx = ic.Right + 12 * s, tw = r.Right - 12 * s - tx;
            Draw.Text(g, dark ? "暗屏托管" : "蓝光托管", bold, T.Text, new RectangleF(tx, r.Top + 14 * s, tw, 20 * s), StringAlignment.Near);
            bool rec = Recording == slot, err = !string.IsNullOrEmpty(KeyError) && (rec || (Recording == null && lastSlot == slot));
            string note = err ? KeyError : rec ? "按退格键可清除快捷键" : dark ? "屏幕调暗，适合夜间使用" : "屏幕照常显示，四周有淡蓝光边";
            swaps.Text(g, kit, dark ? "noteD" : "noteG", note, small, err ? T.Danger : T.Sub, new RectangleF(tx, r.Top + 35 * s, tw, 18 * s), StringAlignment.Near);
            float by = r.Bottom - 14 * s - 30 * s;
            Pill(g, dark ? "dark" : "glow", new RectangleF(r.Left + 14 * s, by, 64 * s, 30 * s), "开始", body, true);

            // 键帽：点一下改快捷键
            var it = kit[dark ? "darkKey" : "glowKey"];
            string kt = dark ? DarkKeyText : GlowKeyText;
            if (string.IsNullOrEmpty(kt)) kt = "设置快捷键";
            if (rec) kt = "按下新的快捷键，Esc 取消";
            float kw = Draw.Measure(g, kt, small) + 20 * s;
            var kr = new RectangleF(r.Right - 14 * s - kw, by + 2 * s, kw, 26 * s);
            kit.Place(it, RectangleF.Inflate(kr, 3 * s, 3 * s));
            Color kb = Draw.Mix(Draw.Mix(T.KeyCap, T.CardHover, it.HoverT), T.CardDown, it.DownT);
            Color edge = T.PanelBorder;
            if (rec)
            {
                kb = Draw.Mix(T.KeyCap, T.Accent, 0.16f * recT);
                edge = Draw.Alpha(T.Accent, (float)(0.65 + 0.35 * Math.Sin((DateTime.Now - DateTime.Today).TotalSeconds * Math.PI * 2 / 1.6)));
            }
            Draw.Fill(g, kr, 7 * s, kb);
            Draw.Stroke(g, RectangleF.Inflate(kr, -0.5f, -0.5f), 7 * s, edge, 1);
            Draw.Text(g, kt, small, rec ? T.Accent : Draw.Mix(T.Sub, T.Text, it.HoverT), kr, StringAlignment.Center);
        }

        void Segments(Graphics g, RectangleF row, Font f, bool en, string prefix, string[] names, Flow seg, int sel)
        {
            var T = kit.T;
            float w = names.Length * SegW * s + 6 * s;
            var tr = new RectangleF(row.Right - w, row.Top + (row.Height - 30 * s) / 2, w, 30 * s);
            Draw.Fill(g, tr, 15 * s, kit.Dm(T.Well));
            float th = 24 * s * seg.Thick;
            var pill = new RectangleF(tr.Left + 3 * s + seg.A * s, tr.Top + (tr.Height - th) / 2, (seg.B - seg.A) * s, th);
            Chosen(g, pill, th / 2);
            using (var fb = F(13, true))
                for (int i = 0; i < names.Length; i++)
                {
                    var it = kit[prefix + i];
                    var r = new RectangleF(tr.Left + 3 * s + i * SegW * s, tr.Top, SegW * s, tr.Height);
                    kit.Place(it, r, en);
                    float on = Math.Max(0, 1 - Math.Abs((seg.A + seg.B) / 2 - (i + 0.5f) * SegW) / (SegW * 0.6f));
                    Draw.Text(g, names[i], sel == i ? fb : f, kit.Dm(Draw.Mix(T.Sub, T.Text, Math.Max(on, 0.3f + it.HoverT * 0.6f))), r, StringAlignment.Center);
                }
        }

        static string StateText(WatchedThread t, Theme T, out Color c)
        {
            string r;
            switch (t.State)
            {
                case WatchState.Idle: r = "空闲"; c = T.Sub; break;
                case WatchState.Working: r = "工作中"; c = T.Good; break;
                case WatchState.Waiting: r = (t.Compacting ? "正在压缩上下文 " : "等待响应 ") + t.Seconds + " 秒"; c = T.Good; break;
                case WatchState.Stuck: r = "已停住 " + t.Seconds + " 秒"; c = T.Warn; break;
                case WatchState.Sent: r = "已发送「继续」，等待恢复"; c = T.Warn; break;
                case WatchState.GaveUp: r = "多次尝试后仍未恢复"; c = T.Danger; break;
                default: r = "状态未知"; c = T.Sub; break;
            }
            return t.SentCount > 0 && t.State != WatchState.Sent ? r + "，已发送 " + t.SentCount + " 次" : r;
        }

        void PageContinue(Graphics g, float x0, float x1, float y, float bottom, Font body, Font small)
        {
            var T = kit.T;
            Card(g, new RectangleF(x0, y, x1 - x0, RowH2 * s));
            Toggle(g, "cont", Row(g, x0, x1, y, RowH2, "自动继续", SaverOn ? "「只当屏保」已打开，自动继续暂停" : "只发送「继续」，不会确认权限，也不会改动你的消息", false, body, small), contKnob, !SaverOn);
            y += RowH2 * s + 15 * s;
            Draw.Text(g, "应用到这些对话", small, T.Sub, new RectangleF(x0 + 4 * s, y, 200 * s, 18 * s), StringAlignment.Near);
            Draw.Text(g, "显示最近一天的对话", small, T.Sub, new RectangleF(x1 - 204 * s, y, 200 * s, 18 * s), StringAlignment.Far);
            y += 25 * s;

            int n = Threads == null || SaverOn ? 0 : Threads.Count;
            float rh = RowH * s;
            var box = new RectangleF(x0, y, x1 - x0, n == 0 ? 96 * s : Math.Min(bottom - y, n * rh));
            listBox = box;
            Card(g, box);
            if (n == 0) { Draw.Text(g, SaverOn ? "关闭「只当屏保」后显示对话" : Threads == null ? "正在读取对话" : "最近一天没有对话", body, T.Sub, box, StringAlignment.Center); return; }
            watchMax = Math.Max(0, n * rh - box.Height);
            watchScroll = Math.Min(watchScroll, watchMax);
            var state = g.Save();
            using (var clip = Draw.Round(box, 14 * s)) g.SetClip(clip, CombineMode.Intersect);
            kit.DimK = 0.45f + 0.55f * Draw.Ease(contKnob); // 总开关关着时整组变淡
            for (int i = 0; i < n; i++)
            {
                var t = Threads[i];
                float ry = box.Top + i * rh - watchScroll;
                if (ry + rh <= box.Top || ry >= box.Bottom) continue;
                var r = new RectangleF(x0 + 14 * s, ry, x1 - x0 - 28 * s, rh);
                if (i > 0) using (var pen = new Pen(kit.Dm(T.Divider), 1)) g.DrawLine(pen, r.Left, (int)ry + 0.5f, r.Right, (int)ry + 0.5f);
                float knob;
                if (!watchKnobs.TryGetValue(t.Id, out knob)) watchKnobs[t.Id] = knob = t.Watched ? 1 : 0;
                Toggle(g, "w:" + t.Id, r, knob, ContOn);
                kit["w:" + t.Id].R = RectangleF.Intersect(kit["w:" + t.Id].R, box); // 滚出去的部分不能点
                Color c;
                string st = StateText(t, T, out c);
                float sw = Draw.Measure(g, st, small), sx = r.Right - 52 * s - sw;
                Draw.Text(g, st, small, kit.Dm(c == T.Danger ? T.Danger : T.Sub), new RectangleF(sx, ry, sw + 4 * s, rh), StringAlignment.Near);
                Dot(g, sx - 14 * s, ry + rh / 2, c);
                float tag = t.Persistent ? Draw.Measure(g, "持续模式", small) + 14 * s : 0;
                float room = sx - 28 * s - r.Left - (tag > 0 ? tag + 8 * s : 0), nw = Math.Min(room, Draw.Measure(g, t.Name, body) + 3 * s);
                Draw.Text(g, t.Name, body, kit.Dm(T.Text), new RectangleF(r.Left, ry, nw, rh), StringAlignment.Near);
                if (tag > 0)
                {
                    var tr = new RectangleF(r.Left + nw + 7 * s, ry + (rh - 20 * s) / 2, tag, 20 * s);
                    Draw.Fill(g, tr, 6 * s, kit.Dm(Draw.Alpha(T.Accent, T.Dark ? 0.18f : 0.12f)));
                    Draw.Text(g, "持续模式", small, kit.Dm(T.Dark ? Draw.Mix(T.Accent, Color.White, 0.25f) : T.Accent), tr, StringAlignment.Center);
                }
            }
            kit.DimK = 1;
            g.Restore(state);
            Bar(g, box, watchScroll, watchMax);
        }

        void QuotaClick(char what, string key)
        {
            var a = Quota == null ? null : Quota.Accounts.Find(x => x.Key == key);
            if (a == null) return;
            if (what == 't') { a.Show = !a.Show; Quota.Save(); }
            if (what == 'u' || what == 'd') { if (Quota.Move(key, what == 'u' ? -1 : 1)) Quota.Save(); }
            if (what == 'n' && naming == null && IsHandleCreated && Visible)
            {
                var r = kit["q:n:" + key].R;
                var at = new Rectangle(Left + (int)(r.Left + 10 * s), Top + (int)(r.Top + 2 * s), (int)(170 * s), (int)(r.Height - 4 * s));
                naming = new NameEdit(at, Quota.NameOf(a), s, kit.T, name =>
                {
                    naming = null;
                    if (name != null) { Quota.Rename(a, name); Quota.Save(); }
                    Kick();
                });
                naming.Show(this);
            }
            Kick();
        }

        static string QuotaState(QuotaAccount a, DateTime now)
        {
            var v = QuotaText.View(a, "", now);
            var parts = new List<string>();
            foreach (var l in v.Lines) parts.Add(l.Label + (l.Percent == "" ? "已恢复" : " " + l.Percent));
            if (v.Age != "") parts.Add(v.Age);
            return string.Join("　", parts);
        }

        void PageQuota(Graphics g, float x0, float x1, float y, float bottom, Font body, Font small)
        {
            var T = kit.T;
            if (Cfg == null) return;
            int mode = (int)Cfg.Quota;
            bool on = mode != 0, missing = Quota != null && Quota.State == QuotaStore.Fetch.Missing;
            float h = RowH + 30;
            Card(g, new RectangleF(x0, y, x1 - x0, h * s));
            Segments(g, Row(g, x0, x1, y, RowH, "显示额度", null, false, body, small), small, true, "qseg", QuotaNames, qseg, mode);
            swaps.Text(g, kit, "qnote", on && missing ? "没有找到额度来源。安装 Agent HUD 或 Orca 并登录账号后才能显示" : QuotaNotes[mode], small, on && missing ? T.Danger : T.Sub,
                new RectangleF(x0 + 14 * s, y + 41 * s, x1 - x0 - 28 * s, 22 * s), StringAlignment.Near);
            y += h * s + 15 * s;
            Draw.Text(g, "账号", small, T.Sub, new RectangleF(x0 + 4 * s, y, 200 * s, 18 * s), StringAlignment.Near);
            Draw.Text(g, "点名称可以修改", small, T.Sub, new RectangleF(x1 - 204 * s, y, 200 * s, 18 * s), StringAlignment.Far);
            y += 25 * s;

            int n = Quota == null ? 0 : Quota.Accounts.Count;
            float rh = RowQ * s;
            var box = new RectangleF(x0, y, x1 - x0, n == 0 ? 96 * s : Math.Min(bottom - y - 26 * s, n * rh));
            listBox = box;
            Card(g, box);
            if (n == 0)
            {
                string t = !on ? "打开后会列出已登录的账号" : missing ? "没有账号" : Quota != null && Quota.State == QuotaStore.Fetch.Failed ? "读不到额度，请确认 Agent HUD 或 Orca 已打开" :
                    Quota != null && Quota.State == QuotaStore.Fetch.Ok ? "还没有登录账号" : "正在读取额度";
                Draw.Text(g, t, body, T.Sub, box, StringAlignment.Center);
            }
            else
            {
                quotaMax = Math.Max(0, n * rh - box.Height);
                quotaScroll = Math.Min(quotaScroll, quotaMax);
                var now = DateTime.Now;
                var state = g.Save();
                using (var clip = Draw.Round(box, 14 * s)) g.SetClip(clip, CombineMode.Intersect);
                for (int i = 1; i < n; i++)
                {
                    float ly = (int)(box.Top + i * rh - quotaScroll) + 0.5f;
                    using (var pen = new Pen(T.Divider, 1)) g.DrawLine(pen, x0 + 14 * s, ly, x1 - 14 * s, ly);
                }
                for (int i = 0; i < n; i++)
                {
                    var a = Quota.Accounts[i];
                    float at, knob;
                    if (!quotaY.TryGetValue(a.Key, out at)) quotaY[a.Key] = at = i * RowQ;
                    if (!quotaKnobs.TryGetValue(a.Key, out knob)) quotaKnobs[a.Key] = knob = a.Show ? 1 : 0;
                    float ry = box.Top + at * s - quotaScroll;
                    if (ry + rh <= box.Top || ry >= box.Bottom) continue;
                    var r = new RectangleF(x0 + 14 * s, ry, x1 - x0 - 28 * s, rh);
                    kit.DimK = (on ? 1 : 0.6f) * (0.55f + 0.45f * Draw.Ease(knob));
                    // 名称：点一下改
                    string name = Quota.NameOf(a);
                    float nw = Math.Min(230 * s, Draw.Measure(g, name, body) + 3 * s);
                    var ni = kit["q:n:" + a.Key];
                    var nr = new RectangleF(r.Left - 8 * s, r.Top + 5 * s, nw + 38 * s, 24 * s);
                    kit.Place(ni, nr);
                    if (ni.HoverT > 0) Draw.Fill(g, nr, 7 * s, Draw.Alpha(Draw.Mix(T.CardHover, T.CardDown, ni.DownT), ni.HoverT));
                    Draw.Text(g, name, body, kit.Dm(T.Text), new RectangleF(r.Left, nr.Top, nw, nr.Height), StringAlignment.Near);
                    Icons.Paint(g, "pen", new RectangleF(r.Left + nw + 8 * s, nr.Top + 6 * s, 12 * s, 12 * s), kit.Dm(Draw.Mix(T.Sub, T.Text, ni.HoverT)), 1.2f);
                    Draw.Text(g, QuotaState(a, now), small, kit.Dm(T.Sub), new RectangleF(r.Left, r.Top + 29 * s, r.Width - 130 * s, 18 * s), StringAlignment.Near);
                    // 先后顺序
                    kit.DimK = on ? 1 : 0.6f;
                    for (int d = 0; d < 2; d++)
                    {
                        bool can = d == 0 ? i > 0 : i < n - 1;
                        var bi = kit[(d == 0 ? "q:u:" : "q:d:") + a.Key];
                        var br = new RectangleF(r.Right - (118 - d * 32) * s, r.Top + (rh - 28 * s) / 2, 28 * s, 28 * s);
                        kit.Place(bi, br, can);
                        float hv = can ? Math.Max(bi.HoverT, bi.DownT) : 0;
                        if (hv > 0) Draw.Fill(g, br, 14 * s, Draw.Alpha(Draw.Mix(T.CardHover, T.CardDown, bi.DownT), hv));
                        Icons.Paint(g, d == 0 ? "up" : "down", RectangleF.Inflate(br, -8 * s, -8 * s), kit.Dm(Draw.Alpha(Draw.Mix(T.Sub, T.Text, hv), can ? 1 : 0.35f)), 1.4f);
                    }
                    Toggle(g, "q:t:" + a.Key, r, knob);
                    foreach (var k in new[] { "q:n:", "q:u:", "q:d:", "q:t:" }) kit[k + a.Key].R = RectangleF.Intersect(kit[k + a.Key].R, box);
                }
                kit.DimK = 1;
                g.Restore(state);
                Bar(g, box, quotaScroll, quotaMax);
            }
            Draw.Text(g, "托管时每分钟读取一次，不会切换账号，也不保存邮箱", small, T.Sub, new RectangleF(x0 + 4 * s, box.Bottom + 9 * s, x1 - x0 - 8 * s, 18 * s), StringAlignment.Near);
        }

        void PageClose(Graphics g, float x0, float x1, float y, float bottom, Font body, Font small)
        {
            var T = kit.T;
            if (Cfg == null) return;
            bool on = Cfg.AutoClose;
            Card(g, new RectangleF(x0, y, x1 - x0, RowH2 * s));
            Toggle(g, "close:on", Row(g, x0, x1, y, RowH2, "托管后自动关闭", "托管满 10 分钟后，关闭下面闲着的程序，正在忙的不关", false, body, small), closeKnob);
            y += RowH2 * s + 13 * s;
            int n = CloseApps.Count;
            Draw.Text(g, "程序", small, T.Sub, new RectangleF(x0 + 4 * s, y, 200 * s, 28 * s), StringAlignment.Near);
            Pill(g, "close:add", new RectangleF(x1 - 92 * s, y, 92 * s, 28 * s), "添加程序", small, true, true, true);
            y += 37 * s;
            float rh = RowQ * s, foot = 27 * s;
            var box = new RectangleF(x0, y, x1 - x0, n == 0 ? 96 * s : Math.Min(bottom - y - foot, n * rh));
            listBox = box;
            Card(g, box);
            if (n == 0) Draw.Text(g, "还没有添加程序", body, T.Sub, box, StringAlignment.Center);
            else
            {
                closeMax = Math.Max(0, n * rh - box.Height);
                closeScroll = Math.Min(closeScroll, closeMax);
                var state = g.Save();
                using (var clip = Draw.Round(box, 14 * s)) g.SetClip(clip, CombineMode.Intersect);
                for (int i = 0; i < n; i++)
                {
                    var a = CloseApps[i];
                    float ry = box.Top + i * rh - closeScroll;
                    if (ry + rh <= box.Top || ry >= box.Bottom) continue;
                    var r = new RectangleF(x0 + 14 * s, ry, x1 - x0 - 28 * s, rh);
                    if (i > 0) using (var pen = new Pen(T.Divider, 1)) g.DrawLine(pen, r.Left, (int)ry + 0.5f, r.Right, (int)ry + 0.5f);
                    kit.DimK = 0.6f + 0.4f * Draw.Ease(closeKnob);
                    if (a.Icon != null) g.DrawImage(a.Icon, new RectangleF(r.Left, r.Top + 14 * s, 26 * s, 26 * s));
                    float tx = r.Left + 38 * s, right = r.Right - 40 * s;
                    float nw = Math.Min(260 * s, Draw.Measure(g, a.Name, body) + 3 * s);
                    Draw.Text(g, a.Name, body, kit.Dm(T.Text), new RectangleF(tx, r.Top + 7 * s, nw, 20 * s), StringAlignment.Near);
                    if (a.HasCheck)
                    {
                        float tw = Draw.Measure(g, a.Note, small) + 14 * s;
                        var tr = new RectangleF(tx + nw + 7 * s, r.Top + 7 * s, tw, 20 * s);
                        Draw.Fill(g, tr, 6 * s, kit.Dm(Draw.Alpha(T.Accent, T.Dark ? 0.18f : 0.12f)));
                        Draw.Text(g, a.Note, small, kit.Dm(T.Dark ? Draw.Mix(T.Accent, Color.White, 0.25f) : T.Accent), tr, StringAlignment.Center);
                    }
                    string st = a.Running ? "占用 " + CloseText.Size(a.Bytes) : "没有运行";
                    float sw = Draw.Measure(g, st, small) + 3 * s;
                    Dot(g, right - sw - 14 * s, r.Top + 17 * s, a.Running ? T.Good : T.Sub);
                    Draw.Text(g, st, small, kit.Dm(T.Sub), new RectangleF(right - sw, r.Top + 7 * s, sw, 20 * s), StringAlignment.Far);
                    Draw.Text(g, a.Last != "" ? a.Last : a.Path, small, kit.Dm(T.Sub), new RectangleF(tx, r.Top + 28 * s, right - tx, 18 * s), StringAlignment.Near);
                    var bi = kit["c:" + a.Path];
                    var br = new RectangleF(r.Right - 24 * s, r.Top + (rh - 28 * s) / 2, 28 * s, 28 * s);
                    kit.Place(bi, RectangleF.Intersect(br, box));
                    float hv = Math.Max(bi.HoverT, bi.DownT);
                    if (hv > 0) Draw.Fill(g, br, 14 * s, Draw.Alpha(Draw.Mix(T.CardHover, T.CardDown, bi.DownT), hv));
                    Icons.Paint(g, "close", RectangleF.Inflate(br, -9 * s, -9 * s), kit.Dm(Draw.Mix(T.Sub, T.Text, hv)), 1.3f);
                }
                kit.DimK = 1;
                g.Restore(state);
                Bar(g, box, closeScroll, closeMax);
            }
            Draw.Text(g, "先正常关闭窗口；如果弹出保存提示，就留着不关", small, T.Sub, new RectangleF(x0 + 4 * s, box.Bottom + 9 * s, x1 - x0 - 8 * s, 18 * s), StringAlignment.Near);
        }

        void PageLog(Graphics g, float x0, float x1, float y, float bottom, Font body, Font bold, Font small)
        {
            var T = kit.T;
            bool any = logLines.Count > 0, today = any && logLines[0].StartsWith(DateTime.Today.ToString("yyyy-MM-dd"));
            float w1 = Draw.Measure(g, "查看今天的记录", body) + 32 * s, w2 = Draw.Measure(g, "打开文件夹", body) + 32 * s;
            kit.DimK = today ? 1 : 0.55f;
            Pill(g, "logOpen", new RectangleF(x0, y, w1, 30 * s), "查看今天的记录", body, false, today, true);
            kit.DimK = any ? 1 : 0.55f;
            Pill(g, "logDir", new RectangleF(x0 + w1 + 8 * s, y, w2, 30 * s), "打开文件夹", body, false, any, true);
            kit.DimK = 1;
            y += 42 * s;
            var box = new RectangleF(x0, y, x1 - x0, bottom - y);
            if (!any)
            {
                float my = box.Top + box.Height * 0.4f;
                Draw.Text(g, "暂无记录", bold, T.Text, new RectangleF(x0, my, x1 - x0, 22 * s), StringAlignment.Center);
                Draw.Text(g, "开始托管后会显示在这里", small, T.Sub, new RectangleF(x0, my + 25 * s, x1 - x0, 18 * s), StringAlignment.Center);
                return;
            }
            listBox = box;
            Card(g, box);
            float lh = 24 * s, pad = 10 * s, total = 0;
            string day = null;
            foreach (var l in logLines) { string d = DayOf(l); if (d != day) { total += lh + 4 * s; day = d; } total += lh; }
            logMax = Math.Max(0, total + pad * 2 - box.Height);
            logScroll = Math.Min(logScroll, logMax);
            var state = g.Save();
            using (var clip = Draw.Round(box, 14 * s)) g.SetClip(clip, CombineMode.Intersect);
            float ly = box.Top + pad - logScroll;
            day = null;
            foreach (var l in logLines)
            {
                string d = DayOf(l);
                if (d != day)
                {
                    day = d;
                    if (ly + lh > box.Top && ly < box.Bottom)
                        Draw.Text(g, DayName(d), small, T.Sub, new RectangleF(box.Left + 14 * s, ly + 3 * s, 200 * s, lh), StringAlignment.Near);
                    ly += lh + 4 * s;
                }
                if (ly + lh > box.Top && ly < box.Bottom)
                {
                    string text = l.Length > 21 ? l.Substring(21) : l;
                    Draw.Text(g, l.Length >= 19 ? l.Substring(11, 5) : "", small, T.Sub, new RectangleF(box.Left + 14 * s, ly, 50 * s, lh), StringAlignment.Near);
                    Draw.Text(g, text, small, text.Contains("失败") || text.Contains("出错") ? T.Danger : T.Text, new RectangleF(box.Left + 62 * s, ly, box.Width - 80 * s, lh), StringAlignment.Near);
                }
                ly += lh;
            }
            g.Restore(state);
            Bar(g, box, logScroll, logMax);
        }

        static string DayOf(string line) { return line.Length >= 10 ? line.Substring(0, 10) : ""; }
        static string DayName(string day)
        {
            DateTime d;
            if (!DateTime.TryParse(day, out d)) return day;
            return d.Date == DateTime.Today ? "今天" : d.Date == DateTime.Today.AddDays(-1) ? "昨天" : d.Month + "月" + d.Day + "日";
        }

        void PageSettings(Graphics g, float x0, float x1, float y, Font body, Font small)
        {
            var T = kit.T;
            float pk = Draw.Ease(pinKnob), more = (RowH2 + RowH) * s;
            float zk = Draw.Ease(sleepKnob), zz = RowH * 2 * s;
            var card = new RectangleF(x0, y, x1 - x0, RowH2 * 3 * s + more * pk + zz * zk);
            Card(g, card);
            string start = IdleAuto && Cfg != null ? "启动后留在托盘，空闲 " + Cfg.IdleMinutes + " 分钟会自动托管" : "启动后留在托盘，不会自动开始托管";
            Toggle(g, "auto", Row(g, x0, x1, y, RowH2, "开机时启动", start, false, body, small), autoKnob);
            y += RowH2 * s;
            Toggle(g, "pin", Row(g, x0, x1, y, RowH2, "解锁密码", "使用 4～6 位数字解锁，防止误触。无法阻止 Ctrl+Alt+Del", true, body, small), pinKnob);
            y += RowH2 * s;
            if (pk > 0)
            {
                var st = g.Save();
                g.SetClip(new RectangleF(x0, y, x1 - x0, more * pk), CombineMode.Intersect);
                kit.DimK = pk;
                Select(g, "grace", Row(g, x0, x1, y, RowH2, "免密时间", "刚开始托管时，不用密码即可解锁", true, body, small), GraceText(Cfg != null ? Cfg.PinGrace : 10), body, PinOn);
                var cr = Row(g, x0, x1, y + RowH2 * s, RowH, "修改密码", null, true, body, small);
                Pill(g, "pinChange", new RectangleF(cr.Right - 62 * s, cr.Top + 8 * s, 62 * s, 30 * s), "修改", body, false, PinOn);
                kit.DimK = 1;
                g.Restore(st);
            }
            y += more * pk;
            Toggle(g, "sleep", Row(g, x0, x1, y, RowH2, "识别睡眠", "这段时间暗屏全黑，不显示额度；托管满 10 分钟算睡着", true, body, small), sleepKnob);
            y += RowH2 * s;
            if (zk > 0 && Cfg != null)
            {
                var st = g.Save();
                g.SetClip(new RectangleF(x0, y, x1 - x0, zz * zk), CombineMode.Intersect);
                kit.DimK = zk;
                Select(g, "sleepA", Row(g, x0, x1, y, RowH, "开始时间", null, true, body, small), AutoStyle.Hm(Cfg.SleepFrom), body, Cfg.Sleep);
                Select(g, "sleepB", Row(g, x0, x1, y + RowH * s, RowH, "结束时间", null, true, body, small), AutoStyle.Hm(Cfg.SleepTo), body, Cfg.Sleep);
                kit.DimK = 1;
                g.Restore(st);
            }
            y = card.Bottom + 15 * s;
            Draw.Text(g, "关于", small, T.Sub, new RectangleF(x0 + 4 * s, y, 200 * s, 18 * s), StringAlignment.Near);
            y += 25 * s;
            Card(g, new RectangleF(x0, y, x1 - x0, (RowH + RowH2) * s));
            var vr = Row(g, x0, x1, y, RowH, "版本 " + Version, null, false, body, small);
            float lw = Draw.Measure(g, "项目主页", body);
            var li = kit["repo"];
            var lr = new RectangleF(vr.Right - lw - 2 * s, vr.Top + 8 * s, lw + 4 * s, 30 * s);
            kit.Place(li, lr);
            Color lc = Draw.Mix(T.Dark ? Draw.Mix(T.Accent, Color.White, 0.15f) : T.Accent, T.Text, li.DownT * 0.5f);
            Draw.Text(g, "项目主页", body, lc, lr, StringAlignment.Center);
            if (li.HoverT > 0) Draw.Fill(g, new RectangleF(lr.Left + 2 * s, lr.Bottom - 6 * s, lw * li.HoverT, 1 * s), 0, lc); // 指着时下划线从左画出来
            var er = Row(g, x0, x1, y + RowH * s, RowH2, "退出程序", "退出后，快捷键和自动托管将停止", true, body, small);
            Pill(g, "exit", new RectangleF(er.Right - 62 * s, er.Top + 10 * s, 62 * s, 30 * s), "退出", body, false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                anim.Dispose();
                if (back != null) back.Dispose();
                if (bg != null) bg.Dispose();
                DropFade();
            }
            base.Dispose(disposing);
        }
    }
}
