using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 双击托盘图标打开的主窗口：普通窗口，左边一列分类，右边是设置。点关闭只是收起，程序还在托盘里。
    class MainWindow : Form
    {
        public const string Version = "1.2.0";

        public event Action<LockStyle> StartLock;
        public event Action<string> SettingsChanged;   // 改了自动托管的设置；参数是写进日志的一句话
        public event Action<bool> IdleAutoChanged;
        public event Action<bool> AutoStartChanged;
        public event Action<LockStyle> RecordKey;      // 点了键帽：开始录制这个形态的快捷键
        public event Action CancelRecord;              // 录制中点了别处、再点一次键帽或窗口失去焦点
        public event Action ExitApp;
        public event Action<bool> AutoContinueChanged;   // 「卡住自动继续」总开关
        public event Action<string, bool> WatchChanged;  // 对话编号、盯不盯

        public Settings Cfg;
        public PinGate Pin;
        readonly PinSheet sheet = new PinSheet();
        float pinKnob;
        Keys heldKey;
        public List<WatchedThread> Threads;
        public bool IdleAuto, AutoStart;
        public string GlowKeyText = "Ctrl+Alt+L", DarkKeyText = "Ctrl+Alt+K";
        public LockStyle? Recording;
        public string KeyError = "";
        public string Summary = "";
        public string Warning = "";

        static readonly string[] Pages = { "托管", "自动托管", "自动继续", "快捷键", "记录", "通用" };
        static readonly string[] SegNames = { "按时间", "日出日落", "总是暗屏", "总是蓝光" };
        static readonly string[][] Steppers = { new[] { "idleMinus", "idlePlus" }, new[] { "aMinus", "aPlus" }, new[] { "bMinus", "bPlus" }, new[] { "gMinus", "gPlus" } };
        const int LW = 780, LH = 540, Side = 188;

        readonly Kit kit = new Kit();
        readonly Timer anim = new Timer { Interval = 15 };
        float s = 1;
        int page;
        float navPos, pageT = 1;      // 侧栏选中块位置；切页进场 0..1
        float idleKnob, autoKnob, segPos, recT;
        DateTime last = DateTime.Now;
        Point? savedPos;
        // 记录页
        List<string> logLines = new List<string>();
        float logScroll, logMax;
        // 自动继续页
        float contKnob, watchScroll, watchMax;
        RectangleF watchBox;
        readonly Dictionary<string, float> watchKnobs = new Dictionary<string, float>();

        public MainWindow()
        {
            Text = "托管";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = true;
            KeyPreview = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            kit.Click += Fire;
            ImeMode = ImeMode.Disable; // 这个窗口只收数字，免得输入法把它们截走
            sheet.Finished += text => Changed(text);
            KeyDown += (o, e) =>
            {
                if (!sheet.Open) return;
                e.Handled = e.SuppressKeyPress = true;
                if (e.KeyCode == heldKey && e.KeyCode != Keys.Back) return; // 按住不放只算一次
                heldKey = e.KeyCode;
                if (e.Modifiers == Keys.None) sheet.Key(e.KeyCode);
                Kick();
            };
            KeyUp += (o, e) => { if (e.KeyCode == heldKey) heldKey = Keys.None; };
            anim.Tick += (o, e) => Step();
            MouseMove += (o, e) => { kit.Mouse(e.Location, false, false, "glowKey", "darkKey"); Kick(); };
            MouseLeave += (o, e) => { kit.Leave(); Kick(); };
            MouseDown += (o, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                if (Recording != null && !kit["glowKey"].R.Contains(e.Location) && !kit["darkKey"].R.Contains(e.Location)) StopRecording();
                kit.Mouse(e.Location, true, false, "glowKey", "darkKey"); Kick();
            };
            MouseUp += (o, e) => { if (e.Button == MouseButtons.Left) { kit.Mouse(e.Location, false, true, "glowKey", "darkKey"); Kick(); } };
            MouseWheel += (o, e) => Wheel(e.Location, e.Delta);
            Deactivate += (o, e) => StopRecording();
            VisibleChanged += (o, e) => { if (!Visible) { sheet.CloseNow(); heldKey = Keys.None; } if (!Visible && WindowState == FormWindowState.Normal) savedPos = Location; }; // 不管怎么收起，下次都开在原位置
            FormClosing += (o, e) =>
            {
                if (e.CloseReason != CloseReason.UserClosing) return;
                e.Cancel = true; // 关掉只是收起，程序还在托盘里
                savedPos = Location;
                StopRecording();
                Hide();
            };
        }

        // 打开（或拉到前面），page 为空就停在上次那一页
        public void Open(string toPage = null)
        {
            kit.T = Theme.Current();
            if (appIcon == null) { appIcon = MakeIcon(); Icon = appIcon; }
            BackColor = Color.FromArgb(255, kit.T.Panel); // 普通窗口的背景色不能带透明度，会直接抛异常
            if (toPage != null) { int i = Array.IndexOf(Pages, toPage); if (i >= 0) GoPage(i, false); }
            idleKnob = IdleAuto ? 1 : 0; autoKnob = AutoStart ? 1 : 0; contKnob = ContOn ? 1 : 0; pinKnob = PinOn ? 1 : 0; watchKnobs.Clear();
            segPos = Cfg != null ? (int)Cfg.Mode : 0;
            if (!Visible)
            {
                var scr = Screen.FromPoint(savedPos ?? Cursor.Position);
                s = LayeredWindow.ScaleAt(new Point(scr.Bounds.Left + 10, scr.Bounds.Top + 10));
                ClientSize = new Size((int)(LW * s), (int)(LH * s));
                var wa = scr.WorkingArea;
                Location = savedPos ?? new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + (wa.Height - Height) / 2);
                Show();
                DarkTitle();
            }
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            if (page == 4) LoadLog();
            Kick();
        }

        // 录制状态变了（开始、收到键、结束），由托盘程序调用
        public void RecordingChanged() { Kick(); }

        // 盯着的对话状态变了，托盘调用；这一页没开着就不用重画
        public void ThreadsChanged() { if (Visible && page == 2) Kick(); }

        bool PinOn { get { return Pin != null && Pin.Enabled; } }
        bool ContOn { get { return Cfg != null && Cfg.AutoContinue; } }

        Icon appIcon;
        // 标题栏和任务栏用的图标：和侧栏左上角一样的小屏幕（蓝边）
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

        void DarkTitle()
        {
            try { int v = kit.T.Dark ? 1 : 0; Native.DwmSetWindowAttribute(Handle, 20, ref v, 4); } catch { }
        }

        void Kick() { last = DateTime.Now; if (!anim.Enabled) anim.Start(); Invalidate(); }

        void StopRecording()
        {
            if (Recording == null) return;
            var h = CancelRecord; if (h != null) h();
        }

        void GoPage(int i, bool animate)
        {
            if (i == page) return;
            StopRecording();
            page = i;
            pageT = animate ? 0 : 1;
            if (!animate) navPos = i;
            if (i == 4) { logScroll = 0; LoadLog(); }
            Kick();
        }

        void Changed(string log) { var h = SettingsChanged; if (h != null) h(log); Kick(); }

        void Fire(string key)
        {
            if (sheet.Click(key)) { Kick(); return; }
            if (key.StartsWith("nav")) { GoPage(key[3] - '0', true); return; }
            if (AutoFire(key)) return;
            if (key.StartsWith("w:"))
            {
                var t = Threads == null ? null : Threads.Find(x => x.Id == key.Substring(2));
                if (t != null) { t.Watched = !t.Watched; var h = WatchChanged; if (h != null) h(t.Id, t.Watched); }
                Kick();
                return;
            }
            switch (key)
            {
                case "glow": { var h = StartLock; if (h != null) h(LockStyle.Glow); } break;
                case "dark": { var h = StartLock; if (h != null) h(LockStyle.Dark); } break;
                case "glowKey":
                case "darkKey":
                    {
                        var slot = key == "glowKey" ? LockStyle.Glow : LockStyle.Dark;
                        if (Recording == slot) { StopRecording(); break; }
                        StopRecording();
                        KeyError = "";
                        var h = RecordKey; if (h != null) h(slot);
                    }
                    break;
                case "idle": IdleAuto = !IdleAuto; { var h = IdleAutoChanged; if (h != null) h(IdleAuto); } break;
                case "auto": AutoStart = !AutoStart; { var h = AutoStartChanged; if (h != null) h(AutoStart); } break;
                case "cont": { var h = AutoContinueChanged; if (h != null) h(!ContOn); } break;
                case "pin": if (Pin != null) sheet.Start(Pin, Pin.Enabled ? PinSheet.Goal.Off : PinSheet.Goal.Set); break;
                case "pinChange": if (Pin != null) sheet.Start(Pin, PinSheet.Goal.Change); break;
                case "gMinus":
                case "gPlus":
                    if (PinOn)
                    {
                        int i = Math.Max(0, Array.IndexOf(Settings.GraceChoices, Cfg.PinGrace));
                        int j = Math.Max(0, Math.Min(Settings.GraceChoices.Length - 1, i + (key == "gPlus" ? 1 : -1)));
                        if (i != j) { Cfg.PinGrace = Settings.GraceChoices[j]; Changed("设置：刚进托管 " + Cfg.PinGrace + " 秒内不用密码"); }
                    }
                    break;
                case "toKeys": GoPage(3, true); break;
                case "toAuto": GoPage(1, true); break;
                case "logOpen": Try(() => { var f = Log.TodayFile; if (File.Exists(f)) Process.Start("notepad.exe", "\"" + f + "\""); }); break;
                case "logDir": Try(() => { if (Log.Dir != null) Process.Start("explorer.exe", "\"" + Log.Dir + "\""); }); break;
                case "repo": Try(() => Process.Start("https://github.com/zsl040720/codex-away-steer")); break;
                case "exit": { var h = ExitApp; if (h != null) h(); } break;
            }
            Kick();
        }

        static void Try(Action a) { try { a(); } catch { } }

        // 自动托管页的控件；空闲自动托管关着时不响应
        bool AutoFire(string key)
        {
            bool isAuto = key.StartsWith("seg") || key.StartsWith("idleM") || key.StartsWith("idleP") ||
                key == "aMinus" || key == "aPlus" || key == "bMinus" || key == "bPlus";
            if (!isAuto) return false;
            if (Cfg == null || !IdleAuto) return true;
            var c = Cfg;
            int step = key.EndsWith("Plus") ? 1 : -1;
            switch (key)
            {
                case "idleMinus":
                case "idlePlus":
                    {
                        int i = Math.Max(0, Array.IndexOf(Settings.IdleChoices, c.IdleMinutes));
                        int j = Math.Max(0, Math.Min(Settings.IdleChoices.Length - 1, i + step));
                        if (i != j) { c.IdleMinutes = Settings.IdleChoices[j]; Changed("设置：空闲 " + c.IdleMinutes + " 分钟后自动托管"); }
                    }
                    return true;
                case "aMinus":
                case "aPlus":
                    if (c.Mode == AutoMode.Schedule) { c.DarkFrom = (c.DarkFrom + step * 30 + 1440) % 1440; Changed("设置：暗屏从 " + AutoStyle.Hm(c.DarkFrom) + " 开始"); }
                    else if (c.Mode == AutoMode.Sun)
                    {
                        int n = Sun.Cities.Length, i = (Sun.IndexOf(c.City) + step + n) % n;
                        c.City = Sun.Cities[i].Name; Changed("设置：城市改为 " + c.City);
                    }
                    return true;
                case "bMinus":
                case "bPlus":
                    if (c.Mode == AutoMode.Schedule) { c.DarkTo = (c.DarkTo + step * 30 + 1440) % 1440; Changed("设置：暗屏到 " + AutoStyle.Hm(c.DarkTo) + " 结束"); }
                    else if (c.Mode == AutoMode.Sun)
                    {
                        int d = Math.Max(0, Math.Min(180, c.SunDelay + step * 30));
                        if (d != c.SunDelay) { c.SunDelay = d; Changed("设置：日落后" + AutoStyle.DelayText(d) + "开始暗屏"); }
                    }
                    return true;
            }
            int m = key[3] - '0';
            if ((int)c.Mode != m) { c.Mode = (AutoMode)m; Changed("设置：自动托管用「" + SegNames[m] + "」"); }
            return true;
        }

        // 滚轮：在步进框上调值；在记录页滚动列表
        void Wheel(Point p, int delta)
        {
            foreach (var pair in Steppers)
            {
                var r = RectangleF.Union(kit[pair[0]].R, kit[pair[1]].R);
                if (r.Width > 0 && r.Contains(p)) { Fire(delta > 0 ? pair[1] : pair[0]); return; }
            }
            if (page == 2 && watchBox.Contains(p))
            {
                watchScroll = Math.Max(0, Math.Min(watchMax, watchScroll - delta / 120f * WatchRowH * s));
                Kick();
            }
            if (page == 4)
            {
                logScroll = Math.Max(0, Math.Min(logMax, logScroll - delta / 120f * 3 * 22 * s));
                Kick();
            }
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

        internal PinSheet Sheet { get { return sheet; } }
        internal void PreviewLog(List<string> lines) { logLines = lines; }

        void Step()
        {
            var now = DateTime.Now;
            float dt = (float)Math.Min(0.05, (now - last).TotalSeconds);
            last = now;
            bool moving = kit.Step(dt);
            Action<float, float, float, Action<float>> to = (v, t, sec, set) => { float nv = Kit.Toward(v, t, dt / sec); if (nv != v) { moving = true; set(nv); } };
            to(navPos, page, 0.05f, v => navPos = v);
            to(pageT, 1, 0.2f, v => pageT = v);
            to(idleKnob, IdleAuto ? 1 : 0, 0.16f, v => idleKnob = v);
            to(autoKnob, AutoStart ? 1 : 0, 0.16f, v => autoKnob = v);
            to(contKnob, ContOn ? 1 : 0, 0.16f, v => contKnob = v);
            to(pinKnob, PinOn ? 1 : 0, 0.16f, v => pinKnob = v);
            moving |= sheet.Step(dt);
            if (Threads != null)
                foreach (var t in Threads)
                {
                    float k;
                    if (watchKnobs.TryGetValue(t.Id, out k)) to(k, t.Watched ? 1 : 0, 0.16f, v => watchKnobs[t.Id] = v);
                }
            if (Cfg != null) to(segPos, (int)Cfg.Mode, 0.06f, v => segPos = v);
            to(recT, Recording != null ? 1 : 0, 0.15f, v => recT = v);
            if (Recording != null) moving = true; // 录制中键帽边框在呼吸
            Invalidate();
            if (!moving) anim.Stop();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (kit.T == null) kit.T = Theme.Current();
            PaintAll(e.Graphics, ClientSize.Width, ClientSize.Height);
        }

        // 预览：不显示窗口，按指定主题、缩放、页面和悬停状态画一张。
        internal Bitmap Preview(bool dark, float scale, int toPage, string hoverKey, bool down)
        {
            kit.T = dark ? Theme.Current(true) : Theme.Light();
            s = scale; page = toPage; navPos = toPage; pageT = 1;
            idleKnob = IdleAuto ? 1 : 0; autoKnob = AutoStart ? 1 : 0; contKnob = ContOn ? 1 : 0; pinKnob = PinOn ? 1 : 0; watchKnobs.Clear(); recT = Recording != null ? 1 : 0;
            segPos = Cfg != null ? (int)Cfg.Mode : 0;
            int w = (int)(LW * s), h = (int)(LH * s);
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp)) PaintAll(g, w, h);
            foreach (var it in kit.Items.Values) { it.HoverT = it.Key == hoverKey ? 1 : 0; it.DownT = it.Key == hoverKey && down ? 1 : 0; }
            using (var g = Graphics.FromImage(bmp)) PaintAll(g, w, h);
            return bmp;
        }

        Font F(float px, bool bold = false, string face = "Microsoft YaHei UI") { return new Font(face, px * s, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel); }

        void PaintAll(Graphics g, int w, int h)
        {
            var T = kit.T;
            kit.S = s; kit.Rise = 0; kit.DimK = 1;
            kit.BeginFrame();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.FromArgb(255, T.Panel));

            // 侧栏
            float sw = Side * s;
            var side = new RectangleF(0, 0, sw, h);
            using (var b = new SolidBrush(T.Dark ? Color.FromArgb(255, 25, 27, 32) : T.Card)) g.FillRectangle(b, side);
            using (var pen = new Pen(T.Divider, 1)) g.DrawLine(pen, sw - 0.5f, 0, sw - 0.5f, h);
            using (var title = F(18, true))
            using (var small = F(11.5f))
            using (var nav = F(13.5f))
            {
                float x = 20 * s, y = 22 * s;
                var ic = new RectangleF(x, y + 2 * s, 30 * s, 24 * s);
                kit.ModeIcon(g, ic, false);
                Draw.Text(g, "托管", title, T.Text, new RectangleF(ic.Right + 10 * s, y, 120 * s, 28 * s), StringAlignment.Near);
                Draw.Text(g, "Codex 排队消息自动送出", small, T.Faint, new RectangleF(x, y + 32 * s, sw - x * 2, 18 * s), StringAlignment.Near);
                y += 72 * s;
                float ih = 38 * s, gap = 4 * s;
                // 选中块：跟着切页滑过去
                var sel = new RectangleF(12 * s, y + navPos * (ih + gap), sw - 24 * s, ih);
                if (!T.Dark) Draw.Shadow(g, sel, 8 * s, 4 * s, 0.10f, 1 * s);
                Draw.Fill(g, sel, 8 * s, T.Dark ? Color.FromArgb(255, 44, 49, 58) : Color.White);
                for (int i = 0; i < Pages.Length; i++)
                {
                    var it = kit["nav" + i];
                    var r = new RectangleF(12 * s, y + i * (ih + gap), sw - 24 * s, ih);
                    kit.Place(it, r);
                    float on = Math.Max(0, 1 - Math.Abs(navPos - i));
                    if (on < 0.5f && it.HoverT > 0) Draw.Fill(g, r, 8 * s, Draw.Alpha(T.Dark ? Color.FromArgb(255, 34, 37, 44) : T.CardHover, it.HoverT * 0.8f));
                    // 选中那一项左边一小条强调色
                    if (on > 0) Draw.Fill(g, new RectangleF(r.Left + 6 * s, r.Top + 11 * s, 3 * s, ih - 22 * s), 1.5f * s, Draw.Alpha(T.Accent, on));
                    Draw.Text(g, Pages[i], nav, Draw.Mix(Draw.Mix(T.Sub, T.Text, it.HoverT * 0.7f), T.Text, on), new RectangleF(r.Left + 18 * s, r.Top, r.Width - 24 * s, r.Height), StringAlignment.Near);
                }
                Draw.Text(g, "版本 " + Version, small, T.Faint, new RectangleF(x, h - 34 * s, sw - x * 2, 18 * s), StringAlignment.Near);
            }

            // 内容：切页时新页从下面 10 像素淡入上来
            var content = new RectangleF(sw, 0, w - sw, h);
            float pe = Draw.Ease(pageT);
            if (pe >= 1) PaintPage(g, content);
            else
            {
                using (var layer = new Bitmap((int)Math.Ceiling(content.Width), h, PixelFormat.Format32bppPArgb))
                {
                    using (var lg = Graphics.FromImage(layer))
                    {
                        lg.SmoothingMode = SmoothingMode.AntiAlias;
                        lg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        lg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        lg.TranslateTransform(-sw, 0);
                        kit.Rise = (1 - pe) * 10 * s;
                        lg.TranslateTransform(0, kit.Rise);
                        PaintPage(lg, content);
                        kit.Rise = 0;
                    }
                    using (var ia = new ImageAttributes())
                    {
                        ia.SetColorMatrix(new ColorMatrix { Matrix33 = pe });
                        g.DrawImage(layer, new Rectangle((int)sw, 0, layer.Width, h), 0, 0, layer.Width, h, GraphicsUnit.Pixel, ia);
                    }
                }
            }
            sheet.Paint(g, kit, w, h);
        }

        void PaintPage(Graphics g, RectangleF c)
        {
            var T = kit.T;
            float x0 = c.Left + 32 * s, x1 = c.Right - 32 * s, y = c.Top + 26 * s;
            using (var h1 = F(20, true))
            using (var sub = F(12.5f))
            using (var body = F(13))
            using (var bold = F(14, true))
            using (var small = F(11.5f))
            using (var key = F(11.5f, false, "Segoe UI"))
            using (var mono = F(11.5f, false, "Consolas"))
            {
                string[] subs = {
                    "托管时键盘鼠标都会被拦下，Codex 里排队的消息会自动送出",
                    "离开电脑一会儿，自动进入托管；按时间或天黑天亮选用哪种",
                    "服务器负载高时 Codex 会自己干等好几分钟，替你插一句「继续」让它接着干",
                    "点右边的按键，再按想要的键，就能改",
                    "只记时间、对话名和结果，不记消息内容，保留 7 天",
                    "开机启动、解锁密码和版本信息" };
                Draw.Text(g, Pages[page], h1, T.Text, new RectangleF(x0, y, x1 - x0, 30 * s), StringAlignment.Near);
                y += 32 * s;
                if (subs[page].Length > 0) Draw.Text(g, subs[page], sub, T.Sub, new RectangleF(x0, y, x1 - x0, 20 * s), StringAlignment.Near);
                y += 20 * s + 22 * s;
                switch (page)
                {
                    case 0: PageHome(g, x0, x1, y, body, bold, small, key); break;
                    case 1: PageAuto(g, x0, x1, y, body, small); break;
                    case 2: PageContinue(g, x0, x1, y, c.Bottom, body, small); break;
                    case 3: PageKeys(g, x0, x1, y, body, bold, small, key); break;
                    case 4: PageLog(g, x0, x1, y, c.Bottom, body, small, mono); break;
                    case 5: PageGeneral(g, x0, x1, y, body, bold, small); break;
                }
            }
        }

        void PageHome(Graphics g, float x0, float x1, float y, Font body, Font bold, Font small, Font key)
        {
            var T = kit.T;
            float gap = 16 * s, cw = (x1 - x0 - gap) / 2, ch = 150 * s;
            for (int i = 0; i < 2; i++)
            {
                bool dark = i == 1;
                var it = kit[dark ? "dark" : "glow"];
                var r = new RectangleF(x0 + i * (cw + gap), y, cw, ch);
                kit.Place(it, r);
                kit.CardBg(g, it, r, 12 * s);
                kit.ModeIcon(g, new RectangleF(r.Left + 18 * s, r.Top + 18 * s, 56 * s, 44 * s), dark);
                Draw.Text(g, dark ? "暗屏托管" : "蓝光托管", bold, T.Text, new RectangleF(r.Left + 18 * s, r.Top + 76 * s, cw - 36 * s, 22 * s), StringAlignment.Near);
                Draw.Text(g, dark ? "屏幕调到很暗，适合睡觉时挂着" : "照常看得见，四周一圈淡蓝光", small, T.Sub, new RectangleF(r.Left + 18 * s, r.Top + 100 * s, cw - 36 * s, 18 * s), StringAlignment.Near);
                string k = dark ? DarkKeyText : GlowKeyText;
                Draw.Text(g, string.IsNullOrEmpty(k) ? "未设快捷键" : "快捷键 " + k, small, T.Faint, new RectangleF(r.Left + 18 * s, r.Top + 122 * s, cw - 36 * s, 18 * s), StringAlignment.Near);
            }
            y += ch + 24 * s;

            // 状态卡：自动托管、上次结果
            var sc = new RectangleF(x0, y, x1 - x0, 96 * s);
            Draw.Fill(g, sc, 12 * s, T.Card);
            float ty = sc.Top + 16 * s;
            string auto = !IdleAuto || Cfg == null ? "空闲自动托管：关着" :
                "空闲 " + Cfg.IdleMinutes + " 分钟自动托管 · 现在会用" + (AutoStyle.Now(Cfg, DateTime.Now) == LockStyle.Dark ? "暗屏" : "蓝光");
            Draw.Text(g, auto, body, T.Text, new RectangleF(sc.Left + 18 * s, ty, sc.Width - 150 * s, 20 * s), StringAlignment.Near);
            float lw = Draw.Measure(g, "去设置", small) + 34 * s;
            var lr = new RectangleF(sc.Right - 12 * s - lw, ty - 6 * s, lw, 32 * s);
            kit.TextButton(g, kit["toAuto"], lr, "", small, T.Accent);
            Draw.Text(g, "去设置", small, T.Accent, new RectangleF(lr.Left + 10 * s, lr.Top, lw - 30 * s, lr.Height), StringAlignment.Near);
            kit.Chevron(g, new RectangleF(lr.Right - 22 * s, lr.Top, 14 * s, lr.Height), 1, T.Accent);
            ty += 30 * s;
            Draw.Text(g, string.IsNullOrEmpty(Summary) ? "这次开机还没有托管过" : Summary, small, T.Sub, new RectangleF(sc.Left + 18 * s, ty, sc.Width - 36 * s, 18 * s), StringAlignment.Near);
            ty += 22 * s;
            if (!string.IsNullOrEmpty(Warning))
                Draw.Text(g, Warning, small, T.Danger, new RectangleF(sc.Left + 18 * s, ty, sc.Width - 36 * s, 18 * s), StringAlignment.Near);
            else
                Draw.Text(g, PinOn ? "解锁：动一下鼠标，输密码" : "解锁：按住屏幕中间的按钮 1 秒，或按快捷键", small, T.Faint, new RectangleF(sc.Left + 18 * s, ty, sc.Width - 36 * s, 18 * s), StringAlignment.Near);
        }

        void PageAuto(Graphics g, float x0, float x1, float y, Font body, Font small)
        {
            var T = kit.T;
            kit.SwitchRow(g, kit["idle"], new RectangleF(x0 - 6 * s, y, x1 - x0 + 12 * s, 44 * s), "电脑空闲后自动托管", idleKnob, body);
            y += 44 * s + 10 * s;
            using (var pen = new Pen(T.Divider, 1)) g.DrawLine(pen, x0, y, x1, y);
            y += 14 * s;
            if (Cfg == null) return;
            var c = Cfg;
            bool en = IdleAuto;
            kit.DimK = 0.4f + 0.6f * Draw.Ease(idleKnob);
            float lx = x0, vx = x0 + 120 * s; // 左边标题、右边控件

            Draw.Text(g, "空闲多久", body, kit.Dm(T.Text), new RectangleF(lx, y, 110 * s, 32 * s), StringAlignment.Near);
            kit.Stepper(g, kit["idleMinus"], kit["idlePlus"], new RectangleF(vx, y + 2 * s, 120 * s, 28 * s), c.IdleMinutes + " 分钟", body, en);
            y += 32 * s + 18 * s;

            Draw.Text(g, "用哪种", body, kit.Dm(T.Text), new RectangleF(lx, y, 110 * s, 34 * s), StringAlignment.Near);
            kit.Segmented(g, "seg", new RectangleF(vx, y, Math.Min(400 * s, x1 - vx), 34 * s), SegNames, segPos, small, en);
            y += 34 * s + 18 * s;

            string note = AutoStyle.Describe(c, DateTime.Now);
            if (c.Mode == AutoMode.Schedule)
            {
                Draw.Text(g, "暗屏时间", body, kit.Dm(T.Text), new RectangleF(lx, y, 110 * s, 32 * s), StringAlignment.Near);
                var a = new RectangleF(vx, y + 2 * s, 96 * s, 28 * s);
                var b = new RectangleF(a.Right + 34 * s, a.Top, 96 * s, 28 * s);
                kit.Stepper(g, kit["aMinus"], kit["aPlus"], a, AutoStyle.Hm(c.DarkFrom), body, en);
                Draw.Text(g, "至", body, kit.Dm(T.Sub), new RectangleF(a.Right, y, b.Left - a.Right, 32 * s), StringAlignment.Center);
                kit.Stepper(g, kit["bMinus"], kit["bPlus"], b, AutoStyle.Hm(c.DarkTo), body, en);
                y += 32 * s + 14 * s;
            }
            else if (c.Mode == AutoMode.Sun)
            {
                Draw.Text(g, "城市", body, kit.Dm(T.Text), new RectangleF(lx, y, 110 * s, 32 * s), StringAlignment.Near);
                kit.Stepper(g, kit["aMinus"], kit["aPlus"], new RectangleF(vx, y + 2 * s, 130 * s, 28 * s), c.City, body, en);
                y += 32 * s + 14 * s;
                Draw.Text(g, "日落后", body, kit.Dm(T.Text), new RectangleF(lx, y, 110 * s, 32 * s), StringAlignment.Near);
                kit.Stepper(g, kit["bMinus"], kit["bPlus"], new RectangleF(vx, y + 2 * s, 130 * s, 28 * s), AutoStyle.DelayText(c.SunDelay), body, en);
                Draw.Text(g, "才开始暗屏", body, kit.Dm(T.Sub), new RectangleF(vx + 140 * s, y, 160 * s, 32 * s), StringAlignment.Near);
                y += 32 * s + 14 * s;
            }

            // 实际效果说明，放在一块淡底里
            var nr = new RectangleF(x0, y, x1 - x0, 62 * s);
            Draw.Fill(g, nr, 10 * s, kit.Dm(T.Card));
            Draw.Text(g, note, body, kit.Dm(T.Text), new RectangleF(nr.Left + 16 * s, nr.Top + 10 * s, nr.Width - 32 * s, 20 * s), StringAlignment.Near);
            Draw.Text(g, "自动进入的托管到点会慢慢换样子；按快捷键或点按钮进入的保持不变", small, kit.Dm(T.Sub), new RectangleF(nr.Left + 16 * s, nr.Top + 34 * s, nr.Width - 32 * s, 18 * s), StringAlignment.Near);
            kit.DimK = 1;
        }

        const int WatchRowH = 46;

        static string StateText(WatchedThread t, out bool bad, out bool hot)
        {
            bad = false; hot = false;
            string r;
            switch (t.State)
            {
                case WatchState.Idle: r = "没在跑"; break;
                case WatchState.Working: r = "在干活"; break;
                case WatchState.Waiting: r = "在等模型 " + t.Seconds + " 秒"; break;
                case WatchState.Stuck: r = "卡住了，等了 " + t.Seconds + " 秒"; hot = true; break;
                case WatchState.Sent: r = "发了「继续」，等它恢复"; hot = true; break;
                case WatchState.GaveUp: r = "试了几次没恢复，已停下"; bad = true; break;
                default: r = "读不到状态"; break;
            }
            return t.SentCount > 0 ? r + " · 发过 " + t.SentCount + " 次" : r;
        }

        void PageContinue(Graphics g, float x0, float x1, float y, float bottom, Font body, Font small)
        {
            var T = kit.T;
            kit.SwitchRow(g, kit["cont"], new RectangleF(x0 - 6 * s, y, x1 - x0 + 12 * s, 44 * s), "卡住自动继续", contKnob, body);
            y += 44 * s;
            Draw.Text(g, ContOn ? "只发「继续」两个字，不点权限确认，不动你排的消息和没发出去的字" : "关着时不会发任何消息，发现卡住只提醒一次", small, T.Faint, new RectangleF(x0, y + 3 * s, x1 - x0, 18 * s), StringAlignment.Near);
            y += 21 * s + 14 * s;
            using (var pen = new Pen(T.Divider, 1)) g.DrawLine(pen, x0, y, x1, y);
            y += 14 * s;
            Draw.Text(g, "盯哪些对话", body, T.Text, new RectangleF(x0, y, 200 * s, 20 * s), StringAlignment.Near);
            Draw.Text(g, "开着持续模式的会自动加进来", small, T.Faint, new RectangleF(x1 - 260 * s, y, 260 * s, 20 * s), StringAlignment.Far);
            y += 20 * s + 10 * s;

            int n = Threads == null ? 0 : Threads.Count;
            float rh = WatchRowH * s, pad = 6 * s, room = bottom - 26 * s - y;
            var box = new RectangleF(x0, y, x1 - x0, n == 0 ? 96 * s : Math.Min(room, n * rh + pad * 2));
            watchBox = box;
            Draw.Fill(g, box, 10 * s, T.Card);
            if (n == 0)
            {
                Draw.Text(g, Threads == null ? "正在找对话…" : "最近没有用过的 Codex 对话", body, T.Faint, box, StringAlignment.Center);
                return;
            }
            watchMax = Math.Max(0, n * rh + pad * 2 - box.Height);
            watchScroll = Math.Min(watchScroll, watchMax);
            var state = g.Save();
            using (var clip = Draw.Round(box, 10 * s)) g.SetClip(clip, CombineMode.Intersect);
            for (int i = 0; i < n; i++)
            {
                var t = Threads[i];
                var r = new RectangleF(box.Left + pad, box.Top + pad + i * rh - watchScroll, box.Width - pad * 2, rh);
                if (r.Bottom <= box.Top || r.Top >= box.Bottom) continue;
                var it = kit["w:" + t.Id];
                kit.Place(it, RectangleF.Intersect(r, box)); // 滚出去的部分不能点
                if (i > 0) using (var pen = new Pen(T.Divider, 1)) g.DrawLine(pen, r.Left + 10 * s, r.Top, r.Right - 10 * s, r.Top);
                if (it.HoverT > 0) Draw.Fill(g, RectangleF.Inflate(r, 0, -2 * s), 7 * s, Draw.Alpha(T.CardHover, it.HoverT));
                float knob;
                if (!watchKnobs.TryGetValue(t.Id, out knob)) watchKnobs[t.Id] = knob = t.Watched ? 1 : 0;
                var sr = new RectangleF(r.Right - 12 * s - 36 * s, r.Top + (rh - 20 * s) / 2, 36 * s, 20 * s);
                kit.Switch(g, sr, knob, it.DownT);
                bool bad, hot;
                string st = StateText(t, out bad, out hot);
                float stw = 190 * s;
                Draw.Text(g, st, small, bad ? T.Danger : (hot ? T.Accent : T.Sub), new RectangleF(sr.Left - 14 * s - stw, r.Top, stw, rh), StringAlignment.Far);
                float nx = r.Left + 10 * s, nw = sr.Left - 24 * s - stw - nx;
                if (t.Persistent)
                {
                    // 持续模式的小标签，跟在名字后面
                    float tw = Draw.Measure(g, "持续", small) + 12 * s;
                    float w0 = Math.Min(Draw.Measure(g, t.Name, body) + 2 * s, nw - tw - 8 * s);
                    Draw.Text(g, t.Name, body, T.Text, new RectangleF(nx, r.Top, w0, rh), StringAlignment.Near);
                    var tr = new RectangleF(nx + w0 + 8 * s, r.Top + (rh - 19 * s) / 2, tw, 19 * s);
                    Draw.Fill(g, tr, 5 * s, Draw.Alpha(T.Accent, T.Dark ? 0.20f : 0.12f));
                    Draw.Text(g, "持续", small, T.Accent, tr, StringAlignment.Center);
                }
                else Draw.Text(g, t.Name, body, T.Text, new RectangleF(nx, r.Top, nw, rh), StringAlignment.Near);
            }
            g.Restore(state);
            if (watchMax > 0)
            {
                float th = Math.Max(30 * s, box.Height * box.Height / (box.Height + watchMax));
                float ty = box.Top + 4 * s + (box.Height - 8 * s - th) * (watchScroll / watchMax);
                Draw.Fill(g, new RectangleF(box.Right - 6 * s, ty, 3 * s, th), 1.5f * s, Draw.Alpha(T.Sub, 0.5f));
            }
        }

        void PageKeys(Graphics g, float x0, float x1, float y, Font body, Font bold, Font small, Font key)
        {
            var T = kit.T;
            for (int i = 0; i < 2; i++)
            {
                bool dark = i == 1;
                var r = new RectangleF(x0, y, x1 - x0, 68 * s);
                Draw.Fill(g, r, 12 * s, T.Card);
                var ic = new RectangleF(r.Left + 16 * s, r.Top + (r.Height - 34 * s) / 2, 42 * s, 34 * s);
                kit.ModeIcon(g, ic, dark);
                Draw.Text(g, dark ? "暗屏托管" : "蓝光托管", bold, T.Text, new RectangleF(ic.Right + 14 * s, r.Top + 13 * s, 200 * s, 22 * s), StringAlignment.Near);
                Draw.Text(g, PinOn ? "托管中按这个键会叫出密码面板" : "托管中按这个键也能解锁", small, T.Sub, new RectangleF(ic.Right + 14 * s, r.Top + 37 * s, 240 * s, 18 * s), StringAlignment.Near);
                bool rec = Recording == (dark ? LockStyle.Dark : LockStyle.Glow);
                string kt = dark ? DarkKeyText : GlowKeyText;
                float kw = Math.Max(96 * s, kit.KeyCapWidth(g, kt, rec, key, small));
                var kr = new RectangleF(r.Right - 16 * s - kw, r.Top + (r.Height - 28 * s) / 2, kw, 28 * s);
                kit.KeyCap(g, kit[dark ? "darkKey" : "glowKey"], kr, kt, rec, recT, key, small);
                y += 68 * s + 12 * s;
            }
            y += 4 * s;
            string hint = "点右边的按键开始录制";
            Color hc = T.Sub;
            if (!string.IsNullOrEmpty(KeyError)) { hint = KeyError; hc = T.Danger; }
            else if (Recording != null) { hint = "直接按想要的键；Esc 取消，退格清空（清空后只能点按钮打开）"; hc = T.Accent; }
            Draw.Text(g, hint, body, hc, new RectangleF(x0, y, x1 - x0, 20 * s), StringAlignment.Near);
            y += 20 * s + 18 * s;
            string[] rules = {
                "可以设成单个功能键（F1～F12、Pause 等），或 Ctrl / Alt / Shift / Win 加一个键",
                "字母、数字、空格不能单按，不然打字时会误触发",
                PinOn ? "设了解锁密码，托管中按快捷键不会直接解锁，要输对密码" : "托管中：组合键按一下就解锁，单个键要按住 1 秒，防误碰" };
            foreach (var line in rules)
            {
                Draw.Fill(g, new RectangleF(x0 + 2 * s, y + 8 * s, 4 * s, 4 * s), 2 * s, T.Faint);
                Draw.Text(g, line, small, T.Sub, new RectangleF(x0 + 14 * s, y, x1 - x0 - 14 * s, 20 * s), StringAlignment.Near);
                y += 24 * s;
            }
            if (!string.IsNullOrEmpty(Warning))
            {
                y += 6 * s;
                Draw.Text(g, Warning, small, T.Danger, new RectangleF(x0, y, x1 - x0, 20 * s), StringAlignment.Near);
            }
        }

        void PageLog(Graphics g, float x0, float x1, float y, float bottom, Font body, Font small, Font mono)
        {
            var T = kit.T;
            // 顶上两个按钮
            float bw1 = Draw.Measure(g, "用记事本打开今天的", small) + 28 * s, bw2 = Draw.Measure(g, "打开文件夹", small) + 28 * s;
            kit.Button(g, kit["logOpen"], new RectangleF(x0, y - 8 * s, bw1, 30 * s), "用记事本打开今天的", small);
            kit.Button(g, kit["logDir"], new RectangleF(x0 + bw1 + 10 * s, y - 8 * s, bw2, 30 * s), "打开文件夹", small);
            y += 34 * s;
            var box = new RectangleF(x0, y, x1 - x0, bottom - 26 * s - y);
            Draw.Fill(g, box, 10 * s, T.Card);
            if (logLines.Count == 0)
            {
                Draw.Text(g, "还没有记录", body, T.Faint, box, StringAlignment.Center);
                return;
            }
            float lh = 22 * s, pad = 12 * s;
            float total = 0;
            string lastDay = null;
            foreach (var l in logLines) { string d = l.Length >= 10 ? l.Substring(0, 10) : ""; if (d != lastDay) { total += lh + 4 * s; lastDay = d; } total += lh; }
            logMax = Math.Max(0, total + pad * 2 - box.Height);
            logScroll = Math.Min(logScroll, logMax);
            var state = g.Save();
            using (var clip = Draw.Round(box, 10 * s)) g.SetClip(clip);
            float ly = box.Top + pad - logScroll;
            lastDay = null;
            foreach (var l in logLines)
            {
                string day = l.Length >= 10 ? l.Substring(0, 10) : "";
                if (day != lastDay)
                {
                    lastDay = day;
                    if (ly + lh > box.Top && ly < box.Bottom)
                        Draw.Text(g, day == DateTime.Today.ToString("yyyy-MM-dd") ? "今天" : day, small, T.Faint, new RectangleF(box.Left + 16 * s, ly + 4 * s, 200 * s, lh), StringAlignment.Near);
                    ly += lh + 4 * s;
                }
                if (ly + lh > box.Top && ly < box.Bottom)
                {
                    string time = l.Length >= 19 ? l.Substring(11, 5) : "";
                    string text = l.Length > 21 ? l.Substring(21) : l;
                    Draw.Text(g, time, mono, T.Sub, new RectangleF(box.Left + 16 * s, ly, 50 * s, lh), StringAlignment.Near);
                    Color tc = text.Contains("失败") || text.Contains("出错") ? T.Danger : T.Text;
                    Draw.Text(g, text, small, tc, new RectangleF(box.Left + 70 * s, ly, box.Width - 86 * s, lh), StringAlignment.Near);
                }
                ly += lh;
            }
            g.Restore(state);
            // 滚动条：细细一条，只在能滚时出现
            if (logMax > 0)
            {
                float th = Math.Max(30 * s, box.Height * box.Height / (box.Height + logMax));
                float ty = box.Top + 4 * s + (box.Height - 8 * s - th) * (logScroll / logMax);
                Draw.Fill(g, new RectangleF(box.Right - 8 * s, ty, 4 * s, th), 2 * s, Draw.Alpha(T.Sub, 0.5f));
            }
        }

        void PageGeneral(Graphics g, float x0, float x1, float y, Font body, Font bold, Font small)
        {
            var T = kit.T;
            kit.SwitchRow(g, kit["auto"], new RectangleF(x0 - 6 * s, y, x1 - x0 + 12 * s, 44 * s), "开机自动启动", autoKnob, body);
            y += 44 * s;
            Draw.Text(g, "开机后在托盘里待命，不会自己开始托管", small, T.Faint, new RectangleF(x0, y - 4 * s, x1 - x0, 18 * s), StringAlignment.Near);
            y += 18 * s + 8 * s;
            kit.SwitchRow(g, kit["pin"], new RectangleF(x0 - 6 * s, y, x1 - x0 + 12 * s, 44 * s), "解锁密码", pinKnob, body);
            y += 44 * s;
            Draw.Text(g, "防小孩乱按：解锁要输 4～6 位数字。拦不住会用 Ctrl+Alt+Del 的人", small, T.Faint, new RectangleF(x0, y - 4 * s, x1 - x0, 18 * s), StringAlignment.Near);
            y += 18 * s;
            float pk = Draw.Ease(pinKnob);
            if (pk > 0)
            {
                // 打开后才有的一行：余地秒数、改密码
                kit.DimK = pk;
                float ry = y + 10 * s;
                Draw.Text(g, "刚进托管", body, kit.Dm(T.Text), new RectangleF(x0, ry, 70 * s, 30 * s), StringAlignment.Near);
                int gr = Cfg != null ? Cfg.PinGrace : 10;
                var st = new RectangleF(x0 + 72 * s, ry + 1 * s, 112 * s, 28 * s);
                kit.Stepper(g, kit["gMinus"], kit["gPlus"], st, gr == 0 ? "不留" : gr + " 秒", body, PinOn);
                Draw.Text(g, gr == 0 ? "一进去就要密码" : "内不用密码", body, kit.Dm(T.Sub), new RectangleF(st.Right + 10 * s, ry, 140 * s, 30 * s), StringAlignment.Near);
                float mw = Draw.Measure(g, "修改密码", body) + 28 * s;
                kit.TextButton(g, kit["pinChange"], new RectangleF(x1 - mw, ry, mw, 30 * s), "修改密码", body, kit.Dm(T.Accent));
                kit["pinChange"].Enabled = PinOn;
                kit.DimK = 1;
                y += 44 * s * pk;
            }
            y += 14 * s;
            using (var pen = new Pen(T.Divider, 1)) g.DrawLine(pen, x0, y, x1, y);
            y += 20 * s;
            Draw.Text(g, "关于", bold, T.Text, new RectangleF(x0, y, 200 * s, 22 * s), StringAlignment.Near);
            y += 30 * s;
            Draw.Text(g, "托管 " + Version + " · 跟随系统的亮色和暗色", small, T.Sub, new RectangleF(x0, y, x1 - x0, 18 * s), StringAlignment.Near);
            y += 24 * s;
            float rw = Draw.Measure(g, "github.com/zsl040720/codex-away-steer", small) + 20 * s;
            var rr = new RectangleF(x0 - 10 * s, y - 6 * s, rw, 30 * s);
            kit.TextButton(g, kit["repo"], rr, "", small, T.Accent);
            Draw.Text(g, "github.com/zsl040720/codex-away-steer", small, T.Accent, new RectangleF(rr.Left + 10 * s, rr.Top, rw, rr.Height), StringAlignment.Near);
            y += 40 * s;
            using (var pen = new Pen(T.Divider, 1)) g.DrawLine(pen, x0, y, x1, y);
            y += 22 * s;
            float ew = Draw.Measure(g, "退出程序", body) + 36 * s;
            kit.Button(g, kit["exit"], new RectangleF(x0, y, ew, 34 * s), "退出程序", body, true);
            Draw.Text(g, "退出后托盘图标消失，快捷键和空闲自动托管都不再生效", small, T.Faint, new RectangleF(x0 + ew + 14 * s, y, x1 - x0 - ew - 14 * s, 34 * s), StringAlignment.Near);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) anim.Dispose();
            base.Dispose(disposing);
        }
    }
}
