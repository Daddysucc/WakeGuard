using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class UpdateServicesTests : IDisposable
{
    private readonly string _tempDir;

    public UpdateServicesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"wakeguard-update-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("V2.4", 2, 4, 0)]
    [InlineData(" 3.0.1 ", 3, 0, 1)]
    public void TryParseVersion_AcceptsStableReleaseTags(string tag, int major, int minor, int build)
    {
        var parsed = UpdateCheck.TryParseVersion(tag);
        Assert.Equal(new Version(major, minor, build), parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("v1.2.3-beta")]
    [InlineData("1.0.0+build12")]
    [InlineData("release-next")]
    public void TryParseVersion_RejectsPrereleaseAndInvalidTags(string? tag)
    {
        Assert.Null(UpdateCheck.TryParseVersion(tag));
    }

    [Fact]
    public void IsDue_EvaluatesNullElapsedAndClockRollbackProperly()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        Assert.True(UpdateCheck.IsDue(null, UpdateCheckFrequency.Weekly, now));
        Assert.False(UpdateCheck.IsDue(now.AddHours(-23), UpdateCheckFrequency.Daily, now));
        Assert.True(UpdateCheck.IsDue(now.AddHours(-24), UpdateCheckFrequency.Daily, now));
        Assert.False(UpdateCheck.IsDue(now.AddDays(-6), UpdateCheckFrequency.Weekly, now));
        Assert.True(UpdateCheck.IsDue(now.AddDays(-7), UpdateCheckFrequency.Weekly, now));
        Assert.False(UpdateCheck.IsDue(now.AddDays(-13), UpdateCheckFrequency.EveryTwoWeeks, now));
        Assert.True(UpdateCheck.IsDue(now.AddDays(-14), UpdateCheckFrequency.EveryTwoWeeks, now));
        Assert.True(UpdateCheck.IsDue(now.AddDays(1), UpdateCheckFrequency.Weekly, now));
    }

    [Fact]
    public void ParseLatestRelease_ParsesNewerStableReleaseWithSha256AndSkipsDraftPrereleaseOrOlder()
    {
        var digest = new string('a', 64);
        var validJson = $$"""
        {
          "tag_name": "v1.2.0",
          "draft": false,
          "prerelease": false,
          "body": "## Highlights\n- Faster polls\n\n**Full Changelog**: https://github.com/Daddysucc/WakeGuard/compare/v1.0.0...v1.2.0",
          "assets": [
            {
              "name": "WakeGuard.win-x64.exe",
              "browser_download_url": "https://github.com/Daddysucc/WakeGuard/releases/download/v1.2.0/WakeGuard.win-x64.exe",
              "size": 123456,
              "digest": "sha256:{{digest}}"
            },
            {
              "name": "bad-digest.exe",
              "browser_download_url": "https://github.com/Daddysucc/WakeGuard/releases/download/v1.2.0/bad.exe",
              "size": 100,
              "digest": "md5:1234"
            }
          ]
        }
        """;

        var parsed = UpdateCheck.ParseLatestRelease(validJson, new Version(1, 0, 0));
        Assert.NotNull(parsed);
        Assert.Equal(new Version(1, 2, 0), parsed.Version);
        Assert.Equal(2, parsed.Assets.Count);
        Assert.Equal(digest, parsed.Assets[0].Sha256);
        Assert.Null(parsed.Assets[1].Sha256);

        Assert.Null(UpdateCheck.ParseLatestRelease(validJson, new Version(1, 2, 0)));
        Assert.Null(UpdateCheck.ParseLatestRelease(validJson.Replace("\"draft\": false", "\"draft\": true"), new Version(1, 0, 0)));
        Assert.Null(UpdateCheck.ParseLatestRelease(validJson.Replace("\"prerelease\": false", "\"prerelease\": true"), new Version(1, 0, 0)));
    }

    [Fact]
    public void UpdatePackage_TryGetAssetNameAndCanDownload_ValidateStrictly()
    {
        Assert.Equal("WakeGuard.win-x64.exe", UpdatePackage.TryGetAssetName("WakeGuard", Architecture.X64));
        Assert.Equal("WakeGuard.win-arm64.exe", UpdatePackage.TryGetAssetName("WakeGuard", Architecture.Arm64));
        Assert.Equal("WakeGuard-Installer.win-x64.exe", UpdatePackage.TryGetAssetName("WakeGuard", isInstaller: true, Architecture.X64));
        Assert.Equal("WakeGuard-Installer.win-arm64.exe", UpdatePackage.TryGetAssetName("WakeGuard", isInstaller: true, Architecture.Arm64));

        var sha = new string('b', 64);
        var valid = new ReleaseAsset(
            "WakeGuard.win-x64.exe",
            "https://github.com/Daddysucc/WakeGuard/releases/download/v1.1.0/WakeGuard.win-x64.exe",
            512,
            sha);

        Assert.True(UpdatePackage.CanDownload(valid));
        Assert.False(UpdatePackage.CanDownload(valid with { DownloadUrl = new Uri("http://github.com/file.exe") }));
        Assert.False(UpdatePackage.CanDownload(valid with { DownloadUrl = new Uri("https://example.com/file.exe") }));
        Assert.False(UpdatePackage.CanDownload(valid with { Sha256 = null }));
        Assert.False(UpdatePackage.CanDownload(valid with { Size = 0 }));

        var release = new Release(new Version(1, 1, 0), null, [valid]);
        Assert.Same(valid, UpdatePackage.TryFindAsset(release, "wakeguard.win-x64.exe"));
        Assert.Null(UpdatePackage.TryFindAsset(release, "WakeGuard.win-arm64.exe"));
    }

    [Fact]
    public async Task UpdatePackage_DownloadAsync_VerifiesSha256AndCleansUpOnMismatchOrOverflow()
    {
        var payload = Encoding.UTF8.GetBytes("WakeGuard signed-like binary payload for testing");
        var sha = Convert.ToHexStringLower(SHA256.HashData(payload));
        var url = "https://github.com/Daddysucc/WakeGuard/releases/download/v1.1.0/WakeGuard.win-x64.exe";

        using var okClient = new HttpClient(new StubHttpHandler(payload));
        var validAsset = new ReleaseAsset("WakeGuard.win-x64.exe", url, payload.Length, sha);
        var destOk = Path.Combine(_tempDir, "ok.exe.new");

        var progressValues = new List<double>();
        var progress = new SyncProgress(progressValues.Add);
        await UpdatePackage.DownloadAsync(okClient, validAsset, destOk, progress);

        Assert.True(File.Exists(destOk));
        Assert.True(await UpdatePackage.IsIntactAsync(destOk, validAsset));
        Assert.NotEmpty(progressValues);
        Assert.Equal(1.0, progressValues[^1]);

        var badHashAsset = validAsset with { Sha256 = new string('f', 64) };
        var destBadHash = Path.Combine(_tempDir, "bad-hash.exe.new");
        await Assert.ThrowsAsync<InvalidDataException>(() => UpdatePackage.DownloadAsync(okClient, badHashAsset, destBadHash));
        Assert.False(File.Exists(destBadHash));

        var smallSizeAsset = validAsset with { Size = payload.Length - 5 };
        var destOverflow = Path.Combine(_tempDir, "overflow.exe.new");
        await Assert.ThrowsAsync<InvalidDataException>(() => UpdatePackage.DownloadAsync(okClient, smallSizeAsset, destOverflow));
        Assert.False(File.Exists(destOverflow));
    }

    [Fact]
    public void ReleaseNotes_ToPlainTextAndGetChangesBetween_FormatChangelogRangeCleanly()
    {
        const string rawNotes = """
            ### Highlights
            - Added **SHA-256** verification for `UpdatePackage`.
            - Fixed [Timeline](https://example.com) ordering.

            **Full Changelog**: https://github.com/Daddysucc/WakeGuard/compare/v1.0.0...v1.1.0
            """;

        var plain = ReleaseNotes.ToPlainText(rawNotes);
        Assert.Contains("Highlights", plain, StringComparison.Ordinal);
        Assert.Contains("• Added SHA-256 verification for UpdatePackage.", plain, StringComparison.Ordinal);
        Assert.Contains("• Fixed Timeline ordering.", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("Full Changelog", plain, StringComparison.Ordinal);

        const string changelog = """
            # Changelog

            ## 1.2.0
            - Added ARM64 auto-update assets.

            ## 1.1.0
            - Added in-app GitHub updater.

            ## 1.0.0
            - Initial release.
            """;

        var diff = ReleaseNotes.GetChangesBetween(changelog, new Version(1, 0, 0), new Version(1, 2, 0));
        Assert.NotNull(diff);
        Assert.Contains("New in v1.2.0", diff, StringComparison.Ordinal);
        Assert.Contains("Added ARM64 auto-update assets.", diff, StringComparison.Ordinal);
        Assert.Contains("New in v1.1.0", diff, StringComparison.Ordinal);
        Assert.DoesNotContain("Initial release.", diff, StringComparison.Ordinal);
    }

    private sealed class SyncProgress(Action<double> onReport) : IProgress<double>
    {
        public void Report(double value) => onReport(value);
    }

    private sealed class StubHttpHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            };
            return Task.FromResult(response);
        }
    }
}
