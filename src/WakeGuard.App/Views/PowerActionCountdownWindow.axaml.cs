using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using WakeGuard.App.Services;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Views;

public partial class PowerActionCountdownWindow : Window, IResultWindow<CountdownOutcome>
{
    private readonly string _actionVerb;
    private readonly int _totalSeconds;
    private readonly bool _isDestructive;
    private readonly DispatcherTimer _timer;
    private int _remainingSeconds;
    private bool _decided;

    public PowerActionCountdownWindow()
    {
        InitializeComponent();
        _actionVerb = string.Empty;
        _timer = null!;
    }

    public PowerActionCountdownWindow(PowerActionCountdownRequest request)
    {
        InitializeComponent();
        MicaBackdrop.Apply(this);

        _actionVerb = request.ActionLabel;
        _totalSeconds = Math.Max(1, request.CountdownSeconds);
        _remainingSeconds = _totalSeconds;
        _isDestructive = NotificationPolicy.IsDestructivePowerAction(request);

        HeadlineText.Text = request.Headline;
        ReasonText.Text = request.Reason;
        DelayButton.IsVisible = request.AllowDelay;
        UpdateCountdownDisplay();

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += OnTick;

        Opened += (_, _) =>
        {
            WindowCorners.Round(TryGetPlatformHandle()?.Handle ?? 0);
            _timer.Start();
            if (_isDestructive)
            {
                CancelButton.Focus();
            }
        };
        Closing += (_, _) =>
        {
            _timer.Stop();
            if (!_decided)
            {
                Outcome = CountdownOutcome.Cancelled;
                ResultReady?.Invoke(this, Outcome);
            }
        };
    }

    public CountdownOutcome Outcome { get; private set; } = CountdownOutcome.Cancelled;

    public event EventHandler<CountdownOutcome>? ResultReady;

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        _remainingSeconds--;
        if (_remainingSeconds <= 0)
        {
            Complete(CountdownOutcome.Confirmed);
            return;
        }

        UpdateCountdownDisplay();
    }

    private void UpdateCountdownDisplay()
    {
        CountdownText.Text = $"{_actionVerb} in {_remainingSeconds}s...";
        CountdownBar.Value = Math.Clamp(_remainingSeconds * 100.0 / _totalSeconds, 0, 100);
    }

    private void Complete(CountdownOutcome outcome)
    {
        if (_decided) return;
        _decided = true;
        _timer.Stop();
        Outcome = outcome;
        ResultReady?.Invoke(this, outcome);
        Close(outcome);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Complete(CountdownOutcome.Cancelled);

    private void OnDelayClick(object? sender, RoutedEventArgs e) => Complete(CountdownOutcome.Delayed);

    private void OnConfirmNowClick(object? sender, RoutedEventArgs e) => Complete(CountdownOutcome.Confirmed);
}
