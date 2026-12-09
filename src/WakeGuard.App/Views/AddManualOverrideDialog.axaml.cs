using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using WakeGuard.App.Services;
using WakeGuard.Core.Models;

namespace WakeGuard.App.Views;

public partial class AddManualOverrideDialog : Window, IResultWindow<bool>
{
    private bool _decided;

    public AddManualOverrideDialog()
    {
        InitializeComponent();
        MicaBackdrop.Apply(this);

        Opened += (_, _) => WindowCorners.Round(TryGetPlatformHandle()?.Handle ?? 0);
        Closing += (_, _) =>
        {
            if (!_decided)
            {
                ResultReady?.Invoke(this, false);
            }
        };
    }

    public event EventHandler<bool>? ResultReady;

    public CallerType SelectedCallerType =>
        CallerTypeCombo.SelectedItem is ComboBoxItem item && Enum.TryParse<CallerType>(item.Tag?.ToString(), out var ct)
            ? ct
            : CallerType.Process;

    public string ExactCallerName => (CallerNameBox.Text ?? string.Empty).Trim();

    public string? NoteText => string.IsNullOrWhiteSpace(NoteBox.Text) ? null : NoteBox.Text.Trim();

    public PowerRequestTypeFlags SelectedFlags
    {
        get
        {
            var flags = PowerRequestTypeFlags.None;
            if (DisplayCheck.IsChecked == true) flags |= PowerRequestTypeFlags.Display;
            if (SystemCheck.IsChecked == true) flags |= PowerRequestTypeFlags.System;
            if (AwayModeCheck.IsChecked == true) flags |= PowerRequestTypeFlags.AwayMode;
            if (ExecutionCheck.IsChecked == true) flags |= PowerRequestTypeFlags.Execution;
            return flags;
        }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnAddClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ExactCallerName))
        {
            ValidationText.Text = "Enter an exact caller name.";
            ValidationBanner.IsVisible = true;
            return;
        }

        if (SelectedFlags == PowerRequestTypeFlags.None)
        {
            ValidationText.Text = "Select at least one overridable request type.";
            ValidationBanner.IsVisible = true;
            return;
        }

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
