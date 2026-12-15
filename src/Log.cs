using System;
using System.Collections.Generic;
using System.IO;

namespace TaskbarMeter
{
    /// <summary>
    /// 常驻程序最怕"静默失败"：关键链路都留一行日志，排障时直接看文件。
    /// 同时避免反过来把日志写成性能问题：错误限流、文件限大小。
    /// </summary>
    internal static class Log
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, int> ErrorCounts = new Dictionary<string, int>();
        private static int _writesSinceSizeCheck;

        public static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TaskbarMeter", "log.txt");

        public static bool Enabled = true;

        private const long MaxBytes = 2 * 1024 * 1024;

        public static void Truncate()
        {
            if (!Enabled) return;
            try
            {
                string dir = Path.GetDirectoryName(FilePath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(FilePath, "TaskbarMeter " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine);
            }
            catch { }
        }

        public static void Write(string message)
        {
            if (!Enabled) return;
            try
            {
                lock (Gate)
                {
                    // 每 200 行才查一次大小，避免每条日志一次 syscall
                    if (++_writesSinceSizeCheck >= 200)
                    {
                        _writesSinceSizeCheck = 0;
                        FileInfo fi = new FileInfo(FilePath);
                        if (fi.Exists && fi.Length > MaxBytes)
                            File.WriteAllText(FilePath, "---- log truncated " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ----" + Environment.NewLine);
                    }
                    File.AppendAllText(FilePath, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + Environment.NewLine);
                }
            }
            catch { }
        }

        /// <summary>
        /// 同一处错误前 3 次全记，之后每 100 次记一条：
        /// 万一 OnPaint 之类每秒失败一次，日志不会滚成几十兆。
        /// </summary>
        public static void Error(string where, Exception ex)
        {
            int n;
            ErrorCounts.TryGetValue(where, out n);
            n++;
            ErrorCounts[where] = n;
            if (n > 3 && n % 100 != 0) return;

            Write("ERROR " + where + " (#" + n + "): " + ex.GetType().Name + ": " + ex.Message);
        }
    }
}
