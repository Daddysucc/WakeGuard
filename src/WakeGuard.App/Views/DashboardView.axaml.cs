using System.ComponentModel;
using Avalonia.Controls;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;

namespace WakeGuard.App.Views;

public partial class DashboardView : UserControl
{
    private DashboardViewModel? _vm;

    public DashboardView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _vm = DataContext as DashboardViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            ApplyStatusClasses(_vm.StatusColor);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is not null && e.PropertyName == nameof(DashboardViewModel.StatusColor))
        {
            ApplyStatusClasses(_vm.StatusColor);
        }
    }

    private void ApplyStatusClasses(TrayStatusColor color)
    {
        StatusPillBorder.Classes.Set("ok", color == TrayStatusColor.Green);
        StatusPillBorder.Classes.Set("warn", color == TrayStatusColor.Amber);
        StatusPillBorder.Classes.Set("bad", color == TrayStatusColor.Red);

        StatusDot.Classes.Set("ok", color == TrayStatusColor.Green);
        StatusDot.Classes.Set("warn", color == TrayStatusColor.Amber);
        StatusDot.Classes.Set("bad", color == TrayStatusColor.Red);
    }
}
