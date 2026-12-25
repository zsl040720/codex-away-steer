using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;

namespace CodexAwaySteer
{
    // 名单里的一个程序。只认完整路径，不认名字
    sealed class CloseApp
    {
        public string Path, Name, Last = "";   // Last 是上次的结果，一句话
        public bool HasCheck;                  // 本机设置里另写了条件
        public Dictionary<string, object> Raw; // 条件原文
        public string Note { get { object v; string s = Raw != null && Raw.TryGetValue("note", out v) ? v as string : null; return string.IsNullOrWhiteSpace(s) ? "附加条件" : s.Trim().Length > 12 ? s.Trim().Substring(0, 12) : s.Trim(); } }
        public bool Running;
        public long Bytes;
        public Image Icon;
    }

    // 挑的时候列出来的一个：正在运行、按路径归成一项
    sealed class RunningApp
    {
        public string Path, Name, Warn = "";
        public long Bytes;
        public Image Icon;
        public bool Picked;
    }

    static class CloseText
    {
        // 解锁通知里的几行：最多三行，多的并成一句
        public static List<string> Lines(List<Closer.Item> items, int most)
        {
            var closed = new List<string>(); var left = new List<string>(); long bytes = 0;
            foreach (var i in items)
            {
                if (i.Closed) { closed.Add(i.App.Name); bytes += i.Bytes; }
                else if (i.Seen && i.Why != "") left.Add(i.App.Name + " 没关：" + i.Why);
            }
            var r = new List<string>();
            if (closed.Count > 0) r.Add("已关闭 " + (closed.Count <= 2 ? string.Join("、", closed) : closed[0] + " 等 " + closed.Count + " 个程序") + "，释放约 " + Size(bytes));
            int room = most - r.Count;
            if (left.Count > room) { int keep = Math.Max(0, room - 1), more = left.Count - keep; left.RemoveRange(keep, more); left.Add(r.Count + keep > 0 ? "另有 " + more + " 个没关" : more + " 个没关"); }
            r.AddRange(left);
            return r;
        }

        public static string Result(Closer.Item i)
        {
            return i.Closed ? "上次：已关闭，释放约 " + Size(i.Bytes) : i.Seen && i.Why != "" ? "上次：没关，" + i.Why : "";
        }

        public static string Size(long bytes)
        {
            double mb = bytes / 1048576.0;
            return mb >= 1000 ? (mb / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " GB" : Math.Max(1, Math.Round(mb)).ToString("0", CultureInfo.InvariantCulture) + " MB";
        }
    }

    // 从正在运行的程序里挑：盖在主窗口上的小窗
    sealed class AppSheet
    {
        const string Prefix = "apps:";
        const float RowH = 50, W = 520, H = 470;
        public event Action<List<RunningApp>> Picked;
        public bool Open { get; private set; }
        public List<RunningApp> Apps;          // null 是正在读
        float shown, scroll, scrollTo, max;
        readonly Dictionary<string, float> ticks = new Dictionary<string, float>();
        RectangleF list;

        public bool Visible { get { return shown > 0; } }
        public void Start() { Apps = null; scroll = scrollTo = 0; ticks.Clear(); Open = true; }
        public void Close() { Open = false; }
        public void CloseNow() { Open = false; shown = 0; }
        public void ShowNow() { Open = true; shown = 1; if (Apps != null) foreach (var a in Apps) ticks[a.Path] = a.Picked ? 1 : 0; }

        int Count { get { int n = 0; if (Apps != null) foreach (var a in Apps) if (a.Picked) n++; return n; } }

        public bool Step(float dt)
        {
            float v = Kit.Toward(shown, Open ? 1 : 0, dt / 0.18f);
            bool moving = v != shown;
            shown = v;
            if (Apps != null) foreach (var a in Apps)
            {
                float t; ticks.TryGetValue(a.Path, out t);
                float nt = Kit.Toward(t, a.Picked ? 1 : 0, dt / 0.15f);
                if (nt != t) { ticks[a.Path] = nt; moving = true; }
            }
            if (scroll != scrollTo) { scroll += (scrollTo - scroll) * (1 - (float)Math.Exp(-dt * 20)); if (Math.Abs(scrollTo - scroll) < 0.5f) scroll = scrollTo; moving = true; }
            return moving;
        }

