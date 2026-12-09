using System.Net;
using System.Text.Json;

namespace WakeGuard.Core.Services;

/// <summary>
/// How often to check GitHub for a newer stable WakeGuard release when automatic checks are enabled.
/// </summary>
public enum UpdateCheckFrequency
{
    Daily,
    Weekly,
    EveryTwoWeeks
}

/// <summary>
/// A downloadable file attached to a GitHub release, including its GitHub-computed SHA-256 digest when available.
/// </summary>
public sealed record ReleaseAsset(string Name, Uri DownloadUrl, long Size, string? Sha256)
{
    public ReleaseAsset(string name, string downloadUrl, long size, string? sha256)
        : this(name, new Uri(downloadUrl, UriKind.Absolute), size, sha256)
    {
    }

    /// <summary>
    /// Parses a GitHub release asset digest formatted as <c>sha256:&lt;64 hex chars&gt;</c>.
    /// </summary>
    public static string? TryParseSha256Digest(string? digest)
    {
        const string prefix = "sha256:";

        if (digest is null
            || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || digest.Length != prefix.Length + 64)
        {
            return null;
        }

        var hex = digest[prefix.Length..];
        foreach (var c in hex)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return null;
            }
        }

        return hex.ToLowerInvariant();
    }
}

/// <summary>
/// A published, stable GitHub release newer than the currently running version.
/// </summary>
public sealed record Release(Version Version, string? Notes, IReadOnlyList<ReleaseAsset> Assets);

/// <summary>
/// Queries the GitHub Releases API to detect newer stable WakeGuard releases.
/// </summary>
public static class UpdateCheck
{
    public static TimeSpan IntervalOf(UpdateCheckFrequency frequency) =>
        frequency switch
        {
            UpdateCheckFrequency.Daily => TimeSpan.FromDays(1),
            UpdateCheckFrequency.EveryTwoWeeks => TimeSpan.FromDays(14),
            _ => TimeSpan.FromDays(7)
        };

    public static bool IsDue(DateTimeOffset? lastCheckTime, UpdateCheckFrequency frequency, DateTimeOffset now) =>
        IsDue(lastCheckTime, now, IntervalOf(frequency));

    public static bool IsDue(DateTimeOffset? lastCheckTime, DateTimeOffset now, TimeSpan interval) =>
        lastCheckTime is not { } at || now - at >= interval || now < at;

    public static bool IsKnownUpdatePending(string? knownVersion, Version currentVersion) =>
        TryParseVersion(knownVersion) is { } version && version > Normalize(currentVersion);

    /// <summary>
    /// Parses a stable release tag such as <c>v1.2.3</c> or <c>1.2</c>.
    /// Rejects non-numeric and prerelease/build-suffixed tags (<c>-beta</c>, <c>+meta</c>).
    /// </summary>
    public static Version? TryParseVersion(string? tagName)
    {
        if (string.IsNullOrWhiteSpace(tagName))
        {
            return null;
        }

        var value = tagName.Trim().TrimStart('v', 'V');
        if (value.Length == 0 || value.IndexOfAny(['-', '+']) >= 0)
        {
            return null;
        }

        foreach (var ch in value)
        {
            if (ch != '.' && !char.IsAsciiDigit(ch))
            {
                return null;
            }
        }

        return Version.TryParse(value, out var parsed) ? Normalize(parsed) : null;
    }

    internal static Version Normalize(Version version) =>
        new(version.Major, Math.Max(version.Minor, 0), Math.Max(version.Build, 0));

    public static Version? TryGetNewerVersion(JsonElement release, Version currentVersion)
    {
        if (release.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (IsTrue(release, "draft") || IsTrue(release, "prerelease"))
        {
            return null;
        }

        var tag = TryGetString(release, "tag_name");
        return TryParseVersion(tag) is { } version && version > Normalize(currentVersion)
            ? version
            : null;
    }

    public static Release? ParseLatestRelease(string json, Version currentVersion)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        return ParseLatestRelease(doc.RootElement, currentVersion);
    }

    public static Release? ParseLatestRelease(JsonElement release, Version currentVersion)
    {
        if (TryGetNewerVersion(release, currentVersion) is not { } version)
        {
            return null;
        }

        var assets = new List<ReleaseAsset>();

        if (release.TryGetProperty("assets", out var assetsJson) && assetsJson.ValueKind == JsonValueKind.Array)
        {
            foreach (var assetJson in assetsJson.EnumerateArray())
            {
                if (assetJson.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = TryGetString(assetJson, "name");
                var url = TryGetString(assetJson, "browser_download_url");

                if (string.IsNullOrWhiteSpace(name)
                    || !Uri.TryCreate(url, UriKind.Absolute, out var downloadUrl)
                    || !assetJson.TryGetProperty("size", out var sizeJson)
                    || !sizeJson.TryGetInt64(out var size)
                    || size <= 0)
                {
                    continue;
                }

                assets.Add(new ReleaseAsset(
                    name,
                    downloadUrl,
                    size,
                    ReleaseAsset.TryParseSha256Digest(TryGetString(assetJson, "digest"))));
            }
        }

        var notes = TryGetString(release, "body");
        return new Release(version, string.IsNullOrWhiteSpace(notes) ? null : notes, assets);
    }

    public static Task<Release?> CheckAsync(
        string latestReleaseApiUrl,
        Version currentVersion,
        CancellationToken cancellationToken = default) =>
        CheckAsync(AppHttp.Client, latestReleaseApiUrl, currentVersion, cancellationToken);

    public static async Task<Release?> CheckAsync(
        HttpClient httpClient,
        string latestReleaseApiUrl,
        Version currentVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(latestReleaseApiUrl);

        using var response = await httpClient.GetAsync(latestReleaseApiUrl, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return ParseLatestRelease(doc.RootElement, currentVersion);
    }

    private static bool IsTrue(JsonElement json, string propertyName) =>
        json.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? TryGetString(JsonElement json, string propertyName) =>
        json.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
