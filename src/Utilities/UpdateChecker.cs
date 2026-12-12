using System.Net.Http;
using System.Text.Json;
using System.Windows;

namespace iTask.Utilities;

/// <summary>
/// Once a day, asks GitHub for iTask's latest release. When it's newer than this copy, the top-left
/// menu offers it (and the menu button gets a dot); clicking opens the release page. Nothing is
/// downloaded or installed. The request carries only what any web request does, plus "iTask/version"
/// as its user agent. Off with "Check for updates" in iTask Settings.
/// </summary>
public static class UpdateChecker
{
    private const string LatestUrl = "https://api.github.com/repos/AananChopra/iTask/releases/latest";
    private const string ReleasesPrefix = "https://github.com/AananChopra/iTask/releases/";
    private static readonly TimeSpan Every = TimeSpan.FromHours(24);
    // Created on first use: static fields initialise top to bottom, and the client needs Current (below).
    private static readonly Lazy<HttpClient> Http = new(CreateClient);
    private static Timer? _timer;
    private static Func<bool> _enabled = () => true;
    private static DateTime _lastChecked = DateTime.MinValue;
    private static int _checking;

    // ITASK_PRETEND_VERSION=0.1.0 makes this copy act old, to try the "update available" path.
    public static Version Current { get; } =
        Version.TryParse(Environment.GetEnvironmentVariable("ITASK_PRETEND_VERSION"), out var pretend) ? pretend
        : typeof(UpdateChecker).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 0, 0);

    /// <summary>The newer release, if there is one: its version and its page.</summary>
    public static (Version Version, string Url)? Available { get; private set; }

    /// <summary>Raised on the UI thread when <see cref="Available"/> changes.</summary>
    public static event EventHandler? Changed;

    public static void Start(Func<bool> enabled)
    {
        _enabled = enabled;
        // First look a minute after starting (not during startup), then hourly see if a day has passed:
        // a timer simply pauses while the PC sleeps.
        _timer = new Timer(_ => { if (DateTime.UtcNow - _lastChecked >= Every) _ = CheckAsync(); }, null,
            TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
    }

    /// <summary>Check right away (e.g. the setting was just switched on).</summary>
    public static void CheckSoon() => _ = CheckAsync();

    public static void Stop() => _timer?.Dispose();

    private static async Task CheckAsync()
    {
        if (!_enabled() || Interlocked.Exchange(ref _checking, 1) == 1)
            return;
        try
        {
            using var response = await Http.Value.GetAsync(LatestUrl);
            _lastChecked = DateTime.UtcNow; // answered at all: don't ask again for a day
            if (!response.IsSuccessStatusCode)
            {
                Log.Info($"Update check: GitHub answered {(int)response.StatusCode}.");
                return;
            }
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = json.RootElement;
            string tag = root.GetProperty("tag_name").GetString() ?? "";
            string url = root.GetProperty("html_url").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest) || !url.StartsWith(ReleasesPrefix, StringComparison.Ordinal))
            {
                Log.Info($"Update check: couldn't read the latest release ('{tag}').");
                return;
            }
            latest = new Version(latest.Major, latest.Minor, Math.Max(0, latest.Build));
            bool newer = latest > Current;
            Log.Info($"Update check: latest is {latest}, this is {Current}{(newer ? " (update available)" : "")}.");
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                var before = Available;
                Available = newer ? (latest, url) : null;
                if (before != Available)
                    Changed?.Invoke(null, EventArgs.Empty);
            });
        }
        catch (Exception ex)
        {
            Log.Info($"Update check failed (offline?): {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _checking, 0);
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"iTask/{Current}"); // GitHub requires one
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }
}
