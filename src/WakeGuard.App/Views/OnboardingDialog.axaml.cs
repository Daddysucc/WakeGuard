using Avalonia.Controls;
using Avalonia.Input;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;

namespace WakeGuard.App.Views;

public partial class OnboardingDialog : Window, IResultWindow<bool>
{
    private readonly OnboardingViewModel _viewModel;
    private bool _decided;

    public OnboardingDialog()
    {
        InitializeComponent();
        _viewModel = null!;
    }

    public OnboardingDialog(OnboardingViewModel viewModel)
    {
        InitializeComponent();
        MicaBackdrop.Apply(this);

        _viewModel = viewModel;
        DataContext = _viewModel;

        _viewModel.RequestClose += (_, result) =>
        {
            _decided = true;
            ResultReady?.Invoke(this, result);
            Close(result);
        };

        Opened += async (_, _) =>
        {
            WindowCorners.Round(TryGetPlatformHandle()?.Handle ?? 0);
            await _viewModel.InitializeAsync();
        };
        Closing += (_, _) =>
        {
            if (!_decided)
            {
                ResultReady?.Invoke(this, false);
            }
        };
    }

    public event EventHandler<bool>? ResultReady;

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }
}
