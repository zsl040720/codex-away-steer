using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace CodexAwaySteer
{
    enum WatchState { Idle, Working, Waiting, Stuck, Sent, GaveUp, Unknown }

    sealed class WatchedThread
    {
        public string Id, Name;
        public bool Persistent, Watched;
        public WatchState State;
        public int Seconds, SentCount;
        public bool Compacting;
    }

    // 只读连接不复用事务，数据库换代、占用或结构不对时由本轮调用方跳过。
    sealed class WatchDb : IDisposable
    {
        const string Dll = "winsqlite3.dll";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_close(IntPtr db);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int bytes, out IntPtr stmt, IntPtr tail);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int sqlite3_bind_text16(IntPtr stmt, int i, string text, int len, IntPtr free);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr sqlite3_column_text16(IntPtr stmt, int n);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_column_count(IntPtr stmt);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_finalize(IntPtr stmt);

        IntPtr db;
        static byte[] Utf8(string s) { return Encoding.UTF8.GetBytes(s + "\0"); }
        public WatchDb(string root, string file)
        {
            string uri = new Uri(Path.GetFullPath(Path.Combine(root, file))).AbsoluteUri + "?mode=ro";
            if (sqlite3_open_v2(Utf8(uri), out db, 1 | 0x40, IntPtr.Zero) != 0) // READONLY | URI
            {
                Dispose();
                throw new IOException();
            }
        }

        public List<string[]> Rows(string sql, params string[] args)
        {
            IntPtr stmt;
            if (sqlite3_prepare_v2(db, Utf8(sql), -1, out stmt, IntPtr.Zero) != 0) throw new IOException();
            try
            {
                for (int i = 0; i < args.Length; ++i)
                    if (sqlite3_bind_text16(stmt, i + 1, args[i], -1, new IntPtr(-1)) != 0) throw new IOException();
                var rows = new List<string[]>();
                int rc;
                while ((rc = sqlite3_step(stmt)) == 100)
                {
                    var row = new string[sqlite3_column_count(stmt)];
                    for (int i = 0; i < row.Length; i++)
                        row[i] = Marshal.PtrToStringUni(sqlite3_column_text16(stmt, i));
                    rows.Add(row);
                }
                if (rc != 101) throw new IOException();
                return rows;
            }
            finally { sqlite3_finalize(stmt); }
        }

        public void Dispose()
        {
            if (db != IntPtr.Zero) sqlite3_close(db);
            db = IntPtr.Zero;
        }
    }

    sealed class WatchTarget
    {
        public string Id, Name, File;
        public bool Persistent, Ambiguous;
    }

    // 只投影事件外壳、调用配对和额度；不映射对话正文、工具参数或工具结果。
    [DataContract]
    sealed class RolloutEvent
    {
        [DataMember] public string timestamp { get; set; }
        [DataMember] public string type { get; set; }
        [DataMember] public Detail payload { get; set; }
        [DataContract]
        public sealed class Detail
        {
            [DataMember] public string type { get; set; }
            [DataMember] public string role { get; set; }
            [DataMember] public string turn_id { get; set; }
            [DataMember] public string call_id { get; set; }
            [DataMember] public string status { get; set; }
            [DataMember] public Limits rate_limits { get; set; }
            [DataMember] public Usage info { get; set; }
        }
        [DataContract]
        public sealed class Usage
        {
            [DataMember] public Tokens last_token_usage { get; set; }
            [DataMember] public double? model_context_window { get; set; }
        }
        [DataContract]
        public sealed class Tokens
        {
            [DataMember] public double total_tokens { get; set; }
        }
        [DataContract]
        public sealed class Limits
        {
            [DataMember] public Window primary { get; set; }
            [DataMember] public Window secondary { get; set; }
        }
        [DataContract]
        public sealed class Window
        {
            [DataMember] public double used_percent { get; set; }
        }
    }

    sealed class TurnSample
    {
        public string Turn;
        public long Progress, Output, Length;
        string lastStamp;
        public TurnSample Copy() { return (TurnSample)MemberwiseClone(); }
        public DateTime Utc;
        public bool Busy, Ended, Limited, Failed, Retryable, Overload;
        public bool Compacting, NearFull; // 正在压缩上下文；上下文快满，随时会压缩
        public bool CanWait { get { return !Busy && !Ended && !Limited && (!Failed || Retryable); } }
        // 压缩时 Codex 要等一到四分钟才写下一条记录，偶尔更久，不能按普通的 90 秒算卡住。
        public int Patience { get { return Overload ? 20 : Compacting ? 600 : NearFull ? 300 : 90; } }
        public string Reason
        {
            get
            {
                return Overload ? "服务器负载高" : Failed ? "连接中断" :
                    (Compacting ? "压缩上下文" : "等待模型") + "超过 " + Patience + " 秒";
            }
        }

        // 倒读完整的行。长度只用来发现并发写入；绝不按文件修改时间推算等待时间。
        static IEnumerable<KeyValuePair<long, byte[]>> Lines(FileStream file, long length)
        {
            var buffer = new byte[65536];
            long pos = length, end = -1;
            while (pos > 0 && length - pos < 32L * 1024 * 1024)
            {
                int count = (int)Math.Min(pos, buffer.Length);
                pos -= count;
                file.Position = pos;
                if (file.Read(buffer, 0, count) != count) throw new IOException();
                for (int i = count - 1; i >= (pos == 0 ? -1 : 0); --i)
                {
                    if (i >= 0 && buffer[i] != 10) continue;
                    long start = pos + i + 1;
                    if (end > start)
                    {
                        int n = checked((int)(end - start));
                        var bytes = new byte[n];
                        if (end <= pos + count) Buffer.BlockCopy(buffer, i + 1, bytes, 0, n);
                        else
                        {
                            file.Position = start;
                            if (file.Read(bytes, 0, n) != n) throw new IOException();
                        }
                        yield return new KeyValuePair<long, byte[]>(start, bytes);
                    }
                    end = start - 1;
                }
            }
        }

        static bool Full(RolloutEvent.Window w) { return w != null && w.used_percent >= 100; }

        public static TurnSample Read(string path, TurnSample previous = null)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var sample = new TurnSample { Length = file.Length };
                var outputs = new HashSet<string>();
                var reader = new DataContractJsonSerializer(typeof(RolloutEvent));
                bool sawLimit = false, sawUsage = false;
                foreach (var line in Lines(file, sample.Length))
                {
                    RolloutEvent ev;
                    using (var stream = new MemoryStream(line.Value))
                        ev = (RolloutEvent)reader.ReadObject(stream);
                    if (ev == null || ev.payload == null) throw new InvalidDataException();
                    var p = ev.payload;
                    if (sample.lastStamp == null)
                    {
                        // 只缓存末行的元数据和配对结果，不留原始行。发送前另做完整复核。
                        sample.lastStamp = string.Join("|", line.Key.ToString(), ev.timestamp, ev.type, p.type, p.role,
                            p.turn_id, p.call_id, p.status, p.rate_limits == null ? "" :
                            (Full(p.rate_limits.primary) || Full(p.rate_limits.secondary)).ToString());
                        if (previous != null && previous.Length == sample.Length && previous.lastStamp == sample.lastStamp
                            && file.Length == sample.Length) return previous;
                    }
                    bool started = ev.type == "event_msg" && p.type == "task_started";
                    if (sample.Progress == 0 && (ev.type == "response_item" || ev.type == "compacted" || started))
                    {
                        sample.Progress = line.Key + 1;
                        DateTime utc;
                        if (DateTime.TryParse(ev.timestamp, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utc)) sample.Utc = utc;
                    }
                    if (started)
                    {
                        if (string.IsNullOrWhiteSpace(p.turn_id) || file.Length != sample.Length) return null;
                        sample.Turn = p.turn_id;
                        return sample;
                    }
                    if (ev.type == "event_msg")
                    {
                        if (p.type == "task_complete" || p.type == "turn_aborted") sample.Ended = true;
                        if (p.info != null && p.info.last_token_usage != null && p.info.model_context_window > 0 && !sawUsage)
                        {
                            sawUsage = true;
                            sample.NearFull = p.info.last_token_usage.total_tokens >= p.info.model_context_window * 0.85;
                        }
                        if (p.rate_limits != null && !sawLimit)
                        {
                            sawLimit = true;
                            sample.Limited = Full(p.rate_limits.primary) || Full(p.rate_limits.secondary);
                        }
                    }
                    if (ev.type != "response_item" || string.IsNullOrEmpty(p.type)) continue;
                    if (p.type.EndsWith("_call_output", StringComparison.Ordinal))
                    {
                        if (p.call_id != null) outputs.Add(p.call_id);
                        continue;
                    }
                    bool call = p.type.EndsWith("_call", StringComparison.Ordinal);
                    // function_call 的 completed 可能只说明模型写完了参数，不能代替工具的回执。
                    bool needsResult = p.type == "function_call" || p.type == "custom_tool_call" ||
                        (call && p.status != "completed" && p.status != "failed");
                    if (needsResult && (p.call_id == null || !outputs.Contains(p.call_id))) sample.Busy = true;
                    if (sample.Output == 0 && (call || p.type == "reasoning" ||
                        (p.type == "message" && p.role == "assistant"))) sample.Output = line.Key + 1;
                }
                return null;
            }
        }
    }

    interface IWatchSource
    {
        List<WatchTarget> Targets(DateTime utc);
        TurnSample Read(WatchTarget target, bool fresh = true);
    }

    sealed class WatchSource : IWatchSource
    {
        readonly string root;
        public WatchSource(string root) { this.root = root; }
        public List<WatchTarget> Targets(DateTime utc)
        {
            var targets = new List<WatchTarget>();
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            long cutoff = (long)(utc.AddDays(-1) - epoch).TotalMilliseconds;
            using (var db = new WatchDb(root, "state_5.sqlite"))
            {
                var rows = db.Rows(@"SELECT id,name,rollout_path,
                    CASE WHEN reasoning_effort='persistent' AND model='gpt-6.3-astra' THEN 1 ELSE 0 END AS persistent,
                    coalesce(updated_at_ms,updated_at*1000)
                    FROM threads t WHERE archived=0 AND agent_path IS NULL AND agent_role IS NULL
                    AND lower(coalesce(source,'')) NOT LIKE '%subagent%'
                    AND NOT EXISTS (SELECT 1 FROM thread_spawn_edges WHERE child_thread_id=t.id)
                    ORDER BY persistent DESC,5 DESC,id");
                var names = new HashSet<string>();
                var duplicate = new HashSet<string>();
                int recent = 0;
                foreach (var r in rows)
                {
                    string name = (r[1] ?? "").Trim();
                    if (!names.Add(name)) duplicate.Add(name);
                    long updated;
                    if (r[3] != "1" && (!long.TryParse(r[4], out updated) || updated < cutoff || recent++ >= 12)) continue;
                    targets.Add(new WatchTarget { Id = r[0], Name = name, File = PlainPath(r[2]), Persistent = r[3] == "1" });
                }
                foreach (var t in targets)
                {
                    t.Ambiguous = t.Name.Length == 0 || duplicate.Contains(t.Name);
                    if (t.Name.Length == 0) t.Name = "未命名对话";
                }
            }
            return targets;
        }

        // 较新的对话把路径存成 \\?\C:\… 的长路径写法，.NET Framework 默认不认，会直接抛异常。
        internal static string PlainPath(string path)
        {
            if (path == null || !path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            return path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path.Substring(8) : path.Substring(4);
        }

        // 当前协议的 serverOverloaded 是字符串；连接错误是有且仅有一个键的对象。
        internal static bool RetryError(string info, out bool overload)
        {
            overload = info == "serverOverloaded";
            if (overload) return true;
            if (string.IsNullOrEmpty(info) || !info.StartsWith("{", StringComparison.Ordinal)) return false;
            var raw = new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(info) as Dictionary<string, object>;
            if (raw == null || raw.Count != 1) return false;
            var item = raw.First();
            if (item.Key != "responseStreamDisconnected" && item.Key != "responseStreamConnectionFailed" &&
                item.Key != "responseTooManyFailedAttempts" && item.Key != "httpConnectionFailed") return false;
            var details = item.Value as Dictionary<string, object>;
            if (details == null) return false;
            object code;
            if (!details.TryGetValue("httpStatusCode", out code) || code == null) return true;
            return code is int && ((int)code < 400 || (int)code == 408 || (int)code >= 500);
        }

        static string Field(string key)
        {
            string body = "feedback_log_body";
            string value = "substr(" + body + ", instr(" + body + ",'" + key + "=')+" + (key.Length + 1) + ")";
            return "CASE WHEN instr(" + body + ",'" + key + "=')>0 THEN substr(" + value + ",1,instr(" + value + "||' ',' ')-1) END";
        }

        static readonly string RetrySql = "SELECT " + Field("error_kind") + "," + Field("delay") + "," + Field("retries") +
            ",ts FROM logs WHERE thread_id=? AND target='codex_core::responses_retry' AND instr(feedback_log_body||' ','turn_id='||?||' ')>0 ORDER BY id DESC LIMIT 1";

        // 压缩一开始 Codex 就记一行日志；对话记录里要等压缩完才有。
        const string CompactSql = "SELECT 1 FROM logs WHERE thread_id=? AND target LIKE 'codex_core::compact%' AND ts>=CAST(? AS INTEGER) LIMIT 1";

        internal static double Delay(string value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            bool ms = value.EndsWith("ms", StringComparison.Ordinal);
            if (!value.EndsWith("s", StringComparison.Ordinal)) return 0;
            double n;
            if (!double.TryParse(value.Substring(0, value.Length - (ms ? 2 : 1)), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out n)) return 0;
            return ms ? n / 1000 : n;
        }

        readonly Dictionary<string, TurnSample> cache = new Dictionary<string, TurnSample>();
        public TurnSample Read(WatchTarget t, bool fresh = true)
        {
            TurnSample last;
            lock (cache) cache.TryGetValue(t.File, out last);
            var sample = TurnSample.Read(t.File, fresh ? null : last);
            if (sample == null) return null;
            lock (cache) cache[t.File] = sample;
            sample = sample.Copy();
            if (!sample.CanWait) return sample;
            using (var db = new WatchDb(root, "thread_history_1.sqlite"))
            {
                var turns = db.Rows("SELECT status,turn_id FROM thread_turns WHERE thread_id=? ORDER BY rollout_ordinal DESC LIMIT 1", t.Id);
                if (turns.Count > 0)
                {
                    var row = turns[0];
                    if (row[1] != sample.Turn) return null;
                    if (row[0] == "failed")
                    {
                        sample.Failed = true;
                        var errors = db.Rows("SELECT json_extract(error_json,'$.codexErrorInfo'),completed_at FROM thread_turns WHERE thread_id=? AND turn_id=? AND status='failed'", t.Id, sample.Turn);
                        if (errors.Count != 1) return null;
                        sample.Retryable = RetryError(errors[0][0], out sample.Overload);
                        long completed;
                        if (long.TryParse(errors[0][1], out completed))
                            sample.Utc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(completed);
                        return sample;
                    }
                    if (row[0] == "completed" || row[0] == "interrupted") sample.Ended = true;
                    else if (row[0] != "inProgress") return null;
                }
            }
            if (sample.Ended) return sample;
            using (var db = new WatchDb(root, "logs_2.sqlite"))
            {
                long from = (long)Math.Floor((sample.Utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds);
                sample.Compacting = db.Rows(CompactSql, t.Id, from.ToString(CultureInfo.InvariantCulture)).Count > 0;
                var logs = db.Rows(RetrySql, t.Id, sample.Turn);
                if (logs.Count != 0)
                {
                    string kind = (logs[0][0] ?? "").Trim('"');
                    // 重试之后又有了新进度，说明那次繁忙已经过去，不能拿旧记录把正常思考当成卡住。
                    long at;
                    if (long.TryParse(logs[0][3], out at) && at + 1 < (sample.Utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds)
                        return sample;
                    if (kind == "usage_limit_exceeded" || kind == "rate_limit_exceeded") sample.Limited = true;
                    else if (kind == "unauthorized" || kind == "content_policy_violation" || kind == "authentication_failed")
                        sample.Ended = true;
                    else sample.Overload = Delay(logs[0][1]) > 60;
                }
            }
            return sample;
        }
    }

    // 秒数来自 Stopwatch；只有启动的首轮允许用 30 分钟内的时间戳补算。
    sealed class WatchClock
    {
        string turn;
        long progress, output, since, lastSent, hostedAt;
        bool initial = true, awaiting, reminded, oldFailure, hostedWait;
        public int Attempts, SentCount;
        public WatchState State = WatchState.Unknown;
        public int Seconds;
        public bool Due { get { return State == WatchState.Stuck; } }
        public bool StoppedNow, RecoveredNow, TimeoutNow;
        public string LastReason;
        public bool RemindOnce()
        {
            if (reminded || !Due) return false;
            reminded = true;
            return true;
        }

        public void Sent(long now, string reason)
        {
            misses = 0;
            SentCount++;
            Attempts++;
            lastSent = now;
            awaiting = true;
            LastReason = reason;
            State = WatchState.Sent;
        }

        // 没送到不算试过一次：很快再来；连着三次都没送到就慢下来，免得来回切窗口。
        long retryAt;
        int misses;
        public void Missed(long now) { misses++; retryAt = now + (misses % 3 == 0 ? 180 : 15); State = WatchState.Waiting; }

        public void UserSteered(long now) { hostedAt = now; hostedWait = true; }

        public void Observe(TurnSample s, long now, DateTime utc, bool startup)
        {
            StoppedNow = RecoveredNow = TimeoutNow = false;
            Seconds = 0;
            if (s == null) { State = WatchState.Unknown; return; }
            bool changed = turn != s.Turn;
            if (changed || output != s.Output)
            {
                RecoveredNow = Attempts > 0 && (changed || s.Output > output);
                Attempts = misses = 0;
                retryAt = 0;
                awaiting = false;
                if (!initial) hostedWait = false;
                if (changed) { reminded = oldFailure = false; turn = s.Turn; }
                output = s.Output;
            }
            if (changed || progress != s.Progress)
            {
                progress = s.Progress;
                since = now;
                if (initial)
                {
                    double age = (utc - s.Utc).TotalSeconds;
                    if (age >= 0 && age <= 1800)
                    {
                        if (startup) since -= (long)age;
                    }
                    else oldFailure = s.Failed;
                }
                initial = false;
            }
            if (s.Ended || s.Limited || (s.Failed && (!s.Retryable || oldFailure)))
            {
                State = WatchState.Idle;
                return;
            }
            if (s.Busy) { State = WatchState.Working; return; }
            int threshold = s.Patience;
            Seconds = (int)Math.Min(int.MaxValue, Math.Max(0, now - since));
            if (awaiting)
            {
                if (now - lastSent < 60) { State = WatchState.Sent; return; }
                awaiting = false;
                TimeoutNow = true;
                StoppedNow = Attempts >= 3;
            }
            if (Attempts >= 3) { State = WatchState.GaveUp; return; }
            if (hostedWait && now - hostedAt < threshold) { State = WatchState.Waiting; return; }
            hostedWait = false;
            bool backoff = Attempts > 0 && now - lastSent < 60 + (Attempts == 1 ? 180 : 360);
            State = !backoff && now >= retryAt && (s.Failed || Seconds >= threshold) ? WatchState.Stuck : WatchState.Waiting;
        }
    }

    // 先落盘客户端编号，再排队。即使在收到返回编号之前崩溃，也能靠这次请求的编号找回。
    sealed class ContinueTicket
    {
        public string ThreadId, ClientId, QueueId;
        public WatchTarget Target;
        public TurnSample Sample;
        public string[] Before;
        public long Created;
        public Func<bool> StillSelected;
        public bool Hosted, WaitForStart;
        readonly string path;

        ContinueTicket(string path) { this.path = path; }
        public static ContinueTicket Create(string dir, WatchTarget t, TurnSample sample, long now, AppServerQueue.Entry[] before)
        {
            string key = Guid.Parse(t.Id).ToString();
            var job = new ContinueTicket(Path.Combine(dir, "continue-" + key + ".pending")) {
                ThreadId = key, Target = t, Sample = sample, Created = now, ClientId = Guid.NewGuid().ToString(),
                Before = before.Select(e => e.id).ToArray()
            };
            if (File.Exists(job.path)) throw new IOException();
            job.Save();
            return job;
        }

        public static IEnumerable<ContinueTicket> Load(string dir)
        {
            foreach (var path in Directory.GetFiles(dir, "continue-*.pending"))
            {
                var fields = File.ReadAllLines(path);
                Guid thread, client;
                if (fields.Length < 2 || !Guid.TryParseExact(fields[0], "D", out thread) ||
                    !Guid.TryParseExact(fields[1], "D", out client) ||
                    Path.GetFileName(path) != "continue-" + thread + ".pending") continue;
                yield return new ContinueTicket(path) { ThreadId = thread.ToString(), ClientId = client.ToString(),
                    QueueId = fields.Length > 2 ? fields[2] : null };
            }
        }

        void Save()
        {
            var tmp = path + ".tmp";
            File.WriteAllLines(tmp, QueueId == null ? new[] { ThreadId, ClientId } :
                new[] { ThreadId, ClientId, QueueId }, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        public void Enqueue(IContinueQueue api)
        {
            var entry = api.Add(ThreadId, ClientId);
            if (entry.clientUserMessageId != ClientId || string.IsNullOrEmpty(entry.id) ||
                Before.Contains(entry.id) || entry.id.IndexOfAny(new[] { '\r', '\n' }) >= 0) throw new InvalidDataException();
            QueueId = entry.id;
            Save();
        }

        public bool Own(AppServerQueue.Entry e)
        {
            return e != null && e.clientUserMessageId == ClientId && !string.IsNullOrEmpty(e.id) &&
                (QueueId == null || e.id == QueueId);
        }

        public bool LastMatches(AppServerQueue.Entry[] items)
        {
            return QueueId != null && items.Length == Before.Length + 1 && Own(items[items.Length - 1]) &&
                items.Count(Own) == 1 && items.Take(Before.Length).Select(e => e.id).SequenceEqual(Before);
        }

        public bool Unchanged(TurnSample current) { return Same(Sample, current); }

        public static bool Same(TurnSample sample, TurnSample current)
        {
            return current != null && current.CanWait && current.Turn == sample.Turn && current.Failed == sample.Failed &&
                current.Progress == sample.Progress && current.Output == sample.Output &&
                current.Compacting == sample.Compacting &&
                (!sample.Overload || current.Overload);
        }

        // 返回 true 表示原编号已经不在队列。只删除客户端编号和服务器编号都属于本次的条目。
        public bool Settle(IContinueQueue api, bool retract)
        {
            var entries = api.List(ThreadId);
            var mine = entries.Where(Own).ToArray();
            if (mine.Length == 0)
            {
                if (entries.Any(e => e.clientUserMessageId == ClientId || (QueueId != null && e.id == QueueId)))
                    return false;
            }
            else if (!retract || mine.Length != 1 || !api.Delete(ThreadId, mine[0].id)) return false;
            File.Delete(path);
            return true;
        }
    }

    // 每次刷新都换一份只读配置。界面不等后台的数据库、队列或 UI Automation。
    sealed class AutoContinue
    {
        sealed class Selection
        {
            public readonly bool Enabled, Paused; // Paused：只当屏保，连看都不看
            readonly HashSet<string> skip;
            public Selection(Settings cfg)
            {
                Paused = cfg.SaverOnly;
                Enabled = cfg.AutoContinue && !Paused;
                skip = new HashSet<string>(cfg.WatchSkip);
            }
            // 卡住和开没开持续模式无关：列表里的都盯，除非用户单独关掉。
            public bool Includes(WatchTarget t) { return !skip.Contains(t.Id); }
        }

        internal delegate bool Steer(string name, int count, Func<bool> verify, Func<bool> allowed, CancellationToken token);
        public readonly object Gate = new object();
        public event Action<List<WatchedThread>> Updated;
        public event Action<string> Alert;
        public event Action<bool> Counted; // false = 送到了一句「继续」，true = 之后恢复了
        readonly string dir;
        readonly IWatchSource source;
        readonly Func<CancellationToken, IContinueQueue> connect;
        readonly Func<bool> active;
        readonly Func<long> now;
        readonly Steer steer;
        readonly Dictionary<string, WatchClock> clocks = new Dictionary<string, WatchClock>();
        readonly Dictionary<string, ContinueTicket> jobs = new Dictionary<string, ContinueTicket>();
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        Thread thread;
        volatile Selection current;
        volatile bool hosting;
        bool loaded, resting, startup = true;

        public AutoContinue(string dir, TargetSpec spec, Settings cfg)
            : this(dir, cfg, new WatchSource(Environment.GetEnvironmentVariable("CODEX_HOME") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")),
                // 发送要在真实窗口里切对话、找按钮、再核对，8 秒不够；收尾清理不带取消标记，仍限 8 秒。
                token => new AppServerQueue.Session(token, token.CanBeCanceled ? 30000 : 8000), () => CodexUi.UserActive(spec),
                () => Stopwatch.GetTimestamp() / Stopwatch.Frequency, new CodexUi(spec).SteerOwn) { }

        internal AutoContinue(string dir, Settings cfg, IWatchSource source,
            Func<CancellationToken, IContinueQueue> connect, Func<bool> active, Func<long> now, Steer steer)
        {
            this.dir = dir;
            this.source = source;
            this.connect = connect;
            this.active = active;
            this.now = now;
            this.steer = steer;
            current = new Selection(cfg);
        }

        public void Configure(Settings cfg) { current = new Selection(cfg); wake.Set(); }
        public void Hosting(bool on) { hosting = on; wake.Set(); }

        public void Start()
        {
            thread = new Thread(Run) { Name = "auto-continue", IsBackground = true };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Stop()
        {
            stop.Cancel();
            wake.Set();
            if (thread != null) thread.Join(9500);
            else Cleanup();
        }

        void Run()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    try { Poll(DateTime.UtcNow); }
                    catch (Exception ex)
                    {
                        if (!stop.IsCancellationRequested) Log.Write("自动继续：本轮跳过，" + ex.GetType().Name);
                    }
                    if (!stop.IsCancellationRequested) wake.WaitOne(5000);
                }
            }
            finally { Cleanup(); }
        }

        void Cleanup()
        {
            lock (Gate)
            {
                foreach (var job in jobs.Values.ToArray()) Settle(job, true, CancellationToken.None);
            }
        }

        void Settle(ContinueTicket job, bool retract, CancellationToken token)
        {
            if (retract) job.Hosted = job.WaitForStart = false;
            try
            {
                using (var api = connect(token))
                    if (job.Settle(api, retract)) jobs.Remove(job.ThreadId);
            }
            catch (Exception) { /* 留下编号，下一次再核实。 */ }
        }

        bool Wanted(ContinueTicket job)
        {
            var cfg = current;
            return !stop.IsCancellationRequested && job.Target != null && cfg.Enabled && cfg.Includes(job.Target) && job.StillSelected()
                && now() - job.Created < 60;
        }

        // 同一把锁也保护 Worker 的扫描和引导。普通队列只隔离还含本工具条目的对话。
        public bool Reserved(QueuedThread t)
        {
            ContinueTicket job;
            if (!loaded) return true;
            if (t.Id == null || !jobs.TryGetValue(t.Id, out job)) return false;
            return t.Entries == null || t.Entries.Any(e => job.Own(e) ||
                (job.QueueId != null && e.id == job.QueueId) || e.clientUserMessageId == job.ClientId);
        }

        public void UserSteered(string id)
        {
            WatchClock clock;
            if (id == null) return;
            if (!clocks.TryGetValue(id, out clock)) clocks[id] = clock = new WatchClock();
            clock.UserSteered(now());
        }

        public void RunHosted(Steer click, CancellationToken token)
        {
            foreach (var job in jobs.Values.Where(x => x.Hosted).ToArray())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (hosting && Wanted(job) && !active())
                        using (var api = connect(token)) Deliver(job, api, click, token);
                }
                catch (Exception) { Log.Write(job.Target.Name + "  自动继续：未能核对托管队列"); }
                finally { Settle(job, true, token); }
            }
        }

        bool Matches(WatchTarget t, TurnSample sample)
        {
            var found = source.Targets(DateTime.UtcNow).Find(x => x.Id == t.Id);
            return found != null && current.Includes(found) && found.File == t.File &&
                (sample.Failed || (!found.Ambiguous && found.Name == t.Name));
        }

        void Deliver(ContinueTicket job, IContinueQueue api, Steer click, CancellationToken token)
        {
            Func<bool> allowed = () => !token.IsCancellationRequested && hosting == job.Hosted && Wanted(job) && !active();
            Func<bool> verify = () => allowed() && Matches(job.Target, job.Sample) &&
                job.Unchanged(source.Read(job.Target)) && job.LastMatches(api.List(job.ThreadId)) && allowed();
            string why = "发送前情况变了";
            bool ok = verify();
            if (ok)
            {
                CodexUi.Why = null;
                ok = click(job.Target.Name, job.Before.Length + 1, verify, allowed, token);
                if (!ok) why = CodexUi.Why ?? why;
                // 按钮没来得及消失，但自己那条已经不在队列里，就是送到了。
                if (!ok && CodexUi.Why == CodexUi.NotGone && !api.List(job.ThreadId).Any(job.Own)) ok = true;
            }
            if (!ok && hosting != job.Hosted) why = "托管刚好开始或结束";
            else if (!ok && active()) why = "你正在用 Codex";
            WatchClock clock;
            if (clocks.TryGetValue(job.ThreadId, out clock))
            {
                if (ok) { clock.Sent(now(), job.Sample.Reason); Count(false); }
                else clock.Missed(now());
            }
            Log.Write(job.Target.Name + "  自动继续：" + job.Sample.Reason + (ok ? "，已引导，等待恢复" : "，这次没送到（" + why + "），已撤回，稍后再试"));
        }

        void Send(WatchTarget t, TurnSample s, WatchClock clock, Selection cfg)
        {
            var token = stop.Token;
            bool hosted = hosting;
            if (active() || (!s.Failed && t.Ambiguous) || jobs.ContainsKey(t.Id)) return;
            using (var api = connect(token))
            {
                var before = api.List(t.Id);
                if ((hosted || s.Failed) && before.Length > 0) return;
                if (before.Any(e => e == null || string.IsNullOrEmpty(e.id)) ||
                    before.Select(e => e.id).Distinct().Count() != before.Length || !Matches(t, s)) return;
                var check = source.Read(t);
                if (!ContinueTicket.Same(s, check) || cfg != current || hosting != hosted || active() || token.IsCancellationRequested) return;
                var job = ContinueTicket.Create(dir, t, s, now(), before);
                // 开关即使在下轮刷新之前关了又开，也不能沿用先前那次排队。
                job.StillSelected = () => current == cfg;
                jobs.Add(t.Id, job);
                try
                {
                    job.Enqueue(api);
                    if (s.Failed) { clock.Sent(now(), s.Reason); Count(false); }
                    if (!Wanted(job) || hosting != hosted || cfg != current) return;
                    if (s.Failed)
                    {
                        job.WaitForStart = true;
                        Log.Write(t.Name + "  自动继续：" + s.Reason + "，已排队，等待新一轮");
                    }
                    else if (hosted) job.Hosted = true;
                    else Deliver(job, api, steer, token);
                }
                finally
                {
                    if (!job.Hosted && !job.WaitForStart)
                    {
                        try { if (job.Settle(api, true)) jobs.Remove(t.Id); }
                        catch (Exception) { /* 下轮重查，绝不按位置删除。 */ }
                    }
                }
            }
        }

        void Count(bool recovered)
        {
            var h = Counted;
            if (h != null) h(recovered);
        }

        void Notify(string text)
        {
            var h = Alert;
            if (h != null) h(text);
        }

        internal List<WatchedThread> Poll(DateTime utc)
        {
            var cfg = current;
            var token = stop.Token;
            if (cfg.Paused)
            {
                lock (Gate)
                {
                    // 刚切过来时手上还有没送完的，撤回自己那条，只试一次；之后不读记录、不连 Codex
                    if (!resting) foreach (var job in jobs.Values.ToArray()) Settle(job, true, token);
                    clocks.Clear();
                    resting = startup = true;
                }
                return new List<WatchedThread>();
            }
            resting = false;
            lock (Gate)
            {
                if (!loaded)
                {
                    foreach (var j in ContinueTicket.Load(dir)) jobs[j.ThreadId] = j;
                    loaded = true;
                }
                foreach (var job in jobs.Values.ToArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (job.Hosted && hosting && Wanted(job)) continue;
                    bool wait = job.WaitForStart && Wanted(job);
                    if (wait)
                    {
                        try { wait = job.Unchanged(source.Read(job.Target)); }
                        catch (Exception) { wait = false; }
                    }
                    Settle(job, !wait, token);
                }
            }
            var rows = new List<WatchedThread>();
            var targets = source.Targets(utc);
            foreach (var t in targets)
            {
                token.ThrowIfCancellationRequested();
                if (cfg != current) break;
                bool watch = cfg.Includes(t);
                var row = new WatchedThread { Id = t.Id, Name = t.Name, Persistent = t.Persistent, Watched = watch,
                    State = WatchState.Unknown };
                rows.Add(row);
                TurnSample sample = null;
                if (watch)
                    try { sample = source.Read(t, false); }
                    catch (Exception) { /* 有的会话正在写，下一轮再读。 */ }
                lock (Gate)
                {
                    if (cfg != current || stop.IsCancellationRequested) break;
                    WatchClock clock;
                    if (!clocks.TryGetValue(t.Id, out clock)) clocks[t.Id] = clock = new WatchClock();
                    clock.Observe(sample, now(), utc, startup);
                    if (clock.RecoveredNow || clock.TimeoutNow)
                        Log.Write(t.Name + "  自动继续：" + clock.LastReason + (clock.RecoveredNow ? "，已恢复或进入新一轮" :
                            clock.StoppedNow ? "，连续三次未恢复，已停下" : "，60 秒内未恢复"));
                    if (clock.RecoveredNow) Count(true);
                    if (clock.StoppedNow) Notify(t.Name + " 连续三次没有恢复，已停下自动继续。");
                    if (clock.Due && !cfg.Enabled && clock.RemindOnce())
                        Notify(t.Name + " 好像卡住了，可以在菜单里打开「卡住自动继续」");
                    if (clock.Due && cfg.Enabled)
                    {
                        try { Send(t, sample, clock, cfg); }
                        catch (Exception ex) { Log.Write(t.Name + "  自动继续：本轮放弃，" + ex.GetType().Name); }
                    }
                    row.State = clock.State;
                    row.Seconds = clock.Seconds;
                    row.Compacting = sample != null && sample.Compacting;
                    row.SentCount = clock.SentCount;
                }
            }
            startup = false;
            var h = Updated;
            if (h != null && cfg == current && !stop.IsCancellationRequested) h(rows);
            return rows;
        }
    }
}
