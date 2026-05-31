using OllamaModelCreator.Core;
using Xunit;

namespace OllamaModelCreator.Tests;

public class TerminalCommandExtractorTests
{
    private static readonly string[] Allowed = { "dotnet", "go", "git", "rg" };

    private static bool Try(string text, out string command) =>
        TerminalCommandExtractor.TryExtractEmbeddedCommand(text, Allowed, out command);

    [Theory]
    [InlineData("哪請 dotnet run", "dotnet run")]
    [InlineData("那請 dotnet run", "dotnet run")]
    [InlineData("dotnet run", "dotnet run")]
    [InlineData("go build ./...", "go build ./...")]
    [InlineData("幫我 git status 看看", "git status")]
    public void ExtractsEmbeddedAllowedCommand(string text, string expected)
    {
        Assert.True(Try(text, out var command));
        Assert.Equal(expected, command);
    }

    [Fact]
    public void BareExecutableWithoutArgs_IsRejected()
    {
        // A bare "dotnet" mention must not run anything.
        Assert.False(Try("我在學 dotnet", out _));
    }

    [Fact]
    public void ChineseArgsAreNotSwallowed()
    {
        // "dotnet" followed only by Chinese is not a runnable command.
        Assert.False(Try("如何用 dotnet 建立專案", out _));
    }

    [Theory]
    [InlineData("dotnet run 嗎")]
    [InlineData("dotnet run？")]
    [InlineData("dotnet run 可以嗎?")]
    public void QuestionForms_AreNotAutoRun(string text)
    {
        Assert.False(Try(text, out _));
    }

    [Fact]
    public void ExecutableMatchIsCaseInsensitive()
    {
        Assert.True(Try("那請 DOTNET run", out var command));
        Assert.Equal("DOTNET run", command);
    }

    [Fact]
    public void DisallowedExecutable_IsRejected()
    {
        Assert.False(Try("那請 python main.py", out _));
    }

    [Fact]
    public void StopsAtTrailingChinese_KeepsAsciiCommandOnly()
    {
        Assert.True(Try("請 dotnet run --no-build 然後告訴我結果", out var command));
        Assert.Equal("dotnet run --no-build", command);
    }
}
