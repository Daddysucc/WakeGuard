using System.Diagnostics;

namespace WakeGuard.Core.Commands;

/// <summary>
/// Executes child processes silently using <see cref="ProcessStartInfo.ArgumentList"/>
/// without shell string concatenation.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    /// <summary>
    /// Ceiling for one command. powercfg/schtasks/PowerShell normally finish in seconds; one that hangs
    /// must not hold a caller (e.g. the monitoring poll, which runs under a lock) forever.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly TimeSpan _timeout;

    public ProcessRunner(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.FileName);

        var startInfo = new ProcessStartInfo
        {
            FileName = command.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var arg in command.Arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);
        var token = timeoutCts.Token;

        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(token);
            var stderrTask = process.StandardError.ReadToEndAsync(token);

            await process.WaitForExitAsync(token).ConfigureAwait(false);

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            return new ProcessResult(process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }

            if (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"'{command.FileName}' did not finish within {_timeout.TotalSeconds:0}s and was terminated.");
            }

            throw;
        }
    }
}
