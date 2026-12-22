using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace CodexAwaySteer
{
    // 找目标窗口的规则。真实模式只认 OpenAI.Codex 安装目录下的 ChatGPT.exe，
    // 不会碰网页版或别的 ChatGPT 程序；模拟模式认标题带指定文字的 Chrome 窗口。
    class TargetSpec
    {
        public string ProcessName = "ChatGPT";
        public string PathMustContain = "\\OpenAI.Codex_";
        public string TitleMustContain = null;
        public string Label = "Codex";
    }

    class CodexUi
    {
        // 只按这两个名字认「引导」按钮，名字必须完全一样。
        public static readonly string[] SteerNames = { "引导", "Steer" };
        static readonly string[] NewChatNames = { "新聊天", "New chat" };

        readonly TargetSpec spec;
        public CodexUi(TargetSpec spec) { this.spec = spec; }

        public IntPtr Hwnd { get; private set; }
        AutomationElement root;
        double sidebarRight;
        uint ownerPid;

        bool SameWindow()
        {
            uint pid;
            if (Hwnd == IntPtr.Zero || GetWindowThreadProcessId(Hwnd, out pid) == 0 ||
                pid != ownerPid || !IsWindowVisible(Hwnd) || GetWindow(Hwnd, 4) != IntPtr.Zero) return false;
            if (spec.TitleMustContain == null) return true;
            var title = new StringBuilder(512);
            GetWindowText(Hwnd, title, title.Capacity);
            return title.ToString().Contains(spec.TitleMustContain);
        }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        public static bool UserActive(TargetSpec spec)
        {
            if (Native.IdleSeconds() >= 10 || spec.TitleMustContain != null) return false; // 临时模拟窗口不受解锁键影响
            uint pid;
            GetWindowThreadProcessId(GetForegroundWindow(), out pid);
            var image = ProcessPath(pid);
            return string.Equals(System.IO.Path.GetFileNameWithoutExtension(image), spec.ProcessName, StringComparison.OrdinalIgnoreCase)
                && (spec.PathMustContain == null || image.IndexOf(spec.PathMustContain, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        #region Win32
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int n);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
        delegate bool EnumProc(IntPtr h, IntPtr l);
        const int SW_SHOWNOACTIVATE = 4, SW_SHOWMINNOACTIVE = 7;
        #endregion

        static string ProcessPath(uint pid)
        {
            var h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero) return "";
            try
            {
                var sb = new StringBuilder(1024);
                int n = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : "";
            }
            finally { CloseHandle(h); }
        }

        // 找目标窗口；找不到返回 false。
        public bool Attach()
        {
            // 一次托管绑定同一个窗口；后续扫描不能把还原标记转移给另一个窗口。
            if (Hwnd != IntPtr.Zero)
            {
                if (!SameWindow()) return false;
                root = AutomationElement.FromHandle(Hwnd);
                return true;
            }
            var pids = new HashSet<uint>();
            foreach (var p in Process.GetProcessesByName(spec.ProcessName))
            {
                if (spec.PathMustContain == null ||
                    ProcessPath((uint)p.Id).IndexOf(spec.PathMustContain, StringComparison.OrdinalIgnoreCase) >= 0)
                    pids.Add((uint)p.Id);
                p.Dispose();
            }
            if (pids.Count == 0) return false;
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, l) =>
            {
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                if (!pids.Contains(pid) || GetWindow(h, 4) != IntPtr.Zero) return true; // 跳过有主人的弹窗
                if (!IsWindowVisible(h)) return true;
                var sb = new StringBuilder(512);
                GetWindowText(h, sb, 512);
                var title = sb.ToString();
                if (title.Length == 0) return true;
                if (spec.TitleMustContain != null && title.IndexOf(spec.TitleMustContain, StringComparison.Ordinal) < 0) return true;
                if (found != IntPtr.Zero) { found = IntPtr.Zero; return false; }
                found = h;
                ownerPid = pid;
                return true;
            }, IntPtr.Zero);
            if (found == IntPtr.Zero) return false;
            Hwnd = found;
            if (!SameWindow()) return false;
            root = AutomationElement.FromHandle(found);
            return true;
        }

        public bool Minimized { get { return Hwnd != IntPtr.Zero && IsIconic(Hwnd); } }
        public void RestoreNoActivate() { if (SameWindow()) ShowWindow(Hwnd, SW_SHOWNOACTIVATE); }
        public void MinimizeNoActivate() { if (SameWindow()) ShowWindow(Hwnd, SW_SHOWMINNOACTIVE); }

        List<AutomationElement> Buttons()
        {
            var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
            // Chromium 的标题栏、窗口按钮不属于页面。侧栏和主区从同一个文档取，
            // 保留未导出 Document 层的宿主对顶层窗口的支持。
            var page = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
            var all = (page ?? root).FindAll(TreeScope.Descendants, cond);
            var list = new List<AutomationElement>(all.Count);
            foreach (AutomationElement e in all) list.Add(e);
            // 只用可见的新聊天按钮定位侧栏。猜宽度可能把侧栏中名为「引导」的对话当成操作。
            var wr = root.Current.BoundingRectangle;
            sidebarRight = double.NaN;
            foreach (var e in list)
            {
                var c = e.Current;
                var r = c.BoundingRectangle;
                if (r.IsEmpty || r.Width <= 0 || r.Height <= 0 || r.Left < wr.Left ||
                    r.Right > wr.Left + wr.Width * 0.6 || c.IsOffscreen || !NewChatNames.Contains(c.Name)) continue;
                if (IsListItemButton(e)) continue;
                sidebarRight = r.Right + 4;
                break;
            }
            if (double.IsNaN(sidebarRight)) list.Clear();
            return list;
        }

        static bool HasInvoke(AutomationElement e)
        {
            object p;
            return e.TryGetCurrentPattern(InvokePattern.Pattern, out p);
        }

        static bool HasExpand(AutomationElement e)
        {
            object p;
            return e.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out p);
        }

        static bool IsListItemButton(AutomationElement e)
        {
            var parent = TreeWalker.ControlViewWalker.GetParent(e);
            return parent != null && parent.Current.ControlType == ControlType.ListItem;
        }

        // 侧栏里的对话：普通对话外层是列表项；置顶区的对话外层是分组（2026-12-20 真实 Codex 里看到的）。
        // 「新聊天」外层也是分组，但定位侧栏时另外认它，名字也不会和对话撞。
        static bool IsThreadContainer(AutomationElement e)
        {
            var parent = TreeWalker.ControlViewWalker.GetParent(e);
            if (parent == null) return false;
            var ct = parent.Current.ControlType;
            return ct == ControlType.ListItem || ct == ControlType.Group;
        }

        bool IsThread(AutomationElement e, string name)
        {
            var c = e.Current;
            var r = c.BoundingRectangle;
            return !r.IsEmpty && r.Width > 0 && r.Height > 0 && r.Right <= sidebarRight &&
                !c.IsOffscreen && c.IsEnabled && c.Name == name && !HasExpand(e) &&
                !NewChatNames.Contains(c.Name) && IsThreadContainer(e) && HasInvoke(e);
        }

        // 当前打开的对话名：主区域顶栏里那个能展开的标题按钮。拿不到返回 null。
        public string CurrentThreadName()
        {
            try
            {
                var wr = root.Current.BoundingRectangle;
                double maxTop = wr.Top + 110 * Native.GetDpiForWindow(Hwnd) / 96.0;
                foreach (var e in Buttons())
                {
                    var c = e.Current;
                    var r = c.BoundingRectangle;
                    if (r.IsEmpty || r.Width <= 0 || r.Height <= 0 || c.IsOffscreen ||
                        r.Left < sidebarRight || r.Top > maxTop) continue;
                    if (string.IsNullOrEmpty(c.Name) || !HasExpand(e)) continue;
                    return c.Name;
                }
            }
            catch { }
            return null;
        }

        // 同一个对话可能在侧栏出现两次（置顶区和项目区），取看得见的第一个。
        // 真正重名的不同对话由队列扫描标记（NameShared）并跳过，不靠这里猜；能展开的项目分组已被 IsThread 排除。
        AutomationElement FindThread(string name)
        {
            foreach (var e in Buttons())
                if (IsThread(e, name)) return e;
            return null;
        }

        public bool CanReturnTo(string name) { return name != null && FindThread(name) != null; }

        public bool OpenThread(string name, CancellationToken token, Func<bool> allowed = null)
        {
            var target = FindThread(name);
            if (target == null) return false;
            var invoke = (InvokePattern)target.GetCurrentPattern(InvokePattern.Pattern);
            if (!IsThread(target, name) || !SameWindow() || (allowed != null && !allowed())) return false;
            token.ThrowIfCancellationRequested();
            invoke.Invoke();
            // 等主区域切过去
            for (int i = 0; i < 20; i++)
            {
                if (token.WaitHandle.WaitOne(200)) token.ThrowIfCancellationRequested();
                if (CurrentThreadName() == name) return true;
            }
            return false;
        }

        bool IsSteer(AutomationElement e)
        {
            var c = e.Current;
            var r = c.BoundingRectangle;
            return !r.IsEmpty && r.Width > 0 && r.Height > 0 && r.Left >= sidebarRight &&
                !c.IsOffscreen && c.IsEnabled && SteerNames.Contains(c.Name) &&
                !HasExpand(e) && HasInvoke(e);
        }

        // 按屏幕位置从上往下排：同一个对话里排了好几条时，先点最上面（最早排进去）的那条，不点乱。
        public List<AutomationElement> SteerButtons()
        {
            return Buttons().Where(IsSteer)
                .OrderBy(e => e.Current.BoundingRectangle.Top)
                .ThenBy(e => e.Current.BoundingRectangle.Left)
                .ToList();
        }

        // 没送到的原因，只给记录用；每个线程各记各的。
        internal const string NotGone = "点了引导，但没看到它消失";
        [ThreadStatic] internal static string Why;
        static bool Fail(string why) { Why = why; return false; }

        // 自动继续只允许操作已经核对过的队尾。桌面可能晚于 app-server 收到队列变化。
        public bool SteerOwn(string name, int count, Func<bool> stillOurs, Func<bool> allowed, CancellationToken token)
        {
            if (!allowed()) return false;
            if (!Attach()) return Fail("没找到 Codex 窗口");
            bool minimized = Minimized;
            string original = null;
            try
            {
                if (minimized)
                {
                    if (!allowed()) return false;
                    RestoreNoActivate();
                    if (token.WaitHandle.WaitOne(1000)) token.ThrowIfCancellationRequested();
                }
                original = CurrentThreadName();
                if (original == null) return Fail("没认出当前对话");
                if (!allowed()) return false;
                if (original != name && !CanReturnTo(original)) return Fail("侧栏里找不到当前对话，怕切不回来");
                if (original != name && !OpenThread(name, token, allowed)) return Fail("没能切到这个对话");
                for (int i = 0; i < 30; ++i) // 桌面显示新排的那条有时要好几秒
                {
                    if (!allowed()) return false;
                    if (CurrentThreadName() != name) return Fail("对话被切走了");
                    var buttons = SteerButtons();
                    if (buttons.Count == count)
                    {
                        var last = buttons[count - 1];
                        if (count > 1 && buttons[count - 2].Current.BoundingRectangle.Top >= last.Current.BoundingRectangle.Top)
                            return false;
                        return PressSteer(last, name, count, token, () => {
                            if (!stillOurs()) return false;
                            var fresh = SteerButtons();
                            return fresh.Count == count && Automation.Compare(fresh[count - 1], last) &&
                                (count == 1 || fresh[count - 2].Current.BoundingRectangle.Top < last.Current.BoundingRectangle.Top) &&
                                allowed();
                        });
                    }
                    if (token.WaitHandle.WaitOne(200)) token.ThrowIfCancellationRequested();
                }
                return Fail("6 秒内没等到「引导」按钮，看到 " + SteerButtons().Count + " 个，应有 " + count + " 个");
            }
            finally
            {
                try
                {
                    if (original != null && original != name && !token.IsCancellationRequested &&
                        !UserActive(spec) && CurrentThreadName() == name)
                        OpenThread(original, token, () => !UserActive(spec));
                }
                finally { if (minimized && !UserActive(spec)) MinimizeNoActivate(); }
            }
        }

        // 取到 InvokePattern 后再核对对话、按钮和取消状态。切页或丢失锚点不算发送成功。
        public bool PressSteer(AutomationElement button, string threadName, int before, CancellationToken token, Func<bool> verify = null)
        {
            var invoke = (InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern);
            if (CurrentThreadName() != threadName || !IsSteer(button) || !SameWindow()) return false;
            if (verify != null && (!verify() || CurrentThreadName() != threadName || !SameWindow())) return false;
            token.ThrowIfCancellationRequested();
            invoke.Invoke();
            for (int i = 0; i < 15; i++)
            {
                if (token.WaitHandle.WaitOne(200)) token.ThrowIfCancellationRequested();
                if (SteerButtons().Count < before && CurrentThreadName() == threadName && SameWindow())
                    return true;
            }
            return Fail(NotGone);
        }

        // 独立 app-server 可能只知道 notLoaded。只看已经显示的对话，
        // 只接受同一个控件组中可用的批准/拒绝按钮对；不切页、不还原、不读提示正文。
        public string VisibleApproval()
        {
            if (Minimized || !SameWindow()) return null;
            var name = CurrentThreadName();
            if (name == null) return null;
            var yes = new List<AutomationElement>();
            var no = new List<AutomationElement>();
            foreach (var button in Buttons())
            {
                var c = button.Current;
                var r = c.BoundingRectangle;
                if (!c.IsEnabled || c.IsOffscreen || r.IsEmpty || r.Left < sidebarRight) continue;
                List<AutomationElement> parents;
                switch (c.Name)
                {
                    case "允许": case "允许一次": case "批准": case "Allow": case "Allow once": case "Approve":
                        parents = yes; break;
                    case "拒绝": case "Deny": case "Reject":
                        parents = no; break;
                    default: continue;
                }
                var parent = TreeWalker.ControlViewWalker.GetParent(button);
                if (parent == null || parent.Current.ControlType == ControlType.Document ||
                    parent.Current.ControlType == ControlType.ListItem) continue;
                parents.Add(parent);
            }
            if (!yes.Any(a => no.Any(b => Automation.Compare(a, b)))) return null;
            return SameWindow() && !Minimized && CurrentThreadName() == name ? name : null;
        }

        // 探测用：列出主区域按钮名（只给开发排查，不进记录）。
        public List<string> DescribeMainButtons()
        {
            var names = new List<string>();
            foreach (var e in Buttons())
            {
                try
                {
                    var c = e.Current;
                    if (c.IsOffscreen || c.BoundingRectangle.IsEmpty || c.BoundingRectangle.Left < sidebarRight) continue;
                    names.Add(c.Name + " [" + (HasInvoke(e) ? "可按" : "-") + "] " + c.BoundingRectangle);
                }
                catch { }
            }
            return names;
        }
    }
}
