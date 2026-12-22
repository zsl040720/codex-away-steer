using System;
using System.Drawing;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 主窗口里设、改、关解锁密码的小窗：盖在内容上，下面的控件这时点不了。
    sealed class PinSheet
    {
        public enum Goal { Set, Change, Off }
        const string Prefix = "sheet:";

        public event Action<string> Finished; // 参数是写进日志的一句话，不含密码
        public bool Open { get; private set; }
        readonly float[] fill = new float[PinGate.MaxLen];
        float shown, shake, padT;
        bool pad, bad;
        PinGate gate;
        Goal goal;
        int stage; // 0 输旧密码，1 设新密码，2 再输一遍
        string entry = "", first = "", msg = "";

        public bool Visible { get { return shown > 0; } }
        int Slots { get { return stage == 0 ? Math.Max(PinGate.MinLen, gate.Len) : stage == 2 ? first.Length : PinGate.MaxLen; } }

        public void Start(PinGate g, Goal what)
        {
            gate = g; goal = what; stage = what == Goal.Set ? 1 : 0;
            entry = first = msg = ""; bad = false; pad = false; padT = 0; shake = 0;
            Array.Clear(fill, 0, fill.Length);
            Open = true;
        }

        public void Close() { Open = false; entry = first = ""; }
        public void CloseNow() { Close(); shown = 0; }

        public bool Step(float dt)
        {
            float a = Kit.Toward(shown, Open ? 1 : 0, dt / 0.18f), p = Kit.Toward(padT, pad ? 1 : 0, dt / 0.2f);
            bool moving = a != shown || p != padT;
            shown = a; padT = p;
            if (Open) moving |= PinUi.Step(fill, entry.Length, ref shake, dt) || (stage == 0 && gate.WaitSeconds > 0);
            return moving;
        }

        // 点了小窗里的控件；不是这里的键返回 false
        public bool Click(string key)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            if (!Open) return true;
            int? k = PinUi.KeyOf(key, Prefix);
            if (k != null) Press(k.Value);
            else if (key == Prefix + "pad") pad = !pad;
            else if (key == Prefix + "next") Next();
            else if (key == Prefix + "cancel") Close();
            return true;
        }

        public void Key(Keys k)
        {
            if (!Open) return;
            if (k >= Keys.D0 && k <= Keys.D9) Press(k - Keys.D0);
            else if (k >= Keys.NumPad0 && k <= Keys.NumPad9) Press(k - Keys.NumPad0);
            else if (k == Keys.Back) Press(PinGate.Back);
            else if (k == Keys.Enter) Next();
            else if (k == Keys.Escape) Close();
        }

        void Wrong(string text) { msg = text; bad = true; shake = 1; entry = ""; }

        void Press(int k)
        {
            if (stage == 0 && gate.WaitSeconds > 0) return;
            if (k == PinGate.Clear) entry = "";
            else if (k == PinGate.Back) { if (entry.Length > 0) entry = entry.Substring(0, entry.Length - 1); }
            else if (entry.Length < Slots) { entry += (char)('0' + k); msg = ""; bad = false; }
            if (stage != 1 && entry.Length == Slots) Next();
        }

        void Next()
        {
            if (stage == 0)
            {
                if (entry.Length < Slots) return;
                var r = gate.Try(entry);
                if (r != PinResult.Ok) { Wrong(gate.WaitSeconds > 0 ? "" : "密码不对，还能试 " + gate.FailsLeft + " 次"); return; }
                entry = "";
                if (goal != Goal.Off) { stage = 1; msg = ""; return; }
                try { gate.Remove(); }
                catch (Exception ex) { Wrong("没关掉：密码文件删不掉（" + ex.GetType().Name + "）"); return; }
                Done("设置：解锁密码 关闭");
            }
            else if (stage == 1)
            {
                if (entry.Length < PinGate.MinLen) return;
                first = entry; entry = ""; stage = 2; msg = "";
                Array.Clear(fill, 0, fill.Length);
            }
            else
            {
                if (entry.Length < Slots) return;
                if (entry != first) { stage = 1; first = ""; Wrong("两次不一样，请重新设一个"); return; }
                try { gate.Set(entry); }
                catch (Exception ex) { stage = 1; first = ""; Wrong("没存上：" + ex.GetType().Name); return; }
                Done(goal == Goal.Set ? "设置：解锁密码 打开" : "设置：解锁密码 已修改");
            }
        }

        void Done(string log)
        {
            Close();
            var h = Finished; if (h != null) h(log);
        }

        internal void Preview(PinGate g, Goal what, int toStage, string typed, bool showPad, bool wrong)
        {
            Start(g, what);
            stage = toStage; first = toStage == 2 ? "0000" : ""; entry = typed; pad = showPad; padT = pad ? 1 : 0; shown = 1;
            for (int i = 0; i < typed.Length; i++) fill[i] = 1;
            if (wrong) { Wrong(stage == 0 ? "密码不对，还能试 4 次" : "两次不一样，请重新设一个"); shake = 0.6f; }
        }

        public void Paint(Graphics g, Kit kit, RectangleF win, System.Drawing.Drawing2D.GraphicsPath shape)
        {
            if (shown <= 0 || gate == null) return;
            // 小窗开着时，下面的控件都不能点
            foreach (var it in kit.Items.Values)
                if (!it.Key.StartsWith(Prefix, StringComparison.Ordinal)) { it.R = RectangleF.Empty; it.Hover = it.Down = false; }
            var T = kit.T;
            float s = kit.S, e = Draw.Ease(shown), pe = Draw.Ease(padT);
            using (var b = new SolidBrush(Color.FromArgb((int)((T.Dark ? 130 : 80) * e), 0, 0, 0))) g.FillPath(b, shape);
            float cw = 340 * s, ch = (206 + 214 * pe) * s;
            var card = new RectangleF(win.Left + (win.Width - cw) / 2, win.Top + (win.Height - ch) / 2 + (1 - e) * 10 * s, cw, ch);
            kit.DimK = e;
            Draw.Shadow(g, card, 14 * s, 20 * s, 0.35f * e, 6 * s);
            Draw.Fill(g, card, 14 * s, Draw.Alpha(Color.FromArgb(255, T.Panel), e));
            Draw.Stroke(g, RectangleF.Inflate(card, -0.5f, -0.5f), 14 * s, Draw.Alpha(T.PanelBorder, e), 1);
            float x = card.Left + 22 * s, iw = cw - 44 * s, y = card.Top + 20 * s;
            using (var title = new Font("Microsoft YaHei UI", 15 * s, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var body = new Font("Microsoft YaHei UI", 13 * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var small = new Font("Microsoft YaHei UI", 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var num = new Font("Segoe UI", 17 * s, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                string[] titles = { "输入当前密码", goal == Goal.Set ? "设置解锁密码" : "设置新密码", "再次输入" };
                Draw.Text(g, titles[stage], title, kit.Dm(T.Text), new RectangleF(x, y, iw, 24 * s), StringAlignment.Near);
                y += 36 * s;
                var row = new RectangleF(x, y, iw, 46 * s);
                Draw.Fill(g, row, row.Height / 2, kit.Dm(T.Card));
                PinUi.Dots(g, kit, row, Slots, fill, shake);
                PinUi.Toggle(g, kit, Prefix + "pad", new RectangleF(row.Right - 41 * s, row.Top + 5 * s, 36 * s, 36 * s), pe);
                y += 56 * s;
                int wait = stage == 0 ? gate.WaitSeconds : 0;
                string hint = wait > 0 ? "连错 5 次，等 " + wait + " 秒再试" : msg != "" ? msg :
                    stage == 1 ? "输入 4～6 位数字，也可点右侧图标用鼠标输入" : stage == 2 ? "请与刚才的密码保持一致" : "使用键盘输入，也可点右侧图标用鼠标输入";
                Draw.Text(g, hint, small, kit.Dm(wait > 0 || (bad && msg != "") ? T.Danger : T.Sub), new RectangleF(x, y, iw, 18 * s), StringAlignment.Near);
                y += 28 * s;
                if (pe > 0)
                {
                    kit.DimK = e * pe;
                    var st = g.Save();
                    g.SetClip(new RectangleF(card.Left, y, cw, 214 * s * pe), System.Drawing.Drawing2D.CombineMode.Intersect);
                    PinUi.Pad(g, kit, Prefix, new RectangleF(x, y, iw, 200 * s), num, small, pad && wait == 0);
                    g.Restore(st);
                    kit.DimK = e;
                    y += 214 * s * pe;
                }
                float bw = 84 * s, bh = 32 * s;
                var nr = new RectangleF(card.Right - 22 * s - bw, y + 6 * s, bw, bh);
                bool can = stage == 1 && entry.Length >= PinGate.MinLen;
                if (stage == 1)
                {
                    // 主按钮：位数不够时淡着
                    var it = kit[Prefix + "next"];
                    kit.Place(it, nr, can);
                    Color bg = Draw.Mix(Draw.Mix(T.Accent, Color.White, can ? it.HoverT * 0.12f : 0), Color.Black, can ? it.DownT * 0.15f : 0);
                    Draw.Fill(g, nr, bh / 2, kit.Dm(can ? bg : T.Track));
                    Draw.Text(g, "下一步", body, kit.Dm(can ? T.AccentText : T.Sub), nr, StringAlignment.Center);
                }
                var cr = stage == 1 ? new RectangleF(nr.Left - 10 * s - bw, nr.Top, bw, bh) : nr;
                var ci = kit[Prefix + "cancel"];
                kit.Place(ci, cr);
                Draw.Fill(g, cr, bh / 2, kit.Dm(Draw.Mix(Draw.Mix(T.Card, T.CardHover, ci.HoverT), T.CardDown, ci.DownT)));
                Draw.Text(g, "取消", body, kit.Dm(T.Text), cr, StringAlignment.Center);
            }
            kit.DimK = 1;
        }
    }
}
