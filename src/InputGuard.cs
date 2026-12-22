using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 所有状态和回调属于 UI 线程。平时只注册快捷键，托管和显式录制期间才装钩子。
    sealed class InputGuard : IDisposable
    {
        sealed class Binding
        {
            public readonly LockStyle Style;
            public int Id;
            public HotkeySpec Key;
            public bool Registered, Down, HeldAtStart;
            public string Error = "";
            public Binding(LockStyle style, int id) { Style = style; Id = id; }
        }

        readonly Binding glow = new Binding(LockStyle.Glow, 0x401);
        readonly Binding dark = new Binding(LockStyle.Dark, 0x402);
        readonly IntPtr window;
        readonly Native.HookProc keyboardProc, mouseProc;
        readonly Control dispatch = new Control();
        readonly Timer holdTick = new Timer { Interval = 25 };
        readonly Stopwatch held = new Stopwatch();
        Binding holding;

        IntPtr keyboard, mouse;
        int modifiers, heldBeforeLock, generation;
        bool disposed, hotkeyPending, mousePending;
        Native.POINT anchor;
        Action<HotkeySpec> got;
        Action cancelled, cleared;
        uint captureKey;
        readonly HashSet<int> digitsDown = new HashSet<int>(); // 按着没放的数字键：去掉自动重复

        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out Native.POINT point);

        public event Action<LockStyle> Hotkey;
        public event Action MouseActivity;
        public event Action<int> PinKey; // 托管中敲了数字（0～9）、退格或 Esc；按键本身照样拦下
        // 还有数字键按着：这时撤掉拦截，自动重复会把数字打进别的程序
        public bool PinKeyDown { get { return digitsDown.Count > 0; } }
        public bool HotkeysOk { get { return glow.Error == "" && dark.Error == ""; } }
        public string HotkeyError { get { return glow.Error + dark.Error; } }

        public InputGuard(IntPtr hotkeyWindow, HotkeySpec glowKey, HotkeySpec darkKey)
        {
            if (hotkeyWindow == IntPtr.Zero) throw new ArgumentException("缺少热键窗口");
            window = hotkeyWindow;
            keyboardProc = Keyboard;
            mouseProc = Mouse;
            dispatch.CreateControl();
            holdTick.Tick += CheckHold;
            Init(glow, glowKey);
            Init(dark, darkKey);
        }

        void Init(Binding slot, HotkeySpec key)
        {
            string error;
            if (TrySetHotkey(slot.Style, key, out error)) return;
            // 系统注册冲突时，托管期间仍能用配置的有效按键解锁。
            if (HotkeySpec.Validate(key) == null && !key.Equals(glow.Key)) slot.Key = key;
            slot.Error = error;
        }

        public bool TrySetHotkey(LockStyle slot, HotkeySpec spec, out string error)
        {
            if (disposed) throw new ObjectDisposedException("InputGuard");
            var item = slot == LockStyle.Glow ? glow : dark;
            var other = slot == LockStyle.Glow ? dark : glow;
            error = HotkeySpec.Validate(spec);
            if (error != null) return false;
            if (!spec.IsEmpty && spec.Equals(other.Key))
            {
                error = "蓝光和暗屏不能用同一个快捷键。";
                return false;
            }
            if (spec.Equals(item.Key) && item.Registered) return true;
            // 先用备用编号注册，失败时原来的按键仍可用；旧编号的延迟消息自动失效。
            int next = item.Id ^ 4;
            if (!spec.IsEmpty && !Native.RegisterHotKey(window, next, spec.Mods | 0x4000, spec.Vk))
            {
                error = spec.Display.Length <= 12 ? spec.Display + " 已被占用或不可用" : "快捷键已被占用或不可用";
                return false;
            }
            if (item.Registered) Native.UnregisterHotKey(window, item.Id);
            item.Id = next;
            item.Key = spec;
            item.Registered = !spec.IsEmpty;
            item.Error = "";
            return true;
        }

        public void OnWndProc(ref Message m)
        {
            if (disposed || keyboard != IntPtr.Zero || m.Msg != 0x312 || m.HWnd != window) return;
            int id = (int)m.WParam;
            if (glow.Registered && id == glow.Id) Fire(glow.Style);
            if (dark.Registered && id == dark.Id) Fire(dark.Style);
        }

        void Fire(LockStyle style)
        {
            var h = Hotkey;
            if (h != null) h(style);
        }

        public void BeginCapture(Action<HotkeySpec> onKey, Action onCancel, Action onClear)
        {
            if (disposed) throw new ObjectDisposedException("InputGuard");
            if (Locked) throw new InvalidOperationException("请先解除托管。");
            if (onKey == null || onCancel == null || onClear == null) throw new ArgumentNullException();
            EndCapture();
            got = onKey;
            cancelled = onCancel;
            cleared = onClear;
            Attach(false);
        }

        public void EndCapture()
        {
            if (got != null) Detach();
        }

        public bool Locked
        {
            get { return keyboard != IntPtr.Zero && got == null; }
            set
            {
                if (value == Locked) return;
                if (disposed) throw new ObjectDisposedException("InputGuard");
                if (!value) { Detach(); return; }
                EndCapture();
                Attach(true);
            }
        }

        void Attach(bool protect)
        {
            ++generation;
            // 进入前系统已收到的按键允许抬起；之后只根据事件左右分开记修饰键。
            foreach (int vk in new int[] { 0xa2, 0xa3, 0xa4, 0xa5, 0xa0, 0xa1, 0x5b, 0x5c })
                if (GetAsyncKeyState(vk) < 0) modifiers |= Modifier(vk);
            heldBeforeLock = modifiers;
            var module = Native.GetModuleHandle(null);
            if (protect)
            {
                foreach (var item in new[] { glow, dark })
                    item.HeldAtStart = item.Down = !item.Key.IsEmpty && GetAsyncKeyState((int)item.Key.Vk) < 0;
                GetCursorPos(out anchor);
                mouse = Native.SetWindowsHookEx(14, mouseProc, module, 0);
            }
            if (!protect || mouse != IntPtr.Zero) keyboard = Native.SetWindowsHookEx(13, keyboardProc, module, 0);
            if (keyboard == IntPtr.Zero)
            {
                Detach();
                throw new InvalidOperationException(protect ? "无法启用输入保护，已取消托管。" : "无法开始录制快捷键。");
            }
        }

        static int Modifier(int vk)
        {
            switch (vk)
            {
                case 0x11: case 0xa2: return 1;
                case 0xa3: return 2;
                case 0x12: case 0xa4: return 4;
                case 0xa5: return 8;
                case 0x10: case 0xa0: return 16;
                case 0xa1: return 32;
                case 0x5b: return 64;
                case 0x5c: return 128;
                default: return 0;
            }
        }

        uint Mods
        {
            get
            {
                return ((modifiers & 3) != 0 ? HotkeySpec.Ctrl : 0) |
                       ((modifiers & 12) != 0 ? HotkeySpec.Alt : 0) |
                       ((modifiers & 48) != 0 ? HotkeySpec.Shift : 0) |
                       ((modifiers & 192) != 0 ? HotkeySpec.Win : 0);
            }
        }

        IntPtr Keyboard(int code, IntPtr w, IntPtr l)
        {
            if (code < 0 || keyboard == IntPtr.Zero) return Native.CallNextHookEx(keyboard, code, w, l);
            int vk = Marshal.ReadInt32(l), bit = Modifier(vk);
            bool up = (int)w == 0x101 || (int)w == 0x105;
            bool release = false;
            if (bit != 0)
            {
                if (up)
                {
                    modifiers &= ~bit;
                    release = (heldBeforeLock & bit) != 0;
                    heldBeforeLock &= ~bit;
                }
                else
                {
                    modifiers |= bit;
                    StopHold();
                }
            }
            else if (got != null)
            {
                if (up && captureKey == vk) captureKey = 0;
                else if (!up && captureKey == 0)
                {
                    captureKey = (uint)vk;
                    Capture(new HotkeySpec { Mods = Mods, Vk = (uint)vk });
                }
            }
            else
            {
                release = Match(glow, vk, up) | Match(dark, vk, up);
                Digit(vk, up, (Marshal.ReadInt32(l, 8) & 1) != 0);
            }
            // 只放行进入前系统已接收过的相关键的抬起，避免解锁后 Ctrl/Alt 卡住。
            return release ? Native.CallNextHookEx(keyboard, code, w, l) : new IntPtr(1);
        }

        static readonly int[] NavDigits = { 0x2d, 0x23, 0x28, 0x22, 0x25, 0x0c, 0x27, 0x24, 0x26, 0x21 };

        static int? PinKeyOf(int vk, bool extended)
        {
            if (vk >= 0x30 && vk <= 0x39) return vk - 0x30;
            if (vk >= 0x60 && vk <= 0x69) return vk - 0x60;
            if (vk == 8) return PinGate.Back;
            if (vk == 27) return PinGate.Clear;
            // 小键盘没开 NumLock 时发的是方向键一类；托管中 NumLock 也按不动，所以照数字认
            int i = extended ? -1 : Array.IndexOf(NavDigits, vk);
            return i >= 0 ? i : (int?)null;
        }

        void Digit(int vk, bool up, bool extended)
        {
            if (up) { digitsDown.Remove(vk); return; }
            int? key = PinKeyOf(vk, extended);
            if (key == null || Mods != 0 || !digitsDown.Add(vk)) return;
            int current = generation, k = key.Value;
            dispatch.BeginInvoke((Action)delegate
            {
                var h = PinKey;
                if (Locked && generation == current && h != null) h(k);
            });
        }

        void Capture(HotkeySpec key)
        {
            int current = generation;
            dispatch.BeginInvoke((Action)delegate
            {
                if (generation != current || got == null) return;
                if (key.IsSingle && key.Vk == (uint)Keys.Escape) cancelled();
                else if (key.IsSingle && key.Vk == (uint)Keys.Back) cleared();
                else got(key);
            });
        }

        bool Match(Binding item, int vk, bool up)
        {
            if (item.Key.IsEmpty || item.Key.Vk != vk) return false;
            if (up)
            {
                if (holding == item)
                {
                    // 恰好满一秒松手时，UI 定时器可能尚未收到下一次 Tick。
                    if (held.ElapsedMilliseconds >= 1000 && !hotkeyPending) Post(true, item.Style);
                    StopHold();
                }
                bool release = item.HeldAtStart;
                item.HeldAtStart = item.Down = false;
                return release;
            }
            if (item.Down) return false;
            item.Down = true;
            if (Mods != item.Key.Mods || hotkeyPending) return false;
            if (item.Key.IsSingle)
            {
                holding = item;
                held.Restart();
                holdTick.Start();
            }
            else Post(true, item.Style);
            return false;
        }

        void CheckHold(object sender, EventArgs e)
        {
            if (holding == null || held.ElapsedMilliseconds < 1000) return;
            var style = holding.Style;
            StopHold();
            if (Locked && !hotkeyPending) Fire(style);
        }

        void StopHold()
        {
            if (holding == null) return;
            holdTick.Stop();
            held.Reset();
            holding = null;
        }

        IntPtr Mouse(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0 && Locked && !mousePending)
            {
                var e = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(Native.MSLLHOOKSTRUCT));
                int msg = (int)w;
                long dx = e.pt.x - anchor.x, dy = e.pt.y - anchor.y;
                if ((e.flags & 3) == 0 && (msg == 0x200 ? dx * dx + dy * dy > 9 : msg >= 0x201 && msg <= 0x20e))
                {
                    anchor = e.pt;
                    Post(false, LockStyle.Glow);
                }
            }
            return Native.CallNextHookEx(mouse, code, w, l);
        }

        void Post(bool key, LockStyle style)
        {
            if (key) hotkeyPending = true;
            else mousePending = true;
            int current = generation;
            dispatch.BeginInvoke((Action)delegate
            {
                if (!Locked || generation != current) return;
                if (key)
                {
                    hotkeyPending = false;
                    var h = Hotkey;
                    if (h != null) h(style);
                }
                else
                {
                    mousePending = false;
                    var m = MouseActivity;
                    if (m != null) m();
                }
            });
        }

        void Detach()
        {
            ++generation;
            StopHold();
            if (keyboard != IntPtr.Zero) Native.UnhookWindowsHookEx(keyboard);
            if (mouse != IntPtr.Zero) Native.UnhookWindowsHookEx(mouse);
            keyboard = mouse = IntPtr.Zero;
            modifiers = heldBeforeLock = 0;
            got = null;
            cleared = cancelled = null;
            captureKey = 0;
            digitsDown.Clear();
            hotkeyPending = mousePending = false;
        }

        public void Dispose()
        {
            if (disposed) return;
            Detach();
            if (glow.Registered) Native.UnregisterHotKey(window, glow.Id);
            if (dark.Registered) Native.UnregisterHotKey(window, dark.Id);
            holdTick.Dispose();
            dispatch.Dispose();
            disposed = true;
        }
    }
}
