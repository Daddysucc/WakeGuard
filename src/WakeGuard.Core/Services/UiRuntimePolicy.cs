using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Tracks minimized/hidden-to-tray UI suspension and surfaces clear manual override
/// precedence notices when manual modes override Heuristic Auto-Sleep.
/// </summary>
public sealed class UiRuntimePolicy
{
    public bool IsWindowVisible { get; private set; } = true;
    public bool IsWindowMinimized { get; private set; }
    public bool ShouldRunUiUpdates => IsWindowVisible && !IsWindowMinimized;

    public bool UpdateWindowState(bool isVisible, bool isMinimized, out bool becameActive)
    {
        var prev = ShouldRunUiUpdates;
        IsWindowVisible = isVisible;
        IsWindowMinimized = isMinimized;
        var next = ShouldRunUiUpdates;
        becameActive = !prev && next;
        return prev != next;
    }

    public static string? GetManualOverridePrecedenceNotice(SleepControlMode mode) =>
        mode switch
        {
            SleepControlMode.KeepAwake =>
                "Manual override active: Keep Awake is holding the PC awake and takes precedence over Heuristic Auto-Sleep.",
            SleepControlMode.AutoSleep =>
                "Manual override active: Auto-Sleep Guard is enforcing fixed idle timers instead of Heuristic Auto-Sleep.",
            _ => null
        };
}
