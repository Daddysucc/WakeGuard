using System.Net;
using System.Net.Http.Headers;
using System.Reflection;

namespace WakeGuard.Core.Services;

/// <summary>
/// Shared HTTP client configuration for WakeGuard update checks and GitHub release downloads.
/// </summary>
public static class AppHttp
{
    public static HttpClient Client { get; } = CreateClient(GetDefaultUserAgent());

    public static HttpClient CreateClient(string userAgent)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.All
        };

        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static string GetDefaultUserAgent()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        var versionStr = v is not null
            ? $"{v.Major}.{Math.Max(v.Minor, 0)}.{Math.Max(v.Build, 0)}"
            : "1.0.0";
        return $"WakeGuard/{versionStr}";
    }
}
