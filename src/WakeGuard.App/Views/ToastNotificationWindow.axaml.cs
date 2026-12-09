using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace WakeGuard.App.Views;

public enum ToastAction
{
    Dismissed = 0,
    Block = 1,
    Allow = 2,
    IgnoreOnce = 3
}

public partial class ToastNotificationWindow : Window
{
    private readonly DispatcherTimer _autoCloseTimer;

    public ToastNotificationWindow()
    {
        InitializeComponent();
        _autoCloseTimer = null!;
    }

    public ToastNotificationWindow(
        string title,
        string callerLine,
        string details,
        string? audioHint,
        bool showOffenderActions,
        TimeSpan autoCloseAfter)
    {
        InitializeComponent();

        TitleText.Text = title;
        var titleBrushKey = showOffenderActions ? "StatusBadBrush" : "AccentTextBrush";
        if (Application.Current?.TryFindResource(titleBrushKey, ActualThemeVariant, out var brushObj) == true && brushObj is IBrush brush)
        {
            TitleText.Foreground = brush;
        }

        CallerText.Text = callerLine;
        DetailsText.Text = details;

        if (!string.IsNullOrWhiteSpace(audioHint))
        {
            AudioHintText.Text = audioHint;
            AudioHintText.IsVisible = true;
        }

        ActionPanel.IsVisible = showOffenderActions;

        Opened += (_, _) => PositionBottomRight();

        _autoCloseTimer = new DispatcherTimer { Interval = autoCloseAfter };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            Close();
        };
        Closed += (_, _) => _autoCloseTimer.Stop();
        _autoCloseTimer.Start();
    }

    public ToastAction SelectedAction { get; private set; } = ToastAction.Dismissed;

    private void PositionBottomRight()
    {
        var screen = Screens.Primary;
        if (screen is null) return;

        var workArea = screen.WorkingArea;
        var scaling = screen.Scaling;
        var widthPx = (Bounds.Width > 0 ? Bounds.Width : Width) * scaling;
        var heightPx = (Bounds.Height > 0 ? Bounds.Height : 180) * scaling;
        var marginPx = 12 * scaling;

        Position = new PixelPoint(
            (int)Math.Round(workArea.Right - widthPx - marginPx),
            (int)Math.Round(workArea.Bottom - heightPx - marginPx));
    }

    private void OnBlockClick(object? sender, RoutedEventArgs e)
    {
        SelectedAction = ToastAction.Block;
        _autoCloseTimer.Stop();
        Close();
    }

    private void OnAllowClick(object? sender, RoutedEventArgs e)
    {
        SelectedAction = ToastAction.Allow;
        _autoCloseTimer.Stop();
        Close();
    }

    private void OnIgnoreClick(object? sender, RoutedEventArgs e)
    {
        SelectedAction = ToastAction.IgnoreOnce;
        _autoCloseTimer.Stop();
        Close();
    }

    private void OnDismissClick(object? sender, RoutedEventArgs e)
    {
        SelectedAction = ToastAction.Dismissed;
        _autoCloseTimer.Stop();
        Close();
    }
}
