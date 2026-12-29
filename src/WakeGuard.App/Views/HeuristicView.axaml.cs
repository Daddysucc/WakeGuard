using Avalonia.Controls;
using Avalonia.Interactivity;
using WakeGuard.App.ViewModels;

namespace WakeGuard.App.Views;

public partial class HeuristicView : UserControl
{
    public HeuristicView()
    {
        InitializeComponent();
    }

    private void OnConfirmButtonLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is HeuristicViewModel vm)
        {
            vm.DisarmInlineConfirm();
        }
    }
}
