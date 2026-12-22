using System.Xml.Linq;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Events;

/// <summary>
/// Parses and normalizes Windows <c>System</c> Event Log records into plain-English summaries
/// while preserving raw descriptions, process paths, GUIDs, reason codes, and BootIds for Technical Details.
/// </summary>
public static class SystemEventParser
{
    public const string ProviderKernelPower = "Microsoft-Windows-Kernel-Power";
    public const string ProviderPowerTroubleshooter = "Microsoft-Windows-Power-Troubleshooter";
    public const string ProviderUserModePowerService = "Microsoft-Windows-UserModePowerService";
    public const string ProviderKernelGeneral = "Microsoft-Windows-Kernel-General";
    public const string ProviderUser32 = "User32";
    public const string ProviderEventLog = "EventLog";

    public static NormalizedSystemEvent? Parse(RawSystemEvent raw, Func<Guid, string?>? planNameResolver = null)
    {
        var data = ParseEventData(raw.EventXml);
        var desc = raw.Description?.Trim() ?? string.Empty;
        var bootId = GetFirstNonEmpty(data, "BootId");

        return (raw.ProviderName, raw.EventId) switch
        {
            (ProviderKernelPower, 41) => new NormalizedSystemEvent(
                raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.BootShutdown,
                "PC restarted unexpectedly (power loss or crash)",
                "Windows rebooted without cleanly shutting down first (Kernel-Power 41).",
                RawDescription: desc,
                BootId: bootId),
            (ProviderKernelPower, 42) => ParseKernelPower42(raw, data, desc, bootId),
            (ProviderKernelPower, 506) => ParseKernelPower506(raw, data, desc, bootId),
            (ProviderKernelPower, 507) => ParseKernelPower507(raw, data, desc, bootId),
            (ProviderKernelPower, 107) => new NormalizedSystemEvent(
                raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.SleepResume,
                "PC resumed from sleep",
                "Hardware woke from sleep state.",
                RawDescription: desc,
                BootId: bootId),
            (ProviderPowerTroubleshooter, 1) => ParsePowerTroubleshooter1(raw, data, desc, bootId),
            (ProviderKernelPower, 59) => ParseKernelPower59(raw, data, desc, bootId),
            (ProviderKernelPower, 187) => ParseKernelPower187(raw, data, desc, bootId),
            (ProviderKernelPower, 566) => ParseKernelPower566(raw, data, desc, bootId),
            (ProviderUserModePowerService, 12) => ParseUserModePowerService12(raw, data, desc, bootId, planNameResolver),
            (ProviderKernelGeneral, 12) => new NormalizedSystemEvent(
                raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.BootShutdown,
                "PC started up",
                string.Empty,
                RawDescription: desc,
                BootId: bootId),
            (ProviderKernelGeneral, 13) => new NormalizedSystemEvent(
                raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.BootShutdown,
                "PC shut down",
                string.Empty,
                RawDescription: desc,
                BootId: bootId),
            (ProviderUser32, 1074) => ParseUser32_1074(raw, data, desc, bootId),
            (ProviderEventLog, 6008) => new NormalizedSystemEvent(
                raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.BootShutdown,
                "Previous shutdown was unexpected",
                "Windows logged an unexpected shutdown (EventLog 6008).",
                RawDescription: desc,
                BootId: bootId),
            _ => null
        };
    }

