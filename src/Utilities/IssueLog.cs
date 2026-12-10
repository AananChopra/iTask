using System.IO;
using iTask.WindowsIntegration;

namespace iTask.Utilities;

/// <summary>
/// A short, readable diary of the times iTask had to do something about a problem (restarts, a
/// Windows feature that didn't respond, crashes), plus anything the user flags from the menu.
/// The main log has everything; this is the part worth reading after a few days of use.
/// %LOCALAPPDATA%\iTask\issues.log. Never throws.
/// </summary>
public static class IssueLog
{
    private const long MaxBytes = 512 * 1024;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (DateTime last, int skipped)> Throttle = new();

    public static string FilePath => Path.Combine(AppPaths.LocalDirectory, "issues.log");

    /// <summary>When the machine last woke, so entries can say how soon after waking they happened.</summary>
    public static DateTime? LastWake { get; set; }

    private static readonly DateTime StartedAt = DateTime.Now;

    /// <summary>iTask's vital signs, added to every entry (set once the app is up).</summary>
    public static Func<string>? Context { get; set; }

    /// <summary>With <paramref name="withLog"/>, the entry carries the last lines of the main log along.</summary>
    public static void Add(string kind, string message, bool withLog = false)
    {
        try
        {
            string woke = LastWake is { } w && DateTime.Now - w < TimeSpan.FromMinutes(15)
                ? $", {Describe(DateTime.Now - w)} after waking"
                : "";
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {kind,-16} {message}  [running {Describe(DateTime.Now - StartedAt)}{woke}]";
            line += DescribeContext();
            if (withLog)
                line += RecentLog();
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.LocalDirectory);
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > MaxBytes)
                    File.Move(FilePath, FilePath + ".old", overwrite: true);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not write the issue log: {ex.Message}");
        }
    }

    /// <summary>
    /// Like <see cref="Add"/>, but at most once per <paramref name="every"/> for the same
    /// <paramref name="kind"/>; the next entry says how many were left out.
    /// </summary>
    public static void AddThrottled(string kind, string message, TimeSpan every)
    {
        int skipped;
        lock (Gate)
        {
            Throttle.TryGetValue(kind, out var state);
            if (state.last != default && DateTime.UtcNow - state.last < every)
            {
                Throttle[kind] = (state.last, state.skipped + 1);
                return;
            }
            skipped = state.skipped;
            Throttle[kind] = (DateTime.UtcNow, 0);
        }
        Add(kind, skipped > 0 ? $"{message} (+{skipped} more since the last entry)" : message);
    }

    /// <summary>The user noticed something wrong: record what was going on right now.</summary>
    public static void UserReport() =>
        Add("YOU FLAGGED THIS", $"In front: {WindowUtils.DescribeForeground()}\n    our windows: {HealthMonitor.DescribeOwnWindows()}", withLog: true);

    private static string DescribeContext()
    {
        try { return Context?.Invoke() is { Length: > 0 } text ? $"{Environment.NewLine}    {text}" : ""; }
        catch { return ""; }
    }

    private static string RecentLog()
    {
        try
        {
            return $"{Environment.NewLine}    just before, from the main log:" +
                string.Concat(Log.Recent().Select(l => $"{Environment.NewLine}      {l}"));
        }
        catch { return ""; }
    }

    public static string DescribeSpan(TimeSpan t) => Describe(t);

    private static string Describe(TimeSpan t) =>
        t.TotalSeconds < 90 ? $"{(int)t.TotalSeconds}s"
        : t.TotalMinutes < 90 ? $"{(int)t.TotalMinutes}m"
        : $"{(int)t.TotalHours}h{t.Minutes:00}m";
}
