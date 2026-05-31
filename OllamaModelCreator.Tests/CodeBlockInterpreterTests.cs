using OllamaModelCreator.Core;
using Xunit;

namespace OllamaModelCreator.Tests;

public class CodeBlockInterpreterTests
{
    [Fact]
    public void GoFullFileBlock_ReturnsRewrite()
    {
        var response =
            "好的，這是修改後的程式碼：\n\n" +
            "```go\n" +
            "package main\n\n" +
            "import \"fmt\"\n\n" +
            "func main() {\n" +
            "\tfmt.Println(\"hello world\")\n" +
            "}\n" +
            "```\n";

        var result = CodeBlockInterpreter.TryGetFullFileRewrite(response, "main.go");

        Assert.NotNull(result);
        Assert.StartsWith("package main", result);
        Assert.Contains("hello world", result);
    }

    [Fact]
    public void GoSnippetWithoutPackage_ReturnsNull()
    {
        // A small model often emits only the changed lines, not a whole file.
        // Overwriting the file with a snippet would destroy it, so refuse.
        var response =
            "加上這行就好：\n\n" +
            "```go\n" +
            "fmt.Println(\"hello world\")\n" +
            "```\n";

        var result = CodeBlockInterpreter.TryGetFullFileRewrite(response, "main.go");

        Assert.Null(result);
    }

    [Fact]
    public void ProseWithoutCodeBlock_ReturnsNull()
    {
        var response = "你可以在 main 函式裡呼叫 fmt.Println 來顯示 hello world。";

        var result = CodeBlockInterpreter.TryGetFullFileRewrite(response, "main.go");

        Assert.Null(result);
    }

    [Fact]
    public void WrongLanguageBlock_ReturnsNull()
    {
        var response =
            "```python\n" +
            "print('hello world')\n" +
            "```\n";

        var result = CodeBlockInterpreter.TryGetFullFileRewrite(response, "main.go");

        Assert.Null(result);
    }

    [Fact]
    public void MultipleCompatibleBlocks_ReturnsNull()
    {
        // Two candidate files = ambiguous; refuse rather than guess which to write.
        var response =
            "方案一：\n```go\npackage main\nfunc main() {}\n```\n" +
            "方案二：\n```go\npackage main\nfunc main() { println(1) }\n```\n";

        var result = CodeBlockInterpreter.TryGetFullFileRewrite(response, "main.go");

        Assert.Null(result);
    }

    [Fact]
    public void CSharpFullFile_ReturnsRewrite()
    {
        var response =
            "```csharp\n" +
            "namespace Demo;\n\n" +
            "public class Foo\n{\n    public void Bar() { }\n}\n" +
            "```\n";

        var result = CodeBlockInterpreter.TryGetFullFileRewrite(response, "Foo.cs");

        Assert.NotNull(result);
        Assert.Contains("class Foo", result);
    }

    [Fact]
    public void CSharpSnippet_ReturnsNull()
    {
        var response =
            "```csharp\n" +
            "Console.WriteLine(\"hello world\");\n" +
            "```\n";

        var result = CodeBlockInterpreter.TryGetFullFileRewrite(response, "Foo.cs");

        Assert.Null(result);
    }
}