    public static string ExtractPowerTroubleshooterWakeSource(string? eventXml, string? description)
    {
        var data = ParseEventData(eventXml);
        var wakeText = GetFirstNonEmpty(data, "WakeSourceText");
        if (!string.IsNullOrWhiteSpace(wakeText)
            && !string.Equals(wakeText, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return PowerStateTranslator.TranslateWakeSource(wakeText);
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            foreach (var line in description.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (line.StartsWith("Wake Source:", StringComparison.OrdinalIgnoreCase))
                {
                    var val = line["Wake Source:".Length..].Trim();
                    if (val.Length > 0)
                    {
                        return PowerStateTranslator.TranslateWakeSource(val);
                    }
                }
            }
        }

        var wakeType = GetFirstNonEmpty(data, "WakeSourceType");
        return PowerStateTranslator.TranslateWakeSource(null, wakeType);
    }

    public static string TranslateWakeSource(string rawWakeSource) =>
        PowerStateTranslator.TranslateWakeSource(rawWakeSource);

    public static string FormatActorDisplayName(string? rawProcessOrPath)
    {
        if (string.IsNullOrWhiteSpace(rawProcessOrPath))
        {
            return "Unknown process";
        }

        var exeName = Path.GetFileName(rawProcessOrPath.Trim());
        if (string.Equals(exeName, "ProcessGovernor.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(exeName, "ProcessLasso.exe", StringComparison.OrdinalIgnoreCase))
        {
            return "Process Lasso";
        }

        if (string.Equals(exeName, "StartMenuExperienceHost.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(exeName, "ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(exeName, "explorer.exe", StringComparison.OrdinalIgnoreCase))
        {
            return "Start Menu";
        }

        return exeName;
    }

    private static NormalizedSystemEvent ParseKernelPower42(
        RawSystemEvent raw,
        IReadOnlyDictionary<string, string> data,
        string desc,
        string? bootId)
    {
        var reasonRaw = GetFirstNonEmpty(data, "Reason");
        int? reasonCode = int.TryParse(reasonRaw, out var code) ? code : null;
        var reasonText = PowerStateTranslator.TranslateKernelPower42Reason(reasonRaw, reasonCode);

        var targetRaw = GetFirstNonEmpty(data, "TargetState");
        int? targetState = int.TryParse(targetRaw, out var ts) ? ts : null;
        var targetLabel = PowerStateTranslator.TranslateTargetSleepState(targetState);

        var summary = $"PC entering {targetLabel} ({reasonText})";
        return new NormalizedSystemEvent(
            raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.SleepResume,
            summary,
            $"Entered sleep via {reasonText}",
            reasonCode,
            reasonText,
            RawDescription: desc,
            BootId: bootId);
    }

    private static NormalizedSystemEvent ParsePowerTroubleshooter1(
        RawSystemEvent raw,
        IReadOnlyDictionary<string, string> data,
        string desc,
        string? bootId)
    {
        var wakeSource = ExtractPowerTroubleshooterWakeSource(raw.EventXml, desc);
        var sleepTime = TryParseIsoUtc(GetFirstNonEmpty(data, "SleepTime"));
        var wakeTime = TryParseIsoUtc(GetFirstNonEmpty(data, "WakeTime"));

        var summary = $"Woken by {wakeSource}";
        var details = sleepTime is { } s && wakeTime is { } w && w > s
            ? $"Slept {FormatSimpleSpan(w - s)}"
            : string.Empty;

        return new NormalizedSystemEvent(
            raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.SleepResume,
            summary,
            details,
            WakeSource: wakeSource,
            SleepStartUtc: sleepTime,
            WakeEndUtc: wakeTime,
            RawDescription: desc,
            BootId: bootId);
    }

    private static NormalizedSystemEvent ParseKernelPower506(
        RawSystemEvent raw,
        IReadOnlyDictionary<string, string> data,
        string desc,
        string? bootId)
    {
        var reasonRaw = GetFirstNonEmpty(data, "Reason");
        int? reasonCode = int.TryParse(reasonRaw, out var code) ? code : null;
        return new NormalizedSystemEvent(
            raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.SleepResume,
            "PC entering Modern Standby",
            "Entered Modern Standby (S0ix) low-power idle.",
            reasonCode,
            reasonRaw,
            RawDescription: desc,
            BootId: bootId);
    }

    private static NormalizedSystemEvent ParseKernelPower507(
        RawSystemEvent raw,
        IReadOnlyDictionary<string, string> data,
        string desc,
        string? bootId)
    {
        var reasonRaw = GetFirstNonEmpty(data, "Reason");
        int? reasonCode = int.TryParse(reasonRaw, out var code) ? code : null;
        var wakeReason = reasonCode switch
        {
            1 => "Power button",
            2 => "Laptop lid",
            4 => "Keyboard, mouse, or input",
            10 => "AC power change",
            32 => "Battery change",
            37 => "Scheduled wake timer",
            _ => "Modern Standby wake"
        };

        return new NormalizedSystemEvent(
            raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.SleepResume,
            "PC exited Modern Standby",
            $"Exited Modern Standby (S0ix) via {wakeReason}.",
            reasonCode,
            wakeReason,
            WakeSource: wakeReason,
            RawDescription: desc,
            BootId: bootId);
    }

    private static NormalizedSystemEvent ParseKernelPower59(
        RawSystemEvent raw,
        IReadOnlyDictionary<string, string> data,
        string desc,
        string? bootId)
    {
        var reasonRaw = GetFirstNonEmpty(data, "Reason");
        int? reasonCode = int.TryParse(reasonRaw, out var code) ? code : null;
        return new NormalizedSystemEvent(
            raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.SleepResume,
            "PC entered Away Mode",
            PowerStateTranslator.TranslatePowerState("Away Mode"),
            reasonCode,
            reasonRaw,
            RawDescription: desc,
            BootId: bootId);
    }

    private static NormalizedSystemEvent ParseKernelPower187(
        RawSystemEvent raw,
        IReadOnlyDictionary<string, string> data,
        string desc,
        string? bootId)
    {
        var callerRaw = GetFirstNonEmpty(data, "Caller", "ProcessName", "Process", "ApplicationName", "ImageName");
        var actor = string.IsNullOrWhiteSpace(callerRaw) ? null : FormatActorDisplayName(callerRaw);
        var summary = actor is not null
            ? $"{actor} requested system sleep"
            : "An app requested system sleep";

        return new NormalizedSystemEvent(
            raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.SleepResume,
            summary,
            "An application asked Windows to put the PC to sleep.",
            ActorProcess: actor,
            RawDescription: desc,
            FullActorPath: callerRaw,
            BootId: bootId);
    }

    private static NormalizedSystemEvent ParseKernelPower566(
        RawSystemEvent raw,
        IReadOnlyDictionary<string, string> data,
        string desc,
        string? bootId)
    {
        var xmlReason = GetFirstNonEmpty(data, "Reason");
        var translated = PowerStateTranslator.TranslateKernelPower566(xmlReason, desc);
        int? reasonCode = int.TryParse(xmlReason, out var code) ? code : null;

        return new NormalizedSystemEvent(
            raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.DisplayTransition,
            translated.Summary,
            translated.Details,
            reasonCode,
            translated.NormalizedReasonName ?? xmlReason,
            RawDescription: desc,
            BootId: bootId);
    }

    private static NormalizedSystemEvent ParseUserModePowerService12(
        RawSystemEvent raw,
        IReadOnlyDictionary<string, string> data,
        string desc,
        string? bootId,
        Func<Guid, string?>? planNameResolver)
    {
        var processPath = GetFirstNonEmpty(data, "ProcessPath", "CallingProcess", "Process");
        var actor = FormatActorDisplayName(processPath);

        var schemeRaw = GetFirstNonEmpty(data, "SchemeGuid", "NewSchemeGuid", "EffectiveSchemeGuid", "Guid");
        Guid? planGuid = Guid.TryParse(schemeRaw, out var parsedGuid) ? parsedGuid : null;

        var planName = ResolvePlanDisplayName(planGuid, schemeRaw, planNameResolver);
        var summary = $"{actor} switched power plan to {planName}";

        return new NormalizedSystemEvent(
            raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.PlanChanged,
            summary,
            string.Empty,
            ActorProcess: actor,
            TargetPowerPlanGuid: planGuid,
            RawDescription: desc,
            FullActorPath: processPath,
            BootId: bootId,
            TargetPlanName: planName);
    }

    private static NormalizedSystemEvent ParseUser32_1074(
        RawSystemEvent raw,
        IReadOnlyDictionary<string, string> data,
        string desc,
        string? bootId)
    {
        var procRaw = GetFirstNonEmpty(data, "param1", "Process");
        var reasonRaw = GetFirstNonEmpty(data, "param3", "Reason");
        var actionRaw = GetFirstNonEmpty(data, "param5", "ShutdownType", "Type");

        var actor = string.IsNullOrWhiteSpace(procRaw) ? null : FormatActorDisplayName(procRaw);
        var translated = PowerStateTranslator.TranslateShutdownEvent(actor, procRaw, reasonRaw, actionRaw);

        return new NormalizedSystemEvent(
            raw.TimeCreatedUtc, raw.ProviderName, raw.EventId, TimelineCategory.BootShutdown,
            translated.Summary,
            translated.Details,
            ReasonText: reasonRaw,
            ActorProcess: actor,
            RawDescription: desc,
            FullActorPath: procRaw,
            BootId: bootId);
    }

    private static string ResolvePlanDisplayName(Guid? guid, string? rawFallback, Func<Guid, string?>? planNameResolver)
    {
        if (guid is { } g)
        {
            var resolved = planNameResolver?.Invoke(g);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }

            var match = PowerBroadcastConstants.StandardWindowsPlans.FirstOrDefault(p => p.Guid == g);
            if (match.Guid != Guid.Empty)
            {
                return match.Name;
            }

            return "Custom power plan";
        }

        return !string.IsNullOrWhiteSpace(rawFallback) ? rawFallback : "Unknown plan";
    }

    private static DateTimeOffset? TryParseIsoUtc(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            text.Trim(),
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var dto)
            ? dto
            : null;
    }

    private static string FormatSimpleSpan(TimeSpan dur)
    {
        if (dur.TotalHours >= 1) return $"{(int)dur.TotalHours}h {dur.Minutes}m";
        if (dur.TotalMinutes >= 1) return $"{(int)dur.TotalMinutes}m";
        return $"{Math.Max(0, dur.Seconds)}s";
    }

    public static IReadOnlyDictionary<string, string> ParseEventData(string? eventXml)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(eventXml))
        {
            return dict;
        }

        try
        {
            var doc = XDocument.Parse(eventXml);
            var index = 0;
            foreach (var elem in doc.Descendants().Where(e => e.Name.LocalName == "Data"))
            {
                index++;
                var name = elem.Attribute("Name")?.Value;
                var val = elem.Value?.Trim();
                if (string.IsNullOrEmpty(val))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(name))
                {
                    dict[name] = val;
                }
                else
                {
                    dict[$"param{index}"] = val;
                }
            }
        }
        catch
        {
            // Ignore malformed XML gracefully and fall back to Description
        }

        return dict;
    }

    private static string? GetFirstNonEmpty(IReadOnlyDictionary<string, string> data, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (data.TryGetValue(k, out var val) && !string.IsNullOrWhiteSpace(val))
            {
                return val.Trim();
            }
        }
        return null;
    }
}
