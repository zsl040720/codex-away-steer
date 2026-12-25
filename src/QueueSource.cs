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
        public AppServerQueue.Entry[] Entries;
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

    interface IContinueQueue : IDisposable
    {
        AppServerQueue.Entry[] List(string threadId);
        AppServerQueue.Entry Add(string threadId, string clientId);
        bool Delete(string threadId, string queuedId);
    }

    // 真实模式：起一个独立的 codex app-server，
    // 列出最近的对话，逐个查排队条数。普通扫描不改队列，只有自动继续单独调用 Add 和 Delete。
    class AppServerQueue : IQueueSource
    {

        // 服务端可能附带 preview、input 等正文。只映射必要的字段；
        // 排队项只映射编号（用来排先后），正文字段不映射。不要把响应或异常原文写进日志。
        [DataContract]
        internal sealed class Entry
        {
            [DataMember] public string id { get; set; }
            [DataMember] public string clientUserMessageId { get; set; }
        }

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
        internal sealed class Result<T>
        {
            [DataMember] public T[] data { get; set; }
            [DataMember] public string nextCursor { get; set; }
            [DataMember] public Entry queuedSubmission { get; set; }
            [DataMember] public bool? deleted { get; set; }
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
            var data = ReadResult<T>(reader, seq, token).data;
            if (data == null && !initializing) throw new InvalidDataException("队列接口缺少列表");
            return data;
        }

        internal static Result<T> ReadResult<T>(TextReader reader, int seq, CancellationToken token)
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
                return r.result;
            }
            throw new EndOfStreamException("app-server 提前退出");
        }

        internal static string FindCodex()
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

        // 一次扫描或一次操作共用一条独立 stdio 连接。仅排固定的“继续”，不接收外部正文。
        internal sealed class Session : IContinueQueue
        {
            readonly JavaScriptSerializer json = new JavaScriptSerializer();
            readonly CancellationToken token;
            readonly Process proc;
            readonly Timer killer;
            readonly CancellationTokenRegistration cancel;
            readonly StreamWriter stdin;
            int seq;

            public Session(CancellationToken token, int limitMs = 8000)
            {
                this.token = token;
                token.ThrowIfCancellationRequested();
                var exe = FindCodex();
                if (exe == null) throw new FileNotFoundException();
                proc = Process.Start(new ProcessStartInfo(exe, "app-server --stdio") {
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                    RedirectStandardError = true, CreateNoWindow = true,
                    StandardOutputEncoding = new UTF8Encoding(false), WorkingDirectory = Path.GetDirectoryName(exe)
                });
                try
                {
                    killer = new Timer(_ => Kill(), null, limitMs, Timeout.Infinite);
                    cancel = token.Register(Kill);
                    proc.ErrorDataReceived += (s, e) => { };
                    proc.BeginErrorReadLine();
                    stdin = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
                    Call<Entry>("initialize", new {
                        clientInfo = new { name = "codex_away_steer", version = "1.0" },
                        capabilities = new { experimentalApi = true }
                    });
                    stdin.Write("{\"method\":\"initialized\",\"params\":{}}\n");
                }
                catch { Dispose(); throw; }
            }

            void Kill() { try { proc.Kill(); } catch { } }

            internal Result<T> Call<T>(string method, object args)
            {
                token.ThrowIfCancellationRequested();
                stdin.Write(json.Serialize(new { method = method, @params = args, id = ++seq }) + "\n");
                return ReadResult<T>(proc.StandardOutput, seq, token);
            }

            public Entry[] List(string threadId)
            {
                var items = new List<Entry>();
                string cursor = null;
                do
                {
                    var r = Call<Entry>("thread/queue/list", new { threadId = threadId, limit = 50, cursor = cursor });
                    if (r.data == null || (cursor != null && cursor == r.nextCursor)) throw new InvalidDataException();
                    items.AddRange(r.data);
                    cursor = r.nextCursor;
                } while (!string.IsNullOrEmpty(cursor));
                return items.ToArray();
            }

            internal static object AddArgs(string threadId, string clientId)
            {
                return new { threadId = threadId, clientUserMessageId = clientId,
                    input = new[] { new { type = "text", text = "继续", text_elements = new object[0] } } };
            }

            public Entry Add(string threadId, string clientId)
            {
                var item = Call<Entry>("thread/queue/add", AddArgs(threadId, clientId)).queuedSubmission;
                if (item == null || item.clientUserMessageId != clientId || string.IsNullOrEmpty(item.id))
                    throw new InvalidDataException();
                return item;
            }

            public bool Delete(string threadId, string queuedId)
            {
                return Call<Entry>("thread/queue/delete", new {
                    threadId = threadId, queuedSubmissionId = queuedId
                }).deleted == true;
            }

            public void Dispose()
            {
                cancel.Dispose();
                try { if (stdin != null) stdin.Close(); } catch { }
                try { if (!proc.WaitForExit(500)) Kill(); } catch { }
                if (killer != null) killer.Dispose();
                proc.Dispose();
            }
        }

        public List<QueuedThread> Scan(CancellationToken token)
        {
            using (var api = new Session(token))
            {
                var data = api.Call<ThreadInfo>("thread/list", new { limit = 60 }).data;
                if (data == null) throw new InvalidDataException();
                var threads = MapThreads(data);
                foreach (var t in threads)
                {
                    t.Entries = api.List(t.Id);
                    t.Count = t.Entries.Length;
                    foreach (var e in t.Entries) t.Oldest = Math.Min(t.Oldest, UuidV7Millis(e.id));
                }
                return threads;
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
