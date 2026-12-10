using System.IO;
using System.Diagnostics;

namespace iTask.Utilities;

/// <summary>Tiny append-only file logger. Never throws.</summary>
public static class Log
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly object Gate = new();

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex}");

    private static readonly Queue<string> Last = new();

    /// <summary>The last few lines written, for the issue log.</summary>
    public static string[] Recent()
    {
        lock (Gate)
            return Last.ToArray();
    }

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        Debug.WriteLine(line);
        try
        {
            lock (Gate)
            {
                Last.Enqueue(line.Length <= 300 ? line.ReplaceLineEndings(" ") : line[..300].ReplaceLineEndings(" "));
                while (Last.Count > 20)
                    Last.Dequeue();
                Directory.CreateDirectory(AppPaths.LocalDirectory);
                var file = new FileInfo(AppPaths.LogFile);
                if (file.Exists && file.Length > MaxBytes)
                    Rotate(file.FullName);
                File.AppendAllText(AppPaths.LogFile, line + Environment.NewLine);
            }
        }
        catch
        {
            // Logging must never take the shell down.
        }
    }

    /// <summary>
    /// Moves the full log to .old. If that fails (something has one of the files open), start the
    /// log over instead; otherwise every later write would retry, fail and be lost.
    /// </summary>
    private static void Rotate(string path)
    {
        try
        {
            File.Move(path, path + ".old", overwrite: true);
        }
        catch
        {
            using var truncate = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        }
    }
}
