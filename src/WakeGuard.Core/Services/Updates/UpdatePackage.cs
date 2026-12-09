using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace WakeGuard.Core.Services;

/// <summary>
/// Resolves, downloads, and SHA-256-verifies single-file portable WakeGuard release packages from GitHub.
/// </summary>
public static class UpdatePackage
{
    public static string? TryGetRuntimeId(Architecture architecture) =>
        architecture switch
        {
            Architecture.X64 => "win-x64",
            Architecture.Arm64 => "win-arm64",
            Architecture.X86 => "win-x86",
            _ => null
        };

    /// <summary>
    /// Gets the release asset name, e.g. <c>WakeGuard.win-x64.exe</c> (portable) or
    /// <c>WakeGuard-Installer.win-x64.exe</c> (installer), or <c>null</c> for unreleased architectures.
    /// </summary>
    public static string? TryGetAssetName(string appName, Architecture architecture) =>
        TryGetAssetName(appName, isInstaller: false, architecture);

    public static string? TryGetAssetName(string appName, bool isInstaller, Architecture architecture)
    {
        if (string.IsNullOrWhiteSpace(appName))
        {
            return null;
        }

        return TryGetRuntimeId(architecture) is { } rid
            ? isInstaller
                ? $"{appName}-Installer.{rid}.exe"
                : $"{appName}.{rid}.exe"
            : null;
    }

    public static ReleaseAsset? TryFindAsset(Release release, string assetName)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (string.IsNullOrWhiteSpace(assetName))
        {
            return null;
        }

        return release.Assets.FirstOrDefault(a =>
            string.Equals(a.Name, assetName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Ensures the asset is hosted on <c>https://github.com</c>, has a positive byte size,
    /// and carries a GitHub-supplied SHA-256 digest.
    /// </summary>
    public static bool CanDownload(ReleaseAsset asset) =>
        asset is not null
        && asset.DownloadUrl.IsAbsoluteUri
        && string.Equals(asset.DownloadUrl.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.Equals(asset.DownloadUrl.Host, "github.com", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(asset.Sha256)
        && asset.Sha256.Length == 64
        && asset.Size > 0;

    public static async Task<bool> IsIntactAsync(
        string filePath,
        ReleaseAsset asset,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath)
            || asset is null
            || string.IsNullOrWhiteSpace(asset.Sha256)
            || asset.Size <= 0
            || !File.Exists(filePath))
        {
            return false;
        }

        byte[] expectedHash;
        try
        {
            expectedHash = Convert.FromHexString(asset.Sha256);
        }
        catch (FormatException)
        {
            return false;
        }

        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != asset.Size)
        {
            return false;
        }

        var actualHash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return actualHash.Length == expectedHash.Length
               && CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    public static Task DownloadAsync(
        ReleaseAsset asset,
        string destinationFilePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) =>
        DownloadAsync(AppHttp.Client, asset, destinationFilePath, progress, cancellationToken);

    public static async Task DownloadAsync(
        HttpClient httpClient,
        ReleaseAsset asset,
        string destinationFilePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFilePath);

        if (!CanDownload(asset))
        {
            throw new InvalidOperationException($"The asset '{asset.Name}' cannot be verified for download.");
        }

        try
        {
            var dir = Path.GetDirectoryName(destinationFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using (var response = await httpClient.GetAsync(
                       asset.DownloadUrl,
                       HttpCompletionOption.ResponseHeadersRead,
                       cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();

                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var destination = new FileStream(
                    destinationFilePath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None);

                var buffer = new byte[81920];
                var totalRead = 0L;

                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    totalRead += read;
                    if (totalRead > asset.Size)
                    {
                        throw new InvalidDataException($"Downloaded payload for '{asset.Name}' exceeded declared size ({asset.Size} bytes).");
                    }

                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    progress?.Report(Math.Clamp((double)totalRead / asset.Size, 0d, 1d));
                }
            }

            if (!await IsIntactAsync(destinationFilePath, asset, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidDataException($"Downloaded file '{asset.Name}' failed size or SHA-256 verification.");
            }
        }
        catch
        {
            TryDelete(destinationFilePath);
            throw;
        }
    }

    private static void TryDelete(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch
        {
            // Best effort cleanup
        }
    }
}
