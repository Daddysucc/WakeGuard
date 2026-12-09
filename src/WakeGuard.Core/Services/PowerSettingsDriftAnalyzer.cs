using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Compares every Windows power plan (including custom third-party plans) against managed
/// Away Mode and Wake Timer (<c>RTCWAKE</c>) baselines so drifted plans can be flagged and re-applied.
/// </summary>
public static class PowerSettingsDriftAnalyzer
{
    public static IReadOnlyList<PowerSettingDriftItem> AnalyzePlanDrift(
        IReadOnlyList<PowerPlanSnapshot> plans,
        IReadOnlyList<ManagedSetting> managedSettings)
    {
        var items = new List<PowerSettingDriftItem>();
        var planSettings = managedSettings
            .Where(s => s.IsManaged && s.Category == ManagedSettingCategory.PowerPlanSetting)
            .ToList();

        if (plans.Count == 0 || planSettings.Count == 0)
        {
            return items;
        }

        // Determine if policy categories are globally enforced across all plans
        var awayAcManagedGlobally = HasGlobalBaseline(planSettings, isAc: true, PowerBroadcastConstants.GuidAwayModePolicy, out var awayAcTarget);
        var awayDcManagedGlobally = HasGlobalBaseline(planSettings, isAc: false, PowerBroadcastConstants.GuidAwayModePolicy, out var awayDcTarget);
        var rtcAcManagedGlobally = HasGlobalBaseline(planSettings, isAc: true, PowerBroadcastConstants.GuidRtcWake, out var rtcAcTarget);

        var lookup = BuildSettingLookup(planSettings);

        foreach (var plan in plans)
        {
            CheckSetting(
                items,
                plan,
                lookup,
                isAc: true,
                PowerBroadcastConstants.GuidAwayModePolicy,
                "Allow Away Mode Policy (AC)",
                plan.AwayModeAc,
                awayAcManagedGlobally,
                awayAcTarget,
                $"power.awaymode.{plan.PlanGuid:N}.ac");

            CheckSetting(
                items,
                plan,
                lookup,
                isAc: false,
                PowerBroadcastConstants.GuidAwayModePolicy,
                "Allow Away Mode Policy (DC)",
                plan.AwayModeDc,
                awayDcManagedGlobally,
                awayDcTarget,
                $"power.awaymode.{plan.PlanGuid:N}.dc");

            CheckSetting(
                items,
                plan,
                lookup,
                isAc: true,
                PowerBroadcastConstants.GuidRtcWake,
                "Allow Wake Timers / RTCWAKE (AC)",
                plan.RtcWakeAc,
                rtcAcManagedGlobally,
                rtcAcTarget,
                $"power.rtcwake.{plan.PlanGuid:N}.ac");
        }

        return items;
    }

    private static void CheckSetting(
        List<PowerSettingDriftItem> items,
        PowerPlanSnapshot plan,
        Dictionary<(Guid PlanGuid, bool IsAc, Guid SettingGuid), ManagedSetting> lookup,
        bool isAc,
        Guid settingGuid,
        string policyName,
        uint? liveValue,
        bool globalEnforced,
        string globalDesired,
        string fallbackKey)
    {
        if (liveValue is not { } observed)
        {
            return;
        }

        lookup.TryGetValue((plan.PlanGuid, isAc, settingGuid), out var explicitSetting);
        if (explicitSetting is null && !globalEnforced)
        {
            return;
        }

        var desired = explicitSetting?.DesiredValue ?? globalDesired;
        if (!uint.TryParse(desired.Trim(), out var desiredUint))
        {
            return;
        }

        if (observed == desiredUint)
        {
            return;
        }

        var subgroup = PowerBroadcastConstants.GuidSleepSubgroup;
        var fixCmd = CommandBuilder.BuildSetPowerSettingValue(plan.PlanGuid, subgroup, settingGuid, desiredUint, isAc);
        items.Add(new PowerSettingDriftItem(
            SettingKey: explicitSetting?.SettingKey ?? fallbackKey,
            PlanGuid: plan.PlanGuid,
            PlanName: plan.Name,
            PolicyName: policyName,
            IsAc: isAc,
            SettingGuid: settingGuid,
            DesiredValue: desiredUint.ToString(),
            ObservedValue: observed.ToString(),
            OriginalValue: explicitSetting?.OriginalValue ?? observed.ToString(),
            FixCommand: fixCmd));
    }

    private static bool HasGlobalBaseline(
        List<ManagedSetting> settings,
        bool isAc,
        Guid settingGuid,
        out string desiredValue)
    {
        var matches = settings
            .Where(s => TryParseScope(s.ScopeId, out _, out var ac, out var sg) && ac == isAc && sg == settingGuid)
            .ToList();

        if (matches.Count >= 2 || (matches.Count == 1 && matches[0].DesiredValue.Trim() == "0"))
        {
            desiredValue = matches[0].DesiredValue.Trim();
            return true;
        }

        desiredValue = "0";
        return false;
    }

    private static Dictionary<(Guid PlanGuid, bool IsAc, Guid SettingGuid), ManagedSetting> BuildSettingLookup(List<ManagedSetting> settings)
    {
        var dict = new Dictionary<(Guid, bool, Guid), ManagedSetting>();
        foreach (var s in settings)
        {
            if (TryParseScope(s.ScopeId, out var planGuid, out var isAc, out var settingGuid))
            {
                dict[(planGuid, isAc, settingGuid)] = s;
            }
        }
        return dict;
    }

    public static bool TryParseScope(string scopeId, out Guid planGuid, out bool isAc, out Guid settingGuid)
    {
        planGuid = Guid.Empty;
        isAc = true;
        settingGuid = Guid.Empty;

        var parts = scopeId.Split('|');
        if (parts.Length == 3
            && Guid.TryParse(parts[0], out planGuid)
            && Guid.TryParse(parts[2], out settingGuid))
        {
            isAc = string.Equals(parts[1], "AC", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        if (parts.Length == 4
            && Guid.TryParse(parts[0], out planGuid)
            && Guid.TryParse(parts[3], out settingGuid))
        {
            isAc = string.Equals(parts[1], "AC", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        return false;
    }
}
