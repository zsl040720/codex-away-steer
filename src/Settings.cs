using System;
using System.IO;
using System.Collections.Generic;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CodexAwaySteer
{
    sealed class Settings
    {
        public bool AutoContinue = false;
        public bool SaverOnly;                       // 只当屏保：照常锁屏和调暗，Codex 那一套全停；各项原来的设置不动，关掉就恢复
        public bool AutoClose;                       // 托管后自动关闭名单里闲着的程序
        public QuotaMode Quota = QuotaMode.Off;      // 托管时显示各账号的已用额度
        public List<string> WatchSkip = new List<string>();
        public bool IdleAuto = true;
        public bool AutoStart = true;
        public bool HudTip;                          // 「配合 Agent HUD 使用」自动弹过没有
        public int IdleMinutes = 10;                 // 5 / 10 / 20 / 30
        public AutoMode Mode = AutoMode.Schedule;    // 自动托管用哪种
        public bool Sleep;                       // 识别睡眠：这段时间里托管满 10 分钟算睡着
        public int SleepFrom = 23 * 60, SleepTo = 8 * 60 + 30;
        public int DarkFrom = 23 * 60, DarkTo = 7 * 60; // 固定时间：暗屏时段（一天里的分钟数）
        public string City = "北京";                 // 日出日落：城市
        public int SunDelay = 0;                     // 日出日落：日落后推迟多少分钟才变暗
        public int PinGrace = 10;                    // 设了解锁密码时，刚进托管多少秒内不用输
        public static readonly int[] GraceChoices = { 0, 10, 20, 30, 60 };
        public static readonly int[] IdleChoices = { 5, 10, 20, 30 };
        public HotkeySpec GlowKey = HotkeySpec.DefaultGlow, DarkKey = HotkeySpec.DefaultDark;
        public bool FirstRun { get; private set; }
        readonly string file;
        internal static bool Simulating;

        Settings(string dataDir) { file = Path.Combine(dataDir, "settings.ini"); }

        static int Minutes(string value, int max, int fallback)
        {
            int n;
            return int.TryParse(value, out n) && n >= 0 && n <= max && n % 30 == 0 ? n : fallback;
        }

        static List<string> WatchIds(string value)
        {
            var ids = new List<string>();
            foreach (string raw in value.Split(','))
            {
                Guid id;
                if (Guid.TryParseExact(raw.Trim(), "D", out id) && id != Guid.Empty && !ids.Contains(id.ToString()))
                    ids.Add(id.ToString());
            }
            return ids;
        }

        public static Settings Load(string dataDir)
        {
            var s = new Settings(dataDir);
            if (!File.Exists(s.file)) { s.FirstRun = true; return s; }
            foreach (var line in File.ReadAllLines(s.file, Encoding.UTF8))
            {
                int sep = line.IndexOf('=');
                if (sep < 1) continue;
                string key = line.Substring(0, sep).Trim(), value = line.Substring(sep + 1).Trim();
                HotkeySpec hotkey;
                if (key.Equals("GlowKey", StringComparison.OrdinalIgnoreCase))
                {
                    if (HotkeySpec.TryParse(value, out hotkey)) s.GlowKey = hotkey;
                    continue;
                }
                if (key.Equals("DarkKey", StringComparison.OrdinalIgnoreCase))
                {
                    if (HotkeySpec.TryParse(value, out hotkey)) s.DarkKey = hotkey;
                    continue;
                }
                switch (key.ToUpperInvariant())
                {
                    case "WATCHSKIP": s.WatchSkip = WatchIds(value); continue;
                    case "AUTOCONTINUE":
                        s.AutoContinue = value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase);
                        continue;
                    case "IDLEMINUTES":
                        int n;
                        s.IdleMinutes = int.TryParse(value, out n) && Array.IndexOf(IdleChoices, n) >= 0 ? n : 10;
                        continue;
                    case "PINGRACE":
                        int pg;
                        s.PinGrace = int.TryParse(value, out pg) && Array.IndexOf(GraceChoices, pg) >= 0 ? pg : 10;
                        continue;
                    case "DARKFROM": s.DarkFrom = Minutes(value, 1439, 23 * 60); continue;
                    case "DARKTO": s.DarkTo = Minutes(value, 1439, 7 * 60); continue;
                    case "SUNDELAY": s.SunDelay = Minutes(value, 180, 0); continue;
                    case "CITY": s.City = Sun.Cities[Sun.IndexOf(value)].Name; continue;
                    case "SLEEP": s.Sleep = value.Equals("True", StringComparison.OrdinalIgnoreCase); continue;
                    case "SLEEPFROM": s.SleepFrom = Minutes(value, 1439, 23 * 60); continue;
                    case "SLEEPTO": s.SleepTo = Minutes(value, 1439, 8 * 60 + 30); continue;
                    case "AUTOCLOSE": s.AutoClose = value.Equals("True", StringComparison.OrdinalIgnoreCase); continue;
                    case "QUOTA":
                        QuotaMode q;
                        s.Quota = Enum.TryParse(value, true, out q) && q.ToString().Equals(value, StringComparison.OrdinalIgnoreCase) && Enum.IsDefined(typeof(QuotaMode), q) ? q : QuotaMode.Off;
                        continue;
                    case "AUTOMODE":
                        AutoMode m;
                        // Enum.TryParse 也接受数字和逗号拼接，配置文件只认四个模式名。
                        s.Mode = Enum.TryParse(value, true, out m) && Enum.IsDefined(typeof(AutoMode), m) &&
                            m.ToString().Equals(value, StringComparison.OrdinalIgnoreCase) ? m : AutoMode.Schedule;
                        continue;
                }
                bool on;
                if (value == "1" || value == "0") on = value == "1";
                else if (!bool.TryParse(value, out on)) continue;
                if (key.Equals("IdleAuto", StringComparison.OrdinalIgnoreCase)) s.IdleAuto = on;
                if (key.Equals("HudTip", StringComparison.OrdinalIgnoreCase)) s.HudTip = on;
                if (key.Equals("SaverOnly", StringComparison.OrdinalIgnoreCase)) s.SaverOnly = on;
                if (key.Equals("AutoStart", StringComparison.OrdinalIgnoreCase)) s.AutoStart = on;
            }
            return s;
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, "IdleAuto=" + IdleAuto + "\r\nAutoStart=" + AutoStart +
                    "\r\nHudTip=" + HudTip + "\r\nSaverOnly=" + SaverOnly + "\r\nAutoClose=" + AutoClose + "\r\nSleep=" + Sleep + "\r\nSleepFrom=" + SleepFrom + "\r\nSleepTo=" + SleepTo + "\r\nQuota=" + Quota + "\r\nAutoContinue=" + AutoContinue + "\r\nWatchSkip=" + string.Join(",", WatchSkip) +
                    "\r\nGlowKey=" + GlowKey.Serialize() + "\r\nDarkKey=" + DarkKey.Serialize() +
                    "\r\nPinGrace=" + PinGrace + "\r\nIdleMinutes=" + IdleMinutes + "\r\nAutoMode=" + Mode + "\r\nDarkFrom=" + DarkFrom + "\r\nDarkTo=" + DarkTo +
                    "\r\nCity=" + City + "\r\nSunDelay=" + SunDelay + "\r\n",
                    new UTF8Encoding(false));
                if (File.Exists(file)) File.Replace(tmp, file, null);
                else File.Move(tmp, file);
                FirstRun = false;
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        public static void ApplyAutoStart(bool on)
        {
            if (Simulating) return;
            const string path = @"Software\Microsoft\Windows\CurrentVersion\Run";
            const string name = "CodexAwaySteer";
            using (var key = on ? Registry.CurrentUser.CreateSubKey(path) : Registry.CurrentUser.OpenSubKey(path, true))
            {
                if (on) key.SetValue(name, "\"" + Application.ExecutablePath + "\"", RegistryValueKind.String);
                else if (key != null) key.DeleteValue(name, false);
            }
        }
    }
}
