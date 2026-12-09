using Cmf.Cli.Plugin.PrAnalyzer.Services;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class TerminalMenuTests
{
    [Theory]
    [InlineData("1", true, false, false)]
    [InlineData("2", false, true, false)]
    [InlineData("3", true, true, false)]
    [InlineData("4", true, false, true)]
    [InlineData("", true, false, false)]
    public void ReadSelection_MapsChoicesToLocalAnalysis(string choice, bool usesRoslyn, bool usesAi, bool allFiles)
    {
        using var input = new StringReader(choice + "\n");
        using var output = new StringWriter();

        var args = TerminalMenu.ReadSelection(input, output);

        Assert.Equal("analyze", args[0]);
        Assert.Equal(usesRoslyn, args.Contains("--run-roslyn"));
        Assert.Equal(usesAi, args.Contains("--run-ai"));
        Assert.Equal(usesAi, args.Contains("--ai-local"));
        Assert.Equal(allFiles, args.Contains("--all-files"));
        Assert.DoesNotContain("--publish-comment", args);
        Assert.DoesNotContain("--fail-on", args);
    }

    [Fact]
    public void ReadSelection_RetriesInvalidEntriesAndCanExit()
    {
        using var input = new StringReader("unexpected\n0\n");
        using var output = new StringWriter();

        Assert.Empty(TerminalMenu.ReadSelection(input, output));
        Assert.Contains("Choose 1, 2, 3, 4 or 0.", output.ToString());
    }
}
