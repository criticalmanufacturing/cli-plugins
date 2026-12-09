using System.Diagnostics;
using System.Text;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

public sealed class ProcessRunner
{
    public async Task<ProcessResult> RunAsync(
        string executable,
        IEnumerable<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string?>? environment = null,
        CancellationToken cancellationToken = default,
        Action<string>? onStandardOutputLine = null,
        Action<string>? onStandardErrorLine = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            }
        };

        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                process.StartInfo.Environment[pair.Key] = pair.Value;
            }
        }

        process.Start();
        using var standardOutput = process.StandardOutput;
        using var standardError = process.StandardError;
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        var standardOutputTask = onStandardOutputLine is null
            ? standardOutput.ReadToEndAsync(timeoutSource.Token)
            : ReadOutputAsync(standardOutput, onStandardOutputLine, timeoutSource.Token);
        var standardErrorTask = onStandardErrorLine is null
            ? standardError.ReadToEndAsync(timeoutSource.Token)
            : ReadOutputAsync(standardError, onStandardErrorLine, timeoutSource.Token);

        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
            // A child process may still hold the pipes after the process we launched has exited.
            var streams = await Task.WhenAll(standardOutputTask, standardErrorTask).WaitAsync(timeoutSource.Token);
            return new ProcessResult(process.ExitCode, streams[0], streams[1]);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"Process '{executable}' exceeded the timeout of {timeout.TotalSeconds:0} seconds.");
        }
    }

    private static async Task<string> ReadOutputAsync(StreamReader reader, Action<string> onLine, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var output = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            output.AppendLine(line);
            onLine(line);
        }

        return output.ToString();
    }

    private static void TryKill(Process process)
    {
        if (!process.HasExited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // The process exited between the status check and the kill request.
            }
        }
    }
}
