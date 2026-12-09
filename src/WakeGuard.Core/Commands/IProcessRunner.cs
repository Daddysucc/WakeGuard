namespace WakeGuard.Core.Commands;

public sealed record ProcessCommand(string FileName, IReadOnlyList<string> Arguments);

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool IsSuccess => ExitCode == 0;
}

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default);
}
