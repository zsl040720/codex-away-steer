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

        public static readonly Color Blue = Color.FromArgb(74, 144, 255); // 蓝光、强调色

        public static Theme Current(bool forceDark = false)
        {
            return (forceDark || !Native.AppsLight()) ? DarkTheme() : LightTheme();
        }

        public static Theme Light() { return LightTheme(); }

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
                g.DrawString(s, f, b, new RectangleF(box.Left, top, box.Width, lineH + 2), fmt);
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
        readonly bool clickThrough, noActivate;
        byte alpha = 255;
        bool hasBitmap;

        public LayeredWindow(bool clickThrough, bool noActivate)
        {
            this.clickThrough = clickThrough;
            this.noActivate = noActivate;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = true;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST;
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
