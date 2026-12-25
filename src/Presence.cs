using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexAwaySteer
{
    // 在 / 走开了 / 睡了。只看托管和解锁的时间，外加「离上次动键鼠多久」，不看按了什么。
    // 写进 state.json 给别的程序读，只是状态，不是授权。
    sealed class Presence
    {
        public const int AsleepAfter = 10 * 60, AwakeAfter = 3 * 60, Fresh = 60; // 秒
        public enum Is { Here, Away, Asleep }

        public Is Now { get; private set; }
        public DateTime Since { get; private set; }
        public DateTime? Open;                   // 这一觉的开始时间，也是它的编号；真醒了才清掉
        public DateTime? LastFrom, LastTo;       // 上一觉
        DateTime? locked;
        DateTime unlocked;

        public Presence(DateTime now) { Since = unlocked = now; }

        void Set(Is s, DateTime t) { if (Now != s) { Now = s; Since = t; } }

        public void Lock(DateTime t) { locked = t; Set(Is.Away, t); }

        // 解锁马上算「在」；是不是真醒，等 Tick 判断
        public void Unlock(DateTime t) { locked = null; unlocked = t; Set(Is.Here, t); }

        // 每次心跳调一次。返回 true 表示刚刚判定睡着或醒了
        public bool Tick(DateTime t, int from, int to, double idleSeconds)
        {
            if (locked.HasValue)
            {
                if (Now == Is.Asleep || (t - locked.Value).TotalSeconds < AsleepAfter) return false;
                // 夜里短暂解锁又回去睡的，接着算同一觉，哪怕已经过了结束时间
                if (!Open.HasValue && !AutoStyle.InRange(t, from, to)) return false;
                if (!Open.HasValue) Open = locked;
                Set(Is.Asleep, t);
                return true;
            }
            // 满 3 分钟没再托管，而且人还在动键鼠，才算醒
            if (!Open.HasValue || (t - unlocked).TotalSeconds < AwakeAfter || idleSeconds >= Fresh) return false;
            Finish();
            return true;
        }

        // 这一觉到此为止（用户自己退出程序时也用）
        public void Finish()
        {
            if (!Open.HasValue || locked.HasValue) return;
            LastFrom = Open; LastTo = unlocked; Open = null;
        }

        static string T(DateTime t) { return t.ToString("s", CultureInfo.InvariantCulture); }

        // 接在 state.json 原有字段后面
        public string Json()
        {
            return ",\"presence\":\"" + (Now == Is.Here ? "here" : Now == Is.Away ? "away" : "asleep") + "\",\"presenceSince\":\"" + T(Since) + "\"" +
                (Open.HasValue ? ",\"sleep\":{\"id\":\"" + T(Open.Value) + "\",\"from\":\"" + T(Open.Value) + "\"}" : "") +
                (LastTo.HasValue ? ",\"lastSleep\":{\"id\":\"" + T(LastFrom.Value) + "\",\"from\":\"" + T(LastFrom.Value) + "\",\"to\":\"" + T(LastTo.Value) + "\"}" : "");
        }

        // 程序重开后接着上次的：没结束的那一觉留着，等人真的动了再算醒
        public static Presence Restore(string stateFile, DateTime now)
        {
            var p = new Presence(now);
            try
            {
                if (!File.Exists(stateFile)) return p;
                var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(stateFile, Encoding.UTF8)) as Dictionary<string, object>;
                if (d == null) return p;
                DateTime? a = Get(d, "sleep", "from"), b = Get(d, "lastSleep", "from"), c = Get(d, "lastSleep", "to");
                if (a.HasValue && a.Value <= now && (now - a.Value).TotalHours < 24) p.Open = a;
                if (b.HasValue && c.HasValue) { p.LastFrom = b; p.LastTo = c; }
            }
            catch (Exception) { return new Presence(now); } // 读不懂就从头算
            return p;
        }

        static DateTime? Get(Dictionary<string, object> d, string part, string key)
        {
            object o, v; DateTime t;
            var x = d.TryGetValue(part, out o) ? o as Dictionary<string, object> : null;
            return x != null && x.TryGetValue(key, out v) && DateTime.TryParseExact(v as string, "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out t) ? t : (DateTime?)null;
        }
    }
}
