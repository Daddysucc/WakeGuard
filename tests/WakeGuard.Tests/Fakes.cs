using WakeGuard.Core.Commands;
using WakeGuard.Core.Events;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

internal static class SampleFixtures
{
    public const string SampleA = """
        DISPLAY:
        [PROCESS] \Device\HarddiskVolume3\Users\Example\AppData\Local\Programs\antigravity\Antigravity.exe
        Electron

        SYSTEM:
        None.

        AWAYMODE:
        [PROCESS] \Device\HarddiskVolume3\Program Files\LGHUB\lghub_agent.exe
        G HUB is shutting down

        EXECUTION:
        [PROCESS] \Device\HarddiskVolume3\Program Files\LGHUB\lghub_agent.exe
        G HUB is shutting down

        PERFBOOST:
        None.

        ACTIVELOCKSCREEN:
        None.
        """;

    public const string SampleB = """
        DISPLAY:
        None.

        SYSTEM:
        [DRIVER] NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE&DEV_0001&SUBSYS_00000000&REV_1000\0&0000000&0&0001)
        An audio stream is currently in use.
        [PROCESS] \Device\HarddiskVolume3\Windows\System32\dllhost.exe
        A file delete operation is in progress.

        AWAYMODE:
        None.

        EXECUTION:
        [PROCESS] \Device\HarddiskVolume3\Windows\System32\dllhost.exe
        A file delete operation is in progress.

        PERFBOOST:
        None.

        ACTIVELOCKSCREEN:
        None.
        """;

    public const string SampleC = """
        [SERVICE]

        [PROCESS]
        Antigravity.exe DISPLAY SYSTEM
        lghub_agent.exe SYSTEM AWAYMODE EXECUTION

        [DRIVER]
        NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE&DEV_0001&SUBSYS_00000000&REV_1000\0&0000000&0&0001) SYSTEM
        """;
}

internal sealed class FakeDosDevicePathResolver : IDosDevicePathResolver
{
    private readonly IReadOnlyDictionary<string, string> _driveMap;

    public FakeDosDevicePathResolver(IReadOnlyDictionary<string, string>? driveMap = null)
    {
        _driveMap = driveMap ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["C:"] = @"\Device\HarddiskVolume3",
            ["D:"] = @"\Device\HarddiskVolume4"
        };
    }

    public string? ResolveNtPath(string ntPath) =>
        Win32DosDevicePathResolver.TranslateNtPath(ntPath, _driveMap);
}

internal sealed class FakePowerSchemeReader : IPowerSchemeReader
{
    public ActivePowerPlanInfo ActivePlan { get; set; } = new(
        PowerBroadcastConstants.SchemeBalanced,
        "Balanced",
        DisplayTimeoutSeconds: 600,
        SleepTimeoutSeconds: 1800);

    public ActivePowerPlanInfo ReadActivePlan() => ActivePlan;
}

internal sealed class FakeIdleTimeProvider : IIdleTimeProvider
{
    public TimeSpan RawIdle { get; set; }

    public IdleSnapshot GetIdleSnapshot(DateTimeOffset nowUtc, DateTimeOffset? lastResumeUtc)
    {
        var (effective, clamped) = Win32IdleTimeProvider.ClampToLastResume(RawIdle, nowUtc, lastResumeUtc);
        return new IdleSnapshot(RawIdle, effective, clamped, nowUtc, lastResumeUtc);
    }
}

internal sealed class FakeOverrideRegistryReader : IOverrideRegistryReader
{
    public List<ParsedPowerOverride> Overrides { get; } = [];

    public IReadOnlyList<ParsedPowerOverride> ReadOverrides() => Overrides;
}

internal sealed class FakeAudioSessionProvider : IAudioSessionProvider
{
    public int CallCount { get; private set; }
    public List<AudioSessionInfo> Sessions { get; } = [];

    public IReadOnlyList<AudioSessionInfo> GetActiveRenderSessions()
    {
        CallCount++;
        return Sessions;
    }
}

internal sealed class FakeEventLogReader : IEventLogReader
{
    public List<NormalizedSystemEvent> Events { get; } = [];
    public Exception? ThrowException { get; set; }

    public Task<IReadOnlyList<NormalizedSystemEvent>> ReadSystemEventsAsync(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        CancellationToken cancellationToken = default)
    {
        if (ThrowException is not null)
        {
            throw ThrowException;
        }

        var filtered = Events
            .Where(e => e.TimestampUtc >= startUtc && e.TimestampUtc < endUtc)
            .OrderBy(e => e.TimestampUtc)
            .ToList();
        return Task.FromResult<IReadOnlyList<NormalizedSystemEvent>>(filtered);
    }
}

