using System.Text.Json;
using System.Text.Json.Serialization;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Seed;

public sealed record SeedPowerOverride(
    CallerType CallerType,
    string ExactRawName,
    PowerRequestTypeFlags RequestTypes,
    DateTimeOffset DateAddedUtc,
    string Note);

public sealed record SeedManagedPowerSetting(
    string SettingKey,
    ManagedSettingCategory Category,
    string ScopeId,
    string DisplayName,
    string DesiredValue,
    string OriginalValue,
    bool IsLocked = false,
    string? LockReason = null);

public sealed record SeedExternalNote(
    string NoteKey,
    string Title,
    string Content);

/// <summary>
/// Portable external seed profile loaded from <c>seed.json</c> (no machine-specific data is embedded in binaries).
/// </summary>
public sealed record SeedProfile(
    int SchemaVersion,
    string? ProfileName,
    IReadOnlyList<SeedPowerOverride> PowerRequestOverrides,
    IReadOnlyList<SeedManagedPowerSetting> ManagedPowerSettings,
    IReadOnlyList<SeedExternalNote> ExternalNotes)
{
    public static SeedProfile Empty { get; } = new(1, null, [], [], []);
}

public sealed record SeedProfileLoadResult(
    SeedProfile? Profile,
    string? SourcePath,
    string? ErrorMessage)
{
    public bool Found => Profile is not null;
}

/// <summary>
/// Serializes and parses <see cref="PowerRequestTypeFlags"/> as clean comma/space-separated tokens
/// (e.g. <c>"DISPLAY, SYSTEM"</c>) or string arrays in <c>seed.json</c>.
/// </summary>
public sealed class PowerRequestTypeFlagsJsonConverter : JsonConverter<PowerRequestTypeFlags>
{
    public override PowerRequestTypeFlags Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return PowerRequestTypeHelper.ParseFlags(reader.GetString());
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var intVal))
        {
            return (PowerRequestTypeFlags)intVal;
        }

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var flags = PowerRequestTypeFlags.None;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    return flags;
                }

                if (reader.TokenType == JsonTokenType.String
                    && PowerRequestTypeHelper.TryParseToken(reader.GetString(), out var flag))
                {
                    flags |= flag;
                }
            }
        }

        throw new JsonException("Expected string, string array, or integer for PowerRequestTypeFlags.");
    }

    public override void Write(Utf8JsonWriter writer, PowerRequestTypeFlags value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(PowerRequestTypeHelper.FormatFlags(value).Replace(",", ", "));
    }
}
