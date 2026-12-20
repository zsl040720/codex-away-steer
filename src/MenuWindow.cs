using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 托盘双击（或右键「打开菜单」）弹出的小窗口。贴在托盘上方，点别处就收起。
    class MenuWindow : LayeredWindow
    {
        public event Action<LockStyle> StartLock;
        public event Action<bool> IdleAutoChanged;
        public event Action<bool> AutoStartChanged;
        public event Action OpenLog;
        public event Action ExitApp;
        public event Action<LockStyle> RecordKey;   // 点了键帽：开始录制这个形态的快捷键
        public event Action CancelRecord;           // 录制中点了别处、再点一次键帽或菜单收起

        public string GlowKeyText = "Ctrl+Alt+L", DarkKeyText = "Ctrl+Alt+K"; // 空串 = 未设置
        public LockStyle? Recording;                // 正在录哪个形态
        public string KeyError = "";                // 录制时的问题（被占用、不能单按等）

        // 录制状态变了（开始、收到键、结束），由托盘程序调用
        public void RecordingChanged() { Kick(); }

        public bool IdleAuto, AutoStart;
        public string Summary = "";      // 上次托管的结果
        public string Warning = "";      // 快捷键注册失败等

        class Item
        {
            public string Key;
            public RectangleF R;
            public float HoverT, DownT;
            public bool Hover, Down;
        }

        readonly Dictionary<string, Item> items = new Dictionary<string, Item>();
        readonly Timer anim = new Timer { Interval = 15 };
        Theme theme;
        float s = 1;
        float shown, target;
        float idleKnob, autoKnob; // 开关小圆点的位置 0..1
        DateTime last = DateTime.Now;
        const int Margin = 24;
        bool closing;
        float recT;  // 录制状态的过渡

        public MenuWindow() : base(false, false)
        {
            foreach (var k in new[] { "glow", "dark", "glowKey", "darkKey", "idle", "auto", "log", "exit" }) items[k] = new Item { Key = k };
            anim.Tick += (o, e) => Step();
            MouseMove += (o, e) => Hit(e.Location, false, false);
            MouseLeave += (o, e) => { foreach (var it in items.Values) { it.Hover = false; it.Down = false; } Kick(); };
            MouseDown += (o, e) => { if (e.Button == MouseButtons.Left) Hit(e.Location, true, false); };
            MouseUp += (o, e) => { if (e.Button == MouseButtons.Left) Hit(e.Location, false, true); };
            Deactivate += (o, e) => { StopRecording(); Close01(); };
            KeyPreview = true;
            KeyDown += (o, e) => { if (e.KeyCode == Keys.Escape) Close01(); };
        }

        public void Open()
        {
            theme = Theme.Current();
            var cur = Cursor.Position;
            var scr = Screen.FromPoint(cur);
            s = ScaleAt(cur);
            idleKnob = IdleAuto ? 1 : 0;
            autoKnob = AutoStart ? 1 : 0;
            int w = (int)(360 * s) + Margin * 2;
            int h = (int)((string.IsNullOrEmpty(Warning) ? 424 : 448) * s) + Margin * 2;
            var wa = scr.WorkingArea;
            // 贴着任务栏那一侧的右下角（任务栏在上面就贴右上）
            int x = wa.Right - w + Margin - (int)(10 * s);
            int y = wa.Bottom - h + Margin - (int)(10 * s);
            if (scr.Bounds.Top < wa.Top) y = wa.Top - Margin + (int)(10 * s);
            Bounds = new Rectangle(x, y, w, h);
            closing = false;
            shown = 0; target = 1;
            if (!Visible) Show();
            Activate();
            Render();
            Kick();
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
            recT = Recording != null ? 1 : 0;
            theme = dark ? Theme.Current(true) : ThemeLight();
            s = scale; shown = 1; target = 1;
            idleKnob = IdleAuto ? 1 : 0; autoKnob = AutoStart ? 1 : 0;
            Bounds = new Rectangle(-10000, -10000, (int)(360 * s) + Margin * 2, (int)((string.IsNullOrEmpty(Warning) ? 424 : 448) * s) + Margin * 2);
            foreach (var it in items.Values) { it.HoverT = it.Key == hoverKey ? 1 : 0; it.DownT = it.Key == hoverKey && down ? 1 : 0; it.Down = it.DownT > 0; }
            Render();
        }
        static Theme ThemeLight() { var t = Theme.Current(false); return t.Dark ? Theme.Light() : t; }

        void Kick() { last = DateTime.Now; if (!anim.Enabled) anim.Start(); }

        void StopRecording()
        {
            if (Recording == null) return;
            var h = CancelRecord; if (h != null) h();
        }

        void Hit(Point p, bool down, bool up)
        {
            // 键帽压在卡片上面：指着键帽时卡片本身不算被指着
            bool onGlowKey = items["glowKey"].R.Contains(p), onDarkKey = items["darkKey"].R.Contains(p);
            if (down && Recording != null && !onGlowKey && !onDarkKey) StopRecording(); // 录制中点别处 = 取消
            foreach (var it in items.Values)
            {
                bool inside = it.R.Contains(p);
                if (it.Key == "glow" && onGlowKey) inside = false;
                if (it.Key == "dark" && onDarkKey) inside = false;
                it.Hover = inside;
                if (down) it.Down = inside;
                if (up)
                {
                    if (it.Down && inside) Fire(it.Key);
                    it.Down = false;
                }
            }
            Kick();
        }

        void Fire(string key)
        {
            switch (key)
            {
                case "glowKey":
                case "darkKey":
                    {
                        var slot = key == "glowKey" ? LockStyle.Glow : LockStyle.Dark;
                        if (Recording == slot) { StopRecording(); break; }
                        StopRecording();
                        KeyError = "";
                        var h = RecordKey; if (h != null) h(slot);
                    }
                    break;
                case "glow": Close01(); { var h = StartLock; if (h != null) h(LockStyle.Glow); } break;
                case "dark": Close01(); { var h = StartLock; if (h != null) h(LockStyle.Dark); } break;
                case "idle": IdleAuto = !IdleAuto; { var h = IdleAutoChanged; if (h != null) h(IdleAuto); } break;
                case "auto": AutoStart = !AutoStart; { var h = AutoStartChanged; if (h != null) h(AutoStart); } break;
                case "log": Close01(); { var h = OpenLog; if (h != null) h(); } break;
                case "exit": Close01(); { var h = ExitApp; if (h != null) h(); } break;
            }
        }

        static float Toward(float v, float to, float step)
        {
            if (Math.Abs(to - v) <= step) return to;
            return v + Math.Sign(to - v) * step;
        }

        void Step()
        {
            var now = DateTime.Now;
            float dt = (float)Math.Min(0.05, (now - last).TotalSeconds);
            last = now;
            bool moving = false;
            float ns = Toward(shown, target, dt / (target > shown ? 0.18f : 0.14f));
            if (ns != shown) { shown = ns; moving = true; }
            foreach (var it in items.Values)
            {
                float h = Toward(it.HoverT, it.Hover ? 1 : 0, dt / 0.12f);
                float d = Toward(it.DownT, it.Down ? 1 : 0, dt / 0.08f);
                if (h != it.HoverT || d != it.DownT) moving = true;
                it.HoverT = h; it.DownT = d;
            }
            float ik = Toward(idleKnob, IdleAuto ? 1 : 0, dt / 0.16f);
            float ak = Toward(autoKnob, AutoStart ? 1 : 0, dt / 0.16f);
            if (ik != idleKnob || ak != autoKnob) moving = true;
            if (Recording != null) moving = true; // 录制中键帽边框在呼吸
            recT = Toward(recT, Recording != null ? 1 : 0, dt / 0.15f);
            idleKnob = ik; autoKnob = ak;
            if (shown <= 0 && target <= 0)
            {
                anim.Stop();
                Hide();
                return;
            }
            Render();
            if (!moving) anim.Stop();
        }

        void Render()
        {
            int w = Width, h = Height;
            float e = Draw.Ease(shown);
            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float rise = (1 - e) * 8 * s;
                g.TranslateTransform(0, rise);
                var card = new RectangleF(Margin, Margin, w - Margin * 2, h - Margin * 2);
                float rad = 14 * s;
                Draw.Shadow(g, card, rad, 18 * s, theme.Dark ? 0.6f : 0.25f, 5 * s);
                Draw.Fill(g, card, rad, theme.Panel);
                Draw.Stroke(g, RectangleF.Inflate(card, -0.5f, -0.5f), rad, theme.PanelBorder, 1);

                float pad = 18 * s;
                float x0 = card.Left + pad, x1 = card.Right - pad;
                using (var title = new Font("Microsoft YaHei UI", 16f * s, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var cardT = new Font("Microsoft YaHei UI", 14f * s, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var body = new Font("Microsoft YaHei UI", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var small = new Font("Microsoft YaHei UI", 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var key = new Font("Segoe UI", 11f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                {
                    float y = card.Top + 16 * s;
                    Draw.Text(g, "托管", title, theme.Text, new RectangleF(x0, y, 200 * s, 26 * s), StringAlignment.Near);
                    Draw.Text(g, "Codex 排队消息自动送出", small, theme.Sub, new RectangleF(x0, y, x1 - x0, 26 * s), StringAlignment.Far);
                    y += 26 * s + 14 * s;

                    ModeCard(g, items["glow"], items["glowKey"], new RectangleF(x0, y, x1 - x0, 68 * s), rise, false,
                        "蓝光托管", "照常看得见，四周一圈淡蓝光", GlowKeyText, Recording == LockStyle.Glow, cardT, small, key);
                    y += 68 * s + 8 * s;
                    ModeCard(g, items["dark"], items["darkKey"], new RectangleF(x0, y, x1 - x0, 68 * s), rise, true,
                        "暗屏托管", "屏幕调到很暗，适合睡觉时挂着", DarkKeyText, Recording == LockStyle.Dark, cardT, small, key);
                    y += 68 * s + 12 * s;

                    string hint = "托管时键盘鼠标都会被拦下；点右边的按键可以改快捷键";
                    Color hc = theme.Faint;
                    if (!string.IsNullOrEmpty(KeyError)) { hint = KeyError; hc = theme.Danger; }
                    else if (Recording != null) { hint = "直接按想要的键（单个功能键或组合键）；Esc 取消，退格清空"; hc = theme.Accent; }
                    Draw.Text(g, hint, small, hc, new RectangleF(x0, y, x1 - x0, 18 * s), StringAlignment.Near);
                    y += 18 * s + 12 * s;

                    using (var pen = new Pen(theme.Divider, 1)) g.DrawLine(pen, x0, y, x1, y);
                    y += 6 * s;

                    SwitchRow(g, items["idle"], new RectangleF(x0 - 6 * s, y, x1 - x0 + 12 * s, 40 * s), rise, "电脑空闲 10 分钟后自动进入暗屏托管", idleKnob, body);
                    y += 40 * s;
                    SwitchRow(g, items["auto"], new RectangleF(x0 - 6 * s, y, x1 - x0 + 12 * s, 40 * s), rise, "开机自动启动", autoKnob, body);
                    y += 40 * s + 6 * s;

                    using (var pen = new Pen(theme.Divider, 1)) g.DrawLine(pen, x0, y, x1, y);
                    y += 10 * s;

                    Draw.Text(g, string.IsNullOrEmpty(Summary) ? "这次开机还没有托管过" : Summary, small, theme.Sub,
                        new RectangleF(x0, y, x1 - x0, 18 * s), StringAlignment.Near);
                    y += 18 * s + 6 * s;
                    if (!string.IsNullOrEmpty(Warning))
                    {
                        Draw.Text(g, Warning, small, theme.Danger, new RectangleF(x0, y, x1 - x0, 18 * s), StringAlignment.Near);
                        y += 18 * s + 6 * s;
                    }

                    float fy = card.Bottom - 12 * s - 32 * s;
                    // 文字按钮：字和上面的正文左右对齐，底色向外多出 10 像素
                    float lw = Draw.Measure(g, "打开记录", body) + 20 * s, ew = Draw.Measure(g, "退出", body) + 20 * s;
                    TextButton(g, items["log"], new RectangleF(x0 - 10 * s, fy, lw, 32 * s), rise, "打开记录", body, theme.Text);
                    TextButton(g, items["exit"], new RectangleF(x1 + 10 * s - ew, fy, ew, 32 * s), rise, "退出", body, theme.Sub);
                }
                Push(bmp, (byte)(255 * e));
            }
        }

        // 记命中区（窗口坐标 = 画图坐标 + 上浮偏移）
        static void Place(Item it, RectangleF r, float rise) { var hr = r; hr.Offset(0, rise); it.R = hr; }

        void ModeCard(Graphics g, Item it, Item keyItem, RectangleF r, float rise, bool dark, string title, string sub, string keys, bool recording, Font tf, Font sf, Font kf)
        {
            Place(it, r, rise);
            Color bg = Draw.Mix(theme.Card, theme.CardHover, it.HoverT);
            bg = Draw.Mix(bg, theme.CardDown, it.DownT);
            float rad = 12 * s; // 外框圆角 14、间距 18 —— 离角够远，用卡片自己的圆角
            Draw.Fill(g, r, rad, bg);
            if (it.HoverT > 0) Draw.Stroke(g, RectangleF.Inflate(r, -0.5f, -0.5f), rad, Draw.Alpha(theme.Accent, 0.55f * it.HoverT), 1);

            // 图标：一个小屏幕。蓝光 = 四周淡蓝边；暗屏 = 深色屏幕里一弯月亮
            var ic = new RectangleF(r.Left + 14 * s, r.Top + (r.Height - 36 * s) / 2, 44 * s, 36 * s);
            if (!dark)
            {
                Draw.Fill(g, ic, 7 * s, theme.Dark ? Color.FromArgb(255, 52, 58, 68) : Color.FromArgb(255, 226, 232, 241));
                Draw.Stroke(g, RectangleF.Inflate(ic, -1.2f * s, -1.2f * s), 6 * s, Draw.Alpha(Theme.Blue, 0.85f), 2f * s);
                Draw.Stroke(g, RectangleF.Inflate(ic, -3.6f * s, -3.6f * s), 4 * s, Draw.Alpha(Theme.Blue, 0.28f), 2.4f * s);
            }
            else
            {
                Draw.Fill(g, ic, 7 * s, Color.FromArgb(255, 22, 24, 30));
                float m = 14 * s;
                var moon = new RectangleF(ic.Left + (ic.Width - m) / 2, ic.Top + (ic.Height - m) / 2, m, m);
                using (var path = new GraphicsPath())
                using (var cut = new GraphicsPath())
                {
                    path.AddEllipse(moon);
                    var c2 = moon; c2.Offset(m * 0.38f, -m * 0.22f);
                    cut.AddEllipse(c2);
                    var reg = new Region(path);
                    reg.Exclude(cut);
                    using (var b = new SolidBrush(Color.FromArgb(235, 210, 220, 235))) g.FillRegion(b, reg);
                    reg.Dispose();
                }
            }

            float tx = ic.Right + 14 * s;
            // 右侧键帽
            // 键帽：可以点，点了进入录制
            string kt = recording ? "请按新的快捷键" : (string.IsNullOrEmpty(keys) ? "未设置" : keys);
            Font useF = recording || string.IsNullOrEmpty(keys) ? sf : kf;
            float kw = Draw.Measure(g, kt, useF) + 16 * s, kh = 24 * s;
            var kr = new RectangleF(r.Right - 12 * s - kw, r.Top + (r.Height - kh) / 2, kw, kh);
            Place(keyItem, RectangleF.Inflate(kr, 4 * s, 6 * s), rise); // 命中区比画出来的大一点，好点
            Color kbg = Draw.Mix(theme.KeyCap, theme.CardHover, keyItem.HoverT * 0.6f);
            kbg = Draw.Mix(kbg, theme.CardDown, keyItem.DownT);
            if (recording) kbg = Draw.Mix(kbg, Draw.Mix(theme.KeyCap, theme.Accent, theme.Dark ? 0.22f : 0.10f), recT);
            Draw.Fill(g, kr, 6 * s, kbg);
            Color kborder = Draw.Mix(theme.Divider, Draw.Alpha(theme.Accent, 0.7f), keyItem.HoverT);
            if (recording)
            {
                float pulse = (float)(0.55 + 0.45 * Math.Sin((DateTime.Now - DateTime.Today).TotalSeconds * Math.PI * 2 / 1.6));
                kborder = Draw.Mix(kborder, Draw.Alpha(theme.Accent, pulse), recT);
            }
            Draw.Stroke(g, RectangleF.Inflate(kr, -0.5f, -0.5f), 6 * s, kborder, recording ? 1.5f * s : 1);
            Color ktc = recording ? theme.Accent : (string.IsNullOrEmpty(keys) ? theme.Faint : theme.KeyText);
            Draw.Text(g, kt, useF, ktc, kr, StringAlignment.Center);

            float tw = kr.Left - 10 * s - tx;
            Draw.Text(g, title, tf, theme.Text, new RectangleF(tx, r.Top + 13 * s, tw, 22 * s), StringAlignment.Near);
            Draw.Text(g, sub, sf, theme.Sub, new RectangleF(tx, r.Top + 37 * s, tw, 18 * s), StringAlignment.Near);
        }

        void SwitchRow(Graphics g, Item it, RectangleF r, float rise, string text, float knob, Font f)
        {
            Place(it, r, rise);
            if (it.HoverT > 0) Draw.Fill(g, r, 8 * s, Draw.Alpha(theme.CardHover, it.HoverT));
            Draw.Text(g, text, f, theme.Text, new RectangleF(r.Left + 6 * s, r.Top, r.Width - 60 * s, r.Height), StringAlignment.Near);
            float tw = 36 * s, th = 20 * s;
            var tr = new RectangleF(r.Right - 6 * s - tw, r.Top + (r.Height - th) / 2, tw, th);
            float k = Draw.Ease(knob);
            Draw.Fill(g, tr, th / 2, Draw.Mix(theme.Track, theme.Accent, k));
            float kd = th - 4 * s;
            var kr = new RectangleF(tr.Left + 2 * s + (tw - th) * k, tr.Top + 2 * s, kd, kd);
            if (it.DownT > 0) kr.Inflate(1.2f * s * it.DownT, 0); // 按下时小圆点稍微压扁变宽
            Draw.Shadow(g, kr, kd / 2, 2 * s, 0.35f, 0.6f * s);
            Draw.Fill(g, kr, kd / 2, theme.Knob);
        }

        void TextButton(Graphics g, Item it, RectangleF r, float rise, string text, Font f, Color c)
        {
            Place(it, r, rise);
            Color bg = Draw.Alpha(Draw.Mix(theme.CardHover, theme.CardDown, it.DownT), Math.Max(it.HoverT, it.DownT));
            if (bg.A > 0) Draw.Fill(g, r, 8 * s, bg);
            Draw.Text(g, text, f, c, r, StringAlignment.Center);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) anim.Dispose();
            base.Dispose(disposing);
        }
    }
}
