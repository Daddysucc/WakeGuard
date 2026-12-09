using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;
using WakeGuard.Core.Storage;

namespace WakeGuard.App;

public partial class MainWindow : Window
{
    private const string WindowWidthKey = "window_width";
    private const string WindowHeightKey = "window_height";
    private const string WindowLeftKey = "window_left";
    private const string WindowTopKey = "window_top";
    private const string WindowMaximizedKey = "window_maximized";

    private readonly MainWindowViewModel _viewModel;
    private readonly WakeGuardStore _store;
    private readonly DialogService _dialogService;
    private bool _allowExplicitExit;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = null!;
        _store = null!;
        _dialogService = null!;
    }

    public MainWindow(MainWindowViewModel viewModel, WakeGuardStore store, DialogService dialogService)
    {
        InitializeComponent();
        MicaBackdrop.Apply(this);

        _viewModel = viewModel;
        _store = store;
        _dialogService = dialogService;
        DataContext = _viewModel;

        RestoreWindowBounds();

        Opened += (_, _) =>
        {
            WindowCorners.Round(TryGetPlatformHandle()?.Handle ?? 0);
            UpdateMaximizeChrome();
            _viewModel.SetUiWindowVisibility(IsVisible, WindowState == WindowState.Minimized);
        };

        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == OffScreenMarginProperty)
            {
                UpdateMaximizeChrome();
            }

            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty)
            {
                _viewModel.SetUiWindowVisibility(IsVisible, WindowState == WindowState.Minimized);
            }
        };

        Closing += OnClosing;
    }

    public void AllowExplicitExit() => _allowExplicitExit = true;

    public void RestoreAndActivate()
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
        _viewModel.SetUiWindowVisibility(true, WindowState == WindowState.Minimized);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleMaximizeRestore();
        }
        else
        {
            BeginMoveDrag(e);
        }
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object? sender, RoutedEventArgs e) => ToggleMaximizeRestore();

    private void OnCloseButtonClick(object? sender, RoutedEventArgs e) => Close();

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void UpdateMaximizeChrome()
    {
        var isMax = WindowState == WindowState.Maximized;
        RootChrome.Padding = isMax ? OffScreenMargin : new Thickness(0);
        MaximizeButton.Content = isMax ? "\u2750" : "\u25A1";
    }

    public static bool ShouldHideToTrayOnClose(
        bool allowExplicitExit,
        WindowCloseReason closeReason,
        bool minimizeToTrayEnabled)
    {
        if (allowExplicitExit || !minimizeToTrayEnabled)
        {
            return false;
        }

        // Never block OS shutdown or explicit application shutdown.
        return closeReason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined;
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        SaveWindowBounds();

        var minimizeToTrayEnabled = _store is null
            || !string.Equals(_store.GetAppSetting("minimize_to_tray"), "false", StringComparison.OrdinalIgnoreCase);

        if (ShouldHideToTrayOnClose(_allowExplicitExit, e.CloseReason, minimizeToTrayEnabled))
        {
            e.Cancel = true;
            Hide();
            _viewModel?.SetUiWindowVisibility(false, WindowState == WindowState.Minimized);
            return;
        }

        if (!_allowExplicitExit && Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _allowExplicitExit = true;
            desktop.Shutdown(0);
        }
    }

    private void RestoreWindowBounds()
    {
        if (double.TryParse(_store.GetAppSetting(WindowWidthKey), out var w) && w >= MinWidth && w <= 4096)
        {
            Width = w;
        }
        if (double.TryParse(_store.GetAppSetting(WindowHeightKey), out var h) && h >= MinHeight && h <= 2400)
        {
            Height = h;
        }

        if (int.TryParse(_store.GetAppSetting(WindowLeftKey), out var left)
            && int.TryParse(_store.GetAppSetting(WindowTopKey), out var top))
        {
            var screens = Screens.All;
            if (screens.Any(s =>
                    left >= s.WorkingArea.X - 100 && left < s.WorkingArea.Right - 80
                    && top >= s.WorkingArea.Y - 40 && top < s.WorkingArea.Bottom - 80))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = new PixelPoint(left, top);
            }
        }

        if (string.Equals(_store.GetAppSetting(WindowMaximizedKey), "true", StringComparison.OrdinalIgnoreCase))
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SaveWindowBounds()
    {
        if (_store is null)
        {
            return;
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            var isMax = WindowState == WindowState.Maximized;
            _store.SetAppSetting(WindowMaximizedKey, isMax ? "true" : "false", now);

            if (!isMax && WindowState == WindowState.Normal)
            {
                _store.SetAppSetting(WindowWidthKey, Math.Round(Width).ToString("F0"), now);
                _store.SetAppSetting(WindowHeightKey, Math.Round(Height).ToString("F0"), now);
                _store.SetAppSetting(WindowLeftKey, Position.X.ToString(), now);
                _store.SetAppSetting(WindowTopKey, Position.Y.ToString(), now);
            }
        }
        catch
        {
            // Non-fatal on window close
        }
    }
}
