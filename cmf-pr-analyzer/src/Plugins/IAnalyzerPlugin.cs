using Cmf.Cli.Plugin.PrAnalyzer.Models;

namespace Cmf.Cli.Plugin.PrAnalyzer.Plugins;

public interface IAnalyzerPlugin
{
    string Id { get; }

    Task<AnalyzerRun> AnalyzeAsync(
        AnalyzerContext context,
        CancellationToken cancellationToken = default);
}
