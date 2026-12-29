using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using WakeGuard.App.Services;

namespace WakeGuard.App.Views;

public partial class DestructiveConfirmationDialog : Window, IResultWindow<bool>
{
    private bool _decided;

    public DestructiveConfirmationDialog() => InitializeComponent();

    public DestructiveConfirmationDialog(
        string title,
        string header,
        string description,
        string confirmButtonText,
        bool isDestructive = false,
        string? detailsNote = null,
        string? checkboxLabel = null,
        bool checkboxDefault = true)
    {
        InitializeComponent();
        MicaBackdrop.Apply(this);

        Title = title;
        TitleBarText.Text = title;
        HeaderText.Text = header;
        DescriptionText.Text = description;
        ConfirmButton.Content = confirmButtonText;

        if (!string.IsNullOrWhiteSpace(detailsNote))
        {
            DetailsText.Text = detailsNote;
            DetailsBanner.IsVisible = true;
        }

        if (!string.IsNullOrWhiteSpace(checkboxLabel))
        {
            OptionCheckBox.Content = checkboxLabel;
            OptionCheckBox.IsChecked = checkboxDefault;
            OptionCheckBox.IsVisible = true;
        }

        if (isDestructive)
        {
            ConfirmButton.Classes.Add("danger");
            if (Application.Current?.TryFindResource("StatusBadBgBrush", out var bg) == true && bg is IBrush bgBrush)
            {
                ConfirmButton.Background = bgBrush;
            }
            if (Application.Current?.TryFindResource("StatusBadBrush", out var br) == true && br is IBrush brBrush)
            {
                ConfirmButton.BorderBrush = brBrush;
            }
            if (Application.Current?.TryFindResource("DangerTextBrush", out var fg) == true && fg is IBrush fgBrush)
            {
                ConfirmButton.Foreground = fgBrush;
            }
            if (DetailsBanner.IsVisible)
            {
                if (Application.Current?.TryFindResource("StatusBadBgBrush", out var wbg) == true && wbg is IBrush wbgBrush)
                {
                    DetailsBanner.Background = wbgBrush;
                }
                if (Application.Current?.TryFindResource("StatusBadBrush", out var wbr) == true && wbr is IBrush wbrBrush)
                {
                    DetailsBanner.BorderBrush = wbrBrush;
                }
            }
        }

        Opened += (_, _) =>
        {
            WindowCorners.Round(TryGetPlatformHandle()?.Handle ?? 0);
            CancelButton.Focus();
        };
        Closing += (_, _) =>
        {
            if (!_decided)
            {
                ResultReady?.Invoke(this, false);
            }
        };
    }

    public bool IsOptionChecked => OptionCheckBox.IsChecked == true;
    public Button CancelButtonControl => CancelButton;
    public Button ConfirmButtonControl => ConfirmButton;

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
