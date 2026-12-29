using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Services;

/// <summary>
/// Centralizes WakeGuard's silent-by-default notification and popup policy.
/// Unsolicited offender toasts, automatic pre-sleep countdown popups, first-run onboarding wizards,
/// and background UAC error popups are disabled unless the user explicitly opts in via Settings.
/// </summary>
public static class NotificationPolicy
{
    public const string ToastNotificationsEnabledKey = "toast_notifications_enabled";
    public const string PreSleepCountdownPopupEnabledKey = "pre_sleep_countdown_popup_enabled";

    public static bool IsToastNotificationsEnabled(WakeGuardStore? store) =>
        store is not null
        && string.Equals(store.GetAppSetting(ToastNotificationsEnabledKey), "true", StringComparison.OrdinalIgnoreCase);

    public static bool IsPreSleepCountdownPopupEnabled(WakeGuardStore? store) =>
        store is not null
        && string.Equals(store.GetAppSetting(PreSleepCountdownPopupEnabledKey), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns true when the countdown request is for a destructive power action
    /// (<see cref="Core.Models.PowerCompletionAction.ShutDown"/>, <see cref="Core.Models.PowerCompletionAction.Restart"/>,
    /// or <see cref="Core.Models.PowerCompletionAction.LogOff"/>).
    /// </summary>
    public static bool IsDestructivePowerAction(PowerActionCountdownRequest request) =>
        request.Action is { } action && SleepControlCoordinator.IsDestructivePowerAction(action);

    /// <summary>
    /// Automatic pre-sleep warning countdowns (where <see cref="PowerActionCountdownRequest.AllowDelay"/> is true)
    /// are silenced by default for non-destructive actions (Sleep, Hibernate, Lock, Turn Off Displays) so WakeGuard
    /// never steals focus or pops alerts unprompted. Explicit user-triggered quick power actions
    /// (<c>AllowDelay == false</c>) and all destructive actions (<c>ShutDown</c>, <c>Restart</c>, <c>LogOff</c>)
    /// ALWAYS show their cancelable confirmation countdown.
    /// </summary>
    public static bool ShouldShowCountdownWindow(WakeGuardStore? store, PowerActionCountdownRequest request) =>
        !request.AllowDelay
        || IsDestructivePowerAction(request)
        || IsPreSleepCountdownPopupEnabled(store);

    public static bool ShouldAutoShowOnboardingOnStartup() => false;

    public static bool ShouldShowNativeUacCancelDialog(string[]? args) =>
        !(args?.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase)) ?? false);
}
