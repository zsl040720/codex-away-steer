using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 托管时盖在每块屏幕上的一层：挡住点击；暗屏形态下压暗；蓝光形态下几乎透明。
    class Catcher : Form
    {
        public string QuietText; // 暗屏时屏幕中间那行很暗的小字（只在主屏）
        public PointF QuietOffset; // 每隔几分钟换个位置，防烧屏（相对屏幕宽高的比例）
        public float Scale = 1;
        public bool QuietHidden;
        public float QuietK = 1; // 小字的浓淡，夜里淡到 0

        // 空光标：只用在自己的盖层上，不改系统光标；程序没了，盖层跟着没，指针自然恢复。
        [DllImport("user32.dll")] static extern IntPtr CreateCursor(IntPtr inst, int hotX, int hotY, int w, int h, byte[] and, byte[] xor);
        internal static readonly Cursor Blank = MakeBlank();
        static Cursor MakeBlank()
        {
            var and = new byte[128];
            for (int i = 0; i < and.Length; i++) and[i] = 0xff;
            var h = CreateCursor(IntPtr.Zero, 0, 0, 32, 32, and, new byte[128]);
            return h == IntPtr.Zero ? Cursors.Default : new Cursor(h);
        }

        // 指针正停在这层上时，改了马上生效，不用等鼠标再动
        public bool Pointer { set { var c = value ? Cursors.Default : Blank; if (Cursor != c) Cursor = c; } }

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
            if (string.IsNullOrEmpty(QuietText) || QuietHidden || QuietK <= 0) return;
            var g = e.Graphics;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using (var f = new Font("Microsoft YaHei UI", 11f * Scale, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                var box = new RectangleF(ClientSize.Width * QuietOffset.X, ClientSize.Height * (0.5f + QuietOffset.Y) - 20 * Scale, ClientSize.Width, 40 * Scale);
                Draw.Text(g, QuietText, f, Color.FromArgb((int)(255 * QuietK), 78, 84, 94), box, StringAlignment.Center);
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
            // 照参考设计的样子：贴边是实打实的饱和蓝，往里化成一层白雾再淡掉
            // （色标 0 / 0.22 / 0.48 / 0.76 / 1）。用户 12-21 要回原版那样浓。
            var acc = Color.FromArgb(62, 172, 248);
            var haze = Draw.Mix(acc, Color.White, 0.55f);
            var mid = Draw.Mix(acc, haze, 0.45f);
            const float K = 0.40f; // 用户 12-21：削到原版的四成
            float[] stopD = { 0f, 0.22f, 0.48f, 0.76f, 1f };
            Color[] stopC = { acc, mid, haze, haze, haze };
            float[] stopA = { K, 0.78f * K, 0.40f * K, 0.13f * K, 0f };
            float line = 2.4f * s;
            var lineC = Draw.Mix(acc, Color.White, 0.2f);
            const float lineA = 0.45f;
            // 颜色只和离屏幕边的距离有关：每个距离算一次，再整行照抄（大屏上逐点算要两三百毫秒）。
            int n = side % 2 == 0 ? h : w;
            var px = new int[n];
            for (int d = 0; d < n; d++)
            {
                float u = Math.Min(1, (float)d / depth);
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
                px[d] = (A << 24) | ((col.R * A / 255) << 16) | ((col.G * A / 255) << 8) | (col.B * A / 255);
            }
            try
            {
                for (int y = 0; y < h; y++)
                {
                    if (side == 0 || side == 2) { int v = px[side == 0 ? y : h - 1 - y]; for (int x = 0; x < w; x++) row[x] = v; }
                    else if (y == 0) for (int x = 0; x < w; x++) row[x] = px[side == 3 ? x : w - 1 - x];
                    System.Runtime.InteropServices.Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, w);
                }
            }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }
    }

    // 四条边上的白色点阵（照参考设计）：6 像素一格的小白点，贴边浓、往里淡，亮斑沿边起伏。
    // 只画一次；每条边两张亮斑位置错开的图轮流淡入淡出，看着像亮斑在挪，不用每帧重画。
    static class GlowDots
    {
        public const int Step = 6;
        static float Wave(int n, float u, float t)
        {
            float v = (float)Math.Sin(u * 5 - t * 1.8f + n * 2.3f) * 0.5f + 0.5f;
            return v * v * (3 - 2 * v);
        }

        // ox/oy：窗口左上角相对屏幕左上角的偏移（点阵格子对齐屏幕原点）；sw/sh 屏幕宽高；depth 点阵铺多深。
        public static Bitmap Render(int w, int h, int side, int depth, float phase, int ox, int oy, int sw, int sh)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            var row = new int[w];
            try
            {
                for (int y = 0; y < h; y++)
                {
                    Array.Clear(row, 0, w);
                    int gy = oy + y, cy = gy % Step;
                    if (cy == 2 || cy == 3)
                    {
                        for (int x = 0; x < w; x++)
                        {
                            int gx = ox + x, cx = gx % Step;
                            if (cx != 2 && cx != 3) continue;
                            float d;
                            switch (side)
                            {
                                case 0: d = gy; break;
                                case 2: d = sh - 1 - gy; break;
                                case 1: d = sw - 1 - gx; break;
                                default: d = gx; break;
                            }
                            float k = 1 - Math.Min(1, d / depth);
                            if (k <= 0) continue;
                            float u = side % 2 == 0 ? (float)gx / sw : (float)gy / sh;
                            float a = 0.593f * (float)Math.Pow(k, 1.4) * (0.25f + 0.75f * Wave(side, u, phase));
                            int A = (int)(a * 255 + 0.5f);
                            row[x] = (A << 24) | (A << 16) | (A << 8) | A;
                        }
                    }
                    System.Runtime.InteropServices.Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, w);
                }
            }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }
    }

    // 底边两个角漫上来的一大团光（照参考设计）。left: 左下角，否则右下角。
    static class GlowCorner
    {
        public static Bitmap Render(int w, int h, bool left)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            var row = new int[w];
            var acc = Color.FromArgb(62, 172, 248);
            var haze = Draw.Mix(acc, Color.White, 0.55f);
            var c0 = Draw.Mix(acc, haze, 0.2f);
            // 按到角的（椭圆）距离先算一张表，逐点只查表
            const int N = 2048;
            var lut = new int[N + 1];
            for (int i = 0; i <= N; i++)
            {
                float r = i / (float)N; // 0 角上，1 光团外沿
                Color col; float a;
                if (r < 0.45f) { float f = r / 0.45f; col = Draw.Mix(c0, haze, f); a = 0.40f * (0.80f + (0.34f - 0.80f) * f); }
                else { float f = (r - 0.45f) / 0.55f; col = haze; a = 0.40f * 0.34f * (1 - f) * (1 - f); }
                int A = (int)(a * 255 + 0.5f);
                lut[i] = (A << 24) | ((col.R * A / 255) << 16) | ((col.G * A / 255) << 8) | (col.B * A / 255);
            }
            lut[N] = 0;
            try
            {
                for (int y = 0; y < h; y++)
                {
                    float dy = (h - 1 - y) / (float)h;
                    float dy2 = dy * dy;
                    for (int x = 0; x < w; x++)
                    {
                        float dx = (left ? x : w - 1 - x) / (float)w;
                        float r = (float)Math.Sqrt(dx * dx + dy2);
                        row[x] = r >= 1 ? 0 : lut[(int)(r * N)];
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
        public string CountText = "已送出 0 条";
        public string Last = "";     // 最近送出：对话名 · 时间
        public string Status = "等着排队消息";
        public string KeyHint = "";  // 「也可以按 … 解锁」，按实际设置的快捷键生成；没设快捷键就不显示
        public string Waiting = "";  // 有对话在等你批准时的提示（只提示，不点）
        public string Decisions = ""; // Claude/Codex 托管期间替你做的选择数，例如「替你做了 2 个选择，有 1 件事等你」
        public LockStyle Style;
        public bool Saver;             // 只当屏保：不显示送了几条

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
        // 解锁密码：设了以后，过了刚进托管的余地，按住解锁换成输密码
        public event Action<int> PinKey;
        readonly PinGate pin;
        readonly Kit kit = new Kit();
        readonly float[] fill = new float[PinGate.MaxLen];
        float cardTop, lift;           // 卡片在窗口里的位置；展开小键盘时往上让多少，免得出屏幕
        // 额度：有的话卡片变宽、整张居中；展开小键盘时让出位置
        List<QuotaView> quota = new List<QuotaView>();
        QuotaDraw.Block block;
        string quotaSig = "", updated = "";
        float quotaH;                  // 这一块眼下多高（逻辑像素），内容变了慢慢变过去
        readonly Rectangle screenRect;
        float shake, pinT, padT;       // 输错抖动、换成密码、小键盘展开
        bool pad, wrong;               // 小键盘开着没有（默认收起，用键盘敲）
        int slots;
        const int BaseH = 178, PadH = 212;

        // 正按着解锁时到点也让它按完；已经开始敲数字就先换过去
        bool PinMode { get { return pin.Enabled && (pin.Entry.Length > 0 || (pin.Required && !pressing && !done)); } }
        DateTime lastTick = DateTime.Now;

        public UnlockPanel(Rectangle screen, float scale, LockStyle style, PinGate pin) : base(false, true)
        {
            Style = style;
            this.pin = pin;
            theme = Theme.Menu(style == LockStyle.Dark || !Native.AppsLight());
            s = scale;
            screenRect = screen;
            Arrange();
            slots = Math.Max(PinGate.MinLen, pin.Len);
            pinT = PinMode ? 1 : 0;
            kit.S = s;
            kit.Click += k =>
            {
                if (k == "pad") { pad = !pad; Kick(); return; }
                int? n = PinUi.KeyOf(k, "n");
                var pk = PinKey;
                if (n != null && pk != null) pk(n.Value);
            };
            anim.Tick += (o, e) => Step();
            MouseMove += (o, e) => { hover = button.Contains(e.Location); kit.Mouse(e.Location, false, false); Kick(); };
            MouseLeave += (o, e) => { hover = false; pressing = false; kit.Leave(); Kick(); };
            MouseDown += (o, e) =>
            {
                if (e.Button != MouseButtons.Left || done) return;
                kit.Mouse(e.Location, true, false);
                if (button.Contains(e.Location) && !PinMode) { pressing = true; Capture = true; }
                Kick();
            };
            MouseUp += (o, e) => { pressing = false; Capture = false; if (e.Button == MouseButtons.Left) kit.Mouse(e.Location, false, true); Kick(); };
        }

        // 按有没有额度、有没有密码算窗口大小；卡片在里面怎么放看 CardRect
        void Arrange()
        {
            var b = screenRect;
            float padH = pin.Enabled ? PadH * s : 0;
            if (quota.Count == 0 && quotaH <= 0)
            {
                int w = (int)(380 * s) + Margin * 2;
                float top = b.Height * 0.62f - BaseH * s / 2;
                lift = Math.Max(0, top + BaseH * s + padH + 20 * s - b.Height);
                cardTop = Margin + lift;
                int h = (int)(BaseH * s + padH + lift) + Margin * 2;
                Bounds = new Rectangle(b.Left + (b.Width - w) / 2, b.Top + (int)(top - lift) - Margin, w, h);
                return;
            }
            int qw = (int)((block.W + 44) * s) + Margin * 2;
            int qh = (int)(BaseH * s + Math.Max(padH, Math.Max(quotaH, block.H > 0 ? block.H + 14 : 0) * s)) + Margin * 2;
            Bounds = new Rectangle(b.Left + (b.Width - qw) / 2, b.Top + (b.Height - qh) / 2, qw, qh);
        }

        RectangleF CardRect(float pe)
        {
            if (quotaH <= 0) return new RectangleF(Margin, cardTop - lift * pe, Width - Margin * 2, (BaseH + PadH * pe) * s);
            float h = (BaseH + quotaH * (1 - pe) + PadH * pe) * s;
            return new RectangleF(Margin, (Height - h) / 2, Width - Margin * 2, h);
        }

        public void SetQuota(List<QuotaView> views, string updatedText)
        {
            string sig = QuotaText.Signature(views);
            if (sig == quotaSig && updatedText == updated) return;
            quotaSig = sig; updated = updatedText;
            quota = views;
            var was = block;
            block = QuotaDraw.Measure(views, screenRect.Width / s * 0.92f - 44, screenRect.Height / s * 0.94f - BaseH - 14);
            if (views.Count == 0) block.W = was.W; // 收起途中宽度先不变
            if (!Visible01) { quotaH = QuotaTo; if (quotaH <= 0) block = new QuotaDraw.Block(); }
            Arrange();
            if (Visible01) Kick(); // 收着的时候不用画，弹出来时会画
        }
        float QuotaTo { get { return quota.Count == 0 ? 0 : block.H + 14; } }

        internal void PreviewQuota(bool dark, float padOpen) { theme = Theme.Menu(dark); shown = target = 1; pad = padOpen > 0; padT = padOpen; pinT = pad ? 1 : pinT; Render(); }

        internal void Preview(bool dark, float h, bool press, float hov)
        {
            theme = Theme.Menu(dark); shown = 1; target = 1; hold = h; pressing = press; hoverT = hov;
            Render();
        }

        // 预览密码面板：敲了几位、小键盘开没开、是不是刚输错
        internal void PreviewPin(bool dark, int typed, bool showPad, bool bad, string hoverKey)
        {
            theme = Theme.Menu(dark); shown = target = 1; pinT = 1;
            pad = showPad; padT = pad ? 1 : 0; wrong = bad; shake = bad ? 0.6f : 0;
            for (int i = 0; i < fill.Length; i++) fill[i] = i < typed ? 1 : 0;
            if (hoverKey != null) kit[hoverKey].HoverT = 1;
            Render();
        }

        public bool PadOpen { get { return pad; } set { pad = value; padT = value ? 1 : 0; } }

        public void PinPressed(PinResult r)
        {
            if (r == PinResult.Ok) done = true;
            if (r == PinResult.Wrong) shake = 1;
            wrong = r == PinResult.Wrong && pin.WaitSeconds == 0;
            Kick();
        }

        // 倒计时在走或该换成密码了：面板亮着才重画
        int lastSecond = -1;
        public void Tick()
        {
            if (!pin.Enabled || !Visible01) return;
            int sec = pin.FreeSeconds * 1000 + pin.WaitSeconds;
            if (sec != lastSecond) { lastSecond = sec; Kick(); }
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
            float pm = Kit.Toward(pinT, PinMode || (done && pinT > 0.5f) ? 1 : 0, dt / 0.2f), pd = Kit.Toward(padT, pad && pinT > 0 ? 1 : 0, dt / 0.2f);
            if (pm != pinT || pd != padT) { pinT = pm; padT = pd; moving = true; }
            moving |= kit.Step(dt);
            if (quotaH != QuotaTo)
            {
                quotaH = Kit.Toward(quotaH, QuotaTo, dt / 0.2f * Math.Max(60, Math.Abs(QuotaTo - quotaH)));
                if (quotaH <= 0) block = new QuotaDraw.Block();
                Arrange();
                moving = true;
            }
            moving |= PinUi.Step(fill, done ? slots : pin.Entry.Length, ref shake, dt);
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
                kit.T = theme; kit.Rise = (1 - e) * 10 * s; kit.BeginFrame();
                float pe = Draw.Ease(padT), me = Draw.Ease(pinT);
                var card = CardRect(pe);
                float rad = 18 * s;
                Draw.Shadow(g, card, rad, 22 * s, theme.Dark ? 0.55f : 0.22f, 6 * s);
                Draw.Fill(g, card, rad, theme.Panel);
                Draw.Stroke(g, RectangleF.Inflate(card, -0.5f, -0.5f), rad, theme.PanelBorder, 1);

                float padX = 22 * s;
                using (var title = new Font("Microsoft YaHei UI", 15f * s, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var body = new Font("Microsoft YaHei UI", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var small = new Font("Microsoft YaHei UI", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var btnF = new Font("Microsoft YaHei UI", 14f * s, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    // 第一行：圆点 + 托管中 ………… 已送出 N 条
                    var row1 = new RectangleF(card.Left + padX, card.Top + 18 * s, card.Width - padX * 2, 24 * s);
                    float dot = 8 * s;
                    Draw.Fill(g, new RectangleF(row1.Left, row1.Top + (row1.Height - dot) / 2, dot, dot), dot / 2, theme.Accent);
                    string mode = Saver ? "屏保中" : Style == LockStyle.Dark ? "暗屏托管中" : "蓝光托管中";
                    Draw.Text(g, mode, title, theme.Text, new RectangleF(row1.Left + dot + 8 * s, row1.Top, row1.Width, row1.Height), StringAlignment.Near);
                    if (!Saver) Draw.Text(g, CountText, body, theme.Sub, row1, StringAlignment.Far);

                    // 第二行：最近一条 / 当前在干什么
                    var row2 = new RectangleF(row1.Left, row1.Bottom + 6 * s, row1.Width, 20 * s);
                    string line2 = string.IsNullOrEmpty(Last) ? Status : "最近：" + Last + "　·　" + Status;
                    if (Saver) line2 = "正在运行的程序不受影响";
                    else if (!string.IsNullOrEmpty(Decisions)) line2 = Decisions + "　·　" + Status;
                    Color c2 = theme.Sub;
                    if (!string.IsNullOrEmpty(Waiting)) { line2 = Waiting; c2 = theme.Dark ? Color.FromArgb(240, 190, 90) : Color.FromArgb(176, 110, 0); }
                    Draw.Text(g, line2, small, c2, row2, StringAlignment.Near);

                    // 按住解锁
                    float qh = quotaH * (1 - pe) * s;
                    if (qh > 1 && quota.Count > 0)
                    {
                        var qr = new RectangleF(card.Left + padX, row2.Bottom + 14 * s, card.Width - padX * 2, qh);
                        var st = g.Save();
                        g.SetClip(qr, CombineMode.Intersect);
                        QuotaDraw.Panel(g, quota, block, updated, qr, theme, s, Math.Max(0, 1 - pe * 2));
                        g.Restore(st);
                    }
                    button = new RectangleF(card.Left + padX, row2.Bottom + 16 * s + qh, card.Width - padX * 2, 46 * s);
                    var bAbs = button; bAbs.Offset(0, (1 - e) * 10 * s); button = bAbs; // 命中区跟着位移
                    var b = new RectangleF(button.Left, button.Top - (1 - e) * 10 * s, button.Width, button.Height);
                    float br = b.Height / 2;
                    var row4 = new RectangleF(card.Left + padX, b.Bottom + 10 * s, card.Width - padX * 2, 18 * s);
                    if (me > 0) RenderPin(g, card, b, row4, me, pe, small);
                    if (me >= 1) button = RectangleF.Empty;
                    else {
                    // 换成密码时，按钮原地淡出
                    Color baseC = Draw.Mix(theme.Card, pressing ? theme.CardDown : theme.CardHover, hoverT);
                    if (me <= 0) Draw.Fill(g, b, br, baseC);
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
                    Draw.Text(g, label, btnF, Draw.Alpha(lc, 1 - me), b, StringAlignment.Center);
                    int free = pin.FreeSeconds;
                    string h4 = free > 0 ? free + " 秒内不用密码，之后要输密码才能解锁" : KeyHint;
                    if (!string.IsNullOrEmpty(h4)) Draw.Text(g, h4, small, Draw.Alpha(theme.Faint, 1 - me), row4, StringAlignment.Center);
                    }
                }
                // 暗屏时整块面板只亮到七成，半夜不晃眼
                Push(bmp, (byte)(255 * e * (Style == LockStyle.Dark ? 0.72f : 1f)));
            }
        }

        void RenderPin(Graphics g, RectangleF card, RectangleF b, RectangleF row4, float me, float pe, Font small)
        {
            int wait = pin.WaitSeconds;
            kit.DimK = 1;
            Draw.Fill(g, b, b.Height / 2, theme.Card);
            kit.DimK = me;
            PinUi.Dots(g, kit, b, slots, fill, shake);
            PinUi.Toggle(g, kit, "pad", new RectangleF(b.Right - 41 * s, b.Top + 5 * s, 36 * s, 36 * s), pe);
            string hint = done ? "已解锁" : wait > 0 ? "连错 5 次，等 " + wait + " 秒再试" :
                wrong ? "密码不对，还能试 " + pin.FailsLeft + " 次" : pad ? "点数字，或直接敲键盘" : "敲键盘输密码；没键盘就点右边的小键盘";
            Draw.Text(g, hint, small, kit.Dm(!done && (wait > 0 || wrong) ? theme.Danger : theme.Sub), row4, StringAlignment.Center);
            if (pe > 0)
            {
                kit.DimK = me * pe;
                var st = g.Save();
                g.SetClip(card, CombineMode.Intersect);
                using (var num = new Font("Segoe UI", 17 * s, FontStyle.Regular, GraphicsUnit.Pixel))
                    PinUi.Pad(g, kit, "n", new RectangleF(b.Left, row4.Bottom + 12 * s, b.Width, 196 * s), num, small, pad && wait == 0 && !done);
                g.Restore(st);
            }
            kit.DimK = 1;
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
        // 到点自动换形态时用：慢慢淡入淡出，不亮屏、不弹面板
        public float EnterSeconds = 0.35f, LeaveSeconds = 0.3f;
        public bool QuietStart;

        readonly List<Catcher> catchers = new List<Catcher>();
        readonly List<GlowEdge> edges = new List<GlowEdge>();
        readonly List<int> edgeSide = new List<int>();     // 0-3 四条边光，4/5 底角光团，6-13 点阵（6 + 边*2 + 哪一张）
        readonly List<Rectangle> edgeScreen = new List<Rectangle>();
        readonly UnlockPanel panel;
        QuotaStrip strip;   // 暗屏上常驻的额度，那行小字也跟着它走
        List<QuotaView> stripViews;
        readonly Timer timer = new Timer { Interval = 33 };
        readonly DateTime start = DateTime.Now;
        DateTime lastActivity = DateTime.MinValue;
        float awake;        // 0 安静，1 被鼠标唤醒
        float enter;        // 进场 0..1
        bool leaving;
        float leave = 0;
        string count = "已送出 0 条";
        Catcher primary;

        // 暗屏：安静时 95% 黑，唤醒后 62% 黑。蓝光：盖子几乎全透明（只为挡点击）。
        const double DarkQuiet = 0.95, DarkAwake = 0.62, DarkNight = 254 / 255.0, GlowCover = 1 / 255.0 + 0.001;
        const double Breathe = 2.9; // 呼吸一轮的秒数，照参考设计

        public event Action<int> PinKey;
        readonly PinGate pin;

        // 睡觉时段：暗屏全黑，不显示额度和小字，动鼠标照样出面板。差一点不到全不透明，免得下面的程序以为自己被完全挡住。
        public bool Night;
        float nightK = -1;

        public LockScreen(LockStyle style, string keyHint, PinGate pin)
        {
            Style = style;
            this.pin = pin;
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
                    // 光带深度照参考设计：底边最深、顶边次之、左右窄（占短边的比例）
                    int sh = Math.Min(b.Width, b.Height);
                    int dTop = (int)(sh * 0.20f), dBottom = (int)(sh * 0.26f), dSide = (int)(sh * 0.14f);
                    int cw = (int)(b.Width * 0.32f), ch = (int)(b.Height * 0.52f);
                    // 点阵铺多深（占短边）：上 0.20、右 0.10、下 0.28、左 0.10。先建的在下面：点阵 → 底角 → 四边。
                    float[] dotReach = { 0.20f, 0.10f, 0.28f, 0.10f };
                    for (int dn = 0; dn < 8; dn++)
                    {
                        int ds = dn / 2, dd = (int)(sh * dotReach[ds]);
                        Rectangle r;
                        switch (ds)
                        {
                            case 0: r = new Rectangle(b.Left, b.Top, b.Width, dd); break;
                            case 2: r = new Rectangle(b.Left, b.Bottom - dd, b.Width, dd); break;
                            case 1: r = new Rectangle(b.Right - dd, b.Top, dd, b.Height); break;
                            default: r = new Rectangle(b.Left, b.Top, dd, b.Height); break;
                        }
                        edges.Add(new GlowEdge { Bounds = r });
                        edgeSide.Add(6 + dn);
                        edgeScreen.Add(b);
                    }
                    foreach (int side in new[] { 4, 5, 0, 1, 2, 3 })
                    {
                        Rectangle r;
                        switch (side)
                        {
                            case 0: r = new Rectangle(b.Left, b.Top, b.Width, dTop); break;
                            case 2: r = new Rectangle(b.Left, b.Bottom - dBottom, b.Width, dBottom); break;
                            case 1: r = new Rectangle(b.Right - dSide, b.Top, dSide, b.Height); break;
                            case 3: r = new Rectangle(b.Left, b.Top, dSide, b.Height); break;
                            case 4: r = new Rectangle(b.Left, b.Bottom - ch, cw, ch); break;  // 左下角光团
                            default: r = new Rectangle(b.Right - cw, b.Bottom - ch, cw, ch); break; // 右下角光团
                        }
                        var g = new GlowEdge { Bounds = r };
                        edges.Add(g);
                        edgeSide.Add(side);
                        edgeScreen.Add(b);
                    }
                }
            }
            if (primary == null) primary = catchers[0];
            var scr = Screen.FromPoint(Cursor.Position).Bounds;
            panel = new UnlockPanel(scr, LayeredWindow.ScaleAt(new Point(scr.Left + scr.Width / 2, scr.Top + scr.Height / 2)), style, pin) { KeyHint = keyHint };
            panel.PinKey += k => { var h = PinKey; if (h != null) h(k); };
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
                int side = edgeSide[i];
                var sb = edgeScreen[i];
                Bitmap bmp;
                if (side >= 6)
                {
                    int ds = (side - 6) / 2;
                    bmp = GlowDots.Render(g.Width, g.Height, ds, ds % 2 == 0 ? g.Height : g.Width,
                        (side - 6) % 2 == 0 ? 0f : (float)(Math.PI / 1.8), g.Left - sb.Left, g.Top - sb.Top, sb.Width, sb.Height);
                }
                else if (side >= 4) bmp = GlowCorner.Render(g.Width, g.Height, side == 4);
                else bmp = GlowEdge.Render(g.Width, g.Height, side, side % 2 == 0 ? g.Height : g.Width, s);
                using (bmp) g.Push(bmp, 0);
            }
            panel.CreateControl();
            UpdateQuiet();
            timer.Start();
            KeepOnTop();
            // 一进来先亮着：蓝光显示面板；暗屏先是半暗的灰、面板浮着，6 秒后慢慢暗到几乎全黑，之后动鼠标只浮出面板。
            if (QuietStart) return;
            if (Style == LockStyle.Dark) awake = 1;
            Wake();
        }

        // 额度的字变了、换了样式时调用；没变就什么也不做
        public void SetQuota(QuotaMode mode, List<QuotaView> views, string updated)
        {
            if (mode == QuotaMode.Off) views = new List<QuotaView>();
            panel.SetQuota(views, updated);
            if (Style != LockStyle.Dark || (mode != QuotaMode.Text && mode != QuotaMode.Ring)) return;
            if (strip == null) strip = new QuotaStrip(Screen.PrimaryScreen.Bounds, primary.Scale, mode == QuotaMode.Ring);
            stripViews = views;
            UpdateQuiet();
        }
        internal double Cover { get { return primary.Opacity; } }
        internal float QuietK { get { return primary.QuietK; } }
        internal QuotaStrip Strip { get { return strip; } }

        public void Wake()
        {
            lastActivity = DateTime.Now;
            if (!leaving) panel.ShowPanel();
            UpdatePointer();
        }

        // 暗屏：指针跟着解锁面板走，面板在就看得见，面板淡完就藏起来。蓝光屏幕本来就看得见，不藏。
        void UpdatePointer()
        {
            bool show = Style != LockStyle.Dark || leaving || panel.Visible01 || (DateTime.Now - lastActivity).TotalSeconds < 6;
            foreach (var c in catchers) c.Pointer = show;
        }
        internal bool PointerHidden { get { return catchers.TrueForAll(c => c.Cursor == Catcher.Blank); } }
        internal bool PointerShown { get { return catchers.TrueForAll(c => c.Cursor == Cursors.Default); } }
        internal bool PanelShown { get { return panel.Visible01; } }

        // 自动发的「继续」单独算；没发过就不显示，免得多一串 0。
        internal static string Counts(int sent, int continued, int recovered)
        {
            return "已送出 " + sent + " 条" + (continued == 0 ? "" : " · 继续 " + continued + " 次 · 恢复 " + recovered + " 次");
        }

        public void SetCount(string text, string last)
        {
            count = text;
            panel.CountText = text;
            if (last != null) panel.Last = last;
            panel.Kick();
            UpdateQuiet();
        }

        // 换形态时把上一个画面的数字接过来
        public void CopyFrom(LockScreen o)
        {
            count = o.count;
            panel.CountText = o.panel.CountText; panel.Last = o.panel.Last; panel.Status = o.panel.Status;
            panel.PadOpen = o.panel.PadOpen;
            panel.Decisions = o.panel.Decisions; panel.Waiting = o.panel.Waiting;
            UpdateQuiet();
        }

        public void PinPressed(PinResult r) { panel.PinPressed(r); Wake(); }
        public bool Saver { set { panel.Saver = value; UpdateQuiet(); } }
        public void SetStatus(string s) { panel.Status = s; panel.Kick(); }
        public void SetDecisions(string s) { s = s ?? ""; if (panel.Decisions == s) return; panel.Decisions = s; panel.Kick(); }
        public void SetWaiting(string s) { if (panel.Waiting == s) return; panel.Waiting = s ?? ""; panel.Kick(); if (!string.IsNullOrEmpty(s)) Wake(); }

        void UpdateQuiet()
        {
            if (Style != LockStyle.Dark) return;
            primary.QuietText = panel.Saver ? "屏保中" : "托管中 · " + count;
            if (strip != null) { strip.Set(stripViews, stripViews.Count > 0 ? primary.QuietText : ""); primary.QuietHidden = !strip.Empty; }
            primary.Invalidate();
        }

        public void KeepOnTop()
        {
            foreach (var c in catchers)
                if (c.IsHandleCreated) Native.SetWindowPos(c.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            if (strip != null) strip.KeepOnTop();
            foreach (var g in edges) g.KeepOnTop();
            panel.KeepOnTop();
        }

        // 解锁：盖子和光一起淡出 0.3 秒，然后关掉。
        public void Leave(Action done)
        {
            leaving = true;
            UpdatePointer();
            panel.HidePanel();
            leaveDone = done;
        }
        Action leaveDone;

        int topTick;
        DateTime lastTick = DateTime.MinValue;
        readonly Random rng = new Random();
        void Tick()
        {
            double t = (DateTime.Now - start).TotalSeconds;
            // 按真实经过的时间算进度：电脑忙时计时器会掉帧，写死 33 毫秒会让 3 秒的换形态拖得更久
            var nowT = DateTime.Now;
            float dt = lastTick == DateTime.MinValue ? 0.033f : (float)Math.Min(0.25, Math.Max(0, (nowT - lastTick).TotalSeconds));
            lastTick = nowT;
            enter = Math.Min(1, enter + dt / EnterSeconds);
            if (leaving) leave = Math.Min(1, leave + dt / LeaveSeconds);
            float vis = Draw.Ease(enter) * (1 - Draw.Ease(leave));

            bool recent = (DateTime.Now - lastActivity).TotalSeconds < 6;
            // 屏幕只在刚打开的 6 秒里是灰的；之后动鼠标只叫出面板，屏幕保持黑。
            float aw = !QuietStart && (DateTime.Now - start).TotalSeconds < 6 ? 1 : 0;
            awake += Math.Sign(aw - awake) * Math.Min(Math.Abs(aw - awake), dt / (aw > awake ? 0.4f : 2.5f));
            // 敲到一半走开：面板收起时把没输完的清掉
            if (!recent && panel.Visible01 && !leaving) { pin.ClearEntry(); panel.HidePanel(); }
            panel.Tick();
            UpdatePointer();
            // 解锁面板在就让开，等它收完再回来
            if (strip != null) strip.Step(!Night && !leaving && !panel.Visible01 && awake < 0.5f && enter >= 1, dt);

            if (Style == LockStyle.Dark)
            {
                float nk = nightK < 0 ? (Night ? 1 : 0) : Kit.Toward(nightK, Night ? 1 : 0, dt / 2f); // 到点了用 2 秒慢慢变
                if (nk != nightK) { nightK = nk; primary.QuietK = 1 - nk; primary.Invalidate(); }
                double quiet = DarkQuiet + (DarkNight - DarkQuiet) * nk;
                double op = (quiet + (DarkAwake - quiet) * Draw.Ease(awake)) * vis;
                foreach (var c in catchers) if (Math.Abs(c.Opacity - op) > 0.002) c.Opacity = op;
            }
            else
            {
                foreach (var c in catchers) if (c.Opacity < GlowCover) c.Opacity = GlowCover;
                // 照参考设计轮流呼吸：底边和两个底角涌起来时左右变淡，退下去时左右最亮
                float w = (float)((1 - Math.Cos(t * Math.PI * 2 / Breathe)) / 2);
                w = w * w * (3 - 2 * w);
                // 点阵跟着光走但反着来：哪条边的光退下去，那里就浮出一片白点；两张错开的图 5 秒一轮交替。
                float hv = 0.2f + 0.8f * (1 - w), sv = 0.15f + 0.7f * w;
                float x = (float)((1 - Math.Cos(t * Math.PI * 2 / 5.0)) / 2);
                x = x * x * (3 - 2 * x);
                for (int i = 0; i < edges.Count; i++)
                {
                    float k;
                    int sd = edgeSide[i];
                    if (sd >= 6)
                    {
                        int ds = (sd - 6) / 2;
                        float dots = ds == 0 ? hv * 0.8f : ds == 2 ? hv : sv;
                        k = Math.Min(1, dots * 0.55f) * ((sd - 6) % 2 == 0 ? 1 - x : x);
                        edges[i].SetAlpha((byte)(255 * k * vis));
                        continue;
                    }
                    switch (sd)
                    {
                        case 0: k = 0.28f + 0.72f * w; break;   // 顶边
                        case 2: k = 0.18f + 0.82f * w; break;   // 底边
                        case 1: case 3: k = 1 - 0.30f * w; break; // 左右
                        default: k = 0.15f + 0.85f * w; break;  // 底角光团
                    }
                    edges[i].SetAlpha((byte)(255 * k * vis));
                }
            }

            if (++topTick % 60 == 0 && !leaving) KeepOnTop(); // 正在退场的旧层不再抢最上面，免得盖住新层的面板 // 每 2 秒确认一次自己在最上面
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
            if (strip != null) strip.Dispose();
            panel.Dispose();
        }
    }
}
