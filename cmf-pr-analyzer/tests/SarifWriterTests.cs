using System.Text.Json;
using Cmf.Cli.Plugin.PrAnalyzer.Models;
using Cmf.Cli.Plugin.PrAnalyzer.Serialization;
using Xunit;

namespace Cmf.Cli.Plugin.PrAnalyzer.Tests;

public sealed class SarifWriterTests
{
    [Fact]
    public void Serialize_WritesSarifVersionAndLocation()
    {
        var diagnostic = new Diagnostic(
            "cmf-codereview",
            "CM001",
            "Problem",
            DiagnosticLevel.Error,
            "src/File.cs",
            12,
            null,
            "Fix",
            "fingerprint");

        using var document = JsonDocument.Parse(SarifWriter.Serialize([diagnostic]));
        var root = document.RootElement;

        Assert.Equal("2.1.0", root.GetProperty("version").GetString());
        Assert.Equal("CM001", root.GetProperty("runs")[0].GetProperty("results")[0].GetProperty("ruleId").GetString());
        var location = root.GetProperty("runs")[0].GetProperty("results")[0].GetProperty("locations")[0].GetProperty("physicalLocation");
        Assert.Equal("src/File.cs", location.GetProperty("artifactLocation").GetProperty("uri").GetString());
        Assert.False(location.GetProperty("region").TryGetProperty("startColumn", out _));
    }

    [Fact]
    public void Serialize_IncludesAiSuggestionInResultMessage()
    {
        var diagnostic = new Diagnostic(
            "ai-code-review",
            "ai-bug",
            "Unsafe value",
            DiagnosticLevel.Error,
            "src/My #file.cs",
            4,
            null,
            "Validate the value before using it.",
            "fingerprint");

        using var document = JsonDocument.Parse(SarifWriter.Serialize([diagnostic]));
        var result = document.RootElement.GetProperty("runs")[0].GetProperty("results")[0];
        var location = result.GetProperty("locations")[0].GetProperty("physicalLocation");
        Assert.Equal("src/My%20%23file.cs", location.GetProperty("artifactLocation").GetProperty("uri").GetString());
        var message = result
            .GetProperty("message")
            .GetProperty("text")
            .GetString();

        Assert.Equal("Unsafe value\n\nSuggestion: Validate the value before using it.", message);
    }
}