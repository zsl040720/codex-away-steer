using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 单击托盘图标弹出的快捷小菜单：只放要紧的——两种托管、一行状态、更多设置、退出。
    // 调参数的（自动托管、快捷键、记录、开机自启）都在主窗口里。贴在托盘上方，点别处就收起。
    class MenuWindow : LayeredWindow
    {
        public event Action<LockStyle> StartLock;
        public event Action OpenMain;   // 「更多设置」
        public event Action ExitApp;
        public event Action<bool> SaverChanged;        // 「只当屏保」开关
        public event Action<bool> AutoContinueChanged; // 「卡住自动继续」开关

        public string GlowKeyText = "Ctrl+Alt+L", DarkKeyText = "Ctrl+Alt+K"; // 空串 = 未设置
        public bool IdleAuto;
        public Settings Cfg;             // 只读：显示「空闲多久、现在会用哪种」
        public string Summary = "";      // 上次托管的结果
        public string Warning = "";      // 快捷键注册失败等
        public List<WatchedThread> Threads; // 「卡住自动继续」盯着的对话

        readonly Kit kit = new Kit();
        readonly Timer anim = new Timer { Interval = 15 };
        float s = 1;
        float shown, target, contKnob, saverKnob;
        DateTime last = DateTime.Now;
        const int Margin = 24;
        const int W = 300;
        bool closing;
        DateTime closedByClickAway = DateTime.MinValue;

        public MenuWindow() : base(false, false)
        {
            kit.Click += Fire;
            anim.Tick += (o, e) => Step();
            MouseMove += (o, e) => { kit.Mouse(e.Location, false, false); Kick(); };
            MouseLeave += (o, e) => { kit.Leave(); Kick(); };
            MouseDown += (o, e) => { if (e.Button == MouseButtons.Left) { kit.Mouse(e.Location, true, false); Kick(); } };
            MouseUp += (o, e) => { if (e.Button == MouseButtons.Left) { kit.Mouse(e.Location, false, true); Kick(); } };
            Deactivate += (o, e) => { if (Visible && !closing) closedByClickAway = DateTime.Now; Close01(); };
            KeyPreview = true;
            KeyDown += (o, e) => { if (e.KeyCode == Keys.Escape) Close01(); };
        }

        int PanelH()
        {
            float h = 16 + 22 + 12 + 56 + 8 + 56 + 8 + 40 + 40 + 8 + 18; // 标题、两张卡、两个开关、状态行
            if (!string.IsNullOrEmpty(Summary)) h += 4 + 18;
            if (!string.IsNullOrEmpty(Warning)) h += 4 + 18;
            h += 12 + 1 + 6 + 32 + 8; // 分隔线、底部按钮
            return (int)(h * s) + Margin * 2;
        }

        // 托盘图标在屏幕上的位置（物理像素）。拿不到返回 null，菜单退回按鼠标位置放。
        public static Rectangle? IconRect(NotifyIcon icon)
        {
            try
            {
                var t = typeof(NotifyIcon);
                var winF = t.GetField("window", BindingFlags.NonPublic | BindingFlags.Instance);
                var idF = t.GetField("id", BindingFlags.NonPublic | BindingFlags.Instance);
                if (winF == null || idF == null) return null;
                var win = winF.GetValue(icon) as NativeWindow;
                if (win == null || win.Handle == IntPtr.Zero) return null;
                var nid = new NotifyIconId { hWnd = win.Handle, uID = (uint)(int)idF.GetValue(icon) };
                nid.cbSize = (uint)Marshal.SizeOf(typeof(NotifyIconId));
                Rect r;
                if (Shell_NotifyIconGetRect(ref nid, out r) != 0 || r.Right <= r.Left) return null;
                return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            }
            catch { return null; }
        }

        [StructLayout(LayoutKind.Sequential)] struct NotifyIconId { public uint cbSize; public IntPtr hWnd; public uint uID; public Guid guidItem; }
        [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
        [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref NotifyIconId id, out Rect r);

        // icon：托盘图标的位置（IconRect 拿到的）；没有就按鼠标位置
        public void Open(Rectangle? icon = null)
        {
            // 菜单开着时又点了一下托盘图标：这一下先让菜单失焦收起，半秒后单击计时又会来打开它。
            // 刚因为点别处收起（双击间隔再加 0.6 秒内，按得慢也算）的，这次就不打开，等于「再点一下就收起」。
            if ((DateTime.Now - closedByClickAway).TotalMilliseconds < SystemInformation.DoubleClickTime + 600)
            {
                closedByClickAway = DateTime.MinValue;
                return;
            }
            kit.T = Theme.Menu(!Native.AppsLight());
            var cur = icon.HasValue ? new Point(icon.Value.Left + icon.Value.Width / 2, icon.Value.Top + icon.Value.Height / 2) : Cursor.Position;
            var scr = Screen.FromPoint(cur);
            s = ScaleAt(cur);
            int w = (int)(W * s) + Margin * 2, h = PanelH();
            Bounds = icon.HasValue ? Place(icon.Value, scr, w, h) : Place(cur, scr, w, h);
            closing = false;
            contKnob = ContOn ? 1 : 0; saverKnob = Saver ? 1 : 0;
            shown = 0; target = 1;
            if (!Visible) Show();
            Activate();
            Render();
            Kick();
        }

        // 菜单出现在点的那个图标旁边：任务栏在下就在图标正上方，在上就在正下方，在左右就在旁边；
        // 图标在「隐藏的图标」弹层里（鼠标不在任务栏上）时，出现在鼠标上方。都不超出工作区。
        // 按图标放：图标在「隐藏的图标」弹层里时，卡片底边贴着图标上沿，而不是图标中心
        internal Rectangle Place(Rectangle icon, Screen scr, int w, int h)
        {
            var c = new Point(icon.Left + icon.Width / 2, icon.Top + icon.Height / 2);
            if (scr.WorkingArea.Contains(c)) c.Y = icon.Top + (int)(8 * s); // 弹层里：抵消下面那 8 像素
            return Place(c, scr, w, h);
        }

        internal Rectangle Place(Point cur, Screen scr, int w, int h)
        {
            var wa = scr.WorkingArea; var b = scr.Bounds;
            int gap = (int)(8 * s) - Margin; // 卡片离任务栏 8 像素（窗口四周有一圈投影边距）
            int x, y;
            if (wa.Left > b.Left && cur.X < wa.Left) { x = wa.Left + gap; y = cur.Y - h / 2; }           // 任务栏在左
            else if (wa.Right < b.Right && cur.X >= wa.Right) { x = wa.Right - w - gap; y = cur.Y - h / 2; } // 在右
            else if (wa.Top > b.Top && cur.Y < wa.Top) { x = cur.X - w / 2; y = wa.Top + gap; }            // 在上
            else if (cur.Y >= wa.Bottom) { x = cur.X - w / 2; y = wa.Bottom - h - gap; }                   // 在下
            else { x = cur.X - w / 2; y = cur.Y - h - gap - (int)(8 * s); }                                  // 隐藏图标弹层里
            // 卡片本身（不含投影边距）留在工作区里
            x = Math.Max(wa.Left - Margin + (int)(8 * s), Math.Min(x, wa.Right - w + Margin - (int)(8 * s)));
            y = Math.Max(wa.Top - Margin + (int)(8 * s), Math.Min(y, wa.Bottom - h + Margin - (int)(8 * s)));
            return new Rectangle(x, y, w, h);
        }

        public void Close01()
        {
            if (closing || !Visible) return;
            closing = true;
            target = 0;
            Kick();
        }

        // 预览：不显示窗口，按指定主题、缩放和悬停状态画一张。
        internal void Preview(bool dark, float scale, string hoverKey, bool down)
        {
            kit.T = Theme.Menu(dark);
            s = scale; shown = 1; target = 1; contKnob = ContOn ? 1 : 0; saverKnob = Saver ? 1 : 0;
            Bounds = new Rectangle(-10000, -10000, (int)(W * s) + Margin * 2, PanelH());
            Render(); // 先画一遍定出命中区
            foreach (var it in kit.Items.Values) { it.HoverT = it.Key == hoverKey ? 1 : 0; it.DownT = it.Key == hoverKey && down ? 1 : 0; }
            Render();
        }

        void Kick() { last = DateTime.Now; if (!anim.Enabled) anim.Start(); }

        bool Saver { get { return Cfg != null && Cfg.SaverOnly; } }
        bool ContOn { get { return Cfg != null && Cfg.AutoContinue && !Saver; } } // 当屏保时跟着停

        // 盯着的对话状态变了，托盘调用；菜单开着才重画
        public void ThreadsChanged() { if (Visible && !closing) Kick(); }

        void Fire(string key)
        {
            if (key == "saver")
            {
                var c = SaverChanged; if (c != null && Cfg != null) c(!Cfg.SaverOnly);
                Kick();
                return;
            }
            if (key == "cont") // 开关类：拨完菜单留着，看得到变化
            {
                var c = AutoContinueChanged; if (c != null && Cfg != null) c(!Cfg.AutoContinue);
                Kick();
                return;
            }
            Close01();
            switch (key)
            {
                case "glow": { var h = StartLock; if (h != null) h(LockStyle.Glow); } break;
                case "dark": { var h = StartLock; if (h != null) h(LockStyle.Dark); } break;
                case "more": { var h = OpenMain; if (h != null) h(); } break;
                case "exit": { var h = ExitApp; if (h != null) h(); } break;
            }
        }

        void Step()
        {
            var now = DateTime.Now;
            float dt = (float)Math.Min(0.05, (now - last).TotalSeconds);
            last = now;
            bool moving = kit.Step(dt);
            float ns = Kit.Toward(shown, target, dt / (target > shown ? 0.18f : 0.14f));
            if (ns != shown) { shown = ns; moving = true; }
            float nk = Kit.Toward(contKnob, ContOn ? 1 : 0, dt / 0.16f);
            if (nk != contKnob) { contKnob = nk; moving = true; }
            nk = Kit.Toward(saverKnob, Saver ? 1 : 0, dt / 0.16f);
            if (nk != saverKnob) { saverKnob = nk; moving = true; }
            if (shown <= 0 && target <= 0) { anim.Stop(); Hide(); return; }
            Render();
            if (!moving) anim.Stop();
        }

        // 状态行：空闲自动托管开着时，说空闲多久、现在会用哪种
        string StatusText()
        {
            if (!IdleAuto || Cfg == null) return "空闲自动托管：关着";
            var st = AutoStyle.Now(Cfg, DateTime.Now) == LockStyle.Dark ? "暗屏" : "蓝光";
            return "空闲 " + Cfg.IdleMinutes + " 分钟自动托管 · 现在会用" + st;
        }

        // 「卡住自动继续」那一行右边的小字
        string ContText(out bool bad)
        {
            bad = false;
            if (Saver) return "已暂停";
            if (Threads == null) return "";
            int watched = 0, stuck = 0, gave = 0;
            foreach (var t in Threads)
            {
                if (!t.Watched) continue;
                watched++;
                if (t.State == WatchState.Stuck || t.State == WatchState.Sent) stuck++;
                if (t.State == WatchState.GaveUp) gave++;
            }
            if (gave > 0) { bad = true; return gave + " 个未恢复"; }
            if (stuck > 0) { bad = !ContOn; return stuck + " 个已停住"; }
            return ContOn ? (watched == 0 ? "没有对话" : "已应用 " + watched + " 个") : "";
        }

        void Render()
        {
            var T = kit.T;
            int w = Width, h = Height;
            float e = Draw.Ease(shown);
            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                float rise = (1 - e) * 8 * s;
                kit.S = s; kit.Rise = rise; kit.DimK = 1;
                kit.BeginFrame();
                g.TranslateTransform(0, rise);
                var card = new RectangleF(Margin, Margin, w - Margin * 2, h - Margin * 2);
                float rad = 14 * s;
                Draw.Shadow(g, card, rad, 18 * s, T.Dark ? 0.6f : 0.25f, 5 * s);
                Draw.Fill(g, card, rad, T.Panel);
                Draw.Stroke(g, RectangleF.Inflate(card, -0.5f, -0.5f), rad, T.PanelBorder, 1);

                float pad = 14 * s;
                float x0 = card.Left + pad, x1 = card.Right - pad;
                using (var title = new Font("Microsoft YaHei UI", 15f * s, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var cardT = new Font("Microsoft YaHei UI", 13.5f * s, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var body = new Font("Microsoft YaHei UI", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var small = new Font("Microsoft YaHei UI", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var key = new Font("Segoe UI", 12f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                {
                    float y = card.Top + 16 * s;
                    Draw.Text(g, "托管", title, T.Text, new RectangleF(x0 + 2 * s, y, 120 * s, 22 * s), StringAlignment.Near);
                    y += 22 * s + 12 * s;

                    ModeRow(g, kit["glow"], new RectangleF(x0, y, x1 - x0, 56 * s), false, "蓝光托管", GlowKeyText, cardT, key, small);
                    y += 56 * s + 8 * s;
                    ModeRow(g, kit["dark"], new RectangleF(x0, y, x1 - x0, 56 * s), true, "暗屏托管", DarkKeyText, cardT, key, small);
                    y += 56 * s + 8 * s;

                    kit.SwitchRow(g, kit["saver"], new RectangleF(x0 - 4 * s, y, x1 - x0 + 10 * s, 40 * s), "只当屏保", saverKnob, body);
                    y += 40 * s;
                    var cr = new RectangleF(x0 - 4 * s, y, x1 - x0 + 10 * s, 40 * s);
                    kit.SwitchRow(g, kit["cont"], cr, "自动继续", contKnob, body, saverKnob);
                    bool bad;
                    string ct = ContText(out bad);
                    Draw.Text(g, ct, small, bad ? T.Danger : T.Faint, new RectangleF(cr.Right - 52 * s - 110 * s, y, 104 * s, 40 * s), StringAlignment.Far);
                    y += 40 * s + 8 * s;

                    Draw.Text(g, StatusText(), small, T.Sub, new RectangleF(x0 + 2 * s, y, x1 - x0, 18 * s), StringAlignment.Near);
                    y += 18 * s;
                    if (!string.IsNullOrEmpty(Summary))
                    {
                        y += 4 * s;
                        Draw.Text(g, Summary, small, T.Faint, new RectangleF(x0 + 2 * s, y, x1 - x0, 18 * s), StringAlignment.Near);
                        y += 18 * s;
                    }
                    if (!string.IsNullOrEmpty(Warning))
                    {
                        y += 4 * s;
                        Draw.Text(g, Warning, small, T.Danger, new RectangleF(x0 + 2 * s, y, x1 - x0, 18 * s), StringAlignment.Near);
                        y += 18 * s;
                    }

                    float fy = card.Bottom - 8 * s - 32 * s;
                    using (var pen = new Pen(T.Divider, 1)) g.DrawLine(pen, x0, fy - 6 * s, x1, fy - 6 * s);
                    float mw = Draw.Measure(g, "更多设置", body) + 20 * s, ew = Draw.Measure(g, "退出", body) + 20 * s;
                    // 文字按钮：字和上面的卡片左右对齐，底色向外多出 10 像素
                    var mr = new RectangleF(x0 - 8 * s, fy, mw + 16 * s, 32 * s);
                    kit.TextButton(g, kit["more"], mr, "", body, T.Text);
                    Draw.Text(g, "更多设置", body, T.Text, new RectangleF(mr.Left + 10 * s, fy, mw, 32 * s), StringAlignment.Near);
                    kit.Chevron(g, new RectangleF(mr.Left + 10 * s + mw - 14 * s, fy, 16 * s, 32 * s), 1, T.Sub);
                    kit.TextButton(g, kit["exit"], new RectangleF(x1 + 8 * s - ew, fy, ew, 32 * s), "退出", body, T.Sub);
                }
                Push(bmp, (byte)(255 * e));
            }
        }

        // 一种托管：图标、名字，右边小字写快捷键。整张卡可点。
        void ModeRow(Graphics g, Kit.Item it, RectangleF r, bool dark, string title, string keys, Font tf, Font kf, Font sf)
        {
            var T = kit.T;
            kit.Place(it, r);
            kit.CardBg(g, it, r, 10 * s); // 外框圆角 14、间距 14 —— 离角够远，用卡片自己的圆角
            var ic = new RectangleF(r.Left + 12 * s, r.Top + (r.Height - 30 * s) / 2, 36 * s, 30 * s);
            kit.ModeIcon(g, ic, dark);
            string kt = string.IsNullOrEmpty(keys) ? "未设快捷键" : keys;
            float kw = Draw.Measure(g, kt, string.IsNullOrEmpty(keys) ? sf : kf);
            Draw.Text(g, kt, string.IsNullOrEmpty(keys) ? sf : kf, T.Faint, new RectangleF(r.Right - 14 * s - kw, r.Top, kw, r.Height), StringAlignment.Far);
            Draw.Text(g, title, tf, T.Text, new RectangleF(ic.Right + 12 * s, r.Top, r.Right - 14 * s - kw - ic.Right - 20 * s, r.Height), StringAlignment.Near);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) anim.Dispose();
            base.Dispose(disposing);
        }
    }
}
