using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 小面板和主窗口共用的一套自绘控件：命中区、悬停/按下过渡、卡片、开关、步进框、分段条、按钮。
    class Kit
    {
        public class Item
        {
            public string Key;
            public RectangleF R;
            public float HoverT, DownT;
            public bool Hover, Down;
            public bool Enabled = true;
        }

        public readonly Dictionary<string, Item> Items = new Dictionary<string, Item>();
        public Theme T;
        public float S = 1;
        public float Rise; // 整体上浮动画的偏移（窗口坐标 = 画图坐标 + Rise）
        public float DimK = 1; // 正在画的这组控件的淡化系数
        public event Action<string> Click;

        [System.Runtime.CompilerServices.IndexerName("Get")]
        public Item this[string key]
        {
            get
            {
                Item it;
                if (!Items.TryGetValue(key, out it)) Items[key] = it = new Item { Key = key };
                return it;
            }
        }

        // 每帧开头调用：没画到的控件不该还能点
        public void BeginFrame() { foreach (var it in Items.Values) it.R = RectangleF.Empty; }

        public void Place(Item it, RectangleF r, bool enabled = true) { var hr = r; hr.Offset(0, Rise); it.R = hr; it.Enabled = enabled; }

        // 鼠标事件。onTop：压在别的控件上面的控件（比如卡片上的键帽），指着它时下面那个不算被指着
        public void Mouse(Point p, bool down, bool up, params string[] onTop)
        {
            Item top = null;
            foreach (var k in onTop) { Item t; if (Items.TryGetValue(k, out t) && t.R.Contains(p)) { top = t; break; } }
            var fire = new List<string>();
            foreach (var it in Items.Values)
            {
                bool inside = it.R.Contains(p) && (top == null || it == top);
                it.Hover = inside && it.Enabled;
                if (down) it.Down = inside && it.Enabled;
                if (up) { if (it.Down && inside && it.Enabled) fire.Add(it.Key); it.Down = false; }
            }
            var h = Click;
            if (h != null) foreach (var k in fire) h(k);
        }

        public void Leave() { foreach (var it in Items.Values) { it.Hover = false; it.Down = false; } }

        public Item At(Point p)
        {
            foreach (var it in Items.Values) if (it.R.Contains(p)) return it;
            return null;
        }

        // 推进悬停/按下过渡；返回 true 表示还在动
        public bool Step(float dt)
        {
            bool moving = false;
            foreach (var it in Items.Values)
            {
                float h = Toward(it.HoverT, it.Hover ? 1 : 0, dt / 0.12f);
                float d = Toward(it.DownT, it.Down ? 1 : 0, dt / 0.08f);
                if (h != it.HoverT || d != it.DownT) moving = true;
                it.HoverT = h; it.DownT = d;
            }
            return moving;
        }

        public static float Toward(float v, float to, float step)
        {
            if (Math.Abs(to - v) <= step) return to;
            return v + Math.Sign(to - v) * step;
        }

        public Color Dm(Color c) { return DimK >= 1 ? c : Draw.Alpha(c, DimK); }

        // 输入框类底色：暗色用键帽色；亮色键帽是白的，贴在白底上看不见，改用卡片灰再描一圈边
        public Color FieldBg { get { return T.Dark ? T.KeyCap : T.Card; } }
        public void FieldEdge(Graphics g, RectangleF r, float rad) { if (!T.Dark) Draw.Stroke(g, RectangleF.Inflate(r, -0.5f, -0.5f), rad, Dm(T.Divider), 1); }

        // 托管形态的小图标：蓝光 = 四周淡蓝边的屏幕；暗屏 = 深色屏幕里一弯月亮
        public void ModeIcon(Graphics g, RectangleF ic, bool dark)
        {
            float s = S;
            if (!dark)
            {
                Draw.Fill(g, ic, 7 * s, T.Dark ? Color.FromArgb(255, 52, 58, 68) : Color.FromArgb(255, 226, 232, 241));
                Draw.Stroke(g, RectangleF.Inflate(ic, -1.2f * s, -1.2f * s), 6 * s, Draw.Alpha(Theme.Blue, 0.85f), 2f * s);
                Draw.Stroke(g, RectangleF.Inflate(ic, -3.6f * s, -3.6f * s), 4 * s, Draw.Alpha(Theme.Blue, 0.28f), 2.4f * s);
                return;
            }
            Draw.Fill(g, ic, 7 * s, Color.FromArgb(255, 22, 24, 30));
            float m = Math.Min(ic.Width, ic.Height) * 0.39f;
            var moon = new RectangleF(ic.Left + (ic.Width - m) / 2, ic.Top + (ic.Height - m) / 2, m, m);
            using (var path = new GraphicsPath())
            using (var cut = new GraphicsPath())
            {
                path.AddEllipse(moon);
                var c2 = moon; c2.Offset(m * 0.38f, -m * 0.22f);
                cut.AddEllipse(c2);
                using (var reg = new Region(path))
                {
                    reg.Exclude(cut);
                    using (var b = new SolidBrush(Color.FromArgb(235, 210, 220, 235))) g.FillRegion(b, reg);
                }
            }
        }

        // 可点的卡片底：悬停变亮、描一圈强调色边，按下变深
        public void CardBg(Graphics g, Item it, RectangleF r, float rad)
        {
            Color bg = Draw.Mix(T.Card, T.CardHover, it.HoverT);
            bg = Draw.Mix(bg, T.CardDown, it.DownT);
            Draw.Fill(g, r, rad, bg);
            if (it.HoverT > 0) Draw.Stroke(g, RectangleF.Inflate(r, -0.5f, -0.5f), rad, Draw.Alpha(T.Accent, 0.55f * it.HoverT), 1);
        }

        // 键帽。recording：正在录这个键（边框呼吸）；clickable 为 false 时只是显示
        public void KeyCap(Graphics g, Item it, RectangleF kr, string text, bool recording, float recT, Font f, Font emptyF)
        {
            float s = S;
            bool empty = string.IsNullOrEmpty(text) && !recording;
            string kt = recording ? "请按新的快捷键" : (empty ? "未设置" : text);
            if (it != null) Place(it, RectangleF.Inflate(kr, 4 * s, 6 * s)); // 命中区比画出来的大一点，好点
            float hv = it != null ? it.HoverT : 0, dn = it != null ? it.DownT : 0;
            Color kbg = Draw.Mix(T.KeyCap, T.CardHover, hv * 0.6f);
            kbg = Draw.Mix(kbg, T.CardDown, dn);
            if (recording) kbg = Draw.Mix(kbg, Draw.Mix(T.KeyCap, T.Accent, T.Dark ? 0.22f : 0.10f), recT);
            Draw.Fill(g, kr, 6 * s, kbg);
            Color border = Draw.Mix(T.Divider, Draw.Alpha(T.Accent, 0.7f), hv);
            if (recording)
            {
                float pulse = (float)(0.55 + 0.45 * Math.Sin((DateTime.Now - DateTime.Today).TotalSeconds * Math.PI * 2 / 1.6));
                border = Draw.Mix(border, Draw.Alpha(T.Accent, pulse), recT);
            }
            Draw.Stroke(g, RectangleF.Inflate(kr, -0.5f, -0.5f), 6 * s, border, recording ? 1.5f * s : 1);
            Color tc = recording ? T.Accent : (empty ? T.Faint : T.KeyText);
            Draw.Text(g, kt, recording || empty ? emptyF : f, tc, kr, StringAlignment.Center);
        }

        public float KeyCapWidth(Graphics g, string text, bool recording, Font f, Font emptyF)
        {
            bool empty = string.IsNullOrEmpty(text) && !recording;
            string kt = recording ? "请按新的快捷键" : (empty ? "未设置" : text);
            return Draw.Measure(g, kt, recording || empty ? emptyF : f) + 16 * S;
        }

        // 一行文字 + 右边一个开关
        public void SwitchRow(Graphics g, Item it, RectangleF r, string text, float knob, Font f, float dim = 0)
        {
            float s = S;
            Place(it, r, dim < 0.5f);
            if (it.HoverT > 0) Draw.Fill(g, r, 8 * s, Draw.Alpha(T.CardHover, it.HoverT));
            Draw.Text(g, text, f, Draw.Mix(T.Text, T.Faint, dim), new RectangleF(r.Left + 6 * s, r.Top, r.Width - 60 * s, r.Height), StringAlignment.Near);
            Switch(g, new RectangleF(r.Right - 6 * s - 36 * s, r.Top + (r.Height - 20 * s) / 2, 36 * s, 20 * s), knob, it.DownT);
        }

        public void Switch(Graphics g, RectangleF tr, float knob, float downT)
        {
            float s = S, th = tr.Height, tw = tr.Width;
            float k = Draw.Ease(knob);
            Draw.Fill(g, tr, th / 2, Draw.Mix(T.Track, T.Accent, k));
            float kd = th - 4 * s;
            var kr = new RectangleF(tr.Left + 2 * s + (tw - th) * k, tr.Top + 2 * s, kd, kd);
            if (downT > 0) kr.Inflate(1.2f * s * downT, 0); // 按下时小圆点稍微压扁变宽
            Draw.Shadow(g, kr, kd / 2, 2 * s, 0.35f, 0.6f * s);
            Draw.Fill(g, kr, kd / 2, T.Knob);
        }

        // 步进框：左右两个箭头，中间是值。左半边减、右半边加。
        public void Stepper(Graphics g, Item minus, Item plus, RectangleF r, string value, Font f, bool en)
        {
            float s = S;
            Place(minus, new RectangleF(r.Left, r.Top, r.Width / 2, r.Height), en);
            Place(plus, new RectangleF(r.Left + r.Width / 2, r.Top, r.Width / 2, r.Height), en);
            float rad = 7 * s, zw = 24 * s;
            Draw.Fill(g, r, rad, Dm(FieldBg));
            FieldEdge(g, r, rad);
            for (int side = 0; side < 2; side++)
            {
                var it = side == 0 ? minus : plus;
                var z = side == 0 ? new RectangleF(r.Left + 2 * s, r.Top + 2 * s, zw, r.Height - 4 * s) : new RectangleF(r.Right - 2 * s - zw, r.Top + 2 * s, zw, r.Height - 4 * s);
                float hv = en ? it.HoverT : 0, dn = en ? it.DownT : 0;
                if (hv > 0 || dn > 0) Draw.Fill(g, z, 5 * s, Draw.Alpha(Draw.Mix(T.CardHover, T.CardDown, dn), Math.Max(hv, dn)));
                Chevron(g, z, side == 0 ? -1 : 1, Dm(Draw.Mix(T.Sub, T.Text, hv)));
            }
            Draw.Text(g, value, f, Dm(T.KeyText), new RectangleF(r.Left + zw, r.Top, r.Width - zw * 2, r.Height), StringAlignment.Center);
        }

        // 小箭头（自己画，字体里的箭头字形不可靠）。dir：-1 朝左，1 朝右
        public void Chevron(Graphics g, RectangleF z, int dir, Color c)
        {
            float s = S, cx = z.Left + z.Width / 2, cy = z.Top + z.Height / 2, a = 3.2f * s;
            using (var pen = new Pen(c, 1.6f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(pen, new[] { new PointF(cx - dir * a * 0.6f, cy - a), new PointF(cx + dir * a * 0.6f, cy), new PointF(cx - dir * a * 0.6f, cy + a) });
        }

        // 分段选择条。pos：选中块的位置（可以是小数，用来做滑动）
        public void Segmented(Graphics g, string keyPrefix, RectangleF tr, string[] names, float pos, Font f, bool en)
        {
            float s = S;
            Draw.Fill(g, tr, 9 * s, Dm(FieldBg));
            FieldEdge(g, tr, 9 * s);
            int n = names.Length;
            float sw = tr.Width / n, inset = 3 * s;
            var thumb = new RectangleF(tr.Left + sw * pos + inset, tr.Top + inset, sw - inset * 2, tr.Height - inset * 2);
            if (en) Draw.Shadow(g, thumb, 6 * s, 3 * s, T.Dark ? 0.35f : 0.12f, 1 * s);
            Draw.Fill(g, thumb, 6 * s, Dm(T.Dark ? Color.FromArgb(255, 74, 80, 92) : Color.White));
            for (int i = 0; i < n; i++)
            {
                var it = this[keyPrefix + i];
                var r = new RectangleF(tr.Left + sw * i, tr.Top, sw, tr.Height);
                Place(it, r, en);
                float sel = Math.Max(0, 1 - Math.Abs(pos - i));
                if (en && sel < 0.5f && it.HoverT > 0) Draw.Fill(g, RectangleF.Inflate(r, -inset, -inset), 6 * s, Draw.Alpha(T.CardHover, it.HoverT * 0.8f));
                Color tc = Draw.Mix(Draw.Mix(T.Sub, T.Text, en ? it.HoverT * 0.6f : 0), T.Text, sel);
                Draw.Text(g, names[i], f, Dm(tc), r, StringAlignment.Center);
            }
        }

        // 文字按钮：平时只有字，悬停才有底
        public void TextButton(Graphics g, Item it, RectangleF r, string text, Font f, Color c)
        {
            Place(it, r);
            Color bg = Draw.Alpha(Draw.Mix(T.CardHover, T.CardDown, it.DownT), Math.Max(it.HoverT, it.DownT));
            if (bg.A > 0) Draw.Fill(g, r, 8 * S, bg);
            Draw.Text(g, text, f, c, r, StringAlignment.Center);
        }

        // 有底的普通按钮
        public void Button(Graphics g, Item it, RectangleF r, string text, Font f, bool danger = false)
        {
            Place(it, r);
            Color bg = Draw.Mix(T.Card, T.CardHover, it.HoverT);
            bg = Draw.Mix(bg, T.CardDown, it.DownT);
            Draw.Fill(g, r, 8 * S, bg);
            Draw.Stroke(g, RectangleF.Inflate(r, -0.5f, -0.5f), 8 * S, T.Dark ? T.Divider : Draw.Alpha(T.Divider, 1.4f), 1);
            Draw.Text(g, text, f, danger ? T.Danger : T.Text, r, StringAlignment.Center);
        }
    }
}
