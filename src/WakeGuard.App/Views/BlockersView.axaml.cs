using Avalonia.Controls;
using Avalonia.Interactivity;
using WakeGuard.App.ViewModels;

namespace WakeGuard.App.Views;

public partial class BlockersView : UserControl
{
    public BlockersView()
    {
        InitializeComponent();
    }

    private void OnConfirmButtonLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is BlockersViewModel vm)
        {
            vm.DisarmInlineConfirm();
        }
    }
}
