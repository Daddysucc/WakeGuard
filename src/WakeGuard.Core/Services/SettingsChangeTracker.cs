using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Turns settings edits into change-log rows. Settings are saved on every edit (a number box saves on each
/// keystroke), so changes are collected per setting and written once edits pause, keeping the value from before the
/// burst. A setting edited back to where it started writes nothing.
/// </summary>
public sealed class SettingsChangeTracker
{
    public static readonly TimeSpan DefaultQuietPeriod = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    // Mode changes already have their own Armed / Disarmed / Started entries; mirrored legacy shared-policy fields
    // are deduplicated in favor of PresenceAndMedia.* and StartupBehavior.
    private static readonly HashSet<string> IgnoredPaths = new(StringComparer.Ordinal)
    {
        "Mode",
        "KeepAwake.StartupMode",
        "Heuristic.SleepAction",
        "Heuristic.PreSleepWarningSeconds",
        "Heuristic.MouseJitterTolerancePx",
        "Heuristic.EnableGameDetection",
        "Heuristic.UnattendedGameFallbackMinutes",
        "Heuristic.GameAltTabGraceSeconds",
        "Heuristic.RespectActiveRdpSession",
        "Heuristic.RdpIdleFallbackMinutes",
        "Heuristic.StreamIdleFallbackMinutes",
        "Heuristic.StreamEndedGraceMinutes",
        "Heuristic.StreamClientIdleMinutes",
        "AutoSleep.SleepAction",
        "AutoSleep.PreSleepWarningSeconds",
        "AutoSleep.MouseJitterTolerancePx",
        "AutoSleep.EnableGameDetection",
        "AutoSleep.UnattendedGameFallbackMinutes",
        "AutoSleep.GameAltTabGraceSeconds",
        "AutoSleep.RespectActiveRdpSession",
        "AutoSleep.RdpIdleFallbackMinutes",
        "AutoSleep.StreamIdleFallbackMinutes",
        "AutoSleep.StreamEndedGraceMinutes",
        "AutoSleep.StreamClientIdleMinutes"
    };

    private static readonly Dictionary<string, string> Acronyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ac"] = "AC", ["Cpu"] = "CPU", ["Gpu"] = "GPU", ["Io"] = "IO", ["Rdp"] = "RDP", ["Ttl"] = "TTL",
        ["Kbps"] = "KB/s", ["Px"] = "px", ["Xinput"] = "XInput", ["Guid"] = "GUID"
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, (string? Old, string? New)> _pending = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    private readonly TimeSpan _quietPeriod;
    private DateTimeOffset _lastEditUtc = DateTimeOffset.MinValue;

    public SettingsChangeTracker(TimeSpan? quietPeriod = null)
    {
        _quietPeriod = quietPeriod ?? DefaultQuietPeriod;
    }

    public bool HasPending
    {
        get { lock (_gate) return _pending.Count > 0; }
    }

    public void Record(IReadOnlyDictionary<string, string?> before, IReadOnlyDictionary<string, string?> after, DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            foreach (var key in before.Keys.Union(after.Keys, StringComparer.Ordinal))
            {
                if (IgnoredPaths.Contains(key))
                {
                    continue;
                }

                before.TryGetValue(key, out var oldValue);
                after.TryGetValue(key, out var newValue);
                if (string.Equals(oldValue, newValue, StringComparison.Ordinal))
                {
                    continue;
                }

                if (_pending.TryGetValue(key, out var existing))
                {
                    if (string.Equals(existing.Old, newValue, StringComparison.Ordinal))
                    {
                        _pending.Remove(key);
                        _order.Remove(key);
                    }
                    else
                    {
                        _pending[key] = (existing.Old, newValue);
                    }
                }
                else
                {
                    _pending[key] = (oldValue, newValue);
                    _order.Add(key);
                }
            }

            _lastEditUtc = nowUtc;
        }
    }

    /// <summary>Returns the settled changes (path, old, new) in the order first edited, and clears them.</summary>
    public IReadOnlyList<(string Path, string? Old, string? New)> TakeSettled(DateTimeOffset nowUtc, bool force = false)
    {
        lock (_gate)
        {
            if (_pending.Count == 0 || (!force && nowUtc - _lastEditUtc < _quietPeriod))
            {
                return [];
            }

            var result = _order.Select(k => (k, _pending[k].Old, _pending[k].New)).ToList();
            _pending.Clear();
            _order.Clear();
            return result;
        }
    }

    /// <summary>Discards any pending un-flushed setting changes (used by Factory Reset).</summary>
    public void ClearPending()
    {
        lock (_gate)
        {
            _pending.Clear();
            _order.Clear();
            _lastEditUtc = DateTimeOffset.MinValue;
        }
    }

    public static Dictionary<string, string?> Flatten(SleepControlSettings settings)
    {
        var map = new Dictionary<string, string?>(StringComparer.Ordinal);
        try
        {
            var node = JsonSerializer.SerializeToNode(settings, JsonOptions);
            FlattenInto(node, string.Empty, map);
        }
        catch
        {
            // Logging must never break saving settings
        }

        return map;
    }

    private static void FlattenInto(JsonNode? node, string path, Dictionary<string, string?> map)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, child) in obj)
                {
                    FlattenInto(child, path.Length == 0 ? name : $"{path}.{name}", map);
                }
                break;
            case JsonArray arr:
                map[path] = arr.All(n => n is JsonValue)
                    ? string.Join(", ", arr.Select(n => n?.ToString()))
                    : arr.ToJsonString();
                break;
            case JsonValue value:
                map[path] = value.ToString();
                break;
            default:
                map[path] = null;
                break;
        }
    }

    /// <summary>"Heuristic.StuckRequestThresholdMinutes" → "Heuristic › Stuck request threshold minutes".</summary>
    public static string FriendlyName(string path)
    {
        var parts = path.Split('.');
        return string.Join(" › ", parts.Select((p, i) => SplitWords(p, sentenceCase: i == parts.Length - 1)));
    }

    private static string SplitWords(string pascal, bool sentenceCase)
    {
        if (string.IsNullOrEmpty(pascal))
        {
            return pascal;
        }

        var sb = new StringBuilder(pascal.Length + 8);
        for (var i = 0; i < pascal.Length; i++)
        {
            var c = pascal[i];
            var startsWord = i > 0 && char.IsUpper(c)
                && (!char.IsUpper(pascal[i - 1]) || (i + 1 < pascal.Length && char.IsLower(pascal[i + 1])));
            if (startsWord)
            {
                sb.Append(' ');
            }

            sb.Append(c);
        }

        var text = sb.ToString();
        if (!sentenceCase)
        {
            return text;
        }

        // Lower-case words after the first, but spell acronyms properly ("Gpu" → "GPU")
        var words = text.Split(' ');
        for (var w = 0; w < words.Length; w++)
        {
            if (Acronyms.TryGetValue(words[w], out var acronym))
            {
                words[w] = acronym;
            }
            else if (w > 0 && words[w].Length > 1 && words[w].Skip(1).All(char.IsLower))
            {
                words[w] = char.ToLower(words[w][0], CultureInfo.InvariantCulture) + words[w][1..];
            }
        }

        return string.Join(' ', words);
    }
}
