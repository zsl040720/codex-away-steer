using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace CodexAwaySteer
{
    // 识别睡眠：用编的时间走一遍，不等真的过夜
    static class PresenceChecks
    {
        const int From = 23 * 60, To = 8 * 60 + 30;

        // 从 a 走到 b，每 5 秒一次心跳；返回这段里判定了几次
        static int Walk(Presence p, DateTime a, DateTime b, double idle)
        {
            int n = 0;
            for (var t = a; t <= b; t = t.AddSeconds(5)) if (p.Tick(t, From, To, idle)) n++;
            return n;
        }

        public static void Run(string dir, Action<bool, string> check)
        {
            var d = new DateTime(2026, 1, 1);
            Func<double, DateTime> at = h => d.AddHours(h);              // 25.5 = 次日 1:30
            Func<double, Presence> hosted = h => { var x = new Presence(at(h - 1)); x.Lock(at(h)); return x; };

            var p = hosted(23.5);
            check(p.Now == Presence.Is.Away && Walk(p, at(23.5), at(23.6), 999) == 0 && Walk(p, at(23.6), at(31), 999) == 1 && p.Now == Presence.Is.Asleep && p.Open == at(23.5), "夜里托管满 10 分钟算睡着，只判定一次，跨零点");
            p = hosted(14);
            check(Walk(p, at(14), at(16), 999) == 0 && p.Now == Presence.Is.Away, "白天托管只算走开");
            p = hosted(22);
            check(Walk(p, at(22), at(22.95), 999) == 0 && Walk(p, at(22.95), at(23.1), 999) == 1, "22 点就托管的，到 23 点算睡着");
            p = hosted(32 + 25 / 60.0);
            check(Walk(p, at(32.42), at(36), 999) == 0, "8:25 才托管的，只算走开");
            p = hosted(23.5); Walk(p, at(23.5), at(34), 999);
            check(p.Now == Presence.Is.Asleep, "过了 8:30 没解锁，继续算睡着");

            p.Unlock(at(34));
            check(p.Now == Presence.Is.Here && p.Open.HasValue && Walk(p, at(34), at(34).AddSeconds(170), 1) == 0 && !p.LastTo.HasValue, "解锁马上算在，没满 3 分钟不算醒");
            check(Walk(p, at(34).AddSeconds(175), at(35), 1) == 1 && p.LastFrom == at(23.5) && p.LastTo == at(34) && !p.Open.HasValue, "3 分钟没再托管算醒，结束时间是解锁那一刻");

            p = hosted(23.5); Walk(p, at(23.5), at(27), 999); p.Unlock(at(27)); Walk(p, at(27), at(27).AddMinutes(1), 1); p.Lock(at(27).AddMinutes(1));
            check(Walk(p, at(27).AddMinutes(1), at(30), 999) == 1 && p.Open == at(23.5) && !p.LastTo.HasValue, "夜里解锁看一眼又睡，还是同一觉");
            p.Unlock(at(30));
            check(Walk(p, at(30), at(30.16), 400) == 0 && p.Open.HasValue, "解锁后人没再动，不算醒");
            p = hosted(23.5); Walk(p, at(23.5), at(32), 999); p.Unlock(at(32.45)); p.Lock(at(32.46));
            check(Walk(p, at(32.46), at(33), 999) == 1 && p.Now == Presence.Is.Asleep, "8:27 看一眼又睡，过了 8:30 也接着算");

            // 状态文件
            Directory.CreateDirectory(dir);
            string f = Path.Combine(dir, "state.json");
            Func<Dictionary<string, object>> read = () => (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(f));
            string keep = AwayState.Dir;
            AwayState.Init(dir);
            AwayState.Clear();
            var s = read();
            check(!s.ContainsKey("presence") && !s.ContainsKey("sleep"), "没打开时，状态文件和原来一样");
            AwayState.Presence = p;
            AwayState.Write(false, LockStyle.Dark, at(32.46));
            s = read();
            check(!(bool)s["hosting"] && (string)s["presence"] == "asleep" && (string)((Dictionary<string, object>)s["sleep"])["id"] == "2026-01-01T23:30:00", "只当屏保：写睡着了，但不说在托管");
            var q = Presence.Restore(f, at(33));
            check(q.Now == Presence.Is.Here && q.Open == at(23.5) && Walk(q, at(33), at(33.5), 999) == 0 && Walk(q, at(33.5), at(33.6), 1) == 1, "程序夜里重开：这一觉留着，人动了才算醒");
            AwayState.Presence = q; AwayState.Clear();
            check(Presence.Restore(f, at(34)).LastTo == at(33), "上一觉的起止时间，重开程序还在");
            File.WriteAllText(f, "{坏");
            check(Presence.Restore(f, at(34)).LastTo == null && Presence.Restore(Path.Combine(dir, "没有"), at(34)).Open == null, "状态文件坏了或没有，从头算");
            AwayState.Presence = null; AwayState.Init(keep);

            var c = Settings.Load(dir);
            bool off = !c.Sleep && c.SleepFrom == From && c.SleepTo == To;
            c.Sleep = true; c.SleepFrom = 1410; c.SleepTo = 540; c.Save();
            c = Settings.Load(dir);
            check(off && c.Sleep && c.SleepFrom == 1410 && c.SleepTo == 540, "默认关，时段能存住");
        }
    }
}
