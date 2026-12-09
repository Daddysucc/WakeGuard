using System.IO;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class Stage3AvaloniaCoreTests
{
    [Fact]
    public void InputIdleFilter_AllowsStandardPhysicalKeys_AndExcludesToggleImeAndMouseVks()
    {
        Assert.True(InputIdleFilter.IsStandardPhysicalInputVirtualKey(0x41)); // A
        Assert.True(InputIdleFilter.IsStandardPhysicalInputVirtualKey(0x0D)); // Enter
        Assert.True(InputIdleFilter.IsStandardPhysicalInputVirtualKey(0x20)); // Space
        Assert.True(InputIdleFilter.IsStandardPhysicalInputVirtualKey(0x70)); // F1
        Assert.True(InputIdleFilter.IsStandardPhysicalInputVirtualKey(0xA0)); // Left Shift

        Assert.False(InputIdleFilter.IsStandardPhysicalInputVirtualKey(0x14)); // VK_CAPITAL (Caps Lock)
        Assert.False(InputIdleFilter.IsStandardPhysicalInputVirtualKey(0x90)); // VK_NUMLOCK
        Assert.False(InputIdleFilter.IsStandardPhysicalInputVirtualKey(0x91)); // VK_SCROLL
        Assert.False(InputIdleFilter.IsStandardPhysicalInputVirtualKey(0x01)); // VK_LBUTTON
        Assert.False(InputIdleFilter.IsStandardPhysicalInputVirtualKey(0x02)); // VK_RBUTTON
        Assert.False(InputIdleFilter.IsStandardPhysicalInputVirtualKey(0xE5)); // VK_PROCESSKEY
        Assert.False(InputIdleFilter.IsStandardPhysicalInputVirtualKey(0xFF)); // Unassigned
    }

    [Fact]
    public void InputIdleFilter_IsKeyCurrentlyDown_ChecksOnlyMsb()
    {
        Assert.False(InputIdleFilter.IsKeyCurrentlyDown(0));
        Assert.False(InputIdleFilter.IsKeyCurrentlyDown(0x0001)); // volatile LSB noise ignored
        Assert.True(InputIdleFilter.IsKeyCurrentlyDown(unchecked((short)0x8000)));
        Assert.True(InputIdleFilter.IsKeyCurrentlyDown(unchecked((short)0x8001)));
    }

    [Fact]
    public void PhysicalKeyTransitionTracker_OnlyFiresOnFreshPressTransitionOfPhysicalKeys()
    {
        var tracker = new InputIdleFilter.PhysicalKeyTransitionTracker();
        var states = new Dictionary<int, short>
        {
            [0x41] = unchecked((short)0x8000) // A already held before priming
        };

        // Priming pass never counts an already-held key as a fresh press
        Assert.False(tracker.DetectNewKeyDownTransition(vk => states.GetValueOrDefault(vk)));

        // Still held -> no transition
        Assert.False(tracker.DetectNewKeyDownTransition(vk => states.GetValueOrDefault(vk)));

        // LSB 0x0001 noise on another physical key -> ignored
        states[0x42] = 0x0001;
        Assert.False(tracker.DetectNewKeyDownTransition(vk => states.GetValueOrDefault(vk)));

        // Toggle key down transition -> ignored
        states[0x14] = unchecked((short)0x8000); // Caps Lock
        states[0x90] = unchecked((short)0x8000); // Num Lock
        Assert.False(tracker.DetectNewKeyDownTransition(vk => states.GetValueOrDefault(vk)));

        // Genuine fresh physical press (B) -> detected
        states[0x42] = unchecked((short)0x8000);
        Assert.True(tracker.DetectNewKeyDownTransition(vk => states.GetValueOrDefault(vk)));

        // Held B across next poll -> false
        Assert.False(tracker.DetectNewKeyDownTransition(vk => states.GetValueOrDefault(vk)));

        // Release and re-press B -> true again
        states[0x42] = 0;
        Assert.False(tracker.DetectNewKeyDownTransition(vk => states.GetValueOrDefault(vk)));
        states[0x42] = unchecked((short)0x8000);
        Assert.True(tracker.DetectNewKeyDownTransition(vk => states.GetValueOrDefault(vk)));

        // Reset requires re-priming even while B remains down
        tracker.Reset();
        Assert.False(tracker.DetectNewKeyDownTransition(vk => states.GetValueOrDefault(vk)));
    }

    [Fact]
    public void DayCycleProjector_Builds145Samples_MasksFuture_AndMapsLocalGhostWakes()
    {
        var localOffset = TimeSpan.FromHours(-8);
        var today = new DateOnly(2026, 12, 8);
        var nowLocal = new DateTimeOffset(2026, 12, 8, 12, 0, 0, localOffset);

        var segments = new List<TimelineBarSegment>
        {
            new(1.0, 5.0, IsMarker: false, TimelineCategory.SleepResume, "Asleep", "Slept 01:00-05:00"),
            new(8.0, 9.0, IsMarker: false, TimelineCategory.SleepBlocked, "SleepBlocked", "Blocked 08:00-09:00"),
            new(5.0, 5.0, IsMarker: true, TimelineCategory.SleepResume, "WakeMarker", "Woke at 05:00")
        };

        var ghostWakeLocal = new DateTimeOffset(2026, 12, 8, 3, 30, 0, localOffset);
        var ghostWakes = new List<GhostWakeIncident>
        {
            new()
            {
                WakeTimeUtc = ghostWakeLocal.ToUniversalTime(),
                RawWakeSource = "USB Root Hub",
                CanonicalWakeSource = "USB Root Hub",
                EvidenceSummary = "Spurious wake"
            }
        };

        var result = DayCycleProjector.Build(today, segments, ghostWakes, nowLocal);

        Assert.Equal(145, result.Samples.Count);
        Assert.True(result.HasHistory);
        Assert.InRange(result.NowFraction, 0.499, 0.501);
        Assert.Contains(result.Samples, s => s.State == DayCycleState.Sleeping);
        Assert.Contains(result.Samples, s => s.State == DayCycleState.Blocked);
        Assert.True(result.Samples.Last().IsFuture);
        Assert.Equal(DayCycleState.Future, result.Samples.Last().State);

        var gw = Assert.Single(result.GhostWakes);
        Assert.Equal("03:30", gw.TimeText);
        Assert.InRange(gw.HourFraction, 3.49 / 24.0, 3.51 / 24.0);
        Assert.NotEmpty(result.PhaseSegments);
        Assert.NotEmpty(result.Transitions);
    }

    [Fact]
    public void DayCycleProjector_FutureDateMarksAllSamplesFuture()
    {
        var nowLocal = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        var tomorrow = new DateOnly(2026, 12, 9);

        var result = DayCycleProjector.Build(tomorrow, [], [], nowLocal);

        Assert.Equal(145, result.Samples.Count);
        Assert.All(result.Samples, s =>
        {
            Assert.True(s.IsFuture);
            Assert.Equal(DayCycleState.Future, s.State);
        });
        Assert.False(result.HasHistory);
    }

    [Fact]
    public void SleepControlConfigStore_ThemePreference_RoundTripsAndDefaultsToSystem()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wakeguard_theme_test_{Guid.NewGuid():N}.db");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store);

            Assert.Equal(AppThemePreference.System, configStore.LoadThemePreference());

            configStore.SaveThemePreference(AppThemePreference.Light, DateTimeOffset.UtcNow);
            Assert.Equal(AppThemePreference.Light, configStore.LoadThemePreference());

            configStore.SaveThemePreference(AppThemePreference.Dark, DateTimeOffset.UtcNow);
            Assert.Equal(AppThemePreference.Dark, configStore.LoadThemePreference());

            store.SetAppSetting(SleepControlConfigStore.ThemeSettingKey, "unexpected_value", DateTimeOffset.UtcNow);
            Assert.Equal(AppThemePreference.System, configStore.LoadThemePreference());
        }
        finally
        {
            TryDeleteFile(dbPath);
            TryDeleteFile(dbPath + "-wal");
            TryDeleteFile(dbPath + "-shm");
        }
    }

    [Fact]
    public void UiRuntimePolicy_TracksVisibilitySuspensionAndManualOverridePrecedence()
    {
        var policy = new UiRuntimePolicy();
        Assert.True(policy.ShouldRunUiUpdates);

        Assert.True(policy.UpdateWindowState(isVisible: true, isMinimized: true, out var becameActive));
        Assert.False(policy.ShouldRunUiUpdates);
        Assert.False(becameActive);

        Assert.False(policy.UpdateWindowState(isVisible: false, isMinimized: true, out becameActive));
        Assert.False(policy.ShouldRunUiUpdates);
        Assert.False(becameActive);

        Assert.True(policy.UpdateWindowState(isVisible: true, isMinimized: false, out becameActive));
        Assert.True(policy.ShouldRunUiUpdates);
        Assert.True(becameActive);

        Assert.Null(UiRuntimePolicy.GetManualOverridePrecedenceNotice(SleepControlMode.MonitorOnly));
        Assert.Null(UiRuntimePolicy.GetManualOverridePrecedenceNotice(SleepControlMode.Heuristic));
        Assert.Contains("Keep Awake", UiRuntimePolicy.GetManualOverridePrecedenceNotice(SleepControlMode.KeepAwake));
        Assert.Contains("Auto-Sleep Guard", UiRuntimePolicy.GetManualOverridePrecedenceNotice(SleepControlMode.AutoSleep));
    }

    [Fact]
    public void DayCycleProjector_TranslatesGenericMarkerKindIntoPlainEnglishLabelAndTooltip()
    {
        var today = new DateOnly(2026, 12, 8);
        var nowLocal = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        var markers = new List<TimelineBarSegment>
        {
            new(1.25, 1.25, IsMarker: true, TimelineCategory.BootShutdown, "Marker", "01:15 — Windows shut down cleanly"),
            new(4.50, 4.50, IsMarker: true, TimelineCategory.PlanChanged, "Marker", "04:30 — Active plan changed to Balanced"),
            new(8.00, 8.00, IsMarker: true, TimelineCategory.BootShutdown, "Marker", "08:00 — System boot completed")
        };

        var result = DayCycleProjector.Build(today, markers, [], nowLocal);

        Assert.Equal(3, result.Transitions.Count);
        Assert.Equal("Shutdown", result.Transitions[0].Label);
        Assert.Contains("shut down", result.Transitions[0].TooltipText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Plan Change", result.Transitions[1].Label);
        Assert.Equal("Boot", result.Transitions[2].Label);
        Assert.DoesNotContain(result.Transitions, t => string.Equals(t.Label, "Marker", StringComparison.OrdinalIgnoreCase));
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
