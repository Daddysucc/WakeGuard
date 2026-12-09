using Avalonia.Controls;
using Avalonia.Input;
using WakeGuard.App.ViewModels;

namespace WakeGuard.App.Views;

public partial class PowerSettingsView : UserControl
{
    public PowerSettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => TryAutoLoad();
        Loaded += (_, _) => TryAutoLoad();
        EffectiveViewportChanged += (_, _) => TryAutoLoad();
    }

    private PowerSettingsViewModel? Vm => DataContext as PowerSettingsViewModel;

    private void TryAutoLoad()
    {
        if (IsEffectivelyVisible && Vm is { IsLoaded: false, IsLoading: false })
        {
            _ = Vm.EnsureLoadedAsync();
        }
    }

    private void OnWolHealthCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            Vm?.InspectWolHealthCommand.Execute(null);
        }
    }

    private void OnPlanSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is PowerPlanRowViewModel row)
        {
            Vm?.SelectPlanCommand.Execute(row);
        }
    }

    private void OnWakeDeviceSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is WakeDeviceRowViewModel row)
        {
            Vm?.SelectWakeDeviceCommand.Execute(row);
        }
    }

    private void OnNicSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is NicPropertyRowViewModel row)
        {
            Vm?.SelectNicPropertyCommand.Execute(row);
        }
    }
}
