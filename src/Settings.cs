using System;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CodexAwaySteer
{
    sealed class Settings
    {
        public bool IdleAuto = true;
        public bool AutoStart = true;
        public HotkeySpec GlowKey = HotkeySpec.DefaultGlow, DarkKey = HotkeySpec.DefaultDark;
        public bool FirstRun { get; private set; }
        readonly string file;
        internal static bool Simulating;

        Settings(string dataDir) { file = Path.Combine(dataDir, "settings.ini"); }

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
                bool on;
                if (value == "1" || value == "0") on = value == "1";
                else if (!bool.TryParse(value, out on)) continue;
                if (key.Equals("IdleAuto", StringComparison.OrdinalIgnoreCase)) s.IdleAuto = on;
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
                    "\r\nGlowKey=" + GlowKey.Serialize() + "\r\nDarkKey=" + DarkKey.Serialize() + "\r\n",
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
