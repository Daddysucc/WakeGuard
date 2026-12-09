using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Services;

public enum UpdateCheckStatus
{
    Idle,
    Checking,
    UpToDate,
    UpdateAvailable,
    Failed
}

public enum UpdateInstallState
{
    None,
    Downloading,
    Installing,
    Failed
}

/// <summary>
/// Periodically checks GitHub Releases for newer versions of WakeGuard and handles
/// verified downloads + in-place executable updates when requested by the user.
/// </summary>
public sealed partial class UpdateService : ObservableObject, IDisposable
{
    internal const string UpdateCheckEnabledKey = "update_check_enabled";
    internal const string UpdateCheckFrequencyKey = "update_check_frequency";
    internal const string UpdateLastCheckedUtcKey = "update_last_checked_utc";
    internal const string UpdateAvailableVersionKey = "update_available_version";

    private readonly WakeGuardStore _store;
    private readonly Action _requestShutdown;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    private CancellationTokenSource? _loopCts;
    private int _isChecking;
    private bool _hasCheckedSinceStart;
    private bool _disposed;
    private Release? _availableRelease;
    private string? _cachedChangelogMarkdown;
    private Version? _cachedChangelogVersion;

    public UpdateService(
        WakeGuardStore store,
        Action requestShutdown,
        HttpClient? httpClient = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _requestShutdown = requestShutdown ?? throw new ArgumentNullException(nameof(requestShutdown));
        _httpClient = httpClient ?? AppHttp.Client;
        _ownsHttpClient = false;

        _isAutoCheckEnabled = LoadAutoCheckEnabled(_store);
        _checkFrequency = LoadCheckFrequency(_store);
        _lastCheckedUtc = LoadLastCheckedUtc(_store);
    }

    public static bool IsSupported => !Program.IsDevelopmentBuild;

    [ObservableProperty] private UpdateCheckStatus _status = UpdateCheckStatus.Idle;
    [ObservableProperty] private Version? _availableVersion;
    [ObservableProperty] private UpdateInstallState _installState = UpdateInstallState.None;
    [ObservableProperty] private double _downloadProgress;
    [ObservableProperty] private string? _releaseNotesText;
    [ObservableProperty] private string? _lastErrorMessage;
    [ObservableProperty] private bool _isAutoCheckEnabled;
    [ObservableProperty] private UpdateCheckFrequency _checkFrequency;
    [ObservableProperty] private DateTimeOffset? _lastCheckedUtc;

    partial void OnIsAutoCheckEnabledChanged(bool value)
    {
        _store.SetAppSetting(UpdateCheckEnabledKey, value ? "true" : "false", DateTimeOffset.UtcNow);
        if (value)
        {
            if (_loopCts is not null)
            {
                _ = CheckIfDueAsync(isForced: true);
            }
        }
        else if (InstallState is not (UpdateInstallState.Downloading or UpdateInstallState.Installing))
        {
            _availableRelease = null;
            AvailableVersion = null;
            ReleaseNotesText = null;
            LastErrorMessage = null;
            Status = UpdateCheckStatus.Idle;
        }
    }

    partial void OnCheckFrequencyChanged(UpdateCheckFrequency value)
    {
        _store.SetAppSetting(UpdateCheckFrequencyKey, value.ToString(), DateTimeOffset.UtcNow);
        if (_loopCts is not null && IsAutoCheckEnabled)
        {
            _ = CheckIfDueAsync(isForced: false);
        }
    }

    public void Start()
    {
        if (_disposed || !IsSupported || _loopCts is not null)
        {
            return;
        }

        _loopCts = new CancellationTokenSource();
        var token = _loopCts.Token;
        _ = Task.Run(() => RunCheckLoopAsync(token), token);
    }

