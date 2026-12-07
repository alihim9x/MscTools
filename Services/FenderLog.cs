using System;
using System.Diagnostics;
using System.IO;

namespace ElementCoordinateExtractor.Services
{
    /// <summary>
    /// Ghi log cho công cụ Fender Downstand ra file:
    /// %LOCALAPPDATA%\MscTools\Logs\FenderDownstand.log
    /// </summary>
    internal static class FenderLog
    {
        private static readonly object Sync = new();

        public static string LogPath { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MscTools", "Logs", "FenderDownstand.log");

        public static void Write(string context, Exception ex)
        {
            Append($"[ERROR] {context}{Environment.NewLine}{ex}");
        }

        public static void Info(string message)
        {
            Append($"[INFO] {message}");
        }

        private static void Append(string text)
        {
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {text}{Environment.NewLine}";
            try
            {
                lock (Sync)
                {
                    string? dir = Path.GetDirectoryName(LogPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.AppendAllText(LogPath, line);
                }
            }
            catch (Exception logEx)
            {
                // Không ghi được file log: đẩy cả nội dung gốc lẫn lỗi ghi log ra Debug output.
                Debug.WriteLine(line);
                Debug.WriteLine($"[FenderLog] Không ghi được log: {logEx}");
            }
        }
    }
}
