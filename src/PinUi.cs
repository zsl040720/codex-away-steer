using System;
using System.Drawing;

namespace CodexAwaySteer
{
    // 密码圆点和鼠标数字键，解锁面板和主窗口共用。
    static class PinUi
    {
        // 小键盘的键名：前缀 + 0～9 / B（退格）/ C（清空）；不是这组键返回 null
        public static int? KeyOf(string key, string prefix)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal) || key.Length != prefix.Length + 1) return null;
            char c = key[prefix.Length];
            if (c >= '0' && c <= '9') return c - '0';
            if (c == 'B') return PinGate.Back;
            if (c == 'C') return PinGate.Clear;
            return null;
        }

        // 每个圆点的填充 0..1 往目标走；返回还在动没有
        public static bool Step(float[] fill, int count, ref float shake, float dt)
        {
            bool moving = false;
            for (int i = 0; i < fill.Length; i++)
            {
                float t = Kit.Toward(fill[i], i < count ? 1 : 0, dt / 0.10f);
                if (t != fill[i]) { fill[i] = t; moving = true; }
            }
            if (shake > 0) { shake = Math.Max(0, shake - dt / 0.45f); moving = true; }
            return moving;
        }

        // 圆点：shake 1→0 时变红、左右抖
        public static void Dots(Graphics g, Kit kit, RectangleF r, int slots, float[] fill, float shake)
        {
            float s = kit.S, gap = 26 * s, d = 12 * s;
            float x = r.Left + r.Width / 2 - (slots - 1) * gap / 2 + (float)Math.Sin((1 - shake) * Math.PI * 6) * shake * 9 * s;
            float y = r.Top + r.Height / 2;
            Color on = Draw.Mix(kit.T.Accent, kit.T.Danger, Math.Min(1, shake * 3));
            for (int i = 0; i < slots; i++)
            {
                float f = Math.Max(fill[i], Math.Min(1, shake * 2));
                var c = new RectangleF(x + i * gap - d / 2, y - d / 2, d, d);
                Draw.Stroke(g, RectangleF.Inflate(c, -0.8f * s, -0.8f * s), d / 2, kit.Dm(Draw.Mix(kit.T.Faint, on, f)), 1.5f * s);
                if (f > 0)
                {
                    float q = d * (0.4f + 0.6f * Draw.Ease(f));
                    Draw.Fill(g, new RectangleF(c.Left + (d - q) / 2, c.Top + (d - q) / 2, q, q), q / 2, kit.Dm(Draw.Alpha(on, f)));
                }
            }
        }

        // 展开/收起小键盘的按钮：九个小圆点
        public static void Toggle(Graphics g, Kit kit, string key, RectangleF r, float on)
        {
            float s = kit.S;
            var it = kit[key];
            kit.Place(it, r);
            Color bg = Draw.Mix(kit.T.CardHover, kit.T.CardDown, it.DownT);
            float a = Math.Max(Math.Max(it.HoverT, it.DownT), on);
            if (a > 0) Draw.Fill(g, r, r.Height / 2, kit.Dm(Draw.Alpha(Draw.Mix(bg, Draw.Mix(kit.T.Card, kit.T.Accent, 0.25f), on), a)));
            Color c = Draw.Mix(Draw.Mix(kit.T.Sub, kit.T.Text, it.HoverT), kit.T.Accent, on);
            float d = 3.2f * s, gap = 5.6f * s, cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
            for (int i = 0; i < 9; i++)
                Draw.Fill(g, new RectangleF(cx + (i % 3 - 1) * gap - d / 2, cy + (i / 3 - 1) * gap - d / 2, d, d), d / 2, kit.Dm(c));
        }

        // 3×4 数字键
        public static void Pad(Graphics g, Kit kit, string prefix, RectangleF r, Font num, Font small, bool enabled)
        {
            float s = kit.S, gap = 8 * s, w = (r.Width - gap * 2) / 3, h = (r.Height - gap * 3) / 4;
            const string keys = "123456789C0B";
            var T = kit.T;
            for (int i = 0; i < 12; i++)
            {
                char k = keys[i];
                var it = kit[prefix + k];
                var b = new RectangleF(r.Left + i % 3 * (w + gap), r.Top + i / 3 * (h + gap), w, h);
                kit.Place(it, b, enabled);
                float hv = enabled ? it.HoverT : 0, dn = enabled ? it.DownT : 0;
                Color bg = Draw.Mix(Draw.Mix(T.Card, T.CardHover, hv), T.Dark ? Draw.Mix(T.CardHover, T.Accent, 0.35f) : T.CardDown, dn);
                Draw.Fill(g, b, 10 * s, kit.Dm(bg));
                bool digit = k >= '0' && k <= '9';
                string t = digit ? k.ToString() : k == 'B' ? "退格" : "清空";
                Color c = digit ? T.Text : T.Sub;
                Draw.Text(g, t, digit ? num : small, kit.Dm(enabled ? c : Draw.Alpha(c, 0.4f)), b, StringAlignment.Center);
            }
        }
    }
}
