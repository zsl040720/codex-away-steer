using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 托管时盖在每块屏幕上的一层：挡住点击；暗屏形态下压暗；蓝光形态下几乎透明。
    class Catcher : Form
    {
        public string QuietText; // 暗屏时屏幕中间那行很暗的小字（只在主屏）
        public PointF QuietOffset; // 每隔几分钟换个位置，防 OLED 烙印（相对屏幕宽高的比例）
        public float Scale = 1;

        public Catcher(Rectangle bounds)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = true;
            BackColor = Color.Black;
            Bounds = bounds;
            Opacity = 0;
            DoubleBuffered = true;
            Cursor = Cursors.Default;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (string.IsNullOrEmpty(QuietText)) return;
            var g = e.Graphics;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using (var f = new Font("Microsoft YaHei UI", 11f * Scale, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                var box = new RectangleF(ClientSize.Width * QuietOffset.X, ClientSize.Height * (0.5f + QuietOffset.Y) - 20 * Scale, ClientSize.Width, 40 * Scale);
                Draw.Text(g, QuietText, f, Color.FromArgb(78, 84, 94), box, StringAlignment.Center);
            }
        }

        // 盖层不接受激活，点上去什么也不发生。
        protected override void WndProc(ref Message m)
        {
            const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATEANDEAT = 4;
            if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATEANDEAT; return; }
            base.WndProc(ref m);
        }
    }

    // 屏幕一条边上的蓝光：只画一次，呼吸只改整体透明度。点击穿透（下面有盖层挡着）。
    class GlowEdge : LayeredWindow
    {
        public GlowEdge() : base(true, true) { }

        // side: 0 上 1 右 2 下 3 左。depth 光带宽度（像素）。
        public static Bitmap Render(int w, int h, int side, int depth, float s)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            var row = new int[w];
            // 贴边是饱和的蓝，往里化成一层白雾再淡掉
            // （色标 0 / 0.22 / 0.48 / 0.76 / 1）。不要流动光团、角光和点阵；整体亮度只取它的约三成。
            var acc = Color.FromArgb(62, 172, 248);
            var haze = Draw.Mix(acc, Color.White, 0.55f);
            var mid = Draw.Mix(acc, haze, 0.45f);
            const float K = 0.30f;
            float[] stopD = { 0f, 0.22f, 0.48f, 0.76f, 1f };
            Color[] stopC = { acc, mid, haze, haze, haze };
            float[] stopA = { K, 0.78f * K, 0.40f * K, 0.13f * K, 0f };
            float line = 2.4f * s;
            var lineC = Draw.Mix(acc, Color.White, 0.2f);
            const float lineA = 0.34f;
            try
            {
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        float d; // 离屏幕边的距离
                        switch (side)
                        {
                            case 0: d = y; break;
                            case 2: d = h - 1 - y; break;
                            case 1: d = w - 1 - x; break;
                            default: d = x; break;
                        }
                        float u = Math.Min(1, d / depth);
                        int i = 0;
                        while (i < 3 && u > stopD[i + 1]) i++;
                        float f = (u - stopD[i]) / (stopD[i + 1] - stopD[i]);
                        var col = Draw.Mix(stopC[i], stopC[i + 1], f);
                        float a = stopA[i] + (stopA[i + 1] - stopA[i]) * f;
                        if (d < line)
                        {
                            float la = lineA * Math.Min(1, line - d);
                            // 细线盖在光带上（普通 over 混合）
                            float na = la + a * (1 - la);
                            if (na > 0)
                            {
                                float wl = la / na;
                                col = Draw.Mix(col, lineC, wl);
                            }
                            a = na;
                        }
                        int A = (int)(a * 255 + 0.5f);
                        row[x] = (A << 24) | ((col.R * A / 255) << 16) | ((col.G * A / 255) << 8) | (col.B * A / 255);
                    }
                    System.Runtime.InteropServices.Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, w);
                }
            }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }
    }

    // 解锁面板：托管状态、送出条数、「按住解锁」按钮。
    class UnlockPanel : LayeredWindow
    {
        public event Action Unlocked;
        public int SentCount;
        public string Last = "";     // 最近送出：对话名 · 时间
        public string Status = "等着排队消息";
        public string KeyHint = "";  // 「也可以按 … 解锁」，按实际设置的快捷键生成；没设快捷键就不显示
        public string Waiting = "";  // 有对话在等你批准时的提示（只提示，不点）
        public string Decisions = ""; // Claude/Codex 托管期间替你做的选择数，例如「替你做了 2 个选择，有 1 件事等你」
        public LockStyle Style;

        Theme theme;
        readonly float s;
        readonly Timer anim = new Timer { Interval = 15 };
        float hold;              // 0..1 按住进度
        bool pressing, hover, done;
        float hoverT;            // 悬停过渡
        float shown;             // 0..1 面板显隐
        float target;            // 显隐目标
        const int Margin = 28;   // 留给投影
        RectangleF button;
        DateTime lastTick = DateTime.Now;

        public UnlockPanel(Screen screen, LockStyle style) : base(false, true)
        {
            Style = style;
            theme = Theme.Current(style == LockStyle.Dark);
            s = ScaleAt(new Point(screen.Bounds.Left + screen.Bounds.Width / 2, screen.Bounds.Top + screen.Bounds.Height / 2));
            int w = (int)(380 * s) + Margin * 2, h = (int)(178 * s) + Margin * 2;
            var b = screen.Bounds;
            Bounds = new Rectangle(b.Left + (b.Width - w) / 2, b.Top + (int)(b.Height * 0.62f) - h / 2, w, h);
            anim.Tick += (o, e) => Step();
            MouseMove += (o, e) => { bool hv = button.Contains(e.Location); if (hv != hover) { hover = hv; Kick(); } };
            MouseLeave += (o, e) => { hover = false; pressing = false; Kick(); };
            MouseDown += (o, e) => { if (e.Button == MouseButtons.Left && button.Contains(e.Location) && !done) { pressing = true; Capture = true; Kick(); } };
            MouseUp += (o, e) => { pressing = false; Capture = false; Kick(); };
        }

        internal void Preview(bool dark, float h, bool press, float hov)
        {
            theme = dark ? Theme.Current(true) : Theme.Light(); shown = 1; target = 1; hold = h; pressing = press; hoverT = hov;
            Render();
        }

        public bool Visible01 { get { return shown > 0.01f; } }

        public void ShowPanel() { target = 1; if (!Visible) { Show(); Render(); } Kick(); }
        public void HidePanel() { target = 0; pressing = false; Kick(); }

        public void Kick() { lastTick = DateTime.Now; if (!anim.Enabled) anim.Start(); }

        void Step()
        {
            var now = DateTime.Now;
            float dt = (float)Math.Min(0.05, (now - lastTick).TotalSeconds);
            lastTick = now;
            bool moving = false;
            // 显隐：0.22 秒
            float ds = dt / 0.22f;
            if (shown < target) { shown = Math.Min(target, shown + ds); moving = true; }
            else if (shown > target) { shown = Math.Max(target, shown - ds); moving = true; }
            float ht = hover || pressing ? 1 : 0;
            if (Math.Abs(hoverT - ht) > 0.001f) { hoverT += Math.Sign(ht - hoverT) * Math.Min(Math.Abs(ht - hoverT), dt / 0.12f); moving = true; }
            if (pressing && !done)
            {
                hold = Math.Min(1, hold + dt / 1.0f);
                moving = true;
                if (hold >= 1)
                {
                    done = true; pressing = false;
                    var h = Unlocked; if (h != null) h();
                }
            }
            else if (!done && hold > 0) { hold = Math.Max(0, hold - dt / 0.35f); moving = true; }
            Render();
            if (!moving) anim.Stop();
            if (shown <= 0 && target <= 0 && Visible) Hide();
        }

        public void Render()
        {
            int w = Width, h = Height;
            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float e = Draw.Ease(shown);
                // 进场：从下方 10 像素升上来
                g.TranslateTransform(0, (1 - e) * 10 * s);
                var card = new RectangleF(Margin, Margin, w - Margin * 2, h - Margin * 2);
                float rad = 18 * s;
                Draw.Shadow(g, card, rad, 22 * s, theme.Dark ? 0.55f : 0.22f, 6 * s);
                Draw.Fill(g, card, rad, theme.Panel);
                Draw.Stroke(g, RectangleF.Inflate(card, -0.5f, -0.5f), rad, theme.PanelBorder, 1);

                float pad = 22 * s;
                using (var title = new Font("Microsoft YaHei UI", 15f * s, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var body = new Font("Microsoft YaHei UI", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var small = new Font("Microsoft YaHei UI", 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var btnF = new Font("Microsoft YaHei UI", 14f * s, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    // 第一行：圆点 + 托管中 ………… 已送出 N 条
                    var row1 = new RectangleF(card.Left + pad, card.Top + 18 * s, card.Width - pad * 2, 24 * s);
                    float dot = 8 * s;
                    Draw.Fill(g, new RectangleF(row1.Left, row1.Top + (row1.Height - dot) / 2, dot, dot), dot / 2, theme.Accent);
                    string mode = Style == LockStyle.Dark ? "暗屏托管中" : "蓝光托管中";
                    Draw.Text(g, mode, title, theme.Text, new RectangleF(row1.Left + dot + 8 * s, row1.Top, row1.Width, row1.Height), StringAlignment.Near);
                    Draw.Text(g, "已送出 " + SentCount + " 条", body, theme.Sub, row1, StringAlignment.Far);

                    // 第二行：最近一条 / 当前在干什么
                    var row2 = new RectangleF(row1.Left, row1.Bottom + 6 * s, row1.Width, 20 * s);
                    string line2 = string.IsNullOrEmpty(Last) ? Status : "最近：" + Last + "　·　" + Status;
                    if (!string.IsNullOrEmpty(Decisions)) line2 = Decisions + "　·　" + Status;
                    Color c2 = theme.Sub;
                    if (!string.IsNullOrEmpty(Waiting)) { line2 = Waiting; c2 = theme.Dark ? Color.FromArgb(240, 190, 90) : Color.FromArgb(176, 110, 0); }
                    Draw.Text(g, line2, small, c2, row2, StringAlignment.Near);

                    // 按住解锁
                    button = new RectangleF(card.Left + pad, row2.Bottom + 16 * s, card.Width - pad * 2, 46 * s);
                    var bAbs = button; bAbs.Offset(0, (1 - e) * 10 * s); button = bAbs; // 命中区跟着位移
                    var b = new RectangleF(button.Left, button.Top - (1 - e) * 10 * s, button.Width, button.Height);
                    float br = b.Height / 2;
                    Color baseC = Draw.Mix(theme.Card, pressing ? theme.CardDown : theme.CardHover, hoverT);
                    Draw.Fill(g, b, br, baseC);
                    if (hold > 0)
                    {
                        // 进度：从左往右长满，形状始终是胶囊（裁在按钮里）
                        using (var clip = Draw.Round(b, br))
                        {
                            var oldClip = g.Clip;
                            g.SetClip(clip);
                            // 圆头的进度条：起步就是一个圆，往右长成胶囊
                            float fw = b.Height + (b.Width - b.Height) * Draw.Ease(hold);
                            var fill = new RectangleF(b.Left, b.Top, fw, b.Height);
                            var acc = Style == LockStyle.Dark ? Draw.Mix(theme.Accent, Color.Black, 0.3f) : theme.Accent;
                            Draw.Fill(g, fill, b.Height / 2, Draw.Alpha(acc, Math.Min(1, hold * 6)));
                            g.Clip = oldClip;
                        }
                    }
                    string label = done ? "已解锁" : (pressing || hold > 0.02f ? "继续按住…" : "按住解锁");
                    Color lc = Draw.Mix(theme.Text, theme.AccentText, Math.Min(1, hold * 2.2f));
                    Draw.Text(g, label, btnF, lc, b, StringAlignment.Center);

                    var row4 = new RectangleF(card.Left + pad, b.Bottom + 10 * s, card.Width - pad * 2, 18 * s);
                    if (!string.IsNullOrEmpty(KeyHint)) Draw.Text(g, KeyHint, small, theme.Faint, row4, StringAlignment.Center);
                }
                // 暗屏时整块面板只亮到七成，半夜不晃眼
                Push(bmp, (byte)(255 * e * (Style == LockStyle.Dark ? 0.72f : 1f)));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) anim.Dispose();
            base.Dispose(disposing);
        }
    }

    // 整个托管画面：每块屏幕一层盖子 + （蓝光形态）四条边光 + 一个解锁面板。
    class LockScreen : IDisposable
    {
        public readonly LockStyle Style;
        public event Action Unlocked;

        readonly List<Catcher> catchers = new List<Catcher>();
        readonly List<GlowEdge> edges = new List<GlowEdge>();
        readonly List<int> edgeSide = new List<int>();
        readonly UnlockPanel panel;
        readonly Timer timer = new Timer { Interval = 33 };
        readonly DateTime start = DateTime.Now;
        DateTime lastActivity = DateTime.MinValue;
        float awake;        // 0 安静，1 被鼠标唤醒
        float enter;        // 进场 0..1
        bool leaving;
        float leave = 0;
        int sent;
        Catcher primary;

        // 暗屏：安静时 95% 黑，唤醒后 62% 黑。蓝光：盖子几乎全透明（只为挡点击）。
        const double DarkQuiet = 0.95, DarkAwake = 0.62, GlowCover = 1 / 255.0 + 0.001;
        const double Breathe = 4.2; // 呼吸一轮的秒数，慢一些才安静

        public LockScreen(LockStyle style, string keyHint)
        {
            Style = style;
            foreach (var sc in Screen.AllScreens)
            {
                var c = new Catcher(sc.Bounds);
                c.Scale = LayeredWindow.ScaleAt(new Point(sc.Bounds.Left + 10, sc.Bounds.Top + 10));
                catchers.Add(c);
                if (sc.Primary) primary = c;
                if (style == LockStyle.Glow)
                {
                    float s = c.Scale;
                    var b = sc.Bounds;
                    int depth = (int)(Math.Min(b.Width, b.Height) * 0.10f); // 光带深度取短边的 10%
                    for (int side = 0; side < 4; side++)
                    {
                        Rectangle r;
                        switch (side)
                        {
                            case 0: r = new Rectangle(b.Left, b.Top, b.Width, depth); break;
                            case 2: r = new Rectangle(b.Left, b.Bottom - depth, b.Width, depth); break;
                            case 1: r = new Rectangle(b.Right - depth, b.Top, depth, b.Height); break;
                            default: r = new Rectangle(b.Left, b.Top, depth, b.Height); break;
                        }
                        var g = new GlowEdge { Bounds = r };
                        edges.Add(g);
                        edgeSide.Add(side);
                    }
                }
            }
            if (primary == null) primary = catchers[0];
            var scr = Screen.FromPoint(Cursor.Position);
            panel = new UnlockPanel(scr, style) { KeyHint = keyHint };
            panel.Unlocked += () => { var h = Unlocked; if (h != null) h(); };
            timer.Tick += (o, e) => Tick();
        }

        public void Show()
        {
            foreach (var c in catchers) { c.Show(); }
            for (int i = 0; i < edges.Count; i++)
            {
                var g = edges[i];
                g.Show();
                float s = LayeredWindow.ScaleAt(g.Bounds.Location);
                int depth = edgeSide[i] % 2 == 0 ? g.Height : g.Width;
                using (var bmp = GlowEdge.Render(g.Width, g.Height, edgeSide[i], depth, s)) g.Push(bmp, 0);
            }
            panel.CreateControl();
            UpdateQuiet();
            timer.Start();
            KeepOnTop();
            // 一进来先亮着：蓝光显示面板；暗屏先是半暗的灰、面板浮着，6 秒后慢慢暗到几乎全黑，之后动鼠标只浮出面板。
            if (Style == LockStyle.Dark) awake = 1;
            Wake();
        }

        public void Wake()
        {
            lastActivity = DateTime.Now;
            if (!leaving) panel.ShowPanel();
        }

        public void SetCount(int n, string last)
        {
            sent = n;
            panel.SentCount = n;
            if (last != null) panel.Last = last;
            panel.Kick();
            UpdateQuiet();
        }

        public void SetStatus(string s) { panel.Status = s; panel.Kick(); }
        public void SetDecisions(string s) { s = s ?? ""; if (panel.Decisions == s) return; panel.Decisions = s; panel.Kick(); }
        public void SetWaiting(string s) { if (panel.Waiting == s) return; panel.Waiting = s ?? ""; panel.Kick(); if (!string.IsNullOrEmpty(s)) Wake(); }

        void UpdateQuiet()
        {
            if (Style != LockStyle.Dark) return;
            primary.QuietText = "托管中 · 已送出 " + sent + " 条";
            primary.Invalidate();
        }

        public void KeepOnTop()
        {
            foreach (var c in catchers)
                if (c.IsHandleCreated) Native.SetWindowPos(c.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            foreach (var g in edges) g.KeepOnTop();
            panel.KeepOnTop();
        }

        // 解锁：盖子和光一起淡出 0.3 秒，然后关掉。
        public void Leave(Action done)
        {
            leaving = true;
            panel.HidePanel();
            leaveDone = done;
        }
        Action leaveDone;

        int topTick;
        readonly Random rng = new Random();
        void Tick()
        {
            double t = (DateTime.Now - start).TotalSeconds;
            float dt = 0.033f;
            enter = Math.Min(1, enter + dt / 0.35f);
            if (leaving) leave = Math.Min(1, leave + dt / 0.3f);
            float vis = Draw.Ease(enter) * (1 - Draw.Ease(leave));

            bool recent = (DateTime.Now - lastActivity).TotalSeconds < 6;
            // 屏幕只在刚打开的 6 秒里是灰的；之后动鼠标只叫出面板，屏幕保持黑。
            float aw = (DateTime.Now - start).TotalSeconds < 6 ? 1 : 0;
            awake += Math.Sign(aw - awake) * Math.Min(Math.Abs(aw - awake), dt / (aw > awake ? 0.4f : 2.5f));
            if (!recent && panel.Visible01 && !leaving) panel.HidePanel();

            if (Style == LockStyle.Dark)
            {
                double op = (DarkQuiet + (DarkAwake - DarkQuiet) * Draw.Ease(awake)) * vis;
                foreach (var c in catchers) if (Math.Abs(c.Opacity - op) > 0.002) c.Opacity = op;
            }
            else
            {
                foreach (var c in catchers) if (c.Opacity < GlowCover) c.Opacity = GlowCover;
                // 上下一组、左右一组轮流呼吸，幅度小：0.6～1.0
                float w = (float)((1 - Math.Cos(t * Math.PI * 2 / Breathe)) / 2);
                w = w * w * (3 - 2 * w);
                for (int i = 0; i < edges.Count; i++)
                {
                    float k = edgeSide[i] % 2 == 0 ? 0.6f + 0.4f * w : 0.6f + 0.4f * (1 - w);
                    edges[i].SetAlpha((byte)(255 * k * vis));
                }
            }

            if (++topTick % 60 == 0) KeepOnTop(); // 每 2 秒确认一次自己在最上面
            if (Style == LockStyle.Dark && topTick % (30 * 180) == 0)
            {
                // 每 3 分钟把小字挪个地方（中间一块范围里随机）
                primary.QuietOffset = new PointF((float)(rng.NextDouble() - 0.5) * 0.4f, (float)(rng.NextDouble() - 0.5) * 0.4f);
                primary.Invalidate();
            }

            if (leaving && leave >= 1)
            {
                timer.Stop();
                var d = leaveDone; leaveDone = null;
                if (d != null) d();
            }
        }

        public void Dispose()
        {
            timer.Stop();
            timer.Dispose();
            foreach (var c in catchers) c.Dispose();
            foreach (var g in edges) g.Dispose();
            panel.Dispose();
        }
    }
}
