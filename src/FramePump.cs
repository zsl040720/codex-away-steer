using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace CodexAwaySteer
{
    // 跟着屏幕刷新走的动画节拍。系统定时器约 16 毫秒一跳，在高刷新率的屏幕上会一顿一顿。
    // 后台线程只等「屏幕刚合成完一帧」，画图仍在界面线程；上一帧没画完就跳过，不会越积越多。
    sealed class FramePump : IDisposable
    {
        [DllImport("dwmapi.dll")] static extern int DwmFlush();

        readonly Control owner;
        readonly Action<float> tick;     // 参数：离上一帧多少秒
        readonly ManualResetEvent go = new ManualResetEvent(false);
        readonly Stopwatch clock = new Stopwatch();
        volatile bool running, dead;
        int pending;
        Thread thread;

        public FramePump(Control owner, Action<float> tick) { this.owner = owner; this.tick = tick; }
        public bool Running { get { return running; } }

        public void Start()
        {
            if (running || dead) return;
            running = true;
            clock.Restart();
            if (thread == null) { thread = new Thread(Loop) { IsBackground = true, Name = "FramePump" }; thread.Start(); }
            go.Set();
        }

        public void Stop() { running = false; go.Reset(); }

        void Loop()
        {
            while (true)
            {
                go.WaitOne();
                if (dead) return;
                var w = Stopwatch.StartNew();
                int hr;
                try { hr = DwmFlush(); } catch { hr = -1; }
                if (hr != 0 || w.ElapsedMilliseconds < 1) Thread.Sleep(hr != 0 ? 15 : 1); // 远程桌面等情况下它会立刻返回，别空转
                if (!running || Interlocked.Exchange(ref pending, 1) != 0) continue;
                try { owner.BeginInvoke((Action)Frame); }
                catch (InvalidOperationException) { pending = 0; Thread.Sleep(15); } // 窗口还没建好或刚关掉
            }
        }

        void Frame()
        {
            Interlocked.Exchange(ref pending, 0);
            if (!running) return;
            float dt = (float)Math.Min(0.05, clock.Elapsed.TotalSeconds);
            clock.Restart();
            tick(dt);
        }

        public void Dispose() { dead = true; running = false; go.Set(); }
    }
}
