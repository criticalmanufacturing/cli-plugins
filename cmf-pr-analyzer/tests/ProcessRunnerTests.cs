using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class ProcessRunnerTests
{
    [Fact]
    public async Task RunAsync_TimesOutWhileDrainingOutputAfterTheProcessExits()
    {
        var exception = await Assert.ThrowsAsync<TimeoutException>(() => new ProcessRunner().RunAsync(
            "node", ["-e", "setTimeout(() => console.log('review output'), 100)"],
            Directory.GetCurrentDirectory(), TimeSpan.FromSeconds(1),
            onStandardOutputLine: _ => Thread.Sleep(TimeSpan.FromSeconds(3))));
        Assert.Contains("exceeded the timeout", exception.Message);
    }
}
