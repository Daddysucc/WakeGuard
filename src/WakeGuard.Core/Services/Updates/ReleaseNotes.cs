using System.Text;
using System.Text.RegularExpressions;

namespace WakeGuard.Core.Services;

/// <summary>
/// Converts Markdown release notes and changelogs into clean plain text for UI display.
/// </summary>
public static partial class ReleaseNotes
{
    public static string ToPlainText(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var blocks = new List<string>();
        var headings = new HashSet<int>();
        var current = new StringBuilder();

        void EndBlock()
        {
            if (current.Length > 0)
            {
                blocks.Add(current.ToString());
                current.Clear();
            }
        }

        foreach (var rawLine in markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = rawLine.TrimEnd();
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("**Full Changelog**", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Co-Authored-By:", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("What changed in earlier versions", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("<!--", StringComparison.Ordinal))
            {
                EndBlock();
                continue;
            }

            if (trimmed.Length == 0)
            {
                EndBlock();
                continue;
            }

            if (HeadingRegex().Match(trimmed) is { Success: true } heading)
            {
                EndBlock();
                blocks.Add(Inline(heading.Groups[1].Value));
                headings.Add(blocks.Count - 1);
                continue;
            }

            if (ListItemRegex().Match(trimmed) is { Success: true } item)
            {
                EndBlock();
                var indent = line.Length - trimmed.Length >= 2 ? "    " : string.Empty;
                current.Append(indent + "• " + Inline(item.Groups[1].Value));
                continue;
            }

            if (current.Length > 0)
            {
                current.Append(' ');
            }

            current.Append(Inline(trimmed));
        }

        EndBlock();

        var text = new StringBuilder();
        for (var i = 0; i < blocks.Count; i++)
        {
            if (i > 0)
            {
                var isListItem = blocks[i].TrimStart().StartsWith('•');
                var isAfterListItemOrHeading = blocks[i - 1].TrimStart().StartsWith('•') || headings.Contains(i - 1);
                text.Append(isListItem && isAfterListItemOrHeading ? "\n" : "\n\n");
            }

            text.Append(blocks[i]);
        }

        return text.ToString().Trim();
    }

    public static string? GetChangesBetween(
        string changelogMarkdown,
        Version fromVersion,
        Version toVersion,
        string headingFormat = "New in v{0}")
    {
        if (string.IsNullOrWhiteSpace(changelogMarkdown))
        {
            return null;
        }

        var sections = new List<(Version Version, string Text)>();
        Version? version = null;
        var text = new StringBuilder();

        void EndSection()
        {
            if (version is not null && text.ToString().Trim() is { Length: > 0 } content)
            {
                sections.Add((version, content));
            }

            text.Clear();
        }

        foreach (var line in changelogMarkdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                EndSection();
                version = UpdateCheck.TryParseVersion(line[3..]);
                continue;
            }

            if (version is not null)
            {
                text.Append(line).Append('\n');
            }
        }

        EndSection();

        var normalizedFrom = UpdateCheck.Normalize(fromVersion);
        var normalizedTo = UpdateCheck.Normalize(toVersion);
        var changes = new StringBuilder();

        foreach (var (sectionVersion, content) in sections)
        {
            var normalized = UpdateCheck.Normalize(sectionVersion);
            if (normalized <= normalizedFrom || normalized > normalizedTo)
            {
                continue;
            }

            changes
                .Append("### ")
                .Append(string.Format(headingFormat, normalized.ToString(3)))
                .Append("\n\n")
                .Append(content)
                .Append("\n\n");
        }

        return changes.Length > 0 ? ToPlainText(changes.ToString()) : null;
    }

    private static string Inline(string text)
    {
        text = LinkRegex().Replace(text, "$1");
        text = text.Replace("**", string.Empty, StringComparison.Ordinal)
                   .Replace("__", string.Empty, StringComparison.Ordinal)
                   .Replace("`", string.Empty, StringComparison.Ordinal);
        return text.Trim();
    }

    [GeneratedRegex(@"^#{1,6}\s+(.*)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^[-*+]\s+(.*)$")]
    private static partial Regex ListItemRegex();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex LinkRegex();
}
