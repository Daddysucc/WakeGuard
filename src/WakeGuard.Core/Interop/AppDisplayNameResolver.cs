using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace WakeGuard.Core.Interop;

/// <summary>
/// The name a program gives itself: the description in its own file's version info ("msedge" → "Microsoft Edge",
/// "obs64" → "OBS Studio"), so every app on every PC shows by the name people know it by, with no list to keep up.
/// Looked up once per program and cached; a program that can't be found (not running, or no description) is tried
/// again a few minutes later, and shows by its program name until then. Off until <see cref="Enable"/> is called, so
/// tests and tools see plain program names whatever happens to be running.
/// </summary>
public static partial class AppDisplayNameResolver
{
    private static readonly TimeSpan RetryMissesAfter = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, (string? Name, DateTime CheckedUtc)> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static volatile bool _enabled;

    /// <summary>Turns on looking up programs' own names (the app does this at startup).</summary>
    public static void Enable() => _enabled = true;

    /// <summary>The program's own name for <paramref name="nameOrPath"/>, or null when it isn't known.</summary>
    public static string? TryGet(string nameOrPath, string key)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(key))
        {
            return null;
        }
        var now = DateTime.UtcNow;
        if (Cache.TryGetValue(key, out var hit) && (hit.Name is not null || now - hit.CheckedUtc < RetryMissesAfter))
        {
            return hit.Name;
        }
        string? name = null;
        try
        {
            var path = FindImagePath(nameOrPath, key);
            if (path is not null)
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                name = Clean(info.FileDescription, info.ProductName, key);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException)
        {
            name = null;
        }
        Cache[key] = (name, now);
        return name;
    }

    /// <summary>
    /// Picks a usable name from a program's version info: its description, else its product name, without trailing
    /// version numbers or bitness. Null when neither reads as a name (empty, too long, no letters, or a file name).
    /// </summary>
    public static string? Clean(string? description, string? productName, string key)
    {
        foreach (var candidate in new[] { description, productName })
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }
            var s = TrailingNoise().Replace(candidate.Replace("®", string.Empty).Replace("™", string.Empty).Replace("©", string.Empty).Trim(), string.Empty).Trim();
            // Windows' own programs often give only "Microsoft Windows Operating System" as a product: not a name
            if (s.Length is < 2 or > 40 || !s.Any(char.IsLetter) || s.Contains("Operating System", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            // A file name is not a name ("obs64.exe"); the program name in its own casing is ("HandBrake")
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            return s;
        }
        return null;
    }

    // "HandBrake 1.8.0", "Foo (64-bit)", "Bar x64", "Baz v2.1"
    [GeneratedRegex(@"(\s*\((32|64)-?bit\)|\s+(x64|x86|arm64)|\s+v?\d+(\.\d+)+)+$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingNoise();

    private static string? FindImagePath(string nameOrPath, string key)
    {
        var given = nameOrPath.Trim().Trim('"');
        if (given.Length > 3 && given[1] == ':' && File.Exists(given))
        {
            return given;
        }
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(key);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        try
        {
            foreach (var p in processes)
            {
                if (ImagePathOf(p.Id) is { } path)
                {
                    return path;
                }
            }
            return null;
        }
        finally
        {
            foreach (var p in processes)
            {
                p.Dispose();
            }
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    /// <summary>Full path of a process's program file, or null if it can't be read.</summary>
    public static string? ImagePathOf(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var buffer = new char[1024];
            var size = (uint)buffer.Length;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] buffer, ref uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
