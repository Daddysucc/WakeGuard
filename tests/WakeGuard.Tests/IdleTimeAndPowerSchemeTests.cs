using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;

namespace WakeGuard.Tests;

public sealed class IdleTimeAndPowerSchemeTests
{
    [Fact]
    public void ComputeIdleDuration_Handles_UInt32_Wraparound_Across_49Point7_Days()
    {
        uint lastInputTick = uint.MaxValue - 4_999; // 5 seconds before wraparound
        uint currentTick = 5_000;                  // 5 seconds after wraparound (total 10s = 10,000 ms)

        var idle = Win32IdleTimeProvider.ComputeIdleDuration(currentTick, lastInputTick);
        Assert.Equal(TimeSpan.FromSeconds(10), idle);
    }

    [Fact]
    public void ClampToLastResume_Clamps_Stale_InputIdle_After_S3_Or_Wol_Wake()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 30, TimeSpan.Zero);
        var resumedAt = now - TimeSpan.FromSeconds(30); // Woke 30s ago
        var rawIdle = TimeSpan.FromHours(8);            // Last user input was 8h ago before sleep

        var (effective, clamped) = Win32IdleTimeProvider.ClampToLastResume(rawIdle, now, resumedAt);

        Assert.True(clamped);
        Assert.Equal(TimeSpan.FromSeconds(30), effective);
    }

    [Fact]
    public void ClampToLastResume_Keeps_RawIdle_When_Shorter_Than_TimeSinceResume()
    {
        var now = new DateTimeOffset(2026, 12, 7, 13, 0, 0, TimeSpan.Zero);
        var resumedAt = now - TimeSpan.FromHours(1);
        var rawIdle = TimeSpan.FromMinutes(2);

        var (effective, clamped) = Win32IdleTimeProvider.ClampToLastResume(rawIdle, now, resumedAt);

        Assert.False(clamped);
        Assert.Equal(TimeSpan.FromMinutes(2), effective);
    }

    [Fact]
    public void ActivePowerPlanInfo_Treats_Zero_As_Never()
    {
        var customPlan = new ActivePowerPlanInfo(
            TestSeedFixtures.TestCustomSchemeGuid,
            "Custom High Performance",
            DisplayTimeoutSeconds: 0,
            SleepTimeoutSeconds: 0);

        Assert.True(customPlan.IsDisplayTimeoutNever);
        Assert.True(customPlan.IsSleepTimeoutNever);
    }
}
