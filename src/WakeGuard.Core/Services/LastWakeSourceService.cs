using System.Diagnostics.Eventing.Reader;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Events;

namespace WakeGuard.Core.Services;

public sealed record LastWakeInfo(
    DateTimeOffset? WakeTimeUtc,
    string WakeSource,
    string Details,
    string SourceKind);

public interface ILastWakeSourceProvider
{
    Task<LastWakeInfo> GetLastWakeAsync(CancellationToken cancellationToken = default);

    Task<LastWakeInfo> GetLastWakeAsync(DateTimeOffset? resumedAfterUtc, CancellationToken cancellationToken = default) =>
        GetLastWakeAsync(cancellationToken);
}

public static class LastWakeParser
{
    public static LastWakeInfo ParsePowerCfgLastWake(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return new LastWakeInfo(null, "Unknown", "No wake information returned by powercfg /lastwake.", "powercfg");
        }

        var lines = output
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        string? friendlyName = null;
        string? description = null;
        string? type = null;
        string? wakeSourceCount = null;
        string? reason = null;
        var countValues = new List<string>();
        var sectionIndexCount = 0;
        var inSourceSection = false;
        var sourceFields = new List<(string Label, string Value)>();

        foreach (var line in lines)
        {
            if (line.StartsWith("Wake Source Count", StringComparison.OrdinalIgnoreCase))
            {
                wakeSourceCount = ExtractColonValue(line);
                if (wakeSourceCount is not null)
                {
                    countValues.Add(wakeSourceCount);
                }
                continue;
            }

            if (line.StartsWith("Type:", StringComparison.OrdinalIgnoreCase))
            {
                inSourceSection = true;
                type = ExtractColonValue(line);
                if (type is not null) sourceFields.Add(("Type", type));
                continue;
            }

            if (line.StartsWith("Friendly Name:", StringComparison.OrdinalIgnoreCase))
            {
                inSourceSection = true;
                friendlyName = ExtractColonValue(line);
                if (friendlyName is not null) sourceFields.Add(("Friendly Name", friendlyName));
                continue;
            }

            if (line.StartsWith("Description:", StringComparison.OrdinalIgnoreCase))
            {
                inSourceSection = true;
                description = ExtractColonValue(line);
                if (description is not null) sourceFields.Add(("Description", description));
                continue;
            }

            if (line.StartsWith("Owner Supplied Reason:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Reason:", StringComparison.OrdinalIgnoreCase))
            {
                inSourceSection = true;
                // Wake timers: names the scheduled task that set the timer
                reason = ExtractKeyValueAfterColon(line);
                if (reason is not null) sourceFields.Add(("Reason", reason));
                continue;
            }

            if (line.EndsWith("[0]", StringComparison.Ordinal))
            {
                sectionIndexCount++;
                if (sectionIndexCount >= 2)
                {
                    inSourceSection = true;
                }
                continue;
            }

            var colonIdx = line.IndexOfAny([':', '：']);
            if (colonIdx > 0 && colonIdx + 1 < line.Length)
            {
                var label = line[..colonIdx].Trim();
                var value = line[(colonIdx + 1)..].Trim();
                if (value.Length == 0)
                {
                    continue;
                }

                // Skip Windows drive/registry prefixes that happen to contain ':' on non-KV lines.
                if (label.Length == 1 && char.IsLetter(label[0]))
                {
                    continue;
                }

                if (inSourceSection || sectionIndexCount >= 1)
                {
                    inSourceSection = true;
                    sourceFields.Add((label, value));
                    if (reason is null && value.Contains(@"NT TASK\", StringComparison.OrdinalIgnoreCase))
                    {
                        reason = value;
                    }
                    else if (type is null && IsLocalizedTypeLabel(label))
                    {
                        type = value;
                    }
                    else if (friendlyName is null && IsLocalizedFriendlyNameLabel(label))
                    {
                        friendlyName = value;
                    }
                    else if (description is null && IsLocalizedDescriptionLabel(label))
                    {
                        description = value;
                    }
                    else if (reason is null && IsLocalizedReasonLabel(label))
                    {
                        reason = value;
                    }
                }
                continue;
            }

            if (!inSourceSection && sectionIndexCount < 2)
            {
                var dashVal = ExtractDashCountValue(line);
                if (dashVal is not null)
                {
                    countValues.Add(dashVal);
                }
            }
        }

        var allCountsZero = (wakeSourceCount == "0")
            || (sectionIndexCount == 0 && countValues.Count > 0 && countValues.All(v => v == "0"));
        if (allCountsZero && friendlyName is null && description is null && type is null && sourceFields.Count == 0)
        {
            return new LastWakeInfo(null, "None recorded", "Wake History Count - 0 / Wake Source Count - 0", "powercfg");
        }

        // Locale-independent positional fallback when localized labels weren't recognized by name.
        if (friendlyName is null && description is null && sourceFields.Count > 0)
        {
            type ??= sourceFields[0].Value;
            foreach (var (_, value) in sourceFields.Skip(1))
            {
                if (IsPathOrProcessToken(value) || value.Contains(@"NT TASK\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                friendlyName = value;
                break;
            }
        }

        var source = friendlyName ?? description ?? type ?? "Unknown";
        var details = string.Join(" | ", new[] { type, description, friendlyName, reason }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return new LastWakeInfo(null, source, details.Length > 0 ? details : output.Trim(), "powercfg");
    }

    private static string? ExtractColonValue(string line)
    {
        var idx = line.IndexOfAny([':', '：', '-']);
        if (idx < 0 || idx + 1 >= line.Length)
        {
            return null;
        }
        var val = line[(idx + 1)..].Trim();
        return val.Length == 0 ? null : val;
    }

    private static string? ExtractKeyValueAfterColon(string line)
    {
        var idx = line.IndexOfAny([':', '：']);
        if (idx < 0 || idx + 1 >= line.Length)
        {
            return null;
        }
        var val = line[(idx + 1)..].Trim();
        return val.Length == 0 ? null : val;
    }

    private static string? ExtractDashCountValue(string line)
    {
        var idx = line.LastIndexOf('-');
        if (idx < 0 || idx + 1 >= line.Length)
        {
            return null;
        }
        var val = line[(idx + 1)..].Trim();
        return val.Length > 0 && val.All(char.IsAsciiDigit) ? val : null;
    }

    private static bool IsPathOrProcessToken(string value) =>
        value.StartsWith("[", StringComparison.Ordinal)
        || value.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith(@"ACPI\", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith(@"BTH", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase);

    private static bool IsLocalizedTypeLabel(string label) =>
        label.Equals("Typ", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Tipo", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Type", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Тип", StringComparison.OrdinalIgnoreCase)
        || label.Equals("種類", StringComparison.OrdinalIgnoreCase)
        || label.Equals("类型", StringComparison.OrdinalIgnoreCase)
        || label.Equals("類型", StringComparison.OrdinalIgnoreCase)
        || label.Equals("유형", StringComparison.OrdinalIgnoreCase);

    private static bool IsLocalizedFriendlyNameLabel(string label) =>
        label.Equals("Anzeigename", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Nom convivial", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Nombre descriptivo", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Nome descrittivo", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Nome amigável", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Понятное имя", StringComparison.OrdinalIgnoreCase)
        || label.Equals("フレンドリ名", StringComparison.OrdinalIgnoreCase)
        || label.Equals("友好名称", StringComparison.OrdinalIgnoreCase)
        || label.Equals("易記名稱", StringComparison.OrdinalIgnoreCase)
        || label.Equals("이름", StringComparison.OrdinalIgnoreCase);

    private static bool IsLocalizedDescriptionLabel(string label) =>
        label.Equals("Beschreibung", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Description", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Descripción", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Descrizione", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Descrição", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Beschrijving", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Opis", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Описание", StringComparison.OrdinalIgnoreCase)
        || label.Equals("説明", StringComparison.OrdinalIgnoreCase)
        || label.Equals("说明", StringComparison.OrdinalIgnoreCase)
        || label.Equals("說明", StringComparison.OrdinalIgnoreCase)
        || label.Equals("설명", StringComparison.OrdinalIgnoreCase);

    private static bool IsLocalizedReasonLabel(string label) =>
        label.Contains("Grund", StringComparison.OrdinalIgnoreCase)
        || label.Contains("Raison", StringComparison.OrdinalIgnoreCase)
        || label.Contains("Motivo", StringComparison.OrdinalIgnoreCase)
        || label.Contains("Razón", StringComparison.OrdinalIgnoreCase)
        || label.Contains("Reden", StringComparison.OrdinalIgnoreCase)
        || label.Contains("Powód", StringComparison.OrdinalIgnoreCase)
        || label.Contains("Причина", StringComparison.OrdinalIgnoreCase)
        || label.Contains("理由", StringComparison.OrdinalIgnoreCase)
        || label.Contains("原因", StringComparison.OrdinalIgnoreCase)
        || label.Contains("이유", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Queries the most recent <c>Microsoft-Windows-Power-Troubleshooter</c> Event ID 1
/// on demand (startup and S3/WoL resume), falling back to <c>powercfg /lastwake</c>.
/// </summary>
public sealed class WindowsLastWakeSourceProvider : ILastWakeSourceProvider
{
    private readonly IProcessRunner _runner;

    public WindowsLastWakeSourceProvider(IProcessRunner runner)
    {
        _runner = runner;
    }

    public Task<LastWakeInfo> GetLastWakeAsync(CancellationToken cancellationToken = default) =>
        GetLastWakeAsync(resumedAfterUtc: null, cancellationToken);

    public async Task<LastWakeInfo> GetLastWakeAsync(DateTimeOffset? resumedAfterUtc, CancellationToken cancellationToken = default)
    {
        try
        {
            var query = new EventLogQuery(
                "System",
                PathType.LogName,
                "*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and (EventID=1)]]")
            {
                ReverseDirection = true
            };

            using var reader = new EventLogReader(query);
            using var record = reader.ReadEvent();
            if (record is not null)
            {
                var wakeTime = record.TimeCreated is { } dt
                    ? new DateTimeOffset(dt.ToUniversalTime(), TimeSpan.Zero)
                    : (DateTimeOffset?)null;

                var isStaleForCurrentResume = resumedAfterUtc.HasValue
                    && wakeTime.HasValue
                    && wakeTime.Value < resumedAfterUtc.Value.AddSeconds(-20);

                if (!isStaleForCurrentResume)
                {
                    var description = record.FormatDescription() ?? string.Empty;
                    string? xml = null;
                    try { xml = record.ToXml(); } catch { }
                    var wakeSource = SystemEventParser.ExtractPowerTroubleshooterWakeSource(xml, description);
                    return new LastWakeInfo(wakeTime, wakeSource, description.Trim(), "Power-Troubleshooter (Event ID 1)");
                }
            }
        }
        catch
        {
            // Fall through to powercfg /lastwake
        }

        try
        {
            var res = await _runner.RunAsync(new ProcessCommand("powercfg", ["/lastwake"]), cancellationToken).ConfigureAwait(false);
            if (res.IsSuccess)
            {
                return LastWakeParser.ParsePowerCfgLastWake(res.StandardOutput);
            }
        }
        catch
        {
            // Return unknown safely
        }

        return new LastWakeInfo(null, "Unknown", "Could not read wake source.", "None");
    }
}
