using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.CSharp;

namespace CodexAwaySteer
{
    // 自动关闭：只对自己现编的假程序动手，窗口都在屏幕外面，不抢焦点
    static class CloserChecks
    {
        const string Fake = @"
using System; using System.Drawing; using System.Threading; using System.Windows.Forms;
class Win : Form {
  string mode; bool asked;
  public Win(string m) { mode = m; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; Bounds = new Rectangle(-30000, -30000, 300, 200); }
  protected override bool ShowWithoutActivation { get { return true; } }
  static void Spin() { var t = new Thread(() => { while (true) { } }); t.IsBackground = true; t.Start(); }
  protected override void OnLoad(EventArgs e) { base.OnLoad(e); if (mode == ""busy"") Spin(); }
  protected override void OnFormClosing(FormClosingEventArgs e) {
    base.OnFormClosing(e);
    if (mode == ""prompt"") { e.Cancel = true; if (!asked) { asked = true; BeginInvoke((Action)(() => { using (var d = new Win(""x"")) d.ShowDialog(this); })); } }
    if (mode == ""refuse"") e.Cancel = true;
    if (mode == ""tray"" || mode == ""rebusy"") { e.Cancel = true; Hide(); if (mode == ""rebusy"") Spin(); }
  }
  [STAThread] static void Main(string[] a) { if (a[0] == ""bare"") { Thread.Sleep(120000); return; } var life = new System.Threading.Timer(x => Environment.Exit(0), null, 120000, -1); Application.Run(new Win(a[0])); GC.KeepAlive(life); }
}";

        static readonly List<Process> started = new List<Process>();
        static Process Start(string exe, string mode)
        {
            var p = Process.Start(new ProcessStartInfo(exe, mode) { UseShellExecute = false });
            started.Add(p);
            return p;
        }

        static Closer.Timing Quick() { return new Closer.Timing { First = 1500, Sample = 300, IdleSamples = 3, CloseWait = 1500, Watch = 800, Retry = 500, Busy = 0.4 }; }

        // 跑到 done 成立或超时，拿结果
        static Closer.Item Go(CloseApp app, Func<bool> done, int max, Action<Closer> with = null)
        {
            var c = new Closer(new List<CloseApp> { app }, Quick());
            if (with != null) with(c);
            var w = Stopwatch.StartNew();
            while (w.ElapsedMilliseconds < max && !done()) Thread.Sleep(50);
            Thread.Sleep(300);
            var r = c.Stop()[0];
            if (!c.Join(5000)) throw new InvalidDataException("后台线程没停");
            return r;
        }

        public static void Run(string dir, Action<bool, string> check)
        {
            Directory.CreateDirectory(dir);
            string src = Path.Combine(dir, "fakeapp.exe");
            using (var cs = new CSharpCodeProvider())
            {
                var o = new CompilerParameters(new[] { "System.dll", "System.Drawing.dll", "System.Windows.Forms.dll" }, src) { GenerateExecutable = true, CompilerOptions = "/target:winexe" };
                var res = cs.CompileAssemblyFromSource(o, Fake);
                if (res.Errors.HasErrors) throw new InvalidDataException("假程序没编出来：" + res.Errors[0]);
            }
            Func<string, string> copy = name => { string d = Path.Combine(dir, name); Directory.CreateDirectory(d); string f = Path.Combine(d, "fakeapp.exe"); File.Copy(src, f, true); return f; };
            try
            {
                Cases(dir, copy, check);
            }
            finally { foreach (var p in started) { try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { } p.Dispose(); } started.Clear(); }
        }

