using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 液态选中块：两条边各是一根弹簧，前沿硬、先冲出去，后沿软、拖在后面。单位是逻辑像素。
    sealed class Flow
    {
        float a, b, va, vb, len = 1, peek;
        bool ready;
        public float A { get { return a; } }
        public float B { get { return b; } }

        // 横着拉长时，另一个方向变细；探出去的那几像素不算拉长
        public float Thick { get { return Math.Max(0.86f, Math.Min(1.03f, 1 / (float)Math.Sqrt(Math.Max(0.5f, (b - a - peek) / len)))); } }

        public void Snap(float ta, float tb) { a = ta; b = tb; va = vb = peek = 0; len = Math.Max(1, tb - ta); ready = true; }

        const float Reach = 4, Range = 16;

        // 鼠标在紧挨着的那一项上、离选中块多近，就往那边探多少：贴边探满，离开 16 像素减到 0，中间平滑。
        // 按选中块停稳的位置算，不跟着探出去的边变，免得来回抖
        public static float Near(RectangleF cur, RectangleF next, PointF m, float scale)
        {
            if (cur.Width <= 0 || next.Width <= 0 || cur.Contains(m)) return 0;
            bool down = Math.Abs(next.Top - cur.Top) > Math.Abs(next.Left - cur.Left);
            if (down ? m.X < next.Left || m.X >= next.Right : m.Y < next.Top || m.Y >= next.Bottom) return 0;
            bool after = down ? next.Top > cur.Top : next.Left > cur.Left;
            float d = down ? (after ? m.Y - cur.Bottom : cur.Top - m.Y) : (after ? m.X - cur.Right : cur.Left - m.X);
            float t = d / (Range * scale);
            if (t < 0 || t >= 1) return 0;
            return (after ? Reach : -Reach) * (1 - t * t * (3 - 2 * t));
        }

        // lean：指着旁边那一项时往那边探出多少（负数是往前）。lo/hi 是轨道两头
        public bool Step(float ta, float tb, float lean, float lo, float hi, float dt)
        {
            if (!ready) { Snap(ta, tb); return false; }
            len = Math.Max(1, tb - ta);
            peek = Kit.Toward(peek, Math.Abs(lean), dt * 60);
            if (lean < 0) ta = Math.Max(lo, ta + lean); else tb = Math.Min(hi, tb + lean);
            if (Math.Abs(ta - a) < 0.05f && Math.Abs(tb - b) < 0.05f && Math.Abs(va) < 2 && Math.Abs(vb) < 2)
            {
                bool moved = a != ta || b != tb;
                a = ta; b = tb; va = vb = 0;
                return moved;
            }
            bool forward = ta + tb > a + b;
            for (float left = dt; left > 0; left -= 0.004f)
            {
                float h = Math.Min(left, 0.004f);
                Spring(ref a, ref va, ta, !forward, h);
                Spring(ref b, ref vb, tb, forward, h);
                float w = b - a, max = len * 1.65f, min = len * 0.6f;
                if (w > max) { if (forward) { a = b - max; va = Math.Max(va, vb * 0.6f); } else { b = a + max; vb = Math.Min(vb, va * 0.6f); } }
                if (w < min) { if (forward) a = b - min; else b = a + min; }
                if (a < lo) { a = lo; va = Math.Max(0, va); }
                if (b > hi) { b = hi; vb = Math.Min(0, vb); }
            }
            return true;
        }

        static void Spring(ref float x, ref float v, float to, bool front, float h)
        {
            float k = front ? 600 : 190, z = front ? 0.52f : 0.82f;
            v += ((to - x) * k - 2 * z * (float)Math.Sqrt(k) * v) * h;
            x += v * h;
        }
    }

    // 同一个位置换字：旧字往上淡出，新字从下面淡入
    sealed class Swaps
    {
        sealed class One { public string Old, Now; public float T = 1; public bool Seen; }
        readonly Dictionary<string, One> all = new Dictionary<string, One>();
        public void Reset() { all.Clear(); }

        public bool Step(float dt)
        {
            bool moving = false;
            foreach (var o in all.Values) if (o.T < 1) { o.T = Math.Min(1, o.T + dt / 0.2f); moving = true; }
            return moving;
        }

        public void Text(Graphics g, Kit kit, string key, string text, Font f, Color c, RectangleF r, StringAlignment al)
        {
            One o;
            if (!all.TryGetValue(key, out o)) all[key] = o = new One { Now = text };
            if (o.Now != text) { o.Old = o.Now; o.Now = text; o.T = 0; }
            if (o.T >= 1) { Draw.Text(g, text, f, c, r, al); return; }
            float d = 4 * kit.S, k = o.T;
            var up = r; up.Offset(0, -d * k);
            var dn = r; dn.Offset(0, d * (1 - Draw.Ease(k)));
            if (k < 0.4f) Draw.Text(g, o.Old, f, Draw.Alpha(c, 1 - k / 0.4f), up, al);
            else Draw.Text(g, text, f, Draw.Alpha(c, (k - 0.4f) / 0.6f), dn, al);
        }
    }

    // 点开的选择列表：从按钮那里长出来，盖在内容上，下面的东西这时点不了
    sealed class Picker
    {
        const string Prefix = "pop:";
        public string Owner;           // 是哪个按钮点开的
        public bool Open { get; private set; }
        public float T { get; private set; }
        RectangleF anchor, card;
        string[] names, find;
        int sel, cols;
        float cell;
        string query = "";
        Action<int> pick;

        // find 不为空时可以打字找：每项是空格隔开的拼音，全拼和首字母都认
        public void Start(string owner, RectangleF at, string[] items, string[] pinyin, int selected, int columns, float cellW, Action<int> onPick)
        {
            Owner = owner; anchor = at; names = items; find = pinyin; sel = selected; cols = columns; cell = cellW; pick = onPick;
            query = ""; T = 0; Open = true;
        }

        public void Close() { Open = false; }
        public void CloseNow() { Open = false; T = 0; }
        public void ShowNow() { T = 1; }
        public bool Inside(PointF p) { return card.Contains(p); }
        public bool Step(float dt)
        {
            float t = Kit.Toward(T, Open ? 1 : 0, dt / (Open ? 0.22f : 0.14f));
            bool moving = t != T;
            T = t;
            return moving;
        }

        internal static bool Match(string pinyin, string q)
        {
            if (q.Length == 0) return true;
            string first = "";
            foreach (var part in pinyin.Split(' ')) first += part[0];
            return pinyin.Replace(" ", "").StartsWith(q, StringComparison.Ordinal) || first.StartsWith(q, StringComparison.Ordinal);
        }

        List<int> Shown()
        {
            var r = new List<int>();
            for (int i = 0; i < names.Length; i++) if (find == null || Match(find[i], query)) r.Add(i);
            return r;
        }

        void Choose(int i) { Close(); if (i != sel) pick(i); }

        public bool Click(string key)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            if (Open) Choose(int.Parse(key.Substring(Prefix.Length)));
            return true;
        }

        public void Key(Keys k)
        {
            if (!Open) return;
            if (k == Keys.Escape) { if (query.Length > 0) query = ""; else Close(); }
            else if (find != null && k >= Keys.A && k <= Keys.Z) { if (query.Length < 12) query += (char)('a' + (k - Keys.A)); }
            else if (k == Keys.Back) { if (query.Length > 0) query = query.Substring(0, query.Length - 1); }
            else if (k == Keys.Enter) { var l = Shown(); if (query.Length > 0 && l.Count > 0) Choose(l[0]); }
        }

        public void Paint(Graphics g, Kit kit, RectangleF win, Font body)
        {
            if (T <= 0) return;
            if (Open) foreach (var it in kit.Items.Values) // 正在收起时，下面的控件已经能点了
                if (!it.Key.StartsWith(Prefix, StringComparison.Ordinal)) { it.R = RectangleF.Empty; it.Hover = it.Down = false; }
            var Th = kit.T;
            float s = kit.S, e = Draw.Ease(T), pad = 6 * s, rh = 30 * s, top = find != null ? 36 * s : 0;
            int rows = (names.Length + cols - 1) / cols;
            float w = Math.Max(cols * cell * s + pad * 2, cols == 1 ? anchor.Width : 0), h = rows * rh + top + pad * 2;
            float x = Math.Max(win.Left + 12 * s, anchor.Right - w), y = anchor.Bottom + 6 * s;
            bool up = y + h > win.Bottom - 12 * s;
            if (up) y = Math.Max(win.Top + 12 * s, anchor.Top - 6 * s - h);
            card = new RectangleF(x, y, w, h);
            var state = g.Save();
            float ox = anchor.Right, oy = up ? anchor.Top : anchor.Bottom, z = 0.94f + 0.06f * e;
            g.TranslateTransform(ox, oy); g.ScaleTransform(z, z); g.TranslateTransform(-ox, -oy);
            kit.DimK = e;
            Draw.Shadow(g, card, 14 * s, 16 * s, (Th.Dark ? 0.55f : 0.2f) * e, 5 * s);
            Draw.Fill(g, card, 14 * s, kit.Dm(Th.Pop));
            Draw.Stroke(g, RectangleF.Inflate(card, -0.5f, -0.5f), 14 * s, kit.Dm(Th.PanelBorder), 1);
            if (find != null)
            {
                var q = new RectangleF(x + pad, y + pad, w - pad * 2, 30 * s);
                Draw.Fill(g, q, 9 * s, kit.Dm(Th.KeyCap));
                var tr = new RectangleF(q.Left + 11 * s, q.Top, q.Width - 22 * s, q.Height);
                Draw.Text(g, query.Length > 0 ? query : "输入拼音或首字母，如 hf", body, kit.Dm(query.Length > 0 ? Th.Text : Th.Sub), tr, StringAlignment.Near);
                if (query.Length > 0) Draw.Fill(g, new RectangleF(tr.Left + Draw.Measure(g, query, body) + 2 * s, q.Top + 8 * s, 1.5f * s, 14 * s), 0.7f * s, kit.Dm(Th.Accent));
            }
            var list = Shown();
            if (list.Count == 0) Draw.Text(g, "没有找到", body, kit.Dm(Th.Sub), new RectangleF(x, y + top + pad, w, 60 * s), StringAlignment.Center);
            float cw = (w - pad * 2) / cols;
            for (int n = 0; n < list.Count; n++)
            {
                int i = list[n];
                var it = kit[Prefix + i];
                var r = new RectangleF(x + pad + n % cols * cw, y + pad + top + n / cols * rh, cw, rh);
                kit.Place(it, r, Open);
                var inner = RectangleF.Inflate(r, -1 * s, -1 * s);
                if (i == sel) Draw.Fill(g, inner, 9 * s, kit.Dm(Th.Accent));
                else if (it.HoverT > 0) Draw.Fill(g, inner, 9 * s, kit.Dm(Draw.Alpha(Draw.Mix(Th.KeyCap, Th.CardDown, it.DownT), it.HoverT)));
                Draw.Text(g, names[i], body, kit.Dm(i == sel ? Th.AccentText : Th.Text), cols == 1 ? new RectangleF(r.Left + 11 * s, r.Top, r.Width - 14 * s, r.Height) : r, cols == 1 ? StringAlignment.Near : StringAlignment.Center);
            }
            kit.DimK = 1;
            g.Restore(state);
        }
    }

    // 同一粗细的线条图标，画在 24×24 的格子里
    static class Icons
    {
        public static void Paint(Graphics g, string name, RectangleF r, Color c, float weight = 1.6f)
        {
            var state = g.Save();
            g.TranslateTransform(r.Left, r.Top);
            g.ScaleTransform(r.Width / 24, r.Height / 24);
            using (var p = new Pen(c, weight * 24 / 17f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                switch (name)
                {
                    case "home":
                        using (var q = Draw.Round(new RectangleF(3, 4, 18, 12), 2.5f)) g.DrawPath(p, q);
                        g.DrawLine(p, 9, 20, 15, 20);
                        break;
                    case "again":
                        g.DrawArc(p, 4, 4, 16, 16, 0, 312);
                        g.DrawLines(p, new[] { new PointF(20, 3.5f), new PointF(20, 7.5f), new PointF(16, 7.5f) });
                        break;
                    case "list":
                        g.DrawLine(p, 5, 6, 19, 6); g.DrawLine(p, 5, 12, 19, 12); g.DrawLine(p, 5, 18, 14, 18);
                        break;
                    case "gear":
                        g.DrawLine(p, 4, 7, 13, 7); g.DrawLine(p, 18, 7, 20, 7); g.DrawEllipse(p, 13, 4.5f, 5, 5);
                        g.DrawLine(p, 4, 17, 6, 17); g.DrawLine(p, 11, 17, 20, 17); g.DrawEllipse(p, 6, 14.5f, 5, 5);
                        break;
                    case "min": g.DrawLine(p, 4, 12, 20, 12); break;
                    case "close": g.DrawLine(p, 5, 5, 19, 19); g.DrawLine(p, 19, 5, 5, 19); break;
                    case "up": g.DrawLines(p, new[] { new PointF(5, 15), new PointF(12, 8), new PointF(19, 15) }); break;
                    case "gauge":
                        g.DrawArc(p, 3.5f, 3.5f, 17, 17, -90, 285);
                        g.DrawArc(p, 8.5f, 8.5f, 7, 7, -90, 200);
                        break;
                    case "power":
                        g.DrawArc(p, 4.5f, 5, 15, 15, -52, 284);
                        g.DrawLine(p, 12, 3, 12, 11);
                        break;
                    case "pen":
                        g.DrawLines(p, new[] { new PointF(5, 19), new PointF(6, 14.5f), new PointF(16, 4.5f), new PointF(19.5f, 8), new PointF(9.5f, 18), new PointF(5, 19) });
                        break;
                    case "down": g.DrawLines(p, new[] { new PointF(5, 9), new PointF(12, 16), new PointF(19, 9) }); break;
                }
            }
            g.Restore(state);
        }
    }
}
