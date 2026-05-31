using OllamaModelCreator.Core;
using Xunit;

namespace OllamaModelCreator.Tests;

public class ToolResultClassifierTests
{
    [Fact]
    public void ReadResult_TriggersAnalysis()
    {
        var result = "[FILE COMMAND RESULT]\n[OK] read Program.cs\n```text\nclass X {}\n```";

        Assert.True(ToolResultClassifier.ShouldAnalyzeAfterToolResult(result));
    }

    [Fact]
    public void DirectoryListing_TriggersAnalysis()
    {
        // The reported bug: listing a folder produced only the raw listing, no analysis.
        var result = "[FILE COMMAND RESULT]\n[OK] list App\nApp.csproj\nbin\\\nobj\\\nProgram.cs";

        Assert.True(ToolResultClassifier.ShouldAnalyzeAfterToolResult(result));
    }

    [Fact]
    public void EmptyDirectoryListing_TriggersAnalysis()
    {
        var result = "[FILE COMMAND RESULT]\n[OK] list App\n(empty directory)";

        Assert.True(ToolResultClassifier.ShouldAnalyzeAfterToolResult(result));
    }

    [Fact]
    public void ErrorResult_DoesNotTriggerAnalysis()
    {
        var result = "[FILE COMMAND RESULT]\n[ERR] Directory not found: App";

        Assert.False(ToolResultClassifier.ShouldAnalyzeAfterToolResult(result));
    }

    [Fact]
    public void CreateResult_DoesNotTriggerAnalysis()
    {
        var result = "[FILE COMMAND RESULT]\n[OK] created utils.py";

        Assert.False(ToolResultClassifier.ShouldAnalyzeAfterToolResult(result));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void EmptyOrNull_DoesNotTriggerAnalysis(string? result)
    {
        Assert.False(ToolResultClassifier.ShouldAnalyzeAfterToolResult(result));
    }
}
