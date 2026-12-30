using System.Text.RegularExpressions;

namespace WakeGuard.Core.Services;

/// <summary>
/// Recognises wakes caused by a scheduled task's wake timer and recovers which task set it, so a repeat ghost-waker
/// can be tracked (and temporarily stopped from waking the PC) per task instead of as one generic "wake timer".
/// </summary>
public static partial class WakeTimerSource
{
    public const string Prefix = "Wake timer: ";

    // Power-Troubleshooter / powercfg text:
    // English: "Windows will execute 'NT TASK\Microsoft\Windows\...\Reboot_AC' scheduled task that requested waking the computer."
    // Locale-independent: any quoted or unquoted "NT TASK\..." token.
    [GeneratedRegex(@"'(?:NT TASK\\)?(?<task>[^']+)'\s+scheduled task", RegexOptions.IgnoreCase)]
    private static partial Regex EnglishTaskRegex();

    [GeneratedRegex(@"['""„“«「]\s*NT TASK\\(?<task>[^'""“”»」\r\n]+?)\s*['""“”»」]", RegexOptions.IgnoreCase)]
    private static partial Regex QuotedNtTaskRegex();

    [GeneratedRegex(@"\bNT TASK\\(?<task>[^\s'""“”»」\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex UnquotedNtTaskRegex();

    public static bool IsWakeTimer(string? source) =>
        !string.IsNullOrWhiteSpace(source)
        && (source.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            || source.Contains("wake timer", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith("Timer", StringComparison.OrdinalIgnoreCase));

    /// <summary>The task path ("\Folder\Name") named in wake-event text, if any.</summary>
    public static string? TryExtractTaskPath(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = EnglishTaskRegex().Match(text);
        if (!match.Success)
        {
            match = QuotedNtTaskRegex().Match(text);
        }
        if (!match.Success)
        {
            match = UnquotedNtTaskRegex().Match(text);
        }
        if (!match.Success)
        {
            return null;
        }

        var task = match.Groups["task"].Value.Trim();
        if (task.Length == 0)
        {
            return null;
        }

        return task.StartsWith('\\') ? task : "\\" + task;
    }

    /// <summary>The task path of a source built by <see cref="Describe"/>, or null for any other source.</summary>
    public static string? TryGetTaskPath(string? source) =>
        source is not null && source.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? source[Prefix.Length..].Trim() is { Length: > 0 } path ? path : null
            : null;

    /// <summary>"Wake timer: \Folder\Task" when the wake was a wake timer and its task is named; otherwise the source unchanged.</summary>
    public static string Describe(string wakeSource, string? details)
    {
        if (!IsWakeTimer(wakeSource) || wakeSource.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return wakeSource;
        }

        return TryExtractTaskPath(details) is { } task ? Prefix + task : wakeSource;
    }

    /// <summary>Splits "\Folder\Sub\Name" into ("\Folder\Sub\", "Name") as Get-ScheduledTask expects.</summary>
    public static (string Folder, string Name)? SplitTaskPath(string? taskPath)
    {
        if (string.IsNullOrWhiteSpace(taskPath))
        {
            return null;
        }

        var path = taskPath.Trim();
        if (!path.StartsWith('\\'))
        {
            path = "\\" + path;
        }

        var idx = path.LastIndexOf('\\');
        var name = path[(idx + 1)..];
        return name.Length == 0 ? null : (path[..(idx + 1)], name);
    }
}
