using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;
using WakeGuard.Core.Storage;

namespace WakeGuard.App;

/// <summary>
/// Every page other than the dashboard (sleep modes, blockers, power, history, general settings), in its own
/// window as in Afterglow. Closing it only hides it, so pages keep their state between visits.
/// </summary>
public partial class SettingsWindow : Window
{
    private const string WidthKey = "settings_window_width";
    private const string HeightKey = "settings_window_height";
    private const string LeftKey = "settings_window_left";
    private const string TopKey = "settings_window_top";
    private const string MaximizedKey = "settings_window_maximized";

    private readonly MainWindowViewModel _viewModel;
    private readonly WakeGuardStore _store;
    private bool _allowClose;

    public SettingsWindow()
    {
        InitializeComponent();
        _viewModel = null!;
        _store = null!;
    }

    public SettingsWindow(MainWindowViewModel viewModel, WakeGuardStore store)
    {
        InitializeComponent();
        MicaBackdrop.Apply(this);

        _viewModel = viewModel;
        _store = store;
        DataContext = viewModel;

        RestoreBounds();

        Opened += (_, _) =>
        {
            WindowCorners.Round(TryGetPlatformHandle()?.Handle ?? 0);
            UpdateMaximizeChrome();
            ReportVisibility();
        };

        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == OffScreenMarginProperty)
            {
                UpdateMaximizeChrome();
            }

            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty)
            {
                ReportVisibility();
            }
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
            }
        };

        Closing += OnClosing;
    }

    /// <summary>Lets the window really close when the app exits.</summary>
    public void AllowClose() => _allowClose = true;

    public void ShowAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        ReportVisibility();
    }

    private void ReportVisibility() =>
        _viewModel?.SetSettingsWindowVisibility(IsVisible && WindowState != WindowState.Minimized);

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e) => ToggleMaximizeRestore();

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object? sender, RoutedEventArgs e) => ToggleMaximizeRestore();

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void ToggleMaximizeRestore() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void UpdateMaximizeChrome()
    {
        var isMax = WindowState == WindowState.Maximized;
        RootChrome.Padding = isMax ? OffScreenMargin : new Thickness(0);
        MaximizeButton.Content = isMax ? "❐" : "□";
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        SaveBounds();
        if (_allowClose || e.CloseReason is not (WindowCloseReason.WindowClosing or WindowCloseReason.Undefined))
        {
            return;
        }

        e.Cancel = true;
        Hide();
        ReportVisibility();
    }

    private void RestoreBounds()
    {
        if (double.TryParse(_store.GetAppSetting(WidthKey), out var w) && w >= MinWidth && w <= 4096)
        {
            Width = w;
        }

        if (double.TryParse(_store.GetAppSetting(HeightKey), out var h) && h >= MinHeight && h <= 2400)
        {
            Height = h;
        }

        if (int.TryParse(_store.GetAppSetting(LeftKey), out var left)
            && int.TryParse(_store.GetAppSetting(TopKey), out var top)
            && Screens.All.Any(s =>
                left >= s.WorkingArea.X - 100 && left < s.WorkingArea.Right - 80
                && top >= s.WorkingArea.Y - 40 && top < s.WorkingArea.Bottom - 80))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(left, top);
        }

        if (string.Equals(_store.GetAppSetting(MaximizedKey), "true", StringComparison.OrdinalIgnoreCase))
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SaveBounds()
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var isMax = WindowState == WindowState.Maximized;
            _store.SetAppSetting(MaximizedKey, isMax ? "true" : "false", now);
            if (!isMax && WindowState == WindowState.Normal)
            {
                _store.SetAppSetting(WidthKey, Math.Round(Width).ToString("F0"), now);
                _store.SetAppSetting(HeightKey, Math.Round(Height).ToString("F0"), now);
                _store.SetAppSetting(LeftKey, Position.X.ToString(), now);
                _store.SetAppSetting(TopKey, Position.Y.ToString(), now);
            }
        }
        catch
        {
            // Non-fatal on close
        }
    }
}