        static void Cases(string dir, Func<string, string> copy, Action<bool, string> check)
        {
            Func<string, CloseApp> app = path => new CloseApp { Path = path, Name = "假程序" };

            // 闲着的关掉；名字一样、路径不同的不碰
            string a = copy("idle"), b = copy("same-name");
            Process one = Start(a, "idle"), other = Start(b, "idle");
            var w = Stopwatch.StartNew();
            var r = Go(app(a), () => one.HasExited, 8000);
            check(r.Closed && one.HasExited && r.Bytes > 0 && one.ExitCode == 0, "闲着的程序：正常关掉窗口，报出省了多少");
            check(!other.HasExited, "名字一样、路径不同的程序不碰");
            check(w.ElapsedMilliseconds >= 1200, "没满时间不关");

            // 关过一次又被打开，不再关
            string re = copy("again");
            var first = Start(re, "idle"); Process second = null;
            var again = new Closer(new List<CloseApp> { app(re) }, Quick());
            var t = Stopwatch.StartNew();
            while (!first.HasExited && t.ElapsedMilliseconds < 8000) Thread.Sleep(50);
            second = Start(re, "idle");
            Thread.Sleep(3000);
            var rr = again.Stop()[0];
            check(first.HasExited && !second.HasExited && rr.Closed, "一次托管里关过一次，再被打开就不再关");

            string busy = copy("busy"); var p = Start(busy, "busy");
            r = Go(app(busy), () => false, 3500);
            check(!p.HasExited && !r.Closed && r.Seen && r.Why == "一直在忙", "正在忙的不关");
            p.Kill();

            string save = copy("prompt"); p = Start(save, "prompt");
            r = Go(app(save), () => false, 5000);
            check(!p.HasExited && !r.Closed && r.Why.Contains("等你保存"), "弹出保存框的不强行结束");
            string no = copy("refuse"); p = Start(no, "refuse");
            r = Go(app(no), () => false, 5000);
            check(!p.HasExited && r.Why.Contains("等你保存"), "窗口关不上的（保存提示画在窗口里）也不强行结束");

            string tray = copy("tray"); p = Start(tray, "tray");
            r = Go(app(tray), () => p.HasExited, 9000);
            check(p.HasExited && r.Closed, "关了窗口还留在后台、又闲着的，再结束掉");
            string turn = copy("rebusy"); p = Start(turn, "rebusy");
            r = Go(app(turn), () => false, 5000);
            check(!p.HasExited && !r.Closed && (r.Why == "关到一半又忙起来了" || r.Why == "一直在忙"), "关到一半又忙起来的，停手");
            p.Kill();
            string open = copy("reopen"); p = Start(open, "tray"); Process late = null;
            r = Go(app(open), () => late != null, 9000, c => c.Before = n => { if (late == null) { late = Start(open, "idle"); Thread.Sleep(300); } });
            check(late != null && !p.HasExited && !late.HasExited && !r.Closed, "关到一半又被打开的，停手");

            // 附加条件
            string bare = copy("bare"); p = Start(bare, "bare");
            string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var gate = app(bare); gate.HasCheck = true;
            gate.Raw = new Dictionary<string, object> { { "note", "编译时不关" }, { "run", cmd }, { "args", "/c echo busy" }, { "output", "^free" } };
            r = Go(gate, () => false, 3500);
            check(!p.HasExited && r.Why == "编译时不关" && gate.Note == "编译时不关", "检查命令不通过就不关，原因用那句说明");
            gate.Raw = new Dictionary<string, object> { { "notWhileRunning", new object[] { "fakeapp.exe" } } };
            r = Go(gate, () => false, 2500);
            check(!p.HasExited && r.Why == "附加条件", "某个程序开着时不关；没写说明就叫附加条件");
            gate.Raw = null;
            check(!CloseCheck.Pass(null) && !CloseCheck.Pass(new Dictionary<string, object> { { "typo", 1 } }) &&
                !CloseCheck.Pass(new Dictionary<string, object> { { "run", Path.Combine(dir, "没有这个.exe") } }), "条件看不懂、命令找不到，都当作不通过");
            gate.Raw = new Dictionary<string, object> { { "notWhileRunning", new object[] { "no-such-app.exe" } }, { "run", cmd }, { "args", "/c echo free" }, { "output", "^free" } };
            r = Go(gate, () => p.HasExited, 9000);
            check(p.HasExited && r.Closed, "条件都满足、又闲着，没有窗口的后台程序也能关");

            // 解锁立刻停手
            string stop = copy("stop"); p = Start(stop, "tray");
            var sc = new Closer(new List<CloseApp> { app(stop) }, Quick());
            Thread.Sleep(700);
            t.Restart(); sc.Stop();
            check(t.ElapsedMilliseconds < 100 && sc.Join(1500), "解锁时马上停手，不用等");
            Thread.Sleep(2500);
            check(!p.HasExited, "解锁后不再关任何程序");

            // 挑程序和名单
            string self = Path.Combine(dir, "self.exe"), win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            check(Procs.Blocked(Path.Combine(win, "explorer.exe"), self) && Procs.Blocked(self, self) && Procs.Blocked(@"X:\y\CodexAwaySteer.exe", self) && Procs.Blocked("java.exe", self) && !Procs.Blocked(stop, self), "系统目录里的、本工具自己和不是完整路径的不能选");
            var list = Procs.Pickable(self);
            check(list.Exists(x => Procs.Same(x.Path, stop)) && !list.Exists(x => Procs.Blocked(x.Path, self)), "能列出正在运行的程序，没有系统程序");
            foreach (var n in new[] { "claude", "Codex", "Orca", "Agent HUD", "tailscale-ipn", "clash-verge" }) if (Procs.WarnOf(@"X:\" + n + ".exe") == "") throw new InvalidDataException("少了提醒：" + n);
            check(Procs.WarnOf(@"X:\Tailscale.exe") == "关闭会断网" && Procs.WarnOf(stop) == "", "关了会断网、会中断任务的带提醒");
            string data = Path.Combine(dir, "data");
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "autoclose.json"), "{\"apps\":[{\"path\":" + new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(bare) + ",\"condition\":{\"note\":\"编译时不关\",\"run\":\"x\"}},{\"path\":\"C:\\\\Windows\\\\explorer.exe\"}]}");
            var store = new CloseStore(data, self);
            check(store.Apps.Count == 1 && store.Apps[0].Note == "编译时不关", "手写的附加条件能读；系统程序手写进去也不认");
            store.Add(new List<RunningApp> { new RunningApp { Path = stop, Name = "甲" }, new RunningApp { Path = stop.ToUpperInvariant(), Name = "乙" } });
            store = new CloseStore(data, self);
            check(store.Apps.Count == 2 && store.Apps[0].Raw.ContainsKey("run") && store.Apps[1].Name == "甲", "名单存得住，同一路径不重复，条件原样留着");
            store.Remove(stop);
            check(new CloseStore(data, self).Apps.Count == 1, "能从名单移除");
            File.WriteAllText(Path.Combine(data, "autoclose.json"), "{\"apps\":[{");
            check(new CloseStore(data, self).Apps.Count == 0, "名单文件写坏了：不关任何程序，不出错");

            // 通知最多三行
            Func<string, bool, string, Closer.Item> item = (n, closed, why) => new Closer.Item { App = new CloseApp { Name = n }, Closed = closed, Seen = true, Why = why, Bytes = 1L << 30 };
            var lines = CloseText.Lines(new List<Closer.Item> { item("甲", true, ""), item("乙", false, "一直在忙"), item("丙", false, "编译时不关"), item("丁", false, "一直在忙") }, 3);
            check(lines.Count == 3 && lines[0] == "已关闭 甲，释放约 1.0 GB" && lines[2] == "另有 2 个没关", "解锁通知最多三行，多的写另有几个");
            lines = CloseText.Lines(new List<Closer.Item> { item("甲", true, ""), item("乙", false, "一直在忙"), item("丙", false, "编译时不关") }, 3);
            check(lines.Count == 3 && lines[2] == "丙 没关：编译时不关" && CloseText.Lines(new List<Closer.Item>(), 3).Count == 0, "刚好三行就都写出来，没事不写");
        }
    }
}
