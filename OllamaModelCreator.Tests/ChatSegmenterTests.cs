using OllamaModelCreator.Core;
using Xunit;

namespace OllamaModelCreator.Tests;

public class ChatSegmenterTests
{
    [Fact]
    public void ProseCodeProse_SplitsInOrder()
    {
        var text =
            "建議把 main 改成：\n" +
            "```go\n" +
            "package main\n" +
            "func main() {}\n" +
            "```\n" +
            "這樣就能顯示 hello。";

        var segments = ChatSegmenter.Split(text);

        Assert.Equal(3, segments.Count);
        Assert.Equal(ChatSegmentKind.Text, segments[0].Kind);
        Assert.Contains("建議把 main", segments[0].Content);
        Assert.Equal(ChatSegmentKind.Code, segments[1].Kind);
        Assert.Equal("go", segments[1].Language);
        Assert.Contains("package main", segments[1].Content);
        Assert.Equal(ChatSegmentKind.Text, segments[2].Kind);
        Assert.Contains("hello", segments[2].Content);
    }

    [Fact]
    public void PlainProse_SingleTextSegment()
    {
        var segments = ChatSegmenter.Split("這裡沒有任何程式碼，只是一段說明。");

        Assert.Single(segments);
        Assert.Equal(ChatSegmentKind.Text, segments[0].Kind);
    }

    [Fact]
    public void OnlyCodeBlock_NoEmptyTextSegments()
    {
        var text = "```go\npackage main\n```";

        var segments = ChatSegmenter.Split(text);

        Assert.Single(segments);
        Assert.Equal(ChatSegmentKind.Code, segments[0].Kind);
        Assert.Equal("go", segments[0].Language);
    }

    [Fact]
    public void FenceWithoutLanguage_CodeSegmentWithEmptyLanguage()
    {
        var text = "```\nsome text\n```";

        var segments = ChatSegmenter.Split(text);

        Assert.Single(segments);
        Assert.Equal(ChatSegmentKind.Code, segments[0].Kind);
        Assert.Equal("", segments[0].Language);
        Assert.Contains("some text", segments[0].Content);
    }

    [Fact]
    public void TwoCodeBlocks_PreservesOrder()
    {
        var text =
            "```go\nA\n```\n" +
            "中間說明\n" +
            "```go\nB\n```";

        var segments = ChatSegmenter.Split(text);

        Assert.Equal(3, segments.Count);
        Assert.Equal(ChatSegmentKind.Code, segments[0].Kind);
        Assert.Contains("A", segments[0].Content);
        Assert.Equal(ChatSegmentKind.Text, segments[1].Kind);
        Assert.Equal(ChatSegmentKind.Code, segments[2].Kind);
        Assert.Contains("B", segments[2].Content);
    }

    [Fact]
    public void ApostropheFence_SplitsAsCode()
    {
        var text =
            "說明\n" +
            "'''go\n" +
            "package main\n" +
            "'''\n" +
            "結尾";

        var segments = ChatSegmenter.Split(text);

        Assert.Equal(3, segments.Count);
        Assert.Equal(ChatSegmentKind.Text, segments[0].Kind);
        Assert.Equal(ChatSegmentKind.Code, segments[1].Kind);
        Assert.Equal("go", segments[1].Language);
        Assert.Contains("package main", segments[1].Content);
        Assert.Equal(ChatSegmentKind.Text, segments[2].Kind);
    }

    [Fact]
    public void FenceWithSpaceBeforeLanguage_SplitsAsCode()
    {
        var text = "``` go\npackage main\n```";

        var segments = ChatSegmenter.Split(text);

        Assert.Single(segments);
        Assert.Equal(ChatSegmentKind.Code, segments[0].Kind);
        Assert.Equal("go", segments[0].Language);
    }