        public void Wheel(int delta, float s) { scrollTo = Math.Max(0, Math.Min(max, scrollTo - delta / 120f * RowH * s)); }

        public bool Click(string key)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            if (!Open) return true;
            if (key == Prefix + "cancel") Close();
            else if (key == Prefix + "ok")
            {
                Close();
                var h = Picked; if (h != null) h(Apps.FindAll(a => a.Picked));
            }
            else if (Apps != null)
            {
                var a = Apps.Find(x => x.Path == key.Substring(Prefix.Length + 2));
                if (a != null) a.Picked = !a.Picked;
            }
            return true;
        }

        public void Paint(Graphics g, Kit kit, RectangleF win, System.Drawing.Drawing2D.GraphicsPath shape)
        {
            if (shown <= 0) return;
            foreach (var it in kit.Items.Values)
                if (!it.Key.StartsWith(Prefix, StringComparison.Ordinal)) { it.R = RectangleF.Empty; it.Hover = it.Down = false; }
            var T = kit.T;
            float s = kit.S, e = Draw.Ease(shown);
            using (var b = new SolidBrush(Color.FromArgb((int)((T.Dark ? 130 : 80) * e), 0, 0, 0))) g.FillPath(b, shape);
            var card = new RectangleF(win.Left + (win.Width - W * s) / 2, win.Top + (win.Height - H * s) / 2 + (1 - e) * 10 * s, W * s, H * s);
            kit.DimK = e;
            Draw.Shadow(g, card, 14 * s, 20 * s, 0.35f * e, 6 * s);
            Draw.Fill(g, card, 14 * s, Draw.Alpha(Color.FromArgb(255, T.Panel), e));
            Draw.Stroke(g, RectangleF.Inflate(card, -0.5f, -0.5f), 14 * s, Draw.Alpha(T.PanelBorder, e), 1);
            float x = card.Left + 22 * s, iw = card.Width - 44 * s, y = card.Top + 18 * s;
            using (var title = new Font("Microsoft YaHei UI", 15 * s, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var body = new Font("Microsoft YaHei UI", 13 * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var small = new Font("Microsoft YaHei UI", 12 * s, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                Draw.Text(g, "选择要自动关闭的程序", title, kit.Dm(T.Text), new RectangleF(x, y, iw, 24 * s), StringAlignment.Near);
                Draw.Text(g, "列出正在运行的程序，系统程序不能选", body, kit.Dm(T.Sub), new RectangleF(x, y + 27 * s, iw, 18 * s), StringAlignment.Near);
                y += 58 * s;
                list = new RectangleF(x, y, iw, card.Bottom - 66 * s - y);
                Draw.Fill(g, list, 12 * s, kit.Dm(T.Card));
                Draw.Stroke(g, RectangleF.Inflate(list, -0.5f, -0.5f), 12 * s, kit.Dm(T.Divider), 1);
                if (Apps == null || Apps.Count == 0) Draw.Text(g, Apps == null ? "正在读取" : "没有可以选的程序", body, kit.Dm(T.Sub), list, StringAlignment.Center);
                else
                {
                    max = Math.Max(0, Apps.Count * RowH * s - list.Height);
                    var st = g.Save();
                    using (var clip = Draw.Round(list, 12 * s)) g.SetClip(clip, System.Drawing.Drawing2D.CombineMode.Intersect);
                    for (int i = 0; i < Apps.Count; i++)
                    {
                        var a = Apps[i];
                        var r = new RectangleF(list.Left, list.Top + i * RowH * s - scroll, list.Width, RowH * s);
                        if (r.Bottom <= list.Top || r.Top >= list.Bottom) continue;
                        var it = kit[Prefix + "r:" + a.Path];
                        kit.Place(it, RectangleF.Intersect(r, list), Open);
                        if (it.HoverT > 0) using (var hb = new SolidBrush(kit.Dm(Draw.Alpha(Draw.Mix(T.CardHover, T.CardDown, it.DownT), it.HoverT * 0.7f)))) g.FillRectangle(hb, r);
                        if (i > 0) using (var pen = new Pen(kit.Dm(T.Divider), 1)) g.DrawLine(pen, r.Left + 12 * s, (int)r.Top + 0.5f, r.Right - 12 * s, (int)r.Top + 0.5f);
                        float t; ticks.TryGetValue(a.Path, out t);
                        Tick(g, kit, new RectangleF(r.Left + 13 * s, r.Top + 16 * s, 18 * s, 18 * s), Draw.Ease(t));
                        if (a.Icon != null) g.DrawImage(a.Icon, new RectangleF(r.Left + 42 * s, r.Top + 13 * s, 24 * s, 24 * s));
                        string size = CloseText.Size(a.Bytes);
                        float tx = r.Left + 76 * s, tw = r.Right - 80 * s - tx;
                        float nw = Math.Min(tw, Draw.Measure(g, a.Name, body) + 3 * s);
                        Draw.Text(g, a.Name, body, kit.Dm(T.Text), new RectangleF(tx, r.Top + 6 * s, nw, 19 * s), StringAlignment.Near);
                        if (a.Warn != "") Draw.Text(g, a.Warn, small, kit.Dm(T.Danger), new RectangleF(tx + nw + 8 * s, r.Top + 6 * s, tw - nw - 8 * s, 19 * s), StringAlignment.Near);
                        Draw.Text(g, a.Path, small, kit.Dm(T.Sub), new RectangleF(tx, r.Top + 26 * s, tw, 17 * s), StringAlignment.Near);
                        Draw.Text(g, size, body, kit.Dm(T.Sub), new RectangleF(r.Right - 90 * s, r.Top, 76 * s, r.Height), StringAlignment.Far);
                    }
                    g.Restore(st);
                    if (max > 0)
                    {
                        float th = Math.Max(30 * s, list.Height * list.Height / (list.Height + max));
                        Draw.Fill(g, new RectangleF(list.Right - 6 * s, list.Top + 6 * s + (list.Height - 12 * s - th) * (scroll / max), 3 * s, th), 1.5f * s, kit.Dm(Draw.Alpha(T.Sub, 0.5f)));
                    }
                }
                int n = Count;
                float bh = 32 * s, bw = 96 * s;
                var ok = new RectangleF(card.Right - 22 * s - bw, card.Bottom - 49 * s, bw, bh);
                var oi = kit[Prefix + "ok"];
                kit.Place(oi, ok, n > 0);
                Color bg = Draw.Mix(Draw.Mix(T.Accent, Color.White, oi.HoverT * 0.12f), Color.Black, oi.DownT * 0.15f);
                Draw.Fill(g, ok, bh / 2, kit.Dm(n > 0 ? bg : T.Track));
                Draw.Text(g, n > 0 ? "添加 " + n + " 个" : "添加", body, kit.Dm(n > 0 ? T.AccentText : T.Sub), ok, StringAlignment.Center);
                var cr = new RectangleF(ok.Left - 94 * s, ok.Top, 84 * s, bh);
                var ci = kit[Prefix + "cancel"];
                kit.Place(ci, cr);
                Draw.Fill(g, cr, bh / 2, kit.Dm(Draw.Mix(Draw.Mix(T.Card, T.CardHover, ci.HoverT), T.CardDown, ci.DownT)));
                Draw.Text(g, "取消", body, kit.Dm(T.Text), cr, StringAlignment.Center);
            }
            kit.DimK = 1;
        }

        static void Tick(Graphics g, Kit kit, RectangleF r, float t)
        {
            var T = kit.T;
            float s = kit.S;
            Draw.Stroke(g, RectangleF.Inflate(r, -0.75f * s, -0.75f * s), 5 * s, kit.Dm(Draw.Alpha(T.Sub, 0.7f * (1 - t))), 1.5f * s);
            if (t <= 0) return;
            Draw.Fill(g, r, 5 * s, kit.Dm(Draw.Alpha(T.Accent, t)));
            using (var p = new Pen(kit.Dm(Draw.Alpha(T.AccentText, t)), 1.8f * s) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round, LineJoin = System.Drawing.Drawing2D.LineJoin.Round })
                g.DrawLines(p, new[] { new PointF(r.Left + 4.5f * s, r.Top + 9.2f * s), new PointF(r.Left + 7.7f * s, r.Top + 12.3f * s), new PointF(r.Left + 13.5f * s, r.Top + 6 * s) });
        }
    }
}
