using System;
using System.Collections.Generic;
using System.Diagnostics;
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
                    "界面线程录制、重复去重、抑制旧热键、Esc 取消、Backspace 清空");

                Tap(Keys.F23);
                check(entered == 1, "换键冲突后旧单键仍可按一下进入");
                guard.Locked = true;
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
