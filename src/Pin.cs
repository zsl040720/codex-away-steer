using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CodexAwaySteer
{
    enum PinResult { Typing, Wrong, Blocked, Ok }

    // 解锁密码：4～6 位数字。只存加盐后的校验值，不存原文，也不写进日志。
    // 忘了密码：结束程序，删掉数据目录里的 unlock.pin，再打开就没有密码了。
    // 界面线程专用。计时用秒表，改系统时间不影响。
    sealed class PinGate
    {
        public const int MinLen = 4, MaxLen = 6, MaxFails = 5, BlockSeconds = 30;
        public const int Back = -1, Clear = -2; // Press 的两个功能键
        const int Rounds = 50000;

        readonly string file;
        readonly Func<double> now;
        byte[] salt, hash;
        int rounds, fails;
        double blockedUntil, freeUntil;

        public int Len { get; private set; }
        public string Entry { get; private set; }

        public PinGate(string dir, Func<double> clock = null)
        {
            file = Path.Combine(dir, "unlock.pin");
            now = clock ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
            Entry = "";
            Load();
        }

        public bool Enabled { get { return hash != null; } }
        public int FailsLeft { get { return MaxFails - fails; } }
        public int WaitSeconds { get { return (int)Math.Ceiling(Math.Max(0, blockedUntil - now() - 1e-6)); } }
        // 刚进托管留的余地：还剩几秒不用密码
        public int FreeSeconds { get { return Enabled ? (int)Math.Ceiling(Math.Max(0, freeUntil - now() - 1e-6)) : 0; } }
        public bool Required { get { return Enabled && now() >= freeUntil; } }

        public void Begin(int freeSeconds) { Entry = ""; freeUntil = now() + freeSeconds; }
        public void ClearEntry() { Entry = ""; }

        void Load()
        {
            try
            {
                if (!File.Exists(file)) return;
                var p = File.ReadAllText(file, Encoding.ASCII).Trim().Split('|');
                int len = int.Parse(p[1], CultureInfo.InvariantCulture), n = int.Parse(p[2], CultureInfo.InvariantCulture);
                byte[] a = Convert.FromBase64String(p[3]), b = Convert.FromBase64String(p[4]);
                if (p[0] != "1" || len < MinLen || len > MaxLen || n < 1 || n > 1000000 || a.Length < 8 || b.Length != 20) throw new FormatException();
                Len = len; rounds = n; salt = a; hash = b;
            }
            catch (Exception ex)
            {
                // 文件坏了谁也输不对，会把主人自己关在外面：当作没设密码，并记一行
                Log.Write("解锁密码文件读不了，当作没设密码：" + ex.GetType().Name);
            }
        }

        static byte[] Derive(string pin, byte[] salt, int rounds)
        {
            using (var d = new Rfc2898DeriveBytes(pin, salt, rounds)) return d.GetBytes(20);
        }

        public static bool Valid(string pin)
        {
            if (pin == null || pin.Length < MinLen || pin.Length > MaxLen) return false;
            foreach (char c in pin) if (c < '0' || c > '9') return false;
            return true;
        }

        // 先写盘再生效；写不进去会抛异常，原来的密码不变
        public void Set(string pin)
        {
            if (!Valid(pin)) throw new ArgumentException("密码要 4～6 位数字");
            var s = new byte[16];
            using (var r = new RNGCryptoServiceProvider()) r.GetBytes(s);
            var h = Derive(pin, s, Rounds);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string tmp = file + ".tmp";
            File.WriteAllText(tmp, "1|" + pin.Length + "|" + Rounds + "|" + Convert.ToBase64String(s) + "|" + Convert.ToBase64String(h), Encoding.ASCII);
            if (File.Exists(file)) File.Replace(tmp, file, null); else File.Move(tmp, file);
            Len = pin.Length; rounds = Rounds; salt = s; hash = h;
            fails = 0; Entry = "";
        }

        public void Remove()
        {
            File.Delete(file);
            hash = salt = null; Len = 0; fails = 0; Entry = "";
        }

        // 核对一次；解锁和改密码共用同一个错误次数
        public PinResult Try(string pin)
        {
            if (WaitSeconds > 0) return PinResult.Blocked;
            var h = Derive(pin, salt, rounds);
            int diff = 0;
            for (int i = 0; i < h.Length; i++) diff |= h[i] ^ hash[i];
            if (diff == 0) { fails = 0; return PinResult.Ok; }
            if (++fails >= MaxFails)
            {
                fails = 0;
                blockedUntil = now() + BlockSeconds;
                Log.Write("解锁密码连错 " + MaxFails + " 次，停 " + BlockSeconds + " 秒");
            }
            return PinResult.Wrong;
        }

        // 托管面板上按了一个键；够位数就核对
        public PinResult Press(int key)
        {
            if (!Enabled) return PinResult.Typing;
            if (WaitSeconds > 0) { Entry = ""; return PinResult.Blocked; }
            if (key == Clear) Entry = "";
            else if (key == Back) { if (Entry.Length > 0) Entry = Entry.Substring(0, Entry.Length - 1); }
            else if (key >= 0 && key <= 9) Entry += (char)('0' + key);
            if (Entry.Length < Len) return PinResult.Typing;
            string e = Entry;
            Entry = "";
            return Try(e);
        }
    }
}
