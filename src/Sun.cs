using System;

namespace CodexAwaySteer
{
    // 自动托管用哪种形态：按固定时间、按日出日落、总是暗屏、总是蓝光。
    enum AutoMode { Schedule, Sun, Dark, Glow }

    // 按经纬度和日期算当天的日出日落（NOAA 公式，误差一两分钟），不联网。
    static class Sun
    {
        public struct City
        {
            public readonly string Name; public readonly double Lat, Lon;
            public City(string n, double lat, double lon) { Name = n; Lat = lat; Lon = lon; }
        }

        public static readonly City[] Cities =
        {
            new City("北京", 39.90, 116.40), new City("上海", 31.23, 121.47), new City("广州", 23.13, 113.26),
            new City("深圳", 22.54, 114.06), new City("天津", 39.13, 117.20), new City("重庆", 29.56, 106.55),
            new City("成都", 30.66, 104.07), new City("杭州", 30.27, 120.15), new City("武汉", 30.59, 114.31),
            new City("西安", 34.34, 108.94), new City("南京", 32.06, 118.80), new City("长沙", 28.23, 112.94),
            new City("郑州", 34.75, 113.63), new City("沈阳", 41.80, 123.43), new City("哈尔滨", 45.80, 126.53),
            new City("长春", 43.82, 125.32), new City("济南", 36.65, 117.12), new City("青岛", 36.07, 120.38),
            new City("合肥", 31.82, 117.23), new City("福州", 26.07, 119.30), new City("厦门", 24.48, 118.09),
            new City("南昌", 28.68, 115.86), new City("昆明", 25.04, 102.71), new City("贵阳", 26.65, 106.63),
            new City("南宁", 22.82, 108.37), new City("海口", 20.04, 110.34), new City("太原", 37.87, 112.55),
            new City("石家庄", 38.04, 114.51), new City("呼和浩特", 40.84, 111.75), new City("兰州", 36.06, 103.83),
            new City("西宁", 36.62, 101.78), new City("银川", 38.49, 106.23), new City("乌鲁木齐", 43.83, 87.62),
            new City("拉萨", 29.65, 91.14), new City("香港", 22.32, 114.17), new City("澳门", 22.20, 113.54),
            new City("台北", 25.03, 121.57),
        };

        // 和上面一一对应，找城市时用
        public static readonly string[] Pinyin =
        {
            "bei jing", "shang hai", "guang zhou", "shen zhen", "tian jin", "chong qing", "cheng du", "hang zhou", "wu han",
            "xi an", "nan jing", "chang sha", "zheng zhou", "shen yang", "ha er bin", "chang chun", "ji nan", "qing dao",
            "he fei", "fu zhou", "xia men", "nan chang", "kun ming", "gui yang", "nan ning", "hai kou", "tai yuan",
            "shi jia zhuang", "hu he hao te", "lan zhou", "xi ning", "yin chuan", "wu lu mu qi", "la sa", "xiang gang", "ao men", "tai bei",
        };

        public static int IndexOf(string name)
        {
            for (int i = 0; i < Cities.Length; i++) if (Cities[i].Name == name) return i;
            return 0;
        }

        // 按城市日期算日出、日落，结果是电脑本地时间。极昼极夜返回 false。
        public static bool Times(DateTime day, double lat, double lon, out DateTime rise, out DateTime set)
        {
            day = day.Date;
            double g = 2 * Math.PI / (DateTime.IsLeapYear(day.Year) ? 366 : 365) * (day.DayOfYear - 1);
            double eq = 229.18 * (0.000075 + 0.001868 * Math.Cos(g) - 0.032077 * Math.Sin(g)
                        - 0.014615 * Math.Cos(2 * g) - 0.040849 * Math.Sin(2 * g));
            double decl = 0.006918 - 0.399912 * Math.Cos(g) + 0.070257 * Math.Sin(g) - 0.006758 * Math.Cos(2 * g)
                        + 0.000907 * Math.Sin(2 * g) - 0.002697 * Math.Cos(3 * g) + 0.00148 * Math.Sin(3 * g);
            double la = lat * Math.PI / 180;
            double c = Math.Cos(90.833 * Math.PI / 180) / (Math.Cos(la) * Math.Cos(decl)) - Math.Tan(la) * Math.Tan(decl);
            rise = set = day;
            if (c < -1 || c > 1) return false;
            double ha = Math.Acos(c) * 180 / Math.PI;
            // 逐个时刻转为本地时间，不能拿中午的时差代替整天。
            var utc = DateTime.SpecifyKind(day, DateTimeKind.Utc);
            rise = utc.AddMinutes(720 - 4 * (lon + ha) - eq).ToLocalTime();
            set = utc.AddMinutes(720 - 4 * (lon - ha) - eq).ToLocalTime();
            return true;
        }
    }

