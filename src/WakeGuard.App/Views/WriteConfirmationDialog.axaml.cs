using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using WakeGuard.App.Services;

namespace WakeGuard.App.Views;

public partial class WriteConfirmationDialog : Window, IResultWindow<bool>
{
    private bool _decided;

    public WriteConfirmationDialog() => InitializeComponent();

    public WriteConfirmationDialog(
        string header,
        string description,
        IReadOnlyList<string> commandLines,
        bool allowSkipFuturePrompts,
        string? warningText = null,
        string confirmButtonText = "Execute")
    {
        InitializeComponent();
        MicaBackdrop.Apply(this);

        HeaderText.Text = header;
        DescriptionText.Text = description;
        CommandsTextBox.Text = string.Join(Environment.NewLine, commandLines);
        ConfirmButton.Content = confirmButtonText;

        if (!string.IsNullOrWhiteSpace(warningText))
        {
            WarningText.Text = warningText;
            WarningBanner.IsVisible = true;
        }

        if (allowSkipFuturePrompts)
        {
            DontAskAgainCheckBox.IsVisible = true;
        }
        else
        {
            // OS-level mutations must not default Enter to Execute
            ConfirmButton.IsDefault = false;
        }

        Opened += (_, _) =>
        {
            WindowCorners.Round(TryGetPlatformHandle()?.Handle ?? 0);
            if (!allowSkipFuturePrompts)
            {
                CancelButton.Focus();
            }
        };
        Closing += (_, _) =>
        {
            if (!_decided)
            {
                ResultReady?.Invoke(this, false);
            }
        };
    }

    public bool DontAskAgainChecked => DontAskAgainCheckBox.IsChecked == true;

    public event EventHandler<bool>? ResultReady;

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        _decided = true;
        ResultReady?.Invoke(this, true);
        Close(true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        _decided = true;
        ResultReady?.Invoke(this, false);
        Close(false);
    }
}
