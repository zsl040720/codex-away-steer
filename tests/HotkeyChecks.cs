using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 使用自己的消息窗口和非文字功能键，检查系统注册、录制及托管解锁。
    sealed class HotkeyChecks : NativeWindow
    {
        [StructLayout(LayoutKind.Explicit, Size = 40)]
        struct Input
        {
            [FieldOffset(0)] public uint type;
            [FieldOffset(8)] public ushort vk;
            [FieldOffset(12)] public uint flags;
        }

        [DllImport("user32.dll")] static extern uint SendInput(uint count, Input[] inputs, int size);
        InputGuard guard;

        protected override void WndProc(ref Message m)
        {
            if (guard != null) guard.OnWndProc(ref m);
            base.WndProc(ref m);
        }

        static void Pump(int ms)
        {
            var watch = Stopwatch.StartNew();
            do { Application.DoEvents(); Thread.Sleep(5); } while (watch.ElapsedMilliseconds < ms);
        }

        static void Send(Keys key, bool up)
        {
            var input = new Input { type = 1, vk = (ushort)key, flags = up ? 2u : 0u };
            if (SendInput(1, new[] { input }, 40) != 1) throw new InvalidOperationException("模拟按键失败");
        }

        static void Tap(Keys key)
        {
            Send(key, false);
            Send(key, true);
            Pump(70);
        }

        // 用临时资料真开一次托管：快捷键解不开，输错解不开，输对才解，数字不漏给前台窗口。
        public static void PinRun(string exe, string dir, Action<bool, string> check)
        {
            const string right = "2580";
            Directory.CreateDirectory(dir);
            new PinGate(dir).Set(right);
            File.WriteAllText(Path.Combine(dir, "settings.ini"), "PinGrace=0\nIdleAuto=False\nAutoStart=False\n");
            string queue = Path.Combine(dir, "queue.json");
            File.WriteAllText(queue, "{}");
            Func<string> log = () =>
            {
                string logs = Path.Combine(dir, "logs"), all = "";
                if (Directory.Exists(logs))
                    foreach (var f in Directory.GetFiles(logs, "*.log"))
                        using (var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))) all += r.ReadToEnd();
                return all;
            };
            using (var form = new Form { Text = "数字泄漏检查", Width = 300, Height = 120, TopMost = true })
            using (var box = new TextBox { Dock = DockStyle.Fill })
            {
                form.Controls.Add(box);
                form.Show(); form.Activate(); box.Focus();
                Pump(300);
                var info = new ProcessStartInfo(exe, "--sim \"" + queue + "\" --data \"" + dir + "\" --lock glow --exit-after 14") { UseShellExecute = false };
                using (var app = Process.Start(info))
                {
                    try
                    {
                        var watch = Stopwatch.StartNew();
                        while (!log().Contains("进入蓝光托管") && !app.HasExited && watch.ElapsedMilliseconds < 6000) Pump(50);
                        if (app.HasExited || !log().Contains("进入蓝光托管")) throw new InvalidOperationException("模拟托管没打开");
                        Pump(600);
                        Send(Keys.LControlKey, false); Send(Keys.LMenu, false); Tap(Keys.L); Send(Keys.LMenu, true); Send(Keys.LControlKey, true);
                        Pump(500);
                        check(!log().Contains("解锁（"), "设了密码，快捷键解不开");
                        for (int i = 0; i < 4; i++) Tap(Keys.D1);
                        Pump(500);
                        check(!log().Contains("解锁（"), "输错解不开");
                        Tap(Keys.D2); Tap(Keys.D5); Tap(Keys.NumPad8);
                        Send(Keys.D0, false);
                        bool early;
                        try { for (int i = 0; i < 12; i++) { Pump(50); Send(Keys.D0, false); } early = log().Contains("解锁（"); }
                        finally { Send(Keys.D0, true); }
                        watch.Restart();
                        while (!log().Contains("解锁（") && watch.ElapsedMilliseconds < 2000) Pump(30);
                        string text = log();
                        check(!early && text.Contains("解锁（输对了密码）"), "输对才解锁，等手指离开数字键才撤掉拦截");
                        Pump(300);
                        check(box.Text == "", "敲的数字没有漏进前台窗口（前台焦点：" + (Form.ActiveForm == form ? "是" : "否") + "）");
                        check(!text.Contains(right) && !text.Contains("1111"), "记录里没有密码");
                    }
                    finally { if (!app.WaitForExit(16000)) app.Kill(); }
                }
            }
        }

        public void Run(Action<bool, string> check)
        {
            var empty = new HotkeySpec();
            var single = HotkeySpec.Parse("F23");
            var combo = HotkeySpec.Parse("Ctrl+F22");
            var occupied = HotkeySpec.Parse("F24");
            var thread = Thread.CurrentThread.ManagedThreadId;
            var recorded = new List<string>();
            int entered = 0, unlocked = 0;
            long elapsed = -1;
            var watch = new Stopwatch();
            CreateHandle(new CreateParams());
            try
            {
                guard = new InputGuard(Handle, empty, empty);
                guard.Hotkey += style => {
                    if (guard.Locked) { unlocked++; elapsed = watch.ElapsedMilliseconds; }
                    else entered++;
                };
                string error;
                check(guard.HotkeysOk && guard.TrySetHotkey(LockStyle.Glow, single, out error) &&
                    guard.TrySetHotkey(LockStyle.Dark, combo, out error), "空键不报错，可注册单键和组合键");
                check(!guard.TrySetHotkey(LockStyle.Dark, single, out error) && error.Length <= 22,
                    "拒绝两个形态用同一个键");
                if (!Native.RegisterHotKey(Handle, 88, 0x4000, occupied.Vk))
                    throw new InvalidOperationException("测试占位键 F24 已被占用");
                try
                {
                    check(!guard.TrySetHotkey(LockStyle.Glow, occupied, out error) && !string.IsNullOrEmpty(error)
                        && error.Length <= 22, "系统注册冲突返回短提示");
                }
                finally { Native.UnregisterHotKey(Handle, 88); }

                bool onUi = true;
                Action<string> record = s => {
                    onUi &= thread == Thread.CurrentThread.ManagedThreadId;
                    recorded.Add(s);
                };
                guard.BeginCapture(k => record(k.Display), () => record("取消"), () => record("清空"));
                Send(Keys.F23, false);
                Tap(Keys.F23); // 自动重复
                Send(Keys.LControlKey, false);
                Tap(Keys.F22);
                Send(Keys.LControlKey, true);
                Tap(Keys.Escape);
                Tap(Keys.Back);
                guard.EndCapture();
                check(onUi && entered == 0 && string.Join(",", recorded) == "F23,Ctrl+F22,取消,清空",
                    "界面线程录制、重复去重、抑制旧热键、Esc 取消、Backspace 清空（收到 " + recorded.Count + " 个，应为 4 个）");

                Tap(Keys.F23);
                check(entered == 1, "换键冲突后旧单键仍可按一下进入");
                var digits = new List<int>();
                guard.PinKey += k => digits.Add(k);
                guard.Locked = true;
                Send(Keys.D7, false);
                Send(Keys.D7, false); // 自动重复
                Pump(40);
                bool heldDown = guard.PinKeyDown;
                Tap(Keys.D7);
                Tap(Keys.NumPad0);
                Tap(Keys.Clear);      // 没开 NumLock 的小键盘 5
                Tap(Keys.Back);
                Tap(Keys.Escape);
                Tap(Keys.F20);
                check(heldDown && !guard.PinKeyDown && string.Join(",", digits) == "7,0,5,-1,-2",
                    "托管中收数字、小键盘、退格和清空，按住不放只算一次");
                Tap(Keys.F23);
                Pump(1100);
                check(unlocked == 0, "托管中短按单键不解锁");
                watch.Start();
                Send(Keys.F23, false);
                try
                {
                    Pump(540);
                    Send(Keys.F23, false);
                    Pump(640);
                    Send(Keys.F23, false);
                    Pump(80);
                }
                finally { Send(Keys.F23, true); }
                check(unlocked == 1 && elapsed >= 1000, "单键按住满一秒才解锁，重复按下只触发一次");
                guard.Locked = false;
                check(guard.TrySetHotkey(LockStyle.Glow, empty, out error) && guard.HotkeysOk &&
                    Native.RegisterHotKey(Handle, 88, 0x4000, single.Vk), "清空后释放系统热键");
                Native.UnregisterHotKey(Handle, 88);
            }
            finally
            {
                if (guard != null) guard.Dispose();
                DestroyHandle();
            }
        }
    }
}
