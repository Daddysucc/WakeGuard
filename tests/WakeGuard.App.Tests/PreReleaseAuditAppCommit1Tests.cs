using Avalonia.Controls;
using WakeGuard.App.Services;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.App.Views;

namespace WakeGuard.App.Tests;

[Collection("AvaloniaHeadless")]
public sealed class PreReleaseAuditAppCommit1Tests(AvaloniaHeadlessFixture fx)
{
    private sealed class NoopRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    [Fact]
    public void DestructiveCountdownWindow_DoesNotMakeConfirmDefault_AndFocusesCancelOnOpened()
    {
        fx.RunOnUi(() =>
        {
            var req = new PowerActionCountdownRequest(
                Headline: "WakeGuard — Shut Down PC",
                ActionLabel: "Shut Down PC",
                Reason: "Test destructive action",
                CountdownSeconds: 15,
                AllowDelay: true,
                Action: PowerCompletionAction.ShutDown);

            var win = new PowerActionCountdownWindow(req);
            var confirmBtn = Assert.IsType<Button>(win.FindControl<Button>("ConfirmNowButton"));
            var cancelBtn = Assert.IsType<Button>(win.FindControl<Button>("CancelButton"));

            Assert.False(confirmBtn.IsDefault);
            win.Show();
            try
            {
                Assert.True(cancelBtn.IsFocused);
            }
            finally
            {
                win.Close();
            }
        });
    }

    [Fact]
    public void WindowsSystemPowerController_LiveProbesHibernateAvailability_WithStartupFallback()
    {
        var ok = true;
        var s4 = true;
        var hiberFile = true;

        using var controller = new WindowsSystemPowerController(
            new NoopRunner(),
            hibernateProbe: () => (ok, s4, hiberFile));

        Assert.True(controller.IsHibernateAvailable());
        Assert.True(controller.GetPowerCapabilities().IsHibernateAvailable);

        // Runtime powercfg -h off
        hiberFile = false;
        Assert.False(controller.IsHibernateAvailable());
        Assert.False(controller.GetPowerCapabilities().IsHibernateAvailable);

        // Runtime powercfg -h on
        hiberFile = true;
        Assert.True(controller.IsHibernateAvailable());
        Assert.True(controller.GetPowerCapabilities().IsHibernateAvailable);

        // Probe failure falls back to startup capability (true)
        ok = false;
        hiberFile = false;
        Assert.True(controller.IsHibernateAvailable());
        Assert.True(controller.GetPowerCapabilities().IsHibernateAvailable);
    }
}