/// <summary>
/// Stateful in-memory fake for <c>IProcessRunner</c> that simulates <c>powercfg /requestsoverride</c>
/// read-back state and records every executed command without touching the host OS.
/// </summary>
internal sealed class FakeProcessRunner : IProcessRunner
{
    private readonly Dictionary<(CallerType Type, string Name), PowerRequestTypeFlags> _overrides = new();
    private readonly Queue<ProcessResult> _queuedResponses = new();

    public List<ProcessCommand> ExecutedCommands { get; } = [];
    public int? ForceNextExitCode { get; set; }
    public string ForceNextStdErr { get; set; } = string.Empty;
    public bool SimulateReadBackDrop { get; set; }
    public string RequestsOutput { get; set; } = string.Empty;

    public void EnqueueResponse(ProcessResult result) => _queuedResponses.Enqueue(result);

    public void SeedOverride(CallerType type, string rawName, PowerRequestTypeFlags flags)
    {
        _overrides[(type, rawName)] = flags;
    }

    public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default)
    {
        ExecutedCommands.Add(command);

        if (_queuedResponses.TryDequeue(out var queued))
        {
            return Task.FromResult(queued);
        }

        if (ForceNextExitCode is { } forcedCode)
        {
            ForceNextExitCode = null;
            return Task.FromResult(new ProcessResult(forcedCode, string.Empty, ForceNextStdErr));
        }

        if (command.FileName.Equals("powercfg", StringComparison.OrdinalIgnoreCase) && command.Arguments.Count > 0)
        {
            var verb = command.Arguments[0];
            if (verb.Equals("/requests", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new ProcessResult(0, RequestsOutput, string.Empty));
            }

            if (verb.Equals("/requestsoverride", StringComparison.OrdinalIgnoreCase))
            {
                if (command.Arguments.Count == 1)
                {
                    return Task.FromResult(new ProcessResult(0, FormatOverridesOutput(), string.Empty));
                }

                if (command.Arguments.Count >= 3)
                {
                    var callerType = Enum.Parse<CallerType>(command.Arguments[1], ignoreCase: true);
                    var rawName = command.Arguments[2];
                    if (command.Arguments.Count == 3)
                    {
                        if (!SimulateReadBackDrop)
                        {
                            RemoveOverrideIgnoreCase(callerType, rawName);
                        }
                        return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
                    }

                    var flags = PowerRequestTypeFlags.None;
                    for (var i = 3; i < command.Arguments.Count; i++)
                    {
                        if (PowerRequestTypeHelper.TryParseToken(command.Arguments[i], out var f))
                        {
                            flags |= f;
                        }
                    }

                    if (!SimulateReadBackDrop)
                    {
                        RemoveOverrideIgnoreCase(callerType, rawName);
                        _overrides[(callerType, rawName)] = flags;
                    }

                    return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
                }
            }
        }

        return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    private void RemoveOverrideIgnoreCase(CallerType callerType, string rawName)
    {
        var keys = _overrides.Keys
            .Where(k => k.Type == callerType && string.Equals(k.Name, rawName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var k in keys)
        {
            _overrides.Remove(k);
        }
    }

    private string FormatOverridesOutput()
    {
        var groups = new[] { CallerType.Service, CallerType.Process, CallerType.Driver };
        var lines = new List<string>();
        foreach (var g in groups)
        {
            lines.Add($"[{g.ToPowerCfgToken()}]");
            foreach (var kvp in _overrides.Where(x => x.Key.Type == g))
            {
                var tokens = string.Join(' ', PowerRequestTypeHelper.ToPowerCfgTokens(kvp.Value));
                lines.Add($"{kvp.Key.Name} {tokens}");
            }
            lines.Add(string.Empty);
        }
        return string.Join(Environment.NewLine, lines);
    }
}

internal sealed class TempDatabaseFixture : IDisposable
{
    public string DbPath { get; }
    public WakeGuardDatabase Database { get; }
    public WakeGuardStore Store { get; }

    public TempDatabaseFixture()
    {
        DbPath = Path.Combine(Path.GetTempPath(), $"wakeguard_test_{Guid.NewGuid():N}.db");
        Database = new WakeGuardDatabase(DbPath, disablePooling: true);
        Database.Initialize();
        Store = new WakeGuardStore(Database);
    }

    public void Dispose()
    {
        TryDelete(DbPath);
        TryDelete(DbPath + "-wal");
        TryDelete(DbPath + "-shm");
    }

    private static void TryDelete(string path)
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
            // Ignore transient cleanup locks in tests
        }
    }
}
