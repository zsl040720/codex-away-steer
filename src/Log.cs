using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace CodexAwaySteer
{
    // 记录只写时间、对话名和结果，不写消息正文。按天分文件，只留最近 7 天。
    static class Log
    {
        static readonly object Gate = new object();
        public static string Dir;
        static DateTime lastCleanup;

        public static void Init(string dataDir)
        {
            lock (Gate)
            {
                Dir = Path.Combine(dataDir, "logs");
                Directory.CreateDirectory(Dir);
                Cleanup(DateTime.Today);
            }
        }

        static void Cleanup(DateTime today)
        {
            lastCleanup = today;
            try
            {
                foreach (var file in Directory.GetFiles(Dir, "????-??-??.log"))
                {
                    DateTime day;
                    if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out day) && day < today.AddDays(-6))
                    {
                        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static string FileFor(DateTime date)
        {
            return Path.Combine(Dir, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
        }

        public static string TodayFile { get { return FileFor(DateTime.Today); } }

        public static void Write(string text)
        {
            if (Dir == null) return;
            lock (Gate)
            {
                try
                {
                    var now = DateTime.Now;
                    if (lastCleanup != now.Date) Cleanup(now.Date);
                    File.AppendAllText(FileFor(now), now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) +
                        "  " + text.Replace('\r', ' ').Replace('\n', ' ') + "\r\n", new UTF8Encoding(false));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
