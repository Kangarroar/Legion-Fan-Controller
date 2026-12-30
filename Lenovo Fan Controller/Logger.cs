using System;
using System.Diagnostics;
using System.IO;

namespace Lenovo_Fan_Controller
{
    /// <summary>
    /// Minimal file logger so users can attach a log to bug reports (EC init,
    /// curve applies, resume handling, watchdog re-applies, errors).
    /// Writes to Documents\LegionFanController\Logs\log.txt and rotates at 1 MB.
    /// </summary>
    public static class Logger
    {
        private const long MaxSizeBytes = 1024 * 1024;
        private static readonly object Gate = new();

        public static string LogDirectory { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "LegionFanController", "Logs");

        public static string LogPath { get; } = Path.Combine(LogDirectory, "log.txt");

        public static void Info(string message) => Write("INFO ", message);
        public static void Warn(string message) => Write("WARN ", message);
        public static void Error(string message, Exception? ex = null) =>
            Write("ERROR", ex == null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}");

        private static void Write(string level, string message)
        {
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
            Debug.WriteLine(line);

            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(LogDirectory);

                    var info = new FileInfo(LogPath);
                    if (info.Exists && info.Length > MaxSizeBytes)
                    {
                        string previous = Path.Combine(LogDirectory, "log.old.txt");
                        File.Copy(LogPath, previous, overwrite: true);
                        File.Delete(LogPath);
                    }

                    File.AppendAllText(LogPath, line + Environment.NewLine);
                }
            }
            catch
            {
                // Logging must never break fan control.
            }
        }
    }
}
