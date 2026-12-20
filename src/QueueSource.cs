using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexAwaySteer
{
    class QueuedThread
    {
        public string Id;
        public string Name;
        public int Count;
        // 最早那条排队消息排进去的时刻（毫秒）。排队项编号是 UUIDv7，前 48 位就是时间；
        // 读不出来时为 long.MaxValue，排在最后。只用编号，不碰正文。
        public long Oldest = long.MaxValue;
        public bool WaitingForApproval, ApprovalUnknown;
        public bool NameShared; // 有别的对话和它同名，侧栏里分不清，跳过
    }

    interface IQueueSource
    {
        // 返回本轮元数据。无排队消息也可能在等批准，点击只处理 Count > 0。
        List<QueuedThread> Scan(CancellationToken token);
    }

    // 真实模式：起一个独立的 codex app-server，
    // 列出最近的对话，逐个查排队条数。不恢复对话、不启动模型、不改队列。
    class AppServerQueue : IQueueSource
    {
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };

        // 服务端可能附带 preview、input 等正文。只映射必要的字段；
        // 排队项只映射编号（用来排先后），正文字段不映射。不要把响应或异常原文写进日志。
        [DataContract]
        internal sealed class Entry { [DataMember] public string id { get; set; } }

        // UUIDv7：前 12 位十六进制是毫秒时间戳。不是 v7 的返回 long.MaxValue。
        internal static long UuidV7Millis(string id)
        {
            if (id == null || id.Length != 36 || id[14] != '7') return long.MaxValue;
            string hex = id.Substring(0, 8) + id.Substring(9, 4);
            long ms;
            return long.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out ms) ? ms : long.MaxValue;
        }

        [DataContract]
        internal sealed class ThreadInfo
        {
            [DataMember] public string id { get; set; }
            [DataMember] public string name { get; set; }
            [DataMember] public string parentThreadId { get; set; }
            [DataMember] public ThreadState status { get; set; }
        }

        [DataContract]
        internal sealed class ThreadState
        {
            [DataMember] public string type { get; set; }
            [DataMember] public string[] activeFlags { get; set; }
        }

        internal static List<QueuedThread> MapThreads(ThreadInfo[] data)
        {
            var threads = new List<QueuedThread>();
            var seen = new HashSet<string>();
            foreach (var t in data)
            {
                if (t == null || t.parentThreadId != null || string.IsNullOrWhiteSpace(t.id) ||
                    string.IsNullOrWhiteSpace(t.name) || !seen.Add(t.id)) continue;
                var state = t.status;
                threads.Add(new QueuedThread {
                    Id = t.id, Name = t.name.Trim(),
                    ApprovalUnknown = state == null || state.type == "notLoaded",
                    WaitingForApproval = state != null && state.type == "active" && state.activeFlags != null &&
                        state.activeFlags.Contains("waitingOnApproval")
                });
            }
            foreach (var g in threads.GroupBy(x => x.Name).Where(g => g.Count() > 1))
                foreach (var t in g) t.NameShared = true;
            return threads;
        }

        [DataContract]
        sealed class Result<T>
        {
            [DataMember] public T[] data { get; set; }
        }

        [DataContract]
        sealed class Reply<T>
        {
            [DataMember] public object id { get; set; }
            [DataMember] public string method { get; set; }
            [DataMember] public Entry error { get; set; }
            [DataMember] public Result<T> result { get; set; }
        }

        internal static T[] ReadReply<T>(TextReader reader, int seq, CancellationToken token, bool initializing = false)
        {
            var serializer = new DataContractJsonSerializer(typeof(Reply<T>));
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                token.ThrowIfCancellationRequested();
                Reply<T> r;
                using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(line)))
                    r = (Reply<T>)serializer.ReadObject(stream);
                if (r == null || r.method != null || !object.Equals(r.id, seq)) continue;
                if (r.error != null || r.result == null) throw new InvalidDataException("队列接口返回错误");
                if (r.result.data == null && !initializing) throw new InvalidDataException("队列接口缺少列表");
                return r.result.data;
            }
            throw new EndOfStreamException("app-server 提前退出");
        }

        static string FindCodex()
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
            if (!Directory.Exists(root)) return null;
            string best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var exe = Path.Combine(dir, "codex.exe");
                if (!File.Exists(exe)) continue;
                var t = File.GetLastWriteTime(exe);
                if (t > bestTime) { bestTime = t; best = exe; }
            }
            return best;
        }

        public List<QueuedThread> Scan(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var exe = FindCodex();
            if (exe == null) throw new Exception("找不到 codex.exe");
            var psi = new ProcessStartInfo(exe, "app-server --stdio")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                WorkingDirectory = Path.GetDirectoryName(exe)
            };
            using (var proc = Process.Start(psi))
            {
                // 防止卡死：最多 8 秒；离开模式一关也立刻结束。
                var killer = new Timer(_ => { try { proc.Kill(); } catch { } }, null, 8000, Timeout.Infinite);
                var reg = token.Register(() => { try { proc.Kill(); } catch { } });
                proc.ErrorDataReceived += (s, e) => { };
                proc.BeginErrorReadLine();
                var stdin = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false));
                try
                {
                    int seq = 0;
                    Action<string, object> send = (method, prm) =>
                    {
                        token.ThrowIfCancellationRequested();
                        seq++;
                        var msg = new Dictionary<string, object> { { "method", method }, { "params", prm }, { "id", seq } };
                        stdin.Write(json.Serialize(msg) + "\n");
                        stdin.Flush();
                    };

                    send("initialize", new Dictionary<string, object> {
                        { "clientInfo", new Dictionary<string, object> { { "name", "codex_away_steer" }, { "version", "1.0" } } },
                        { "capabilities", new Dictionary<string, object> { { "experimentalApi", true } } } });
                    ReadReply<Entry>(proc.StandardOutput, seq, token, true);
                    stdin.Write("{\"method\":\"initialized\",\"params\":{}}\n");
                    stdin.Flush();

                    send("thread/list", new Dictionary<string, object> { { "limit", 60 } });
                    var threads = MapThreads(ReadReply<ThreadInfo>(proc.StandardOutput, seq, token));
                    foreach (var t in threads)
                    {
                        token.ThrowIfCancellationRequested();
                        send("thread/queue/list", new Dictionary<string, object> { { "threadId", t.Id }, { "limit", 50 } });
                        var items = ReadReply<Entry>(proc.StandardOutput, seq, token);
                        t.Count = items.Length;
                        foreach (var e in items) t.Oldest = Math.Min(t.Oldest, UuidV7Millis(e.id));
                    }
                    return threads;
                }
                finally
                {
                    reg.Dispose();
                    killer.Dispose();
                    try { stdin.Close(); } catch { }
                    try { if (!proc.WaitForExit(500)) proc.Kill(); } catch { }
                }
            }
        }
    }

    // 模拟模式：从 JSON 文件读 {"对话名": 条数}，给模拟窗口测试用。
    class FileQueue : IQueueSource
    {
        readonly string path;
        public FileQueue(string path) { this.path = path; }

        public List<QueuedThread> Scan(CancellationToken token)
        {
            var result = new List<QueuedThread>();
            token.ThrowIfCancellationRequested();
            if (!File.Exists(path)) return result;
            var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
            if (d == null) return result;
            foreach (var kv in d)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(kv.Key) || !(kv.Value is int)) continue;
                int n = (int)kv.Value;
                if (n > 0) result.Add(new QueuedThread { Id = kv.Key, Name = kv.Key, Count = n, Oldest = result.Count });
            }
            return result;
        }
    }
}
