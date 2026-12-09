using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using WakeGuard.Core.Models;

namespace WakeGuard.App.Controls;

public partial class ModeSwitcherControl : UserControl
{
    public static readonly StyledProperty<SleepControlMode> CurrentModeProperty =
        AvaloniaProperty.Register<ModeSwitcherControl, SleepControlMode>(
            nameof(CurrentMode),
            SleepControlMode.MonitorOnly);

    public static readonly StyledProperty<ICommand?> SelectModeCommandProperty =
        AvaloniaProperty.Register<ModeSwitcherControl, ICommand?>(nameof(SelectModeCommand));

    public ModeSwitcherControl()
    {
        InitializeComponent();
        UpdateActiveSegments(CurrentMode);
    }

    public SleepControlMode CurrentMode
    {
        get => GetValue(CurrentModeProperty);
        set => SetValue(CurrentModeProperty, value);
    }

    public ICommand? SelectModeCommand
    {
        get => GetValue(SelectModeCommandProperty);
        set => SetValue(SelectModeCommandProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CurrentModeProperty)
        {
            UpdateActiveSegments(CurrentMode);
        }
    }

    private void UpdateActiveSegments(SleepControlMode mode)
    {
        MonitorOnlyBtn.Classes.Set("on", mode == SleepControlMode.MonitorOnly);
        HeuristicBtn.Classes.Set("on", mode == SleepControlMode.Heuristic);
        KeepAwakeBtn.Classes.Set("on", mode == SleepControlMode.KeepAwake);
        AutoSleepBtn.Classes.Set("on", mode == SleepControlMode.AutoSleep);
    }
}
