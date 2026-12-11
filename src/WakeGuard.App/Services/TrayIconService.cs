using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using WakeGuard.Core.Models;

namespace WakeGuard.App.Services;

public enum TrayStatusColor
{
    Green = 0,
    Amber = 1,
    Red = 2,
    Gray = 3
}

/// <summary>
/// Native Avalonia <see cref="TrayIcon"/> + <see cref="NativeMenu"/> manager with 4 dynamic
/// status icons, safe 120-char tooltip clamping, Application registration, and full Keep Awake / Auto-Sleep / Heuristic menu actions.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const string AppIconUri = "avares://WakeGuard.App/Assets/WakeGuard.ico";

    private readonly Application? _application;
    private readonly TrayIcon _trayIcon;
    private readonly Dictionary<TrayStatusColor, WindowIcon> _icons;
    private readonly NativeMenuItem _modeStatusItem;
    private readonly NativeMenuItem _resumeItem;
    private readonly NativeMenuItem _autoSleepToggleItem;
    private readonly NativeMenuItem _heuristicToggleItem;
    private readonly NativeMenuItem _keepAwakeOffItem;
    private bool _disposed;

    public event EventHandler? OpenRequested;
    public event EventHandler<TimeSpan?>? PauseRequested;
    public event EventHandler? ResumeMonitoringRequested;
    public event EventHandler<int?>? KeepAwakeRequested;
    public event EventHandler? AutoSleepToggleRequested;
    public event EventHandler? HeuristicToggleRequested;
    public event EventHandler? TurnOffDisplaysRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService(Application? application = null)
    {
        _application = application ?? Application.Current;
        _icons = LoadStatusIcons();

        var menu = new NativeMenu();

        var openItem = new NativeMenuItem("Open WakeGuard");
        openItem.Click += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(openItem);

        _modeStatusItem = new NativeMenuItem("Mode: Monitor Only") { IsEnabled = false };
        menu.Items.Add(_modeStatusItem);

        menu.Items.Add(new NativeMenuItemSeparator());

        var keepAwakeMenu = new NativeMenu();
        _keepAwakeOffItem = new NativeMenuItem("Off (Monitor Only)");
        _keepAwakeOffItem.Click += (_, _) => KeepAwakeRequested?.Invoke(this, -1);
        keepAwakeMenu.Items.Add(_keepAwakeOffItem);
        keepAwakeMenu.Items.Add(new NativeMenuItemSeparator());
        foreach (var (label, mins) in new (string, int)[]
        {
            ("Indefinite", 0),
            ("30 minutes", 30),
            ("1 hour", 60),
            ("2 hours", 120),
            ("4 hours", 240)
        })
        {
            var presetItem = new NativeMenuItem(label);
            var capturedMins = mins;
            presetItem.Click += (_, _) => KeepAwakeRequested?.Invoke(this, capturedMins);
            keepAwakeMenu.Items.Add(presetItem);
        }
        menu.Items.Add(new NativeMenuItem("Keep Awake") { Menu = keepAwakeMenu });

        _autoSleepToggleItem = new NativeMenuItem("Auto-Sleep Guard") { ToggleType = MenuItemToggleType.CheckBox };
        _autoSleepToggleItem.Click += (_, _) => AutoSleepToggleRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(_autoSleepToggleItem);

        _heuristicToggleItem = new NativeMenuItem("Heuristic Auto-Sleep") { ToggleType = MenuItemToggleType.CheckBox };
        _heuristicToggleItem.Click += (_, _) => HeuristicToggleRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(_heuristicToggleItem);

        var turnOffDisplaysItem = new NativeMenuItem("Turn Off Displays Now");
        turnOffDisplaysItem.Click += (_, _) => TurnOffDisplaysRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(turnOffDisplaysItem);

        menu.Items.Add(new NativeMenuItemSeparator());

        var pauseMenu = new NativeMenu();
        var pause15 = new NativeMenuItem("For 15 minutes");
        pause15.Click += (_, _) => PauseRequested?.Invoke(this, TimeSpan.FromMinutes(15));
        var pause60 = new NativeMenuItem("For 1 hour");
        pause60.Click += (_, _) => PauseRequested?.Invoke(this, TimeSpan.FromHours(1));
        var pauseIndef = new NativeMenuItem("Until resumed");
        pauseIndef.Click += (_, _) => PauseRequested?.Invoke(this, null);
        pauseMenu.Items.Add(pause15);
        pauseMenu.Items.Add(pause60);
        pauseMenu.Items.Add(pauseIndef);
        menu.Items.Add(new NativeMenuItem("Pause monitoring") { Menu = pauseMenu });

        _resumeItem = new NativeMenuItem("Resume monitoring") { IsVisible = false };
        _resumeItem.Click += (_, _) => ResumeMonitoringRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(_resumeItem);

        menu.Items.Add(new NativeMenuItemSeparator());

        var exitItem = new NativeMenuItem("Exit WakeGuard");
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(exitItem);

        _trayIcon = new TrayIcon
        {
            ToolTipText = "WakeGuard — Initializing...",
            Icon = _icons[TrayStatusColor.Green],
            Menu = menu,
            IsVisible = true
        };

        _trayIcon.Clicked += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);

        AttachToApplication(_application, _trayIcon);
    }

    // What the active mode says is happening; preferred over the request monitor's line in the tooltip
    private string? _modeSummary;

    public void UpdateSleepControlState(SleepControlMode mode, string? shortSummary)
    {
        if (_disposed)
        {
            return;
        }
        _modeSummary = string.IsNullOrWhiteSpace(shortSummary) ? null : shortSummary;

        _modeStatusItem.Header = mode switch
        {
            SleepControlMode.Heuristic => "Mode: Heuristic Auto-Sleep",
            SleepControlMode.KeepAwake => "Mode: Keep Awake",
            SleepControlMode.AutoSleep => "Mode: Auto-Sleep Guard",
            _ => "Mode: Monitor Only"
        };
        _autoSleepToggleItem.IsChecked = mode == SleepControlMode.AutoSleep;
        _heuristicToggleItem.IsChecked = mode == SleepControlMode.Heuristic;
        _keepAwakeOffItem.IsEnabled = mode != SleepControlMode.MonitorOnly;

        if (!string.IsNullOrWhiteSpace(shortSummary))
        {
            try { _trayIcon.ToolTipText = ClampTooltip(shortSummary); } catch { }
        }
    }

    public void UpdateStatus(TrayStatusColor color, string statusLine, bool isPaused)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _trayIcon.Icon = _icons[color];
            _trayIcon.ToolTipText = ClampTooltip(isPaused || _modeSummary is null ? statusLine : _modeSummary);
            _resumeItem.IsVisible = isPaused;
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("TrayIconService.UpdateStatus", ex);
        }
    }

    internal static string ClampTooltip(string text)
    {
        var normalized = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        if (normalized.Length <= 120)
        {
            return normalized;
        }

        return normalized[..117] + "...";
    }

    private static Dictionary<TrayStatusColor, WindowIcon> LoadStatusIcons()
    {
        WindowIcon? fallbackIcon = null;
        try
        {
            using var stream = AssetLoader.Open(new Uri(AppIconUri));
            fallbackIcon = new WindowIcon(stream);
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("TrayIconService.LoadFallbackIcon", ex);
        }

        var result = new Dictionary<TrayStatusColor, WindowIcon>(4);
        foreach (var color in Enum.GetValues<TrayStatusColor>())
        {
            try
            {
                result[color] = WakeGuardIconRenderer.CreateTrayWindowIcon(color);
            }
            catch (Exception ex) when (fallbackIcon is not null)
            {
                CrashLogger.LogException($"TrayIconService.CreateTrayWindowIcon({color})", ex);
                result[color] = fallbackIcon;
            }
        }

        return result;
    }

    private static void AttachToApplication(Application? application, TrayIcon trayIcon)
    {
        if (application is null)
        {
            return;
        }

        var existing = TrayIcon.GetIcons(application);
        var icons = existing is not null ? [.. existing] : new TrayIcons();
        if (!icons.Contains(trayIcon))
        {
            icons.Add(trayIcon);
        }

        TrayIcon.SetIcons(application, icons);
    }

    private static void DetachFromApplication(Application? application, TrayIcon trayIcon)
    {
        if (application is null)
        {
            return;
        }

        try
        {
            var existing = TrayIcon.GetIcons(application);
            if (existing is null || !existing.Contains(trayIcon))
            {
                return;
            }

            var remaining = new TrayIcons();
            foreach (var item in existing)
            {
                if (!ReferenceEquals(item, trayIcon))
                {
                    remaining.Add(item);
                }
            }

            TrayIcon.SetIcons(application, remaining.Count > 0 ? remaining : null);
        }
        catch
        {
            // Ignore shutdown races during detach
        }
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
            _trayIcon.IsVisible = false;
            DetachFromApplication(_application, _trayIcon);
            _trayIcon.Dispose();
        }
        catch
        {
        }

        _icons.Clear();
    }
}