    // 现在该用哪种托管，以及菜单上那行说明。
    static class AutoStyle
    {
        // 睡觉的时段（用「识别睡眠」的时间）：屏幕要全黑
        public static bool Night(Settings s, DateTime t) { return s.Sleep && InRange(t, s.SleepFrom, s.SleepTo); }

        public static LockStyle Now(Settings s, DateTime t)
        {
            // 天亮了人还在睡，先不换成蓝光；用户指定始终蓝光的照旧
            if (s.Mode != AutoMode.Glow && Night(s, t)) return LockStyle.Dark;
            switch (s.Mode)
            {
                case AutoMode.Dark: return LockStyle.Dark;
                case AutoMode.Glow: return LockStyle.Glow;
                case AutoMode.Sun:
                    {
                        DateTime start, end;
                        if (SunWindow(s, t, out start, out end))
                            return t >= start && t < end ? LockStyle.Dark : LockStyle.Glow;
                        break; // 算不出来（极昼极夜）就按固定时间
                    }
            }
            return InRange(t, s.DarkFrom, s.DarkTo) ? LockStyle.Dark : LockStyle.Glow;
        }

        // 心跳只跟随自动进入的动态模式，手动选择的形态一直保留到解锁。
        public static LockStyle AtHeartbeat(Settings s, DateTime t, bool automatic, LockStyle current)
        {
            if (!automatic || (s.Mode != AutoMode.Schedule && s.Mode != AutoMode.Sun)) return current;
            return Now(s, t);
        }

        // 固定时间段：[from, to)，单位是一天里的分钟数，可以跨过半夜。from == to 当作全天蓝光。
        public static bool InRange(DateTime t, int from, int to)
        {
            int m = t.Hour * 60 + t.Minute;
            if (from == to) return false;
            return from < to ? m >= from && m < to : m >= from || m < to;
        }

        // 取下一次日出和它之前的那次日落。延迟从实际日落算起，跨午夜也保留日期。
        static bool SunWindow(Settings s, DateTime t, out DateTime start, out DateTime end)
        {
            var city = Sun.Cities[Sun.IndexOf(s.City)];
            // 内置城市都在东八区。电脑在其他时区时，取城市的日历日期再折回本地显示。
            var day = t.ToUniversalTime().AddHours(8).Date;
            DateTime rise, set, unused;
            start = end = t;
            if (!Sun.Times(day, city.Lat, city.Lon, out rise, out set)) return false;
            if (t < rise)
            {
                if (!Sun.Times(day.AddDays(-1), city.Lat, city.Lon, out unused, out set)) return false;
            }
            else if (!Sun.Times(day.AddDays(1), city.Lat, city.Lon, out rise, out unused)) return false;
            start = set.AddMinutes(s.SunDelay);
            end = rise;
            return true;
        }

        public static string Describe(Settings s, DateTime t)
        {
            if ((s.Mode == AutoMode.Sun || s.Mode == AutoMode.Schedule) && Night(s, t))
                return "睡眠时段使用暗屏，" + Hm(s.SleepTo) + " 后恢复自动切换";
            switch (s.Mode)
            {
                case AutoMode.Dark: return "始终使用暗屏";
                case AutoMode.Glow: return "始终使用蓝光";
                case AutoMode.Sun:
                    {
                        DateTime start, end;
                        if (!SunWindow(s, t, out start, out end))
                            return "无法计算日出日落，改为" + ScheduleText(s);
                        if (t >= start && end.Date == t.Date)
                            return "现在使用暗屏，" + end.ToString("HH:mm") + " 日出后使用蓝光";
                        string from = start.Date > t.Date ? "明晚 " : start.Date < t.Date ? "昨晚 " : "今晚 ";
                        string to = end.Date == start.Date ? " 至 " : " 至次日 ";
                        return from + start.ToString("HH:mm") + to + end.ToString("HH:mm") + " 使用暗屏，其余时间使用蓝光";
                    }
            }
            return ScheduleText(s);
        }

        static string ScheduleText(Settings s)
        {
            if (s.DarkFrom == s.DarkTo) return "开始和结束时间相同，全天使用蓝光";
            return (s.DarkFrom < s.DarkTo ? "每天 " : "每晚 ") + Hm(s.DarkFrom) + (s.DarkFrom < s.DarkTo ? " 至 " : " 至次日 ") + Hm(s.DarkTo) + " 使用暗屏，其余时间使用蓝光";
        }

        public static string Hm(int minutes) { minutes = ((minutes % 1440) + 1440) % 1440; return (minutes / 60).ToString("00") + ":" + (minutes % 60).ToString("00"); }

        public static string DelayText(int m) { return m == 0 ? "日落时" : "日落后 " + (m < 60 ? m + " 分钟" : (m / 60.0).ToString("0.#") + " 小时"); }
    }
}