    [Fact]
    public void LongApostropheFence_SplitsAsCode()
    {
        var text =
            "'''''go\n" +
            "package main\n" +
            "'''''\n";

        var segments = ChatSegmenter.Split(text);

        Assert.Single(segments);
        Assert.Equal(ChatSegmentKind.Code, segments[0].Kind);
        Assert.Equal("go", segments[0].Language);
        Assert.Contains("package main", segments[0].Content);
    }

    [Fact]
    public void LongApostropheFenceWithSpaceBeforeLanguage_SplitsAsCode()
    {
        var text =
            "''' go\n" +
            "package main\n" +
            "'''''\n";

        var segments = ChatSegmenter.Split(text);

        Assert.Single(segments);
        Assert.Equal(ChatSegmentKind.Code, segments[0].Kind);
        Assert.Equal("go", segments[0].Language);
        Assert.Contains("package main", segments[0].Content);
    }

    [Fact]
    public void ClosedApostropheFenceBeforeUnclosedTail_StillSplitsClosedCode()
    {
        var text =
            "說明\n" +
            "'''go\n" +
            "package main\n" +
            "'''\n" +
            "後面模型又開始了一個未閉合區塊\n" +
            "'''go\n" +
            "func incomplete() {\n";

        var segments = ChatSegmenter.Split(text);

        Assert.Equal(3, segments.Count);
        Assert.Equal(ChatSegmentKind.Text, segments[0].Kind);
        Assert.Equal(ChatSegmentKind.Code, segments[1].Kind);
        Assert.Equal("go", segments[1].Language);
        Assert.Contains("package main", segments[1].Content);
        Assert.Equal(ChatSegmentKind.Text, segments[2].Kind);
        Assert.Contains("func incomplete", segments[2].Content);
    }

    [Theory]
    [InlineData("csharp")]
    [InlineData("bash")]
    [InlineData("json")]
    [InlineData("xml")]
    [InlineData("markdown")]
    [InlineData("typescript")]
    [InlineData("go")]
    public void ApostropheFenceWithAnyLanguage_SplitsAsCode(string language)
    {
        var text =
            $"'''{language}\n" +
            "sample content\n" +
            "'''\n";

        var segments = ChatSegmenter.Split(text);

        Assert.Single(segments);
        Assert.Equal(ChatSegmentKind.Code, segments[0].Kind);
        Assert.Equal(language, segments[0].Language);
        Assert.Contains("sample content", segments[0].Content);
    }

    [Theory]
    [InlineData("csharp")]
    [InlineData("bash")]
    [InlineData("json")]
    public void LongApostropheFenceWithAnyLanguage_SplitsAsCode(string language)
    {
        var text =
            $"''''''{language}\n" +
            "sample content\n" +
            "''''''\n";

        var segments = ChatSegmenter.Split(text);

        Assert.Single(segments);
        Assert.Equal(ChatSegmentKind.Code, segments[0].Kind);
        Assert.Equal(language, segments[0].Language);
        Assert.Contains("sample content", segments[0].Content);
    }

    [Fact]
    public void ApostropheFenceWithoutLanguage_SplitsAsCode()
    {
        var text =
            "'''\n" +
            "sample content\n" +
            "'''\n";

        var segments = ChatSegmenter.Split(text);

        Assert.Single(segments);
        Assert.Equal(ChatSegmentKind.Code, segments[0].Kind);
        Assert.Equal("", segments[0].Language);
        Assert.Contains("sample content", segments[0].Content);
    }

    [Fact]
    public void ApostropheBashFence_PreservesBashLanguageForExecutionButton()
    {
        var text =
            "'''bash\n" +
            "dotnet test\n" +
            "'''\n";

        var segments = ChatSegmenter.Split(text);

        Assert.Single(segments);
        Assert.Equal(ChatSegmentKind.Code, segments[0].Kind);
        Assert.Equal("bash", segments[0].Language);
        Assert.Contains("dotnet test", segments[0].Content);
    }
}
