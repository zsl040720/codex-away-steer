using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 「配合 Agent HUD 使用」的说明小窗。本程序是给 Agent HUD 的用户做的：
    // Claude 经它发给 Codex 的消息，Codex 忙的时候会排队，要有人点「引导」。
    sealed class HudGuide
    {
        public const string Url = "https://github.com/jazzenchen/agent-hud-open";
        const string Prefix = "hud:";
        static readonly string[] Steps = {
            "在 Agent HUD 中连接 Claude Code 和 Codex",
            "由 Claude 统筹，直接向 Codex 发送任务，无需手动转达",
            "Codex 正在工作时，任务会排队，需要点「引导」才能立即送达",
            "离开前开始托管，由本程序自动点「引导」" };

        public bool Open { get; private set; }
        float shown;

        // 只用来决定提示怎么写：装在别处又没在运行时认不出来，不影响任何功能
        public static bool Installed()
        {
            try
            {
                if (File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Agent HUD", "Agent HUD.exe"))) return true;
                var ps = Process.GetProcessesByName("Agent HUD");
                foreach (var p in ps) p.Dispose();
                return ps.Length > 0;
            }
            catch { return false; }
        }

        public void Show() { Open = true; }
        public void Close() { Open = false; }
        public void CloseNow() { Open = false; shown = 0; }
        public void ShowNow() { Open = true; shown = 1; }

        public bool Step(float dt)
        {
            float a = Kit.Toward(shown, Open ? 1 : 0, dt / 0.18f);
            bool moving = a != shown;
            shown = a;
            return moving;
        }

        public bool Click(string key)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            if (!Open) return true;
            if (key == Prefix + "go") { try { Process.Start(Url); } catch { } }
            Close();
            return true;
        }

        public void Key(Keys k) { if (k == Keys.Escape || k == Keys.Enter) Close(); }

        public void Paint(Graphics g, Kit kit, RectangleF win, GraphicsPath shape, bool installed)
        {
            if (shown <= 0) return;
            if (Open) foreach (var it in kit.Items.Values)
                if (!it.Key.StartsWith(Prefix, StringComparison.Ordinal)) { it.R = RectangleF.Empty; it.Hover = it.Down = false; }
            var T = kit.T;
            float s = kit.S, e = Draw.Ease(shown);
            using (var b = new SolidBrush(Color.FromArgb((int)((T.Dark ? 130 : 80) * e), 0, 0, 0))) g.FillPath(b, shape);
            float cw = 460 * s, ch = 300 * s;
            var card = new RectangleF(win.Left + (win.Width - cw) / 2, win.Top + (win.Height - ch) / 2 + (1 - e) * 10 * s, cw, ch);
            kit.DimK = e;
            Draw.Shadow(g, card, 18 * s, 20 * s, 0.35f * e, 6 * s);
            Draw.Fill(g, card, 18 * s, kit.Dm(T.Panel));
            Draw.Stroke(g, RectangleF.Inflate(card, -0.5f, -0.5f), 18 * s, kit.Dm(T.PanelBorder), 1);
            float x = card.Left + 24 * s, w = cw - 48 * s, y = card.Top + 22 * s;
            using (var title = new Font("Microsoft YaHei UI", 16 * s, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var body = new Font("Microsoft YaHei UI", 13 * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var small = new Font("Microsoft YaHei UI", 12 * s, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                Draw.Text(g, "配合 Agent HUD 使用", title, kit.Dm(T.Text), new RectangleF(x, y, w, 24 * s), StringAlignment.Near);
                y += 29 * s;
                Draw.Text(g, "本程序专为 Agent HUD 设计，两者搭配才能发挥作用", small, kit.Dm(T.Sub), new RectangleF(x, y, w, 18 * s), StringAlignment.Near);
                y += 32 * s;
                var box = new RectangleF(x, y, w, 144 * s);
                Draw.Fill(g, box, 12 * s, kit.Dm(T.Card));
                Draw.Stroke(g, RectangleF.Inflate(box, -0.5f, -0.5f), 12 * s, kit.Dm(T.Divider), 1);
                for (int i = 0; i < Steps.Length; i++)
                {
                    float ry = box.Top + 8 * s + i * 32 * s;
                    var n = new RectangleF(box.Left + 12 * s, ry + 6 * s, 20 * s, 20 * s);
                    Draw.Fill(g, n, 10 * s, kit.Dm(Draw.Alpha(T.Accent, T.Dark ? 0.22f : 0.12f)));
                    Draw.Text(g, (i + 1).ToString(), small, kit.Dm(T.Dark ? Draw.Mix(T.Accent, Color.White, 0.25f) : T.Accent), n, StringAlignment.Center);
                    Draw.Text(g, Steps[i], small, kit.Dm(T.Text), new RectangleF(n.Right + 10 * s, ry, box.Right - n.Right - 16 * s, 32 * s), StringAlignment.Near);
                }
                y = card.Bottom - 22 * s - 32 * s;
                string go = installed ? "查看项目主页" : "前往 GitHub 下载";
                float gw = Draw.Measure(g, go, body) + 36 * s;
                var gr = new RectangleF(card.Right - 24 * s - gw, y, gw, 32 * s);
                var gi = kit[Prefix + "go"];
                kit.Place(gi, gr, Open);
                Draw.Fill(g, gr, 16 * s, kit.Dm(Draw.Mix(Draw.Mix(T.Accent, Color.White, gi.HoverT * 0.12f), Color.Black, gi.DownT * 0.18f)));
                Draw.Text(g, go, body, kit.Dm(T.AccentText), gr, StringAlignment.Center);
                var cr = new RectangleF(gr.Left - 10 * s - 76 * s, y, 76 * s, 32 * s);
                var ci = kit[Prefix + "close"];
                kit.Place(ci, cr, Open);
                Draw.Fill(g, cr, 16 * s, kit.Dm(Draw.Mix(Draw.Mix(T.Dark ? T.KeyCap : T.Card, T.CardHover, ci.HoverT), T.CardDown, ci.DownT)));
                if (!T.Dark) Draw.Stroke(g, RectangleF.Inflate(cr, -0.5f, -0.5f), 16 * s, kit.Dm(T.Divider), 1);
                Draw.Text(g, "关闭", body, kit.Dm(T.Text), cr, StringAlignment.Center);
                Color dc = installed ? T.Good : T.Sub;
                Draw.Fill(g, new RectangleF(x, y + 12.5f * s, 7 * s, 7 * s), 3.5f * s, kit.Dm(dc));
                Draw.Text(g, installed ? "已安装 Agent HUD" : "未检测到 Agent HUD", small, kit.Dm(T.Sub), new RectangleF(x + 14 * s, y, 150 * s, 32 * s), StringAlignment.Near);
            }
            kit.DimK = 1;
        }
    }
}
