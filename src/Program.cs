using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    sealed class AppOptions
    {
        public bool Sim;
        public string SimQueueFile;
        public string DataDir;
        public int IntervalMs = 5000;
        public LockStyle? StartLocked;
        public int ExitAfterSec;
        public TargetSpec Target = new TargetSpec();
        public bool Probe;
        public string ProbeOut;

        static int Positive(string s, int max)
        {
            int n;
            if (!int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n) || n <= 0 || n > max)
                throw new ArgumentException();
            return n;
        }

        internal static AppOptions Parse(string[] args)
        {
            var o = new AppOptions();
            var seen = new HashSet<string>();
            for (int i = 0; i < args.Length; i += 2)
            {
                if (!seen.Add(args[i]) || i + 1 == args.Length) throw new ArgumentException();
                var value = args[i + 1];
                if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException();
                switch (args[i])
                {
                    case "--sim":
                        o.Sim = true;
                        o.SimQueueFile = Path.GetFullPath(value);
                        o.Target = new TargetSpec {
                            ProcessName = "chrome", PathMustContain = null, Label = "模拟 Codex",
                            TitleMustContain = "模拟 Codex" + Environment.GetEnvironmentVariable("AWAY_SIM_TAG")
                        };
                        break;
                    case "--data": o.DataDir = Path.GetFullPath(value); break;
                    case "--interval": o.IntervalMs = Positive(value, int.MaxValue); break;
                    case "--exit-after": o.ExitAfterSec = Positive(value, int.MaxValue / 1000); break;
                    case "--lock":
                        if (value == "dark") o.StartLocked = LockStyle.Dark;
                        else if (value == "glow") o.StartLocked = LockStyle.Glow;
                        else throw new ArgumentException();
                        break;
                    case "--probe":
                        o.Probe = true;
                        o.ProbeOut = Path.GetFullPath(value);
                        break;
                    default: throw new ArgumentException();
                }
            }
            if (o.DataDir == null)
                o.DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    o.Sim ? "CodexAwaySteer-Sim" : "CodexAwaySteer");
            return o;
        }
    }

    static class Program
    {
        static void EnableDpi()
        {
            try { if (Native.SetProcessDpiAwarenessContext(new IntPtr(-4))) return; }
            catch (EntryPointNotFoundException) { }
            Native.SetProcessDPIAware();
        }

        static int Probe(AppOptions o)
        {
            var ui = new CodexUi(o.Target);
            var lines = new List<string>();
            bool found = ui.Attach();
            if (found)
            {
                lines.Add(o.Target.Label + " HWND=" + ui.Hwnd + (ui.Minimized ? " 最小化" : ""));
                lines.Add("当前对话：" + (ui.CurrentThreadName() ?? "未识别"));
                lines.AddRange(ui.DescribeMainButtons());
            }
            else lines.Add("没找到 " + o.Target.Label + " 窗口");
            Directory.CreateDirectory(Path.GetDirectoryName(o.ProbeOut));
            File.WriteAllLines(o.ProbeOut, lines, new UTF8Encoding(false));
            return found ? 0 : 1;
        }

        [STAThread]
        static int Main(string[] args)
        {
            AppOptions o;
            try { o = AppOptions.Parse(args); }
            catch (Exception) { return 2; }

            try
            {
                EnableDpi();
                Settings.Simulating = o.Sim || o.Probe;
                // 只读探测也不初始化日志，避免清理旧文件或影响正在运行的托盘。
                if (o.Probe) return Probe(o);
                bool first;
                using (var instance = new Mutex(false, @"Local\CodexAwaySteer" + (o.Sim ? "-Sim" : ""), out first))
                {
                    if (!first) return 3;
                    Log.Init(o.DataDir);
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    using (var app = new TrayApp(o)) Application.Run(app);
                }
                return 0;
            }
            catch (Exception ex)
            {
                Log.Write("启动或运行失败：" + ex.GetType().Name);
                if (!o.Sim && !o.Probe && !o.StartLocked.HasValue && o.ExitAfterSec == 0)
                    MessageBox.Show("托管已停止，请检查数据目录和快捷键设置。", "托管");
                return 4;
            }
        }
    }
}
