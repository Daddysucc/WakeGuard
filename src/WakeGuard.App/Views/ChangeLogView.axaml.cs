using Avalonia.Controls;
using Avalonia.Interactivity;
using WakeGuard.App.ViewModels;

namespace WakeGuard.App.Views;

public partial class ChangeLogView : UserControl
{
    public ChangeLogView()
    {
        InitializeComponent();
    }

    private void OnConfirmButtonLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.DisarmInlineConfirm();
        }
    }
}
