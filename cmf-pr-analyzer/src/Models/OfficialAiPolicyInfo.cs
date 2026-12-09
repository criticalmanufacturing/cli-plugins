namespace Cmf.Cli.Plugin.PrAnalyzer.Models;

public sealed record OfficialAiPolicyInfo(string Version, string Model, string Region, string PromptSha256,
    string? PackageVersion = null);
