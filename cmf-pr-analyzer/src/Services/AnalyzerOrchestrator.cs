using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Plugins;

namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

public sealed class AnalyzerOrchestrator(IEnumerable<IAnalyzerPlugin> plugins)
{
    public async Task<AnalyzerRun[]> AnalyzeAsync(
        AnalyzerContext context,
        CancellationToken cancellationToken = default)
    {
        return await Task.WhenAll(plugins.Select(plugin => AnalyzePluginAsync(plugin, context, cancellationToken)));
    }

    private static async Task<AnalyzerRun> AnalyzePluginAsync(
        IAnalyzerPlugin plugin,
        AnalyzerContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            return await plugin.AnalyzeAsync(context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // External tools can include secrets or reviewed source in their exception messages.
            return new AnalyzerRun(plugin.Id, AnalyzerRunStatus.Failed, [],
                $"Unexpected {exception.GetType().Name}. Check the analyzer prerequisites.");
        }
    }
}
