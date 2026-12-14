using System.Globalization;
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
    private const string WindowLeftKey = "window_left";
    private const string WindowTopKey = "window_top";
    private const string WindowWidthKey = "window_width";
    private const string WindowHeightKey = "window_height";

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
            _viewModel.SetUiWindowVisibility(IsVisible, WindowState == WindowState.Minimized);
        };

        PropertyChanged += (_, e) =>
        {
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

        if (e.ClickCount == 1)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnCloseButtonClick(object? sender, RoutedEventArgs e) => Close();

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

    // The dashboard window uses fixed manual sizing with user-resizable bounds persisted across launches.
    private void RestoreWindowBounds()
    {
        if (double.TryParse(_store.GetAppSetting(WindowWidthKey), NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
            && double.IsFinite(w)
            && w >= MinWidth
            && w <= 4096)
        {
            Width = w;
        }

        if (double.TryParse(_store.GetAppSetting(WindowHeightKey), NumberStyles.Float, CultureInfo.InvariantCulture, out var h)
            && double.IsFinite(h)
            && h >= MinHeight
            && h <= 2400)
        {
            Height = h;
        }

        if (int.TryParse(_store.GetAppSetting(WindowLeftKey), out var left)
            && int.TryParse(_store.GetAppSetting(WindowTopKey), out var top)
            && Screens.All.Any(s =>
                left >= s.WorkingArea.X - 100 && left < s.WorkingArea.Right - 80
                && top >= s.WorkingArea.Y - 40 && top < s.WorkingArea.Bottom - 80))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(left, top);
        }
    }

    private void SaveWindowBounds()
    {
        if (_store is null || WindowState != WindowState.Normal)
        {
            return;
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            if (double.IsFinite(Width) && Width >= MinWidth)
            {
                _store.SetAppSetting(WindowWidthKey, ((int)Math.Round(Width)).ToString(CultureInfo.InvariantCulture), now);
            }
            if (double.IsFinite(Height) && Height >= MinHeight)
            {
                _store.SetAppSetting(WindowHeightKey, ((int)Math.Round(Height)).ToString(CultureInfo.InvariantCulture), now);
            }
            _store.SetAppSetting(WindowLeftKey, Position.X.ToString(CultureInfo.InvariantCulture), now);
            _store.SetAppSetting(WindowTopKey, Position.Y.ToString(CultureInfo.InvariantCulture), now);
        }
        catch
        {
            // Non-fatal on window close
        }
    }
}
