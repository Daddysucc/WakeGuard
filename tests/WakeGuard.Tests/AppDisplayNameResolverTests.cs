using WakeGuard.Core.Interop;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class AppDisplayNameResolverTests
{
    [Theory]
    [InlineData("Microsoft Edge", "Microsoft Edge", "msedge", "Microsoft Edge")]
    [InlineData("HandBrake 1.8.0", "HandBrake", "handbrake", "HandBrake")]
    [InlineData("Foo Tool (64-bit)", null, "foo", "Foo Tool")]
    [InlineData("Bar App x64", null, "bar", "Bar App")]
    [InlineData("", "OBS Studio", "obs64", "OBS Studio")]
    [InlineData("obs64.exe", "OBS Studio", "obs64", "OBS Studio")]
    [InlineData("Windows PowerShell 5.1", "Microsoft® Windows® Operating System", "powershell", "Windows PowerShell")]
    [InlineData("", "Microsoft® Windows® Operating System", "SearchHost", null)]
    [InlineData("WidgetService.exe", "Widgets Platform Runtime", "WidgetService", "Widgets Platform Runtime")]
    [InlineData("Contoso™ Sync", null, "csync", "Contoso Sync")]
    [InlineData("1.2.3", null, "x", null)]
    [InlineData("A description so long that nobody would want to read it in a table cell", null, "x", null)]
    [InlineData(null, null, "x", null)]
    public void Clean_PicksAReadableNameFromVersionInfo(string? description, string? product, string key, string? expected)
    {
        Assert.Equal(expected, AppDisplayNameResolver.Clean(description, product, key));
    }

    [Theory]
    [InlineData(@"C:\Program Files\HandBrake\HandBrake.exe", "HandBrake")]
    [InlineData("Spotify.exe", "Spotify")]
    [InlineData("\"obs64.exe\"", "obs64")]
    [InlineData(null, "an app")]
    public void WithoutLookups_AppsShowByTheirProgramName(string? process, string expected)
    {
        // Lookups are off outside the app, so tests never depend on what's running
        Assert.Equal(expected, HeuristicAutoSleepEvaluator.FriendlyAppName(process));
    }
}