    private async Task RunCheckLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Give Windows startup / network stack a few seconds before the first automatic check
            await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            await CheckIfDueAsync(isForced: false).ConfigureAwait(false);

            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await CheckIfDueAsync(isForced: false).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("UpdateService.RunCheckLoop", ex);
        }
    }

    private async Task CheckIfDueAsync(bool isForced)
    {
        if (!IsSupported || !IsAutoCheckEnabled)
        {
            return;
        }

        var knownPending = !_hasCheckedSinceStart
                           && UpdateCheck.IsKnownUpdatePending(
                               _store.GetAppSetting(UpdateAvailableVersionKey),
                               Program.Version);

        var isDue = isForced
                    || knownPending
                    || UpdateCheck.IsDue(LastCheckedUtc, CheckFrequency, DateTimeOffset.UtcNow);

        if (isDue)
        {
            await CheckInternalAsync(isManual: false).ConfigureAwait(false);
        }
    }

    public async Task CheckNowAsync()
    {
        if (!IsSupported)
        {
            return;
        }

        await CheckInternalAsync(isManual: true).ConfigureAwait(false);
    }

    private async Task CheckInternalAsync(bool isManual)
    {
        if (Interlocked.CompareExchange(ref _isChecking, 1, 0) != 0)
        {
            return;
        }

        await DispatchUiAsync(() =>
        {
            LastErrorMessage = null;
            Status = UpdateCheckStatus.Checking;
        }).ConfigureAwait(false);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var release = await UpdateCheck.CheckAsync(
                _httpClient,
                Program.LatestReleaseApiUrl,
                Program.Version,
                cts.Token).ConfigureAwait(false);

            var checkedAt = DateTimeOffset.UtcNow;
            string? notesText = null;
            if (release is not null)
            {
                notesText = await ResolveReleaseNotesAsync(release).ConfigureAwait(false);
            }

            await DispatchUiAsync(() =>
            {
                _hasCheckedSinceStart = true;
                LastCheckedUtc = checkedAt;
                _store.SetAppSetting(UpdateLastCheckedUtcKey, checkedAt.ToString("O", CultureInfo.InvariantCulture), checkedAt);
                _store.SetAppSetting(UpdateAvailableVersionKey, release?.Version.ToString(3) ?? string.Empty, checkedAt);

                if (!isManual && !IsAutoCheckEnabled)
                {
                    return;
                }

                if (release?.Version != AvailableVersion && InstallState == UpdateInstallState.Failed)
                {
                    InstallState = UpdateInstallState.None;
                }

                _availableRelease = release;
                AvailableVersion = release?.Version;
                ReleaseNotesText = notesText;
                Status = release is not null ? UpdateCheckStatus.UpdateAvailable : UpdateCheckStatus.UpToDate;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("UpdateService.CheckInternalAsync", ex);
            await DispatchUiAsync(() =>
            {
                LastErrorMessage = ex.Message;
                Status = UpdateCheckStatus.Failed;
            }).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _isChecking, 0);
        }
    }

    private async Task<string?> ResolveReleaseNotesAsync(Release release)
    {
        try
        {
            if (_cachedChangelogVersion != release.Version)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                _cachedChangelogMarkdown = await _httpClient.GetStringAsync(
                    Program.GetChangelogUrl(release.Version),
                    cts.Token).ConfigureAwait(false);
                _cachedChangelogVersion = release.Version;
            }

            if (!string.IsNullOrWhiteSpace(_cachedChangelogMarkdown)
                && ReleaseNotes.GetChangesBetween(
                    _cachedChangelogMarkdown,
                    Program.Version,
                    release.Version,
                    "New in v{0}") is { Length: > 0 } changes)
            {
                return changes;
            }
        }
        catch
        {
            // Fall back cleanly to release body notes when Changelog.md is unavailable
        }

        if (!string.IsNullOrWhiteSpace(release.Notes))
        {
            var plain = ReleaseNotes.ToPlainText(release.Notes);
            return string.IsNullOrWhiteSpace(plain) ? null : plain;
        }

        return null;
    }

    public async Task UpdateAsync()
    {
        if (InstallState is UpdateInstallState.Downloading or UpdateInstallState.Installing)
        {
            return;
        }

        if (InstallState == UpdateInstallState.Failed)
        {
            OpenReleasePage();
            return;
        }

        if (_availableRelease is not { } release)
        {
            return;
        }

        var arch = RuntimeInformation.ProcessArchitecture;
        var isInstalled = Program.IsInstalled;

        // Installed copies update through the installer (so Windows' Installed Apps entry stays current);
        // portable copies, or releases without an installer, replace the executable in place.
        ReleaseAsset? asset = null;
        var useInstaller = false;
        if (isInstalled
            && UpdatePackage.TryGetAssetName(Program.AssetPrefix, isInstaller: true, arch) is { } installerName
            && UpdatePackage.TryFindAsset(release, installerName) is { } installerAsset
            && UpdatePackage.CanDownload(installerAsset))
        {
            asset = installerAsset;
            useInstaller = true;
        }

        var assetName = UpdatePackage.TryGetAssetName(Program.AssetPrefix, isInstaller: false, arch);
        if (asset is null && assetName is not null
            && UpdatePackage.TryFindAsset(release, assetName) is { } portableAsset
            && UpdatePackage.CanDownload(portableAsset))
        {
            asset = portableAsset;
        }

        if (asset is null)
        {
            LastErrorMessage = $"Release v{release.Version.ToString(3)} has no verifiable '{assetName ?? "binary"}' asset.";
            InstallState = UpdateInstallState.Failed;
            return;
        }

        LastErrorMessage = null;
        InstallState = UpdateInstallState.Downloading;
        DownloadProgress = 0;

        try
        {
            var executablePath = Program.ExecutableFilePath;
            var downloadPath = useInstaller
                ? Path.Combine(UpdateHandoff.InstallerDirPath, asset.Name)
                : UpdateHandoff.GetNewExecutablePath(executablePath);

            using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15)))
            {
                var progress = new Progress<double>(p => _ = DispatchUiAsync(() => DownloadProgress = p));
                await UpdatePackage.DownloadAsync(_httpClient, asset, downloadPath, progress, cts.Token)
                    .ConfigureAwait(false);
            }

            await DispatchUiAsync(() => InstallState = UpdateInstallState.Installing).ConfigureAwait(false);

            if (useInstaller)
            {
                UpdateHandoff.StartInstaller(
                    downloadPath,
                    Environment.ProcessId,
                    Program.ReleaseInstance,
                    Program.TryReacquireInstance);
            }
            else
            {
                UpdateHandoff.ReplaceExecutable(
                    executablePath,
                    downloadPath,
                    Environment.ProcessId,
                    Program.ReleaseInstance,
                    Program.TryReacquireInstance);
            }

            await DispatchUiAsync(_requestShutdown).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("UpdateService.UpdateAsync", ex);
            await DispatchUiAsync(() =>
            {
                LastErrorMessage = ex.Message;
                InstallState = UpdateInstallState.Failed;
            }).ConfigureAwait(false);
        }
    }

    public void OpenReleasePage()
    {
        try
        {
            Process.Start(new ProcessStartInfo($"{Program.ProjectReleasesUrl}/latest")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("UpdateService.OpenReleasePage", ex);
        }
    }

    private static bool LoadAutoCheckEnabled(WakeGuardStore store)
    {
        var raw = store.GetAppSetting(UpdateCheckEnabledKey);
        return string.IsNullOrWhiteSpace(raw) || !string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase);
    }

    private static UpdateCheckFrequency LoadCheckFrequency(WakeGuardStore store)
    {
        var raw = store.GetAppSetting(UpdateCheckFrequencyKey);
        return Enum.TryParse<UpdateCheckFrequency>(raw, ignoreCase: true, out var parsed)
            ? parsed
            : UpdateCheckFrequency.Weekly;
    }

    private static DateTimeOffset? LoadLastCheckedUtc(WakeGuardStore store)
    {
        var raw = store.GetAppSetting(UpdateLastCheckedUtcKey);
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }

    private static Task DispatchUiAsync(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _loopCts?.Cancel();
        }
        catch
        {
        }

        _loopCts?.Dispose();
        _loopCts = null;

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
