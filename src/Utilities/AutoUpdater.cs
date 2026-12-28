using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Threading;
using iTask.Configuration;
using iTask.WindowsIntegration;
using static iTask.WindowsIntegration.NativeMethods;

namespace iTask.Utilities;

/// <summary>Stages a verified installer and hands off to Setup after five minutes without input.</summary>
internal sealed class AutoUpdater : IDisposable
{
    private const uint IdleMilliseconds = 5 * 60 * 1000;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private static readonly Assembly AppAssembly = typeof(AutoUpdater).Assembly;
    private static readonly Version InstalledVersion = AppAssembly.GetName().Version ?? new Version(0, 0, 0, 0);
    private static readonly string? Signer = AppAssembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "UpdateSignerSha256")?.Value;
    private static readonly string InstallDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "iTask");
    private static readonly string CacheDirectory = Path.Combine(AppPaths.LocalDirectory, "updates");

    public static bool IsSupported => Signer is { Length: 64 } && Signer.All(Uri.IsHexDigit) &&
        string.Equals(Environment.ProcessPath, Path.Combine(InstallDirectory, "iTask.exe"), StringComparison.OrdinalIgnoreCase);

    private readonly ShellSettings _settings;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private CancellationTokenSource? _download;
    private (UpdatePackage Package, string Path, FileStream Lock)? _staged;
    private UpdatePackage? _lastFailure;
    private DateTime _retryAfter;
    private bool _launched;
    private bool _disposed;

    public AutoUpdater(ShellSettings settings)
    {
        _settings = settings;
        if (!IsSupported)
            return;
        _timer.Tick += async (_, _) => await CheckAsync();
        _timer.Start();
        ClearOldDownloads();
    }

    private bool Enabled => IsSupported && !_disposed && !_launched && _settings.CheckForUpdates && _settings.InstallUpdatesAutomatically;

    public void RefreshSettings()
    {
        if (!Enabled)
        {
            _download?.Cancel();
            ClearStaged();
        }
        else
            _ = CheckAsync();
    }

    private async Task CheckAsync()
    {
        if (!Enabled)
            return;
        var package = UpdateChecker.Package;
        if (_staged is { } staged && staged.Package != package)
            ClearStaged();
        if (package is null || package.Version <= new Version(InstalledVersion.Major, InstalledVersion.Minor, InstalledVersion.Build) ||
            _download is not null || (_lastFailure == package && DateTime.UtcNow < _retryAfter))
            return;

        try
        {
            if (TriedRecently(package))
                return;
            if (_staged is null)
            {
                using var download = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                _download = download;
                try
                {
                    _staged = await Task.Run(() => DownloadAsync(package, download.Token), download.Token);
                }
                finally { _download = null; }
            }
            if (!Enabled || package != UpdateChecker.Package)
            {
                ClearStaged();
                return;
            }
            if (IsIdle() && _staged is { } ready)
                Launch(ready.Path, package);
        }
        catch (OperationCanceledException) when (!Enabled) { }
        catch (Exception ex)
        {
            _lastFailure = package;
            _retryAfter = DateTime.UtcNow.AddHours(1);
            ClearStaged();
            Log.Warn($"Automatic update {package.Version} deferred: {ex.Message}");
        }
    }

    private static async Task<(UpdatePackage, string, FileStream)> DownloadAsync(UpdatePackage package, CancellationToken token)
    {
        Directory.CreateDirectory(CacheDirectory);
        string path = Path.Combine(CacheDirectory, $"iTask-update-{Guid.NewGuid():N}.exe");
        FileStream? guard = null;
        try
        {
            using var response = await Http.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps ||
                response.Content.Headers.ContentLength is { } length && length != package.Size)
                throw new InvalidDataException("Unexpected installer response.");

            using var input = await response.Content.ReadAsStreamAsync(token);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = new byte[65536];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, token)) != 0)
                {
                    total += read;
                    if (total > package.Size)
                        throw new InvalidDataException("Installer exceeded the declared size.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                }
                if (total != package.Size || Convert.ToHexString(hash.GetHashAndReset()) != package.Sha256)
                    throw new InvalidDataException("Installer checksum did not match the release.");
            }

            // Keep the verified installer open for reading until Setup has started, blocking
            // replacement between signature verification and launch.
            guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            guard.Position = 0;
            if (Convert.ToHexString(await SHA256.HashDataAsync(guard, token)) != package.Sha256 ||
                !InstallerTrust.Verify(path, Signer!))
                throw new InvalidDataException("Installer signature did not match the trusted iTask publisher.");
            var info = FileVersionInfo.GetVersionInfo(path);
            if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != package.Version ||
                info.ProductName?.TrimEnd() != "iTask")
                throw new InvalidDataException("Installer version or product did not match the release.");

            return (package, path, guard);
        }
        catch
        {
            guard?.Dispose();
            TryDelete(path);
            throw;
        }
    }

    private void Launch(string path, UpdatePackage package)
    {
        if (!Enabled || !IsIdle())
            return;

        // Record the attempt before execution so a failed Setup and relaunch cannot loop.
        File.WriteAllText(AttemptFile(package), DateTime.UtcNow.ToString("O"));
        var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = CacheDirectory };
        foreach (string arg in new[] { "/SP-", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/ITASKUPDATE",
                     $"/DIR={InstallDirectory}", $"/LOG={Path.Combine(CacheDirectory, "setup.log")}" })
            start.ArgumentList.Add(arg);

        Log.Info($"Installing iTask {package.Version} while idle.");
        using var setup = Process.Start(start) ?? throw new InvalidOperationException("Could not start iTask Setup.");
        _launched = true;
        _timer.Stop();
        ClearStaged();
    }

    internal static bool IsIdle()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info) || unchecked((uint)Environment.TickCount - info.Tick) < IdleMilliseconds)
            return false;

        IntPtr foreground = GetForegroundWindow();
        return foreground == IntPtr.Zero || !WindowUtils.IsFullscreenOn(MonitorFromWindow(foreground, MONITOR_DEFAULTTONEAREST));
    }

    internal static void ConfirmStartup()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(@"Local\iTask.UpdateReady", out var ready))
            {
                using (ready)
                    ready.Set();
            }
        }
        catch (Exception ex) { Log.Warn($"Could not confirm update startup: {ex.Message}"); }
    }

    private static string AttemptFile(UpdatePackage package) => Path.Combine(CacheDirectory, $"attempt-{package.Version}.txt");

    private static bool TriedRecently(UpdatePackage package) =>
        File.Exists(AttemptFile(package)) && DateTime.UtcNow - File.GetLastWriteTimeUtc(AttemptFile(package)) < TimeSpan.FromDays(1);

    private static void ClearOldDownloads()
    {
        try
        {
            if (Directory.Exists(CacheDirectory))
                foreach (var path in Directory.EnumerateFiles(CacheDirectory, "iTask-update-*.exe"))
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(2))
                        TryDelete(path);
        }
        catch (Exception ex) { Log.Warn($"Could not clear old update downloads: {ex.Message}"); }
    }

    private void ClearStaged()
    {
        if (_staged is not { } staged)
            return;
        _staged = null;
        staged.Lock.Dispose();
        if (!_launched)
            TryDelete(staged.Path);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { Log.Warn($"Could not remove update download: {ex.Message}"); }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _download?.Cancel();
        ClearStaged();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Tick;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);
}
