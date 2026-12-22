using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 一套配色：亮暗两套，跟系统「应用」主题走。
    class Theme
    {
        public bool Dark;
        public Color Panel, PanelBorder, Text, Sub, Faint, Accent, AccentText, Card, CardHover, CardDown, Track, Knob, Divider, KeyCap, KeyText, Danger, Shadow;
        public Color Pop, Well, Pill, Good, Warn; // 只有主窗口用：弹出列表、分段槽、选中块、状态点

        public static readonly Color Blue = Color.FromArgb(74, 144, 255); // 蓝光、强调色

        public static Theme Current(bool forceDark = false)
        {
            return (forceDark || !Native.AppsLight()) ? DarkTheme() : LightTheme();
        }

        public static Theme Light() { return LightTheme(); }

        // 小菜单：说明字也用主窗口那档更清楚的灰
        public static Theme Menu(bool dark)
        {
            var t = dark ? DarkTheme() : LightTheme();
            t.Sub = t.Faint = Window(dark).Sub;
            return t;
        }

        // 主窗口的一套：次要文字只有一档灰，对底色的对比都在 4.5:1 以上
        public static Theme Window(bool dark)
        {
            var t = dark ? DarkTheme() : LightTheme();
            t.Good = Color.FromArgb(53, 181, 106);
            t.Warn = dark ? Color.FromArgb(236, 172, 52) : Color.FromArgb(214, 140, 16);
            if (dark)
            {
                t.Panel = Color.FromArgb(255, 27, 29, 36); t.PanelBorder = Color.FromArgb(34, 255, 255, 255);
                t.Text = Color.FromArgb(240, 242, 247); t.Sub = t.Faint = Color.FromArgb(196, 202, 214);
                t.Card = Color.FromArgb(255, 37, 40, 49); t.Divider = Color.FromArgb(22, 255, 255, 255);
                t.KeyCap = Color.FromArgb(255, 52, 57, 69); t.CardHover = Color.FromArgb(255, 65, 71, 87); t.CardDown = Color.FromArgb(255, 45, 49, 60);
                t.Track = Color.FromArgb(255, 74, 80, 94); t.Accent = Color.FromArgb(76, 141, 255); t.KeyText = t.Text;
                t.Pop = Color.FromArgb(248, 46, 50, 62); t.Well = Color.FromArgb(255, 27, 30, 38); t.Pill = Color.FromArgb(255, 75, 82, 99);
            }
            else
            {
                t.Panel = Color.FromArgb(255, 243, 244, 250); t.PanelBorder = Color.FromArgb(30, 20, 26, 44);
                t.Text = Color.FromArgb(27, 31, 42); t.Sub = t.Faint = Color.FromArgb(86, 93, 107);
                t.Card = Color.White; t.Divider = Color.FromArgb(20, 20, 26, 44);
                t.KeyCap = Color.FromArgb(255, 238, 240, 246); t.CardHover = Color.FromArgb(255, 226, 230, 240); t.CardDown = Color.FromArgb(255, 212, 218, 231);
                t.Track = Color.FromArgb(255, 195, 200, 211); t.Accent = Color.FromArgb(36, 104, 232); t.KeyText = t.Text;
                t.Pop = Color.FromArgb(252, 255, 255, 255); t.Well = Color.FromArgb(255, 233, 236, 244); t.Pill = Color.White;
            }
            return t;
        }

        static Theme DarkTheme()
        {
            return new Theme
            {
                Dark = true,
                Panel = Color.FromArgb(250, 30, 33, 39),
                PanelBorder = Color.FromArgb(38, 255, 255, 255),
                Text = Color.FromArgb(242, 244, 247),
                Sub = Color.FromArgb(154, 163, 175),
                Faint = Color.FromArgb(110, 118, 130),
                Accent = Color.FromArgb(74, 144, 255),
                AccentText = Color.White,
                Card = Color.FromArgb(255, 39, 43, 51),
                CardHover = Color.FromArgb(255, 48, 53, 63),
                CardDown = Color.FromArgb(255, 35, 39, 46),
                Track = Color.FromArgb(255, 64, 70, 81),
                Knob = Color.White,
                Divider = Color.FromArgb(28, 255, 255, 255),
                KeyCap = Color.FromArgb(255, 54, 60, 71),
                KeyText = Color.FromArgb(200, 208, 218),
                Danger = Color.FromArgb(255, 120, 110),
                Shadow = Color.Black,
            };
        }

        static Theme LightTheme()
        {
            return new Theme
            {
                Dark = false,
                Panel = Color.FromArgb(252, 255, 255, 255),
                PanelBorder = Color.FromArgb(36, 0, 0, 0),
                Text = Color.FromArgb(29, 33, 41),
                Sub = Color.FromArgb(102, 110, 122),
                Faint = Color.FromArgb(150, 156, 166),
                Accent = Color.FromArgb(47, 123, 245),
                AccentText = Color.White,
                Card = Color.FromArgb(255, 243, 245, 248),
                CardHover = Color.FromArgb(255, 233, 236, 241),
                CardDown = Color.FromArgb(255, 223, 227, 233),
                Track = Color.FromArgb(255, 203, 208, 216),
                Knob = Color.White,
                Divider = Color.FromArgb(24, 0, 0, 0),
                KeyCap = Color.FromArgb(255, 255, 255, 255),
                KeyText = Color.FromArgb(80, 88, 100),
                Danger = Color.FromArgb(214, 60, 50),
                Shadow = Color.Black,
            };
        }
    }

    static class Draw
    {
        public static Color Mix(Color a, Color b, float t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        public static Color Alpha(Color c, float k)
        {
            return Color.FromArgb((int)Math.Max(0, Math.Min(255, c.A * k)), c.R, c.G, c.B);
        }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            rad = Math.Min(rad, Math.Min(r.Width, r.Height) / 2);
            if (rad <= 0.5f) { p.AddRectangle(r); return p; }
            float d = rad * 2;
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // 连续曲率的大圆角：弯得比圆弧早、过渡更柔，窗口外框用
        public static GraphicsPath Smooth(RectangleF r, float rad)
        {
            float p = rad * 1.3f, c = rad * 0.348f, L = r.Left, T = r.Top, R = r.Right, B = r.Bottom;
            var q = new GraphicsPath();
            q.AddBezier(L, T + p, L, T + c, L + c, T, L + p, T);
            q.AddBezier(R - p, T, R - c, T, R, T + c, R, T + p);
            q.AddBezier(R, B - p, R, B - c, R - c, B, R - p, B);
            q.AddBezier(L + p, B, L + c, B, L, B - c, L, B - p);
            q.CloseFigure();
            return q;
        }

        public static void Fill(Graphics g, RectangleF r, float rad, Color c)
        {
            using (var p = Round(r, rad)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        public static void Stroke(Graphics g, RectangleF r, float rad, Color c, float w)
        {
            using (var p = Round(r, rad)) using (var pen = new Pen(c, w)) g.DrawPath(pen, p);
        }

        // 柔和投影：一圈圈往外淡开的圆角矩形，便宜够用。
        public static void Shadow(Graphics g, RectangleF r, float rad, float spread, float strength, float dy)
        {
            int steps = 10;
            for (int i = steps; i >= 1; i--)
            {
                float k = i / (float)steps;
                var rr = RectangleF.Inflate(r, spread * k, spread * k);
                rr.Offset(0, dy * k);
                Fill(g, rr, rad + spread * k, Color.FromArgb((int)(strength * 255 * (1 - k) * (1 - k) / 3.2f), 0, 0, 0));
            }
        }

        // 文字在框里按字身视觉居中（不按行框），中英文都不往下沉。
        public static void Text(Graphics g, string s, Font f, Color c, RectangleF box, StringAlignment h)
        {
            using (var b = new SolidBrush(c))
            using (var fmt = new StringFormat(StringFormat.GenericTypographic))
            {
                fmt.Alignment = h;
                fmt.LineAlignment = StringAlignment.Near;
                fmt.FormatFlags |= StringFormatFlags.NoWrap;
                fmt.Trimming = StringTrimming.EllipsisCharacter;
                float lineH = f.GetHeight(g);
                float ascent = f.FontFamily.GetCellAscent(f.Style) * f.Size / f.FontFamily.GetEmHeight(f.Style);
                // 字身中心约在基线上方 0.36em，按这个对到框中线。
                float baseline = box.Top + box.Height / 2 + f.Size * 0.36f;
                float top = baseline - ascent;
                float left = box.Left;
                if (h != StringAlignment.Near)
                {
                    // 自己算起点再靠左画，才能落在整像素上；放不下时仍交给省略号处理
                    float w = Measure(g, s, f);
                    if (w <= box.Width) { left += h == StringAlignment.Center ? (box.Width - w) / 2 : box.Width - w; fmt.Alignment = StringAlignment.Near; }
                }
                // 画图形用的半像素偏移会把每一横笔摊成两行灰，字就糊了：写字时关掉，并对齐整像素
                var old = g.PixelOffsetMode;
                g.PixelOffsetMode = PixelOffsetMode.None;
                g.DrawString(s, f, b, new RectangleF((float)Math.Round(left), (float)Math.Round(top), box.Right - left + 1, lineH + 2), fmt);
                g.PixelOffsetMode = old;
            }
        }

        public static float Measure(Graphics g, string s, Font f)
        {
            using (var fmt = new StringFormat(StringFormat.GenericTypographic))
            {
                fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
                return g.MeasureString(s, f, 10000, fmt).Width;
            }
        }

        public static float Ease(float t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return 1 - (1 - t) * (1 - t) * (1 - t);
        }
    }

    // 逐像素透明的置顶窗口：圆角抗锯齿、带投影，整体透明度可单独改（渐隐不用重画）。
    class LayeredWindow : Form
    {
        readonly bool clickThrough, noActivate, app;
        byte alpha = 255;
        bool hasBitmap;

        // app：当普通窗口用，上任务栏、不置顶、能最小化
        public LayeredWindow(bool clickThrough, bool noActivate, bool app = false)
        {
            this.app = app;
            this.clickThrough = clickThrough;
            this.noActivate = noActivate;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = app;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = !app;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED;
                if (app) cp.Style |= 0x20000 | 0x80000; // WS_MINIMIZEBOX | WS_SYSMENU：点任务栏图标能收起
                else cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST;
                if (clickThrough) cp.ExStyle |= Native.WS_EX_TRANSPARENT;
                if (noActivate) cp.ExStyle |= Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return noActivate; } }

        public byte WindowAlpha { get { return alpha; } }

        // 预览/测试用：每次上传图像时把图交给它（平时为空）。
        public static Action<LayeredWindow, Bitmap> CaptureHook;

        public void Push(Bitmap bmp, byte a)
        {
            alpha = a;
            var hook = CaptureHook; if (hook != null) hook(this, bmp);
            var screenDc = Native.GetDC(IntPtr.Zero);
            var memDc = Native.CreateCompatibleDC(screenDc);
            var hBmp = bmp.GetHbitmap(Color.FromArgb(0));
            var old = Native.SelectObject(memDc, hBmp);
            try
            {
                var size = new Native.SIZE(bmp.Width, bmp.Height);
                var src = new Native.POINT(0, 0);
                var dst = new Native.POINT(Left, Top);
                var blend = new Native.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = a, AlphaFormat = 1 };
                Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
                hasBitmap = true;
            }
            finally
            {
                Native.SelectObject(memDc, old);
                Native.DeleteObject(hBmp);
                Native.DeleteDC(memDc);
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        // 只改整体透明度，不重新上传图像。
        public void SetAlpha(byte a)
        {
            if (!hasBitmap || a == alpha) return;
            alpha = a;
            var blend = new Native.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = a, AlphaFormat = 1 };
            Native.UpdateLayeredAlphaOnly(Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref blend, 2);
        }

        public void KeepOnTop()
        {
            if (IsHandleCreated)
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        public static float ScaleAt(Point p)
        {
            try
            {
                var mon = MonitorFromPoint(new Native.POINT(p.X, p.Y), 2);
                uint dx, dy;
                if (GetDpiForMonitor(mon, 0, out dx, out dy) == 0) return dx / 96f;
            }
            catch { }
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f;
        }

        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Native.POINT pt, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr mon, int type, out uint x, out uint y);
    }
}
