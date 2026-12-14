namespace WakeGuard.Core.Services;

/// <summary>Minimal process-tree node used to roll child/helper resource usage up to its owning application.</summary>
public readonly record struct ProcessTreeNode(int Pid, int ParentPid, string Name);

/// <summary>
/// Attributes child, helper, container, and compiler processes (such as <c>msedgewebview2</c>, Battle.net
/// <c>agent</c>, IDE compilers, and <c>ffmpeg</c> workers) up to the owning user-facing parent process so App Care
/// and Top App reporting credit the application the user actually recognizes.
/// </summary>
public static class ParentProcessAttribution
{
    private const int MaxWalkDepth = 8;

    private static readonly HashSet<string> HelperOrChildProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        // Web/CEF/container helpers
        "msedgewebview2",
        "cefsharp.browsersubprocess",
        "qtwebengineprocess",
        "steamwebhelper",
        "epicwebhelper",
        "crashpad_handler",
        "jcef_helper",

        // Launcher helpers
        "agent",
        "battlenethelper",
        "eabackgroundservice",
        "upc",
        "ubisoftgamelauncher",
        "galaxycommunication",

        // Compilers, build tools, runtimes & script helpers
        "cl",
        "csc",
        "vbc",
        "vbcscompiler",
        "msbuild",
        "dotnet",
        "link",
        "lld",
        "lld-link",
        "gcc",
        "g++",
        "clang",
        "clang++",
        "rustc",
        "cargo",
        "javac",
        "go",
        "node",
        "esbuild",
        "tsc",
        "python",
        "python3",
        "pip",
        "cmake",
        "ninja",
        "make",
        "git",

        // Media / encoder workers
        "ffmpeg",
        "ffprobe",
        "x264",
        "x265",
        "svtav1encapp",
        "handbrakecli",
        "yt-dlp",

        // Transparent shell bridges (pass through if spawned under a user-facing app)
        "conhost",
        "cmd",
        "powershell",
        "pwsh",
        "openconsole"
    };

    private static readonly HashSet<string> StopBoundaryProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "services",
        "svchost",
        "wininit",
        "smss",
        "csrss",
        "winlogon",
        "lsass",
        "system",
        "idle",
        "dwm",
        "sihost",
        "taskhostw",
        "runtimebroker",
        "backgroundtaskhost",
        "userinit",
        "wmiprvse"
    };

    /// <summary>Returns <see langword="true"/> when <paramref name="processName"/> is a known child/helper process.</summary>
    public static bool IsHelperOrChildProcess(string? processName)
    {
        var norm = NormalizeName(processName);
        return norm.Length > 0 && HelperOrChildProcesses.Contains(norm);
    }

    /// <summary>
    /// Resolves the user-facing owner process name for <paramref name="pid"/> within <paramref name="tree"/>.
    /// Non-helper processes resolve to themselves; helper/child processes walk upward past intermediate shells and
    /// helpers until a user-facing parent is found (or fall back cleanly when orphaned or bounded by OS shells).
    /// </summary>
    public static string ResolveOwnerProcessName(int pid, IReadOnlyDictionary<int, ProcessTreeNode> tree)
    {
        if (!tree.TryGetValue(pid, out var start))
        {
            return string.Empty;
        }

        var originName = NormalizeName(start.Name);
        if (originName.Length == 0 || !HelperOrChildProcesses.Contains(originName))
        {
            return originName;
        }

        var visited = new HashSet<int> { pid };
        var currentPid = start.ParentPid;
        for (var depth = 0; depth < MaxWalkDepth && currentPid > 4; depth++)
        {
            if (!visited.Add(currentPid) || !tree.TryGetValue(currentPid, out var parent))
            {
                break;
            }

            var parentName = NormalizeName(parent.Name);
            if (parentName.Length == 0 || StopBoundaryProcesses.Contains(parentName))
            {
                break;
            }

            if (!HelperOrChildProcesses.Contains(parentName))
            {
                return parentName;
            }

            currentPid = parent.ParentPid;
        }

        // Detached launcher helpers (for example Battle.net's Update Agent started under explorer/services) still
        // belong to their active launcher when it is running alongside them.
        if (string.Equals(originName, "agent", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var node in tree.Values)
            {
                if (string.Equals(NormalizeName(node.Name), "battle.net", StringComparison.OrdinalIgnoreCase))
                {
                    return "battle.net";
                }
            }
        }

        return originName;
    }

    /// <summary>
    /// Aggregates per-process I/O counters into user-facing parent groups before passing them to <see cref="IoAttribution"/>.
    /// </summary>
    public static IReadOnlyList<ProcessIoSample> RollupIoSamples(
        IReadOnlyList<ProcessIoSample> samples,
        IReadOnlyDictionary<int, ProcessTreeNode> tree)
    {
        if (samples.Count == 0)
        {
            return samples;
        }

        var grouped = new Dictionary<string, (int RepPid, string Name, double ReadWrite, double Other, bool HasNet)>(
            StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach (var s in samples)
        {
            var resolved = ResolveOwnerProcessName(s.Pid, tree);
            var ownerName = resolved.Length > 0 ? resolved : NormalizeName(s.Name);
            if (ownerName.Length == 0)
            {
                continue;
            }

            if (grouped.TryGetValue(ownerName, out var acc))
            {
                grouped[ownerName] = (
                    acc.RepPid,
                    acc.Name,
                    acc.ReadWrite + Math.Max(0.0, s.ReadWriteKBps),
                    acc.Other + Math.Max(0.0, s.OtherKBps),
                    acc.HasNet || s.HasNetworkConnection);
            }
            else
            {
                grouped[ownerName] = (
                    s.Pid,
                    ownerName,
                    Math.Max(0.0, s.ReadWriteKBps),
                    Math.Max(0.0, s.OtherKBps),
                    s.HasNetworkConnection);
                order.Add(ownerName);
            }
        }

        var rolled = new List<ProcessIoSample>(order.Count);
        foreach (var key in order)
        {
            var g = grouped[key];
            rolled.Add(new ProcessIoSample(g.RepPid, g.Name, g.ReadWrite, g.Other, g.HasNet));
        }
        return rolled;
    }

    /// <summary>
    /// Aggregates per-PID weights (CPU rate or GPU utilization) by resolved parent process name and returns the top
    /// non-self owner at or above <paramref name="minWeight"/>.
    /// </summary>
    public static string? ResolveTopWeightedProcess(
        IReadOnlyDictionary<int, double> weightByPid,
        IReadOnlyDictionary<int, ProcessTreeNode> tree,
        double minWeight)
    {
        if (weightByPid.Count == 0)
        {
            return null;
        }

        var byOwner = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pid, weight) in weightByPid)
        {
            if (pid <= 4 || weight <= 0 || !tree.ContainsKey(pid))
            {
                continue;
            }

            var owner = ResolveOwnerProcessName(pid, tree);
            if (owner.Length == 0
                || string.Equals(owner, "System", StringComparison.OrdinalIgnoreCase)
                || string.Equals(owner, "Idle", StringComparison.OrdinalIgnoreCase)
                || HeuristicBaselineTracker.IsSelfProcess(owner))
            {
                continue;
            }

            byOwner[owner] = byOwner.TryGetValue(owner, out var prev) ? prev + weight : weight;
        }

        string? topName = null;
        var topWeight = minWeight;
        foreach (var (owner, total) in byOwner)
        {
            if (total >= topWeight)
            {
                topWeight = total;
                topName = owner;
            }
        }

        return topName;
    }

    private static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var trimmed = name.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }
}
