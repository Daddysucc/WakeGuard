using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using WakeGuard.App.Services;
using WakeGuard.Core.Models;

namespace WakeGuard.App.Views;

public partial class EditRequestTypesDialog : Window, IResultWindow<bool>
{
    private bool _decided;

    public EditRequestTypesDialog() => InitializeComponent();

    public EditRequestTypesDialog(string displayTitle, PowerRequestTypeFlags preCheckedFlags)
    {
        InitializeComponent();
        MicaBackdrop.Apply(this);

        EntityTitleText.Text = displayTitle;
        DisplayCheck.IsChecked = (preCheckedFlags & PowerRequestTypeFlags.Display) != 0;
        SystemCheck.IsChecked = (preCheckedFlags & PowerRequestTypeFlags.System) != 0;
        AwayModeCheck.IsChecked = (preCheckedFlags & PowerRequestTypeFlags.AwayMode) != 0;
        ExecutionCheck.IsChecked = (preCheckedFlags & PowerRequestTypeFlags.Execution) != 0;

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

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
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
