using OllamaModelCreator.Core;
using Xunit;

namespace OllamaModelCreator.Tests;

public class ThinkFilterTests
{
    [Fact]
    public void RemovesClosedThinkBlock()
    {
        var result = ThinkFilter.Strip("<think>reasoning here</think>最終答案");
        Assert.Equal("最終答案", result.Trim());
    }

    [Fact]
    public void RemovesUnclosedThinkToEnd()
    {
        var result = ThinkFilter.Strip("答案在前<think>還在想沒收尾");
        Assert.Equal("答案在前", result.Trim());
    }

    [Fact]
    public void LeavesPlainTextUntouched()
    {
        var result = ThinkFilter.Strip("just a normal answer");
        Assert.Equal("just a normal answer", result);
    }
}
