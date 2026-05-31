using OllamaModelCreator.Core;
using Xunit;

namespace OllamaModelCreator.Tests;

public class ProjectScaffoldTests
{
    [Fact]
    public void ConsoleProgramRequest_DefaultsToConsole()
    {
        var req = ProjectScaffold.TryParse("create a C# console program");

        Assert.NotNull(req);
        Assert.Equal("console", req!.Template);
        Assert.Equal("App", req.Name);
    }

    [Fact]
    public void DesktopAppRequest_InfersWpf()
    {
        var req = ProjectScaffold.TryParse("\u5efa\u7acb\u4e00\u500b C# WPF \u8996\u7a97\u7a0b\u5f0f");

        Assert.NotNull(req);
        Assert.Equal("wpf", req!.Template);
    }

    [Fact]
    public void NamedProjectRequest_ExtractsName()
    {
        var req = ProjectScaffold.TryParse("create a console app named Calculator");

        Assert.NotNull(req);
        Assert.Equal("Calculator", req!.Name);
    }

    [Fact]
    public void ChineseNamedProject_ExtractsName()
    {
        var req = ProjectScaffold.TryParse("\u5efa\u7acb\u4e00\u500b C# \u7a0b\u5f0f \u547d\u540d\u70ba SalesTool");

        Assert.NotNull(req);
        Assert.Equal("SalesTool", req!.Name);
    }

    [Fact]
    public void ChineseCalculatorRequest_ParsesAsConsoleCalculator()
    {
        var req = ProjectScaffold.TryParse("\u5efa\u7acb\u4e00\u652f \u8a08\u7b97\u6a5f\u7a0b\u5f0f for c#");

        Assert.NotNull(req);
        Assert.Equal("console", req!.Template);
        Assert.Equal("MagicCalculator", req.Name);
    }

    [Fact]
    public void ChineseDesignCalculatorRequest_ParsesAsConsoleCalculator()
    {
        var req = ProjectScaffold.TryParse("\u53ef\u4ee5\u8a2d\u8a08\u4e00\u96bb\u8a08\u7b97\u6a5f\u7a0b\u5f0f for C#");

        Assert.NotNull(req);
        Assert.Equal("console", req!.Template);
        Assert.Equal("MagicCalculator", req.Name);
    }

    [Fact]
    public void FileEditRequest_IsNotAProject()
    {
        Assert.Null(ProjectScaffold.TryParse("\u4fee\u6539 main.go"));
        Assert.Null(ProjectScaffold.TryParse("\u5efa\u7acb Utils.cs"));
    }

    [Fact]
    public void PlainQuestion_IsNotAProject()
    {
        Assert.Null(ProjectScaffold.TryParse("\u9019\u6bb5\u7a0b\u5f0f\u5728\u505a\u4ec0\u9ebc"));
    }
}
