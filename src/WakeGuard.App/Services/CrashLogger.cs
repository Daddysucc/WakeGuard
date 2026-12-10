using System.IO;
using System.Text;

namespace WakeGuard.App.Services;

/// <summary>
/// Thread-safe crash and error logger writing full stack traces to
/// <c>%LocalAppData%\WakeGuard\crash.log</c> (and best-effort to ProgramData + stderr).
/// </summary>
public static class CrashLogger
{
    private static readonly Lock WriteLock = new();
    private static bool _globalHandlersRegistered;

    public static string LogFilePath { get; } = ResolveLocalLogPath();
    public static string ProgramDataLogFilePath { get; } = ResolveProgramDataLogPath();

    public static void RegisterGlobalHandlers()
    {
        if (_globalHandlersRegistered)
        {
            return;
        }

        _globalHandlersRegistered = true;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogObjectException("AppDomain.UnhandledException", args.ExceptionObject, args.IsTerminating);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogException("TaskScheduler.UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
    }

    public static void LogException(string context, Exception? exception)
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz")).Append("] ");
        sb.Append("ERROR (").Append(context).AppendLine(")");

        if (exception is not null)
        {
            AppendException(sb, exception, depth: 0);
        }
        else
        {
            sb.AppendLine("  <null exception>");
        }

        sb.AppendLine(new string('-', 72));
        WriteEntry(sb.ToString());
    }

    public static void LogMessage(string context, string message) =>
        WriteEntry($"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] INFO ({context})\n  {message}\n{new string('-', 72)}\n");

    public static void LogObjectException(string context, object? exceptionObject, bool isTerminating)
    {
        if (exceptionObject is Exception ex)
        {
            LogException($"{context}, IsTerminating={isTerminating}", ex);
            return;
        }

        var text = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] FATAL ({context}, IsTerminating={isTerminating})\n  {exceptionObject}\n{new string('-', 72)}\n";
        WriteEntry(text);
    }

    private static void AppendException(StringBuilder sb, Exception ex, int depth)
    {
        var indent = new string(' ', depth * 2);
        sb.Append(indent).Append(ex.GetType().FullName).Append(": ").AppendLine(ex.Message);
        if (!string.IsNullOrWhiteSpace(ex.Source))
        {
            sb.Append(indent).Append("Source: ").AppendLine(ex.Source);
        }
        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            sb.AppendLine(ex.StackTrace);
        }

        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.Flatten().InnerExceptions)
            {
                sb.Append(indent).AppendLine("Inner (Aggregate):");
                AppendException(sb, inner, depth + 1);
            }
        }
        else if (ex.InnerException is not null)
        {
            sb.Append(indent).AppendLine("Inner Exception:");
            AppendException(sb, ex.InnerException, depth + 1);
        }
    }

    private static void WriteEntry(string content)
    {
        lock (WriteLock)
        {
            TryAppendText(LogFilePath, content);
            TryAppendText(ProgramDataLogFilePath, content);

            try
            {
                Console.Error.WriteLine(content);
            }
            catch
            {
                // Never throw from crash logger
            }
        }
    }

    private static void TryAppendText(string path, string content)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.AppendAllText(path, content);
        }
        catch
        {
            // Never throw from crash logger
        }
    }

    private static string ResolveLocalLogPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WakeGuard", "crash.log");
    }

    private static string ResolveProgramDataLogPath()
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return Path.Combine(programData, "WakeGuard", "crash.log");
    }
}
