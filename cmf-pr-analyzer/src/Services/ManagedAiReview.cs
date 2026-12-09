using System.Diagnostics;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

internal static class ManagedAiReview
{
    public static bool CanReviewAzure(string command) =>
        command == "ai-review" && GetInstallation() is not null &&
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_AI_PYTHON")) &&
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_AI_AZURE_ADAPTER"));

    public static Task<string> ResolveAsync(
        string command, TimeSpan timeout, ProcessRunner processRunner, CancellationToken cancellationToken)
    {
        return command == "ai-review" && GetInstallation() is { } installation
            ? PrepareAsync(installation, timeout, processRunner, cancellationToken)
            : Task.FromResult(command);
    }

    public static Task<string> PrepareAsync(TimeSpan timeout, ProcessRunner processRunner, CancellationToken cancellationToken) =>
        PrepareAsync(GetInstallation() ?? throw new AiPreparationException(
            "Managed AI preparation requires the npm launcher with CMF_PR_ANALYZER_SKIP_AI_INSTALL unset."),
            timeout, processRunner, cancellationToken);

    private static (string Installer, string Executable)? GetInstallation()
    {
        var installer = Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_AI_INSTALLER");
        var executable = Environment.GetEnvironmentVariable("CMF_PR_ANALYZER_AI_EXECUTABLE");
        return string.IsNullOrEmpty(installer) || string.IsNullOrEmpty(executable) ? null : (installer, executable);
    }

    private static async Task<string> PrepareAsync(
        (string Installer, string Executable) installation, TimeSpan timeout,
        ProcessRunner processRunner, CancellationToken cancellationToken)
    {
        var (installer, executable) = installation;
        var ready = executable + ".ready";
        if (File.Exists(ready) && File.Exists(executable))
        {
            return executable;
        }

        var venvPath = Path.GetDirectoryName(Path.GetDirectoryName(executable))!;
        Directory.CreateDirectory(venvPath);
        var lockPath = Path.Combine(venvPath, ".install.lock");
        await using var installLock = await AcquireInstallLockAsync(lockPath, timeout, cancellationToken);
        if (!File.Exists(ready) || !File.Exists(executable))
        {
            Console.Error.WriteLine("Preparing the AI reviewer for first use. The download can take a few minutes.");
            var result = await processRunner.RunAsync("node", [installer],
                Path.GetDirectoryName(installer)!, timeout, new Dictionary<string, string?>
                {
                    ["AZURE_DEVOPS_TOKEN"] = null,
                    ["SYSTEM_ACCESSTOKEN"] = null,
                    ["CMF_PR_AI_TOKEN"] = null,
                    [OfficialAiPolicy.CredentialVariable] = null
                }, cancellationToken, onStandardOutputLine: Console.Error.WriteLine);
            if (result.ExitCode != 0 || !File.Exists(executable))
            {
                throw new AiPreparationException(
                    "AI preparation failed. Check Python 3.10+, venv and package-index access, then retry cmf-pr-analyzer prepare-ai.");
            }

            await File.WriteAllTextAsync(ready, "", cancellationToken);
            Console.Error.WriteLine("AI reviewer preparation complete.");
        }

        return executable;
    }

    private static async Task<FileStream> AcquireInstallLockAsync(
        string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        var waiting = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (elapsed.Elapsed < timeout)
            {
                if (!waiting)
                {
                    Console.Error.WriteLine("Waiting for another process to finish preparing the AI reviewer.");
                    waiting = true;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            }
            catch (IOException)
            {
                throw new AiPreparationException("Could not acquire the AI cache lock. Retry after the other preparation finishes.");
            }
        }
    }
}

internal sealed class AiPreparationException(string message) : Exception(message);
