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
    [InlineData("VLC media player", "a media player")]
    [InlineData("PotPlayer", "a media player")]
    [InlineData("Opera Internet Browser", "a web browser")]
    [InlineData("Macrium Reflect Backup", "a backup tool")]
    [InlineData("Microsoft OneDrive Sync Service", "a file sync tool")]
    [InlineData("Google Update Setup", "an installer or updater")]
    [InlineData("Windows PowerShell", "a script or command-line tool that's running")]
    [InlineData("Host Process for Windows Services", "a background service or helper")]
    [InlineData("Hue Sync", null)]
    [InlineData("Windows Security notification icon", null)]
    [InlineData("Windows Shell Experience Host", null)]
    [InlineData("Spotify Launcher", null)]
    [InlineData("Visual Studio Code", null)]
    [InlineData("Discord", null)]
    [InlineData(null, null)]
    public void Descriptions_GiveAnEducatedGuessAtWhatKindOfProgramItIs(string? description, string? expected)
    {
        Assert.Equal(expected, HeuristicAutoSleepEvaluator.KindFromDescription(description));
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
