using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    enum LockStyle { Glow, Dark }

    struct HotkeySpec
    {
        public uint Mods, Vk;
        public const uint Alt = 1, Ctrl = 2, Shift = 4, Win = 8;
        public static readonly HotkeySpec DefaultGlow = new HotkeySpec { Mods = Ctrl | Alt, Vk = 'L' };
        public static readonly HotkeySpec DefaultDark = new HotkeySpec { Mods = Ctrl | Alt, Vk = 'K' };

        public bool IsEmpty { get { return Vk == 0; } }
        public bool IsSingle { get { return !IsEmpty && Mods == 0; } }
        public string Display { get { return IsEmpty ? "未设置" : Serialize(); } }

        static string KeyName(uint vk)
        {
            if (vk >= '0' && vk <= '9') return ((char)vk).ToString();
            switch ((Keys)vk)
            {
                case Keys.Scroll: return "ScrollLock";
                case Keys.Back: return "Backspace";
                case Keys.Escape: return "Esc";
                case Keys.Enter: return "Enter";
                default: return ((Keys)vk).ToString();
            }
        }

        public string Serialize()
        {
            if (IsEmpty) return "";
            var parts = new List<string>();
            if ((Mods & Ctrl) != 0) parts.Add("Ctrl");
            if ((Mods & Alt) != 0) parts.Add("Alt");
            if ((Mods & Shift) != 0) parts.Add("Shift");
            if ((Mods & Win) != 0) parts.Add("Win");
            parts.Add(KeyName(Vk));
            return string.Join("+", parts);
        }

        public static HotkeySpec Parse(string s)
        {
            HotkeySpec h;
            return TryParse(s, out h) ? h : new HotkeySpec();
        }

        internal static bool TryParse(string s, out HotkeySpec h)
        {
            h = new HotkeySpec();
            if (string.IsNullOrWhiteSpace(s) || s.Trim() == "未设置") return true;
            var parts = s.Split('+');
            for (int i = 0; i < parts.Length - 1; i++)
            {
                uint bit;
                switch (parts[i].Trim().ToUpperInvariant())
                {
                    case "CTRL": bit = Ctrl; break;
                    case "ALT": bit = Alt; break;
                    case "SHIFT": bit = Shift; break;
                    case "WIN": bit = Win; break;
                    default: return false;
                }
                if ((h.Mods & bit) != 0) return false;
                h.Mods |= bit;
            }
            string key = parts[parts.Length - 1].Trim();
            foreach (Keys k in Enum.GetValues(typeof(Keys)))
            {
                uint vk = (uint)k;
                if (vk < 8 || vk > 254) continue;
                if (!key.Equals(KeyName(vk), StringComparison.OrdinalIgnoreCase)) continue;
                h.Vk = vk;
                return Validate(h) == null;
            }
            return false;
        }

        public static string Validate(HotkeySpec h)
        {
            if (h.IsEmpty && h.Mods == 0) return null;
            uint v = h.Vk;
            if (h.Mods > 15 || v < 8 || v > 254 || !Enum.IsDefined(typeof(Keys), (Keys)v) ||
                (v >= 0x10 && v <= 0x12) || (v >= 0xa0 && v <= 0xa5) || v == 0x5b || v == 0x5c ||
                v == 0xe5 || v == 0xe7)
                return "请按有效按键，不能只用修饰键";
            if (!h.IsSingle || (v >= 0x70 && v <= 0x87) || (v >= 0x60 && v <= 0x6f) ||
                v == (uint)Keys.Pause || v == (uint)Keys.Scroll || v == (uint)Keys.Insert ||
                v == (uint)Keys.NumLock || v == (uint)Keys.PrintScreen) return null;
            return "请加上 Ctrl、Alt、Shift 或 Win";
        }
    }
}
