using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using WakeGuard.App.Services;

namespace WakeGuard.App.Views;

public partial class AlertDialog : Window, IResultWindow<object?>
{
    public AlertDialog() => InitializeComponent();

    public AlertDialog(string title, string message, bool isError = false)
    {
        InitializeComponent();
        MicaBackdrop.Apply(this);

        Title = title;
        WindowTitleText.Text = title;
        MessageText.Text = message;

        if (isError && Application.Current?.TryFindResource("StatusBadBrush", ActualThemeVariant, out var brushObj) == true && brushObj is IBrush badBrush)
        {
            WindowTitleText.Foreground = badBrush;
        }

        Opened += (_, _) => WindowCorners.Round(TryGetPlatformHandle()?.Handle ?? 0);
    }

    public event EventHandler<object?>? ResultReady;

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnOkClick(object? sender, RoutedEventArgs e)
    {
        ResultReady?.Invoke(this, null);
        Close(null);
    }
}
