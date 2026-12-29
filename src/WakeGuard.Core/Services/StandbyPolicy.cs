using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

public sealed record StandbyPolicyDecision(
    StandbyMode Mode,
    bool AllowPreSleepDisplayOff,
    bool CooperateWithNativeStandbyToHibernate,
    PowerCompletionAction EffectiveSleepAction,
    string? PolicyReason);

/// <summary>
/// Resolves sleep, pre-sleep display-off, and standby-to-hibernate cooperation cleanly across
/// Classic S3 and Modern Standby (S0ix / AoAc) systems.
/// </summary>
public static class StandbyPolicy
{
    public static StandbyPolicyDecision Resolve(
        SystemPowerCapabilities capabilities,
        PowerCompletionAction configuredAction,
        bool preferAdaptiveHibernate,
        bool isLowBatteryOverride,
        bool isEmergencyHibernate,
        string? adaptiveHibernateReason = null,
        string? emergencyReason = null,
        bool allowHibernateOnS0ix = false)
    {
        var isS0ix = capabilities.IsModernStandbyS0ix || capabilities.StandbyMode == StandbyMode.ModernStandbyS0ix;
        var resolvedMode = isS0ix
            ? StandbyMode.ModernStandbyS0ix
            : (capabilities.SupportsS3 || capabilities.StandbyMode == StandbyMode.ClassicS3
                ? StandbyMode.ClassicS3
                : StandbyMode.Unknown);

        // On Modern Standby (S0ix), SC_MONITORPOWER=2 triggers Connected Standby immediately, so pre-sleep
        // display-off must cooperate with Windows' own S0ix display-off/idle transition instead.
        var allowPreSleepDisplayOff = !isS0ix;
        var cooperateNative = isS0ix;

        if (isEmergencyHibernate)
        {
            var action = capabilities.IsHibernateAvailable
                ? PowerCompletionAction.Hibernate
                : PowerCompletionAction.Sleep;
            return new StandbyPolicyDecision(
                resolvedMode,
                allowPreSleepDisplayOff,
                cooperateNative,
                action,
                emergencyReason ?? (capabilities.IsHibernateAvailable
                    ? "Emergency hot-bag hibernate triggered"
                    : "Emergency hot-bag sleep fallback (hibernate unavailable)"));
        }

        if (configuredAction == PowerCompletionAction.Sleep && isLowBatteryOverride && capabilities.IsHibernateAvailable && preferAdaptiveHibernate)
        {
            return new StandbyPolicyDecision(
                resolvedMode,
                allowPreSleepDisplayOff,
                cooperateNative,
                PowerCompletionAction.Hibernate,
                adaptiveHibernateReason ?? "Low battery safety: hibernating to protect state");
        }

        if (configuredAction == PowerCompletionAction.Sleep && preferAdaptiveHibernate)
        {
            if (isS0ix && !allowHibernateOnS0ix)
            {
                return new StandbyPolicyDecision(
                    resolvedMode,
                    allowPreSleepDisplayOff,
                    cooperateNative,
                    PowerCompletionAction.Sleep,
                    "Modern Standby (S0ix): entering standby and cooperating with Windows native standby-to-hibernate handoff");
            }

            if (capabilities.IsHibernateAvailable)
            {
                return new StandbyPolicyDecision(
                    resolvedMode,
                    allowPreSleepDisplayOff,
                    cooperateNative,
                    PowerCompletionAction.Hibernate,
                    adaptiveHibernateReason is null ? "Adaptive hibernate" : $"Adaptive: {adaptiveHibernateReason}");
            }
        }

        if (configuredAction == PowerCompletionAction.Hibernate && !capabilities.IsHibernateAvailable)
        {
            return new StandbyPolicyDecision(
                resolvedMode,
                allowPreSleepDisplayOff,
                cooperateNative,
                PowerCompletionAction.Sleep,
                "Hibernate is disabled on this PC (no hiberfil.sys); fell back safely to Sleep.");
        }

        return new StandbyPolicyDecision(
            resolvedMode,
            allowPreSleepDisplayOff,
            cooperateNative,
            configuredAction,
            null);
    }
}
