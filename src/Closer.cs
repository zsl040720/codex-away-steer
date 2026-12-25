using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexAwaySteer
{
    // 读进程信息、关窗口。只看编号、路径、CPU 和内存，不看命令行和窗口内容
    static class Procs
    {
        const uint Query = 0x1000, Synchronize = 0x100000, TerminateRight = 1;
        [StructLayout(LayoutKind.Sequential)]
        struct Mem { public uint cb, Faults; public UIntPtr PeakWs, Ws, A, B, C, D, Pagefile, PeakPagefile; }
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] struct Rect { public int L, T, R, B; }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, uint flags, StringBuilder path, ref int size);
        [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long create, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll")] static extern bool K32GetProcessMemoryInfo(IntPtr h, out Mem m, uint cb);
        [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, uint code);
        [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect r);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

        // 一直握着句柄：系统不会把同一个编号再分给别的程序，关的一定是当初看的那个
        public sealed class One : IDisposable
        {
            public int Pid; public string Path; public long Born;
            internal IntPtr H; public bool CanKill;
            public bool Alive { get { return WaitForSingleObject(H, 0) == 258; } }
            public long Cpu { get { long c, e, k, u; return GetProcessTimes(H, out c, out e, out k, out u) ? k + u : 0; } }
            public long Bytes { get { Mem m; return K32GetProcessMemoryInfo(H, out m, (uint)Marshal.SizeOf(typeof(Mem))) ? (long)m.Pagefile : 0; } }
            public bool Kill() { return CanKill && TerminateProcess(H, 1); }
            public bool Wait(int ms) { return WaitForSingleObject(H, (uint)ms) == 0; }
            public void Dispose() { if (H != IntPtr.Zero) { CloseHandle(H); H = IntPtr.Zero; } }
        }

        public static string Full(string path) { try { return Path.GetFullPath(path.Trim()); } catch (Exception) { return ""; } }
        public static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        static One Open(int pid, bool kill)
        {
            var h = OpenProcess(Query | Synchronize | (kill ? TerminateRight : 0), false, pid);
            bool can = h != IntPtr.Zero && kill;
            if (h == IntPtr.Zero && kill) h = OpenProcess(Query | Synchronize, false, pid);
            if (h == IntPtr.Zero) return null;
            var sb = new StringBuilder(1024); int n = sb.Capacity; long c, e, k, u;
            var o = new One { H = h, Pid = pid, CanKill = can };
            if (!QueryFullProcessImageName(h, 0, sb, ref n) || !GetProcessTimes(h, out c, out e, out k, out u) || !o.Alive) { o.Dispose(); return null; }
            o.Path = sb.ToString(); o.Born = c;
            return o;
        }

        // 本次登录会话里、完整路径一致的进程。名字相同、路径不同的不算
        public static List<One> At(string path, bool kill = false)
        {
            var r = new List<One>();
            int me = Process.GetCurrentProcess().SessionId;
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
                using (p)
                {
                    try { if (p.SessionId != me) continue; } catch (InvalidOperationException) { continue; }
                    var o = Open(p.Id, kill);
                    if (o == null) continue;
                    if (Same(o.Path, path)) r.Add(o); else o.Dispose();
                }
            return r;
        }

        public static void Free(List<One> list) { foreach (var o in list) o.Dispose(); list.Clear(); }

        public static bool AnyNamed(string exe)
        {
            var ps = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe));
            foreach (var p in ps) p.Dispose();
            return ps.Length > 0;
        }

        // 看得见的顶层窗口（包括弹出来的对话框）
        static List<IntPtr> Windows(List<One> list, bool ownersOnly)
        {
            var pids = new HashSet<int>();
            foreach (var o in list) if (o.Alive) pids.Add(o.Pid);
            var r = new List<IntPtr>();
            EnumWindows((h, l) =>
            {
                int pid; Rect c;
                GetWindowThreadProcessId(h, out pid);
                if (pids.Contains(pid) && IsWindowVisible(h) && GetWindowRect(h, out c) && c.R - c.L > 1 && c.B - c.T > 1 && (!ownersOnly || Main(h))) r.Add(h);
                return true;
            }, IntPtr.Zero);
            return r;
        }

        // 主窗口：没有上级，或上级是看不见的（不少程序把主窗口挂在一个隐藏窗口下面）
        static bool Main(IntPtr h) { var o = GetWindow(h, 4); return o == IntPtr.Zero || !IsWindowVisible(o); }

        public static bool HasWindows(List<One> list) { return Windows(list, false).Count > 0; }
        public static void AskClose(List<One> list) { foreach (var h in Windows(list, true)) PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero); }

        // 正在运行、可以挑的程序，同一路径归成一项。系统目录里的和本工具自己不列
        public static List<RunningApp> Pickable(string self)
        {
            var all = new Dictionary<string, RunningApp>(StringComparer.OrdinalIgnoreCase);
            int me = Process.GetCurrentProcess().SessionId;
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    try { if (p.SessionId != me) continue; } catch (InvalidOperationException) { continue; }
                    using (var o = Open(p.Id, false))
                    {
                        if (o == null || Blocked(o.Path, self)) continue;
                        RunningApp a;
                        if (!all.TryGetValue(o.Path, out a)) all[o.Path] = a = new RunningApp { Path = o.Path, Name = NameOf(o.Path), Warn = WarnOf(o.Path) };
                        a.Bytes += o.Bytes;
                    }
                }
            var r = new List<RunningApp>(all.Values);
            r.Sort((x, y) => y.Bytes.CompareTo(x.Bytes));
            foreach (var a in r) a.Icon = IconOf(a.Path);
            return r;
        }

        public static bool Blocked(string path, string self)
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path) || Same(path, self)) return true;
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
            return path.StartsWith(win, StringComparison.OrdinalIgnoreCase) || Same(Path.GetFileNameWithoutExtension(path), "CodexAwaySteer");
        }

        public static string NameOf(string path)
        {
            try
            {
                string d = FileVersionInfo.GetVersionInfo(path).FileDescription;
                if (!string.IsNullOrWhiteSpace(d) && d.Trim().Length <= 40) return d.Trim();
            }
            catch (Exception) { }
            return Path.GetFileNameWithoutExtension(path);
        }

        public static Image IconOf(string path)
        {
            try { using (var i = Icon.ExtractAssociatedIcon(path)) return i.ToBitmap(); }
            catch (Exception) { return null; }
        }

        static readonly string[] Work = { "claude", "codex", "orca", "agent hud", "agent-hud", "chatgpt", "antigravity" };
        static readonly string[] Net = { "tailscale", "clash", "mihomo", "v2ray", "xray", "sing-box", "singbox", "nekoray", "nekobox", "shadowsocks", "trojan", "hysteria", "wireguard", "openvpn", "zerotier", "flclash", "proxifier" };
        public static string WarnOf(string path)
        {
            string n = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            foreach (var w in Net) if (n.Contains(w)) return "关闭会断网";
            foreach (var w in Work) if (n.Contains(w)) return "关闭会中断正在做的任务";
            return "";
        }
    }

    // 名单存在 autoclose.json。附加条件只能在这个文件里手写，界面上只显示那句说明
    sealed class CloseStore
    {
        public readonly List<CloseApp> Apps = new List<CloseApp>();
        readonly string file, self;
        bool broken;

        public CloseStore(string dir, string self) { file = Path.Combine(dir, "autoclose.json"); this.self = self; Load(); }

        void Load()
        {
            if (!File.Exists(file)) return;
            try
            {
                var root = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(file, Encoding.UTF8));
                foreach (Dictionary<string, object> d in (object[])root["apps"])
                {
                    Func<string, string> str = k => { object v; return d.TryGetValue(k, out v) ? v as string : null; };
                    string path = Procs.Full(str("path") ?? "");
                    if (Procs.Blocked(path, self) || Apps.Exists(a => Procs.Same(a.Path, path))) continue;
                    var app = new CloseApp { Path = path, Name = str("name") ?? Procs.NameOf(path), Last = str("last") ?? "", Icon = Procs.IconOf(path) };
                    object o;
                    if (d.TryGetValue("condition", out o) && o != null)
                    {
                        app.HasCheck = true;
                        app.Raw = o as Dictionary<string, object>; // 认不出的条件照原样留着，当作不满足
                    }
                    Apps.Add(app);
                }
            }
            catch (Exception ex)
            {
                // 手写错了一个符号不能把整份名单冲掉：不存盘，等改好
                Apps.Clear(); broken = true;
                Log.Write("自动关闭：名单文件读不出来（" + ex.GetType().Name + "），这次不关任何程序");
            }
        }

        public void Save()
        {
            var list = new List<object>();
            foreach (var a in Apps)
            {
                var d = new Dictionary<string, object> { { "path", a.Path }, { "name", a.Name }, { "last", a.Last } };
                if (a.HasCheck) d["condition"] = a.Raw ?? new Dictionary<string, object>();
                list.Add(d);
            }
            string tmp = file + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                if (broken) { File.Copy(file, file + ".bad", true); broken = false; }
                File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "apps", list } }), new UTF8Encoding(false));
                if (File.Exists(file)) File.Replace(tmp, file, null); else File.Move(tmp, file);
            }
            catch (IOException ex) { Log.Write("自动关闭：名单没存上：" + ex.GetType().Name); }
            catch (UnauthorizedAccessException ex) { Log.Write("自动关闭：名单没存上：" + ex.GetType().Name); }
        }

        public void Add(List<RunningApp> picked)
        {
            foreach (var p in picked)
                if (!Procs.Blocked(p.Path, self) && !Apps.Exists(a => Procs.Same(a.Path, p.Path)))
                    Apps.Add(new CloseApp { Path = p.Path, Name = p.Name, Icon = p.Icon, Running = true, Bytes = p.Bytes });
            Save();
        }
        public void Remove(string path) { Apps.RemoveAll(a => Procs.Same(a.Path, path)); Save(); }
    }

    // 附加条件：有哪些程序在运行时不关；先跑一条命令，结果对得上才关
    static class CloseCheck
    {
        public static bool Pass(Dictionary<string, object> c)
        {
            if (c == null) return false;
            try
            {
                object v;
                bool any = false;
                if (c.TryGetValue("notWhileRunning", out v))
                {
                    foreach (string n in (object[])v) { any = true; if (Procs.AnyNamed(n)) return false; }
                }
                if (c.TryGetValue("run", out v))
                {
                    any = true;
                    object args, exit, output, sec;
                    c.TryGetValue("args", out args); c.TryGetValue("exitCode", out exit); c.TryGetValue("output", out output); c.TryGetValue("timeoutSec", out sec);
                    if (!Command((string)v, args as string ?? "", exit == null ? 0 : Convert.ToInt32(exit), output as string, sec == null ? 20 : Convert.ToInt32(sec))) return false;
                }
                return any; // 一条看得懂的条件都没有，当作不满足
            }
            catch (Exception ex) { Log.Write("自动关闭：附加条件没检查成（" + ex.GetType().Name + "），先不关"); return false; }
        }

        static bool Command(string exe, string args, int want, string output, int seconds)
        {
            var info = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using (var p = Process.Start(info))
            {
                var mem = new MemoryStream();
                var reader = new Thread(() => { try { p.StandardOutput.BaseStream.CopyTo(mem); } catch (Exception) { } }) { IsBackground = true };
                reader.Start();
                if (!p.WaitForExit(Math.Max(1, Math.Min(120, seconds)) * 1000)) { try { p.Kill(); } catch (InvalidOperationException) { } catch (Win32Exception) { } return false; }
                if (!reader.Join(2000)) return false;
                if (p.ExitCode != want) return false;
                if (output == null) return true;
                var b = mem.ToArray();
                return Regex.IsMatch(Encoding.UTF8.GetString(b), output) || Regex.IsMatch(Encoding.Default.GetString(b), output); // 命令行工具可能按本机编码输出
            }
        }
    }

    // 托管满 10 分钟后，关掉名单里闲着的程序
    sealed class Closer
    {
        public sealed class Timing
        {
            public int First = 600000, Sample = 60000, IdleSamples = 5, CloseWait = 15000, Watch = 10000, Retry = 180000;
            public double Busy = 0.02;           // 平均用到单个核心的 2% 就算忙
        }
        public sealed class Item
        {
            public CloseApp App;
            public bool Closed, Done, Seen;      // Done：这次托管不再碰它
            public long Bytes;
            public string Why = "";
            internal long Cpu = -1, When, NextTry; internal int Idle;
            internal HashSet<string> Known = new HashSet<string>();
        }

        readonly Timing time;
        readonly List<Item> items = new List<Item>();
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Thread thread;
        internal Action<string> Before;          // 测试用：强行结束之前

        public Closer(List<CloseApp> apps, Timing t = null)
        {
            time = t ?? new Timing();
            foreach (var a in apps) items.Add(new Item { App = a });
            thread = new Thread(Loop) { IsBackground = true, Name = "Closer", Priority = ThreadPriority.BelowNormal };
            thread.Start();
        }

        // 解锁：立刻停手，拿走结果。不等后台线程
        public List<Item> Stop()
        {
            stop.Set();
            lock (items)
            {
                var r = new List<Item>();
                foreach (var i in items) r.Add(new Item { App = i.App, Closed = i.Closed, Seen = i.Seen, Bytes = i.Bytes, Why = i.Why });
                return r;
            }
        }

        internal bool Join(int ms) { return thread.Join(ms); }

        void Loop()
        {
            // 提前几分钟开始看闲不闲，满 10 分钟时就能下结论
            int lead = Math.Max(0, time.First - time.Sample * time.IdleSamples);
            if (stop.WaitOne(lead)) return;
            while (true)
            {
                foreach (var it in items)
                {
                    if (it.Done) continue;
                    try { Look(it); }
                    catch (Exception ex) { Set(it, "出错了"); Log.Write("自动关闭：" + it.App.Name + " 没关成（" + ex.GetType().Name + "）"); it.NextTry = clock.ElapsedMilliseconds + time.Retry; }
                    if (stop.WaitOne(0)) return;
                }
                if (stop.WaitOne(time.Sample)) return;
            }
        }

        void Set(Item it, string why) { lock (items) it.Why = why; }

        // 这段时间里平均用了几个核心；每个进程只算本次看到的增量，新冒出来的算忙
        static long Total(List<Procs.One> ps, HashSet<string> known, out bool fresh)
        {
            long c = 0; fresh = false;
            var now = new HashSet<string>();
            foreach (var p in ps) { string id = p.Pid + "|" + p.Born; now.Add(id); if (!known.Contains(id)) fresh = true; c += p.Cpu; }
            known.Clear(); known.UnionWith(now);
            return c;
        }

        void Look(Item it)
        {
            var ps = Procs.At(it.App.Path);
            try
            {
                long now = clock.ElapsedMilliseconds;
                if (ps.Count == 0) { it.Idle = 0; it.Cpu = -1; it.Known.Clear(); if (it.Seen && it.Why != "") lock (items) { it.Seen = false; it.Why = ""; } return; }
                lock (items) it.Seen = true;
                bool fresh; int before = it.Known.Count;
                long cpu = Total(ps, it.Known, out fresh);
                bool idle = it.Cpu >= 0 && !(fresh && before == 0) && (cpu - it.Cpu) / 10000.0 / Math.Max(1, now - it.When) < time.Busy;
                it.Cpu = cpu; it.When = now;
                it.Idle = idle ? it.Idle + 1 : 0;
                if (it.Idle < time.IdleSamples) { if (it.NextTry <= now) Set(it, "一直在忙"); return; }
                if (now < time.First - time.Sample / 2 || now < it.NextTry) return;
            }
            finally { Procs.Free(ps); }
            Try(it);
        }

        bool Allowed(Item it)
        {
            if (!it.App.HasCheck || CloseCheck.Pass(it.App.Raw)) return true;
            Set(it, it.App.Note);
            it.NextTry = clock.ElapsedMilliseconds + time.Retry;
            return false;
        }

        void Try(Item it)
        {
            if (!Allowed(it) || stop.WaitOne(0)) return;
            var ps = Procs.At(it.App.Path, true);
            try
            {
                if (ps.Count == 0) return;
                long bytes = 0;
                foreach (var p in ps) bytes += p.Bytes;
                if (Procs.HasWindows(ps))
                {
                    Procs.AskClose(ps);
                    long until = clock.ElapsedMilliseconds + time.CloseWait;
                    while (ps.Exists(p => p.Alive) && clock.ElapsedMilliseconds < until) if (stop.WaitOne(200)) { Settle(it, ps, bytes); return; }
                }
                if (ps.Exists(p => p.Alive))
                {
                    // 还有窗口开着：多半在等你保存，不强行结束，这次托管也不再打扰它
                    if (Procs.HasWindows(ps)) { Leave(it, "窗口没关上，可能在等你保存"); return; }
                    long c0 = Sum(ps), t0 = clock.ElapsedMilliseconds;
                    if (stop.WaitOne(time.Watch)) { Settle(it, ps, bytes); return; }
                    bool busy = (Sum(ps) - c0) / 10000.0 / Math.Max(1, clock.ElapsedMilliseconds - t0) >= time.Busy;
                    if (Before != null) Before(it.App.Name);
                    if (busy || Reopened(it, ps)) { it.Idle = 0; Set(it, "关到一半又忙起来了"); it.NextTry = clock.ElapsedMilliseconds + time.Retry; return; }
                    if (!Allowed(it) || stop.WaitOne(0)) return;
                    if (Procs.HasWindows(ps)) { Leave(it, "窗口没关上，可能在等你保存"); return; }
                    foreach (var p in ps) if (p.Alive) p.Kill();
                    foreach (var p in ps) p.Wait(3000);
                }
                Settle(it, ps, bytes);
                if (!it.Closed) Leave(it, "没有权限关闭");
            }
            finally { Procs.Free(ps); }
        }

        static long Sum(List<Procs.One> ps) { long c = 0; foreach (var p in ps) c += p.Cpu; return c; }

        // 等的这会儿又开了新的，说明有人在用
        static bool Reopened(Item it, List<Procs.One> ps)
        {
            var now = Procs.At(it.App.Path);
            try { return now.Exists(n => !ps.Exists(p => p.Pid == n.Pid && p.Born == n.Born)); }
            finally { Procs.Free(now); }
        }

        void Leave(Item it, string why)
        {
            it.Done = true; Set(it, why);
            Log.Write("自动关闭：" + it.App.Name + " 没关（" + why + "）");
        }

        void Settle(Item it, List<Procs.One> ps, long bytes)
        {
            long left = 0; bool alive = false;
            foreach (var p in ps) if (p.Alive) { alive = true; left += p.Bytes; }
            if (alive) return;
            lock (items) { it.Closed = it.Done = true; it.Bytes = Math.Max(0, bytes - left); it.Why = ""; }
            Log.Write("自动关闭：已关闭 " + it.App.Name + "，释放约 " + CloseText.Size(it.Bytes));
        }
    }
}
