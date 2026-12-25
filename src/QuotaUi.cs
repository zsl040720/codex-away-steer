using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 额度的画法：黑屏上常驻的一排字或一排圆环，解锁面板里的进度条。
    static class QuotaDraw
    {
        static readonly Color Name = Color.FromArgb(214, 220, 230), Value = Color.FromArgb(200, 207, 218), Dim = Color.FromArgb(150, 158, 171),
            Rail = Color.FromArgb(44, 49, 60);

        public static Color Level(int level, bool dark)
        {
            if (level == 2) return dark ? Color.FromArgb(232, 98, 92) : Color.FromArgb(214, 60, 50);
            if (level == 1) return dark ? Color.FromArgb(226, 168, 66) : Color.FromArgb(196, 126, 10);
            return dark ? Color.FromArgb(82, 150, 240) : Color.FromArgb(47, 123, 245);
        }

        static Font F(float px, bool bold = false) { return new Font("Microsoft YaHei UI", px, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel); }

        // 常驻那份的排法：放不下就换行，再放不下整体缩小
        public struct Grid { public int Cols, Rows; public float K, W, H; }
        const float CellW = 208, TextH = 74, RingH = 196, GapX = 46, GapTextY = 22, GapRingY = 30;

        public static Grid Fit(int n, bool ring, float maxW, float maxH)
        {
            var g = new Grid();
            float ch = ring ? RingH : TextH, gy = ring ? GapRingY : GapTextY;
            for (g.K = 1; ; g.K -= 0.05f)
            {
                int most = Math.Max(1, (int)((maxW / g.K + GapX) / (CellW + GapX)));
                g.Rows = (n + most - 1) / most;
                g.Cols = (n + g.Rows - 1) / g.Rows; // 各行摆匀，不留一个孤零零的
                g.W = (g.Cols * (CellW + GapX) - GapX) * g.K;
                g.H = (g.Rows * (ch + gy) - gy) * g.K;
                if ((g.H <= maxH && g.W <= maxW) || g.K <= 0.3f) return g;
            }
        }

        // 透明底的一张图；s 是屏幕缩放，maxW/maxH 是逻辑像素
        public static Bitmap Strip(List<QuotaView> views, bool ring, float s, float maxW, float maxH, string foot = "")
        {
            float footH = foot == "" ? 0 : 34;
            var fit = Fit(views.Count, ring, maxW, maxH - footH);
            float k = fit.K * s;
            var bmp = new Bitmap((int)Math.Ceiling(fit.W * s) + 4, (int)Math.Ceiling((fit.H + footH) * s) + 4, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            using (var name = F(15 * k, true))
            using (var body = F(13 * k))
            using (var small = F(12 * k))
            using (var note = F(11 * s))
            using (var big = new Font("Segoe UI", 21 * k, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                if (foot != "") Draw.Text(g, foot, note, Color.FromArgb(126, 135, 152), new RectangleF(0, bmp.Height - 20 * s, bmp.Width, 18 * s), StringAlignment.Center);
                float ch = (ring ? RingH : TextH) * k, gy = (ring ? GapRingY : GapTextY) * k, cw = CellW * k, gx = GapX * k;
                for (int i = 0; i < views.Count; i++)
                {
                    int row = i / fit.Cols, inRow = Math.Min(fit.Cols, views.Count - row * fit.Cols);
                    float x0 = 2 + (fit.Cols - inRow) * (cw + gx) / 2; // 最后一行居中
                    var r = new RectangleF(x0 + i % fit.Cols * (cw + gx), 2 + row * (ch + gy), cw, ch);
                    if (ring) Ring(g, views[i], r, k, name, body, small, big); else Words(g, views[i], r, k, name, body, small);
                }
            }
            return bmp;
        }

        static void Words(Graphics g, QuotaView v, RectangleF r, float k, Font name, Font body, Font small)
        {
            float aw = v.Age == "" ? 0 : Draw.Measure(g, v.Age, small) + 8 * k;
            Draw.Text(g, v.Name, name, Name, new RectangleF(r.Left, r.Top, r.Width - aw, 24 * k), StringAlignment.Near);
            if (aw > 0) Draw.Text(g, v.Age, small, Dim, new RectangleF(r.Left, r.Top, r.Width, 24 * k), StringAlignment.Far);
            Lines(g, v, new RectangleF(r.Left, r.Top + 27 * k, r.Width, 0), k, body, small);
        }

        static void Lines(Graphics g, QuotaView v, RectangleF r, float k, Font body, Font small)
        {
            float y = r.Top;
            foreach (var l in v.Lines)
            {
                Draw.Text(g, l.Label, body, Dim, new RectangleF(r.Left, y, 50 * k, 22 * k), StringAlignment.Near);
                Draw.Text(g, l.Percent, body, l.Level == 0 ? Value : Level(l.Level, true), new RectangleF(r.Left + 50 * k, y - 1, 46 * k, 22 * k), StringAlignment.Near);
                Draw.Text(g, l.When, small, Dim, new RectangleF(r.Left + 88 * k, y, r.Width - 88 * k, 22 * k), StringAlignment.Far);
                y += 23 * k;
            }
        }

        static void Ring(Graphics g, QuotaView v, RectangleF r, float k, Font name, Font body, Font small, Font big)
        {
            float cx = r.Left + r.Width / 2, cy = r.Top + 54 * k;
            bool any = v.Lines.Count > 0;
            QuotaLine main = any ? v.Lines[0] : null;
            if (!any) Arc(g, cx, cy, 50 * k, 6 * k, null);
            foreach (var l in v.Lines) Arc(g, cx, cy, (l.Week ? 39 : 50) * k, 6 * k, l);
            string mid = main == null || main.Percent == "" ? "–" : main.Percent;
            Draw.Text(g, mid, big, main != null && main.Level > 0 ? Level(main.Level, true) : Value, new RectangleF(cx - 40 * k, cy - 20 * k, 80 * k, 40 * k), StringAlignment.Center);
            Draw.Text(g, v.Name, name, Name, new RectangleF(r.Left, r.Top + 114 * k, r.Width, 24 * k), StringAlignment.Center);
            Lines(g, v, new RectangleF(r.Left, r.Top + 139 * k, r.Width, 0), k, body, small);
            if (v.Age != "") Draw.Text(g, v.Age, small, Dim, new RectangleF(r.Left, r.Top + (139 + v.Lines.Count * 23) * k - (v.Lines.Count == 2 ? 3 * k : 0), r.Width, 18 * k), StringAlignment.Center);
        }

        static void Arc(Graphics g, float cx, float cy, float rad, float w, QuotaLine l)
        {
            var box = new RectangleF(cx - rad, cy - rad, rad * 2, rad * 2);
            using (var pen = new Pen(Rail, w)) g.DrawEllipse(pen, box);
            if (l == null || l.Percent == "" || l.Frac <= 0) return;
            using (var pen = new Pen(Level(l.Level, true), w) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                if (l.Frac >= 1) g.DrawEllipse(pen, box);
                else g.DrawArc(pen, box, -90, Math.Max(1, 360 * l.Frac));
            }
        }

        // ---- 解锁面板里那一块。单位都是逻辑像素 ----
        const float HeadH = 26, NameH = 21, LineH = 21, GapH = 9;
        static float OneH(QuotaView v) { return NameH + v.Lines.Count * LineH + GapH; }

        // 把账号按顺序分成几列，返回最高那列的高度；starts 是每列从第几个开始
        static float Split(List<QuotaView> views, int cols, List<int> starts)
        {
            float lo = 0, sum = 0;
            foreach (var v in views) { lo = Math.Max(lo, OneH(v)); sum += OneH(v); }
            for (float h = Math.Max(lo, sum / cols); ; h += 10)
            {
                starts.Clear(); starts.Add(0);
                float y = 0;
                for (int i = 0; i < views.Count; i++)
                {
                    if (y + OneH(views[i]) > h + 0.5f) { starts.Add(i); y = 0; }
                    y += OneH(views[i]);
                }
                if (starts.Count <= cols) return h;
            }
        }

        public struct Block { public int Cols; public float W, H, K; }
        public static Block Measure(List<QuotaView> views, float maxW, float maxH)
        {
            var b = new Block { K = 1 };
            if (views.Count == 0) return b;
            var tmp = new List<int>();
            for (b.Cols = 1; ; b.Cols++)
            {
                b.W = b.Cols == 1 ? 396 : b.Cols * 320 + (b.Cols - 1) * 30;
                b.H = HeadH + Split(views, b.Cols, tmp);
                bool more = b.Cols < views.Count && b.W + 350 <= maxW;
                if (b.H <= maxH || !more) break;
            }
            b.K = Math.Min(1, Math.Min(maxH / b.H, maxW / b.W));
            b.H *= b.K; b.W *= b.K;
            return b;
        }

        public static void Panel(Graphics g, List<QuotaView> views, Block b, string updated, RectangleF r, Theme T, float s, float a)
        {
            float k = s * b.K;
            var starts = new List<int>();
            Split(views, b.Cols, starts);
            using (var name = F(13 * k, true))
            using (var small = F(12 * k))
            {
                Color text = Draw.Alpha(T.Text, a), sub = Draw.Alpha(T.Sub, a);
                Draw.Text(g, "已用额度", small, sub, new RectangleF(r.Left, r.Top, r.Width, 18 * k), StringAlignment.Near);
                Draw.Text(g, updated, small, sub, new RectangleF(r.Left, r.Top, r.Width, 18 * k), StringAlignment.Far);
                float gap = b.Cols == 1 ? 0 : 30 * k, cw = (r.Width - gap * (b.Cols - 1)) / b.Cols;
                for (int c = 0; c < starts.Count; c++)
                {
                    float x = r.Left + c * (cw + gap), y = r.Top + HeadH * k;
                    int end = c + 1 < starts.Count ? starts[c + 1] : views.Count;
                    for (int i = starts[c]; i < end; i++)
                    {
                        var v = views[i];
                        float nw = Math.Min(cw - 90 * k, Draw.Measure(g, v.Name, name) + 2 * k);
                        Draw.Text(g, v.Name, name, text, new RectangleF(x, y, nw, NameH * k), StringAlignment.Near);
                        if (v.Age != "") Draw.Text(g, v.Age, small, sub, new RectangleF(x + nw + 8 * k, y, cw - nw - 8 * k, NameH * k), StringAlignment.Near);
                        y += NameH * k;
                        foreach (var l in v.Lines)
                        {
                            var row = new RectangleF(x, y, cw, LineH * k);
                            Draw.Text(g, l.Label, small, sub, row, StringAlignment.Near);
                            float bx = x + 50 * k, bw = cw - 206 * k, bh = 5 * k, by = y + (LineH * k - bh) / 2;
                            Draw.Fill(g, new RectangleF(bx, by, bw, bh), bh / 2, Draw.Alpha(T.Track, a));
                            if (l.Percent != "" && l.Frac > 0) Draw.Fill(g, new RectangleF(bx, by, Math.Max(bh, bw * l.Frac), bh), bh / 2, Draw.Alpha(Level(l.Level, T.Dark), a));
                            Draw.Text(g, l.Percent, small, l.Level > 0 ? Draw.Alpha(Level(l.Level, T.Dark), a) : text, new RectangleF(bx + bw, y - 1, 42 * k, LineH * k), StringAlignment.Far);
                            Draw.Text(g, l.When, small, sub, row, StringAlignment.Far);
                            y += LineH * k;
                        }
                        y += GapH * k;
                    }
                }
            }
        }
    }

    // 防烧屏：每隔一阵换个位置。新位置离最近几处都尽量远，不会连着回到同一处。
    sealed class Wander
    {
        const int Remember = 8, Tries = 40;
        readonly Random rng;
        readonly List<PointF> past = new List<PointF>();
        public Wander(Random rng) { this.rng = rng; }

        // 甲在下半屏走，乙在中间一大片走；四周留一点边
        public static RectangleF Area(Size screen, SizeF size, bool ring)
        {
            float mx = screen.Width * 0.02f, my = screen.Height * 0.03f, top = ring ? my : screen.Height * 0.5f;
            top = Math.Min(top, screen.Height - my - size.Height);
            return new RectangleF(Math.Min(mx, (screen.Width - size.Width) / 2), Math.Max(0, top), Math.Max(0, screen.Width - mx * 2 - size.Width), Math.Max(0, screen.Height - my - size.Height - Math.Max(0, top)));
        }

        // 返回左上角的位置
        public PointF Next(RectangleF area)
        {
            PointF best = PointF.Empty; double most = -1;
            for (int i = 0; i < Tries; i++)
            {
                var p = new PointF(area.Left + (float)rng.NextDouble() * area.Width, area.Top + (float)rng.NextDouble() * area.Height);
                double near = double.MaxValue;
                for (int k = 0; k < past.Count; k++)
                {
                    float dx = p.X - past[k].X, dy = p.Y - past[k].Y;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    near = Math.Min(near, k == past.Count - 1 ? d : d * 1.5); // 离刚才那处最要紧
                }
                if (near > most) { most = near; best = p; }
            }
            past.Add(best);
            if (past.Count > Remember) past.RemoveAt(0);
            return best;
        }
    }

    // 暗屏上常驻的那份：只在字变了时画一次，淡入淡出和换位置都不重画。点击穿透。
    sealed class QuotaStrip : LayeredWindow
    {
        public const float Glow = 0.62f;       // 压到六成亮，半夜不晃眼
        public const float Every = 60;         // 每隔多少秒换个位置：先淡出，在新位置淡入
        public const float MaxW = 0.88f;
        public static float MaxH(bool ring) { return ring ? 0.72f : 0.36f; }
        readonly Rectangle screen;
        readonly float s;
        readonly bool ring;
        readonly Wander wander = new Wander(new Random());
        string sig;
        bool empty = true, moving;
        float vis, held;                        // 0..1 淡入淡出；在这里停了多久
        PointF at;                              // 在能走的范围里的比例，内容变大变小时不出屏
        internal int Painted, Moved;            // 测试用：真的画了几次、挪了几次

        public QuotaStrip(Rectangle screen, float s, bool ring) : base(true, true)
        {
            this.screen = screen; this.s = s; this.ring = ring;
            Bounds = new Rectangle(screen.Left, screen.Top, 1, 1);
        }

        public bool Empty { get { return empty; } }
        internal float Visibility { get { return vis; } }

        public void Set(List<QuotaView> views, string foot = "")
        {
            string next = QuotaText.Signature(views) + foot;
            if (next == sig) return;
            sig = next;
            bool first = empty;
            empty = views.Count == 0;
            if (empty) { SetAlpha(0); vis = 0; return; }
            using (var bmp = QuotaDraw.Strip(views, ring, s, screen.Width / s * MaxW, screen.Height / s * MaxH(ring), foot))
            {
                Size = bmp.Size;
                if (first) Relocate(); else Place();
                if (!Visible) Show();
                Push(bmp, (byte)(255 * Glow * Draw.Ease(vis)));
                Painted++;
            }
        }

        void Relocate()
        {
            var a = Wander.Area(screen.Size, Size, ring);
            var p = wander.Next(a);
            at = new PointF(a.Width <= 0 ? 0 : (p.X - a.Left) / a.Width, a.Height <= 0 ? 0 : (p.Y - a.Top) / a.Height);
            held = 0;
            Place();
        }

        void Place()
        {
            var a = Wander.Area(screen.Size, Size, ring);
            var p = new Point(screen.Left + (int)(a.Left + a.Width * at.X), screen.Top + (int)(a.Top + a.Height * at.Y));
            if (p != Location) Location = p;
        }

        // 解锁面板在的时候 show 是 false：让开、先不挪，回来后过几秒再接着挪
        public void Step(bool show, float dt)
        {
            if (empty) return;
            if (!show && (moving || held > Every - 8)) { moving = false; held = Math.Min(held, Every - 8); }
            if (show && !moving && vis >= 1 && (held += dt) >= Every) moving = true;
            if (moving && vis <= 0) { Relocate(); Moved++; moving = false; }
            bool on = show && !moving;
            float v = Kit.Toward(vis, on ? 1 : 0, dt / (show ? 1f : 0.15f));
            if (v != vis) { vis = v; SetAlpha((byte)(255 * Glow * Draw.Ease(vis))); }
        }
    }

    // 改昵称的输入框：真的系统输入框，中文输入法、粘贴、选字都照常
    sealed class NameEdit : Form
    {
        readonly TextBox box = new TextBox { BorderStyle = BorderStyle.None, MaxLength = 16, ImeMode = ImeMode.On };
        Action<string> done;

        public NameEdit(Rectangle at, string text, float s, Theme T, Action<string> done)
        {
            this.done = done;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None;
            BackColor = box.BackColor = Color.FromArgb(255, T.KeyCap); box.ForeColor = Color.FromArgb(255, T.Text);
            box.Font = new Font("Microsoft YaHei UI", 13 * s, FontStyle.Regular, GraphicsUnit.Pixel);
            box.Text = text;
            Bounds = at;
            Controls.Add(box);
            box.SetBounds(0, (at.Height - box.PreferredHeight) / 2, at.Width, box.PreferredHeight);
            box.KeyDown += (o, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Finish(true); }
                if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Finish(false); }
            };
            Shown += (o, e) => { Activate(); box.Focus(); box.SelectAll(); };
            Deactivate += (o, e) => Finish(true); // 点了别处就算改好
        }

        void Finish(bool save)
        {
            var d = done; done = null;
            if (d == null) return;
            d(save ? box.Text : null);
            BeginInvoke((Action)Close);
        }
    }
}
