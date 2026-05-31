using System.Text.RegularExpressions;

namespace OllamaModelCreator.Core;

public sealed record ProjectRequest(string Template, string Name);

public static class ProjectScaffold
{
    private static readonly string[] CreateVerbs =
    {
        "create", "new", "make", "scaffold", "generate", "design",
        "\u5efa\u7acb", "\u5275\u5efa", "\u521b\u5efa", "\u65b0\u589e",
        "\u7522\u751f", "\u4ea7\u751f", "\u751f\u6210",
        "\u8a2d\u8a08", "\u8bbe\u8ba1", "\u505a\u4e00\u500b", "\u505a\u4e00\u4e2a"
    };

    private static readonly string[] ProjectNouns =
    {
        "project", "app", "program", "application", "console", "calculator",
        "\u5c08\u6848", "\u9879\u76ee", "\u7a0b\u5f0f", "\u5e94\u7528",
        "\u61c9\u7528", "\u8a08\u7b97\u6a5f", "\u8ba1\u7b97\u5668",
        "\u8a08\u7b97\u5668", "wpf"
    };

    public static ProjectRequest? TryParse(string userText)
    {
        if (string.IsNullOrWhiteSpace(userText))
            return null;

        // ASCII-only filename chars: .NET \w matches CJK, so Chinese text adjacent to an
        // extension (e.g. "修改main.go") would falsely look like a filename reference.
        if (Regex.IsMatch(userText, @"[A-Za-z0-9_./\\-]+\.(?:cs|go|xaml|json|md|txt|xml|yml|yaml)", RegexOptions.IgnoreCase))
            return null;

        if (!ContainsAny(userText, CreateVerbs) || !ContainsAny(userText, ProjectNouns))
            return null;

        return new ProjectRequest(InferTemplate(userText), InferName(userText));
    }

    private static string InferTemplate(string text)
    {
        if (ContainsAny(text, "wpf", "gui", "window", "\u8996\u7a97", "\u7a97\u53e3", "\u684c\u9762"))
            return "wpf";
        if (ContainsAny(text, "library", "classlib", "\u985e\u5225\u5eab", "\u7c7b\u5e93"))
            return "classlib";
        return "console";
    }

    private static string InferName(string text)
    {
        foreach (var pattern in new[]
                 {
                     @"(?:named|called|name|-n)\s+([A-Za-z_][A-Za-z0-9_]*)",
                     @"(?:\u547d\u540d\u70ba|\u547d\u540d\u4e3a|\u540d\u7a31|\u540d\u79f0|\u53eb\u505a)\s*([A-Za-z_][A-Za-z0-9_]*)",
                     @"for\s+([A-Za-z_][A-Za-z0-9_]*)"
                 })
        {
            var match = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var candidate = match.Groups[1].Value;
                if (!IsLanguageToken(candidate))
                    return candidate;
            }
        }

        if (ContainsAny(text, "calculator", "\u8a08\u7b97\u6a5f", "\u8ba1\u7b97\u5668", "\u8a08\u7b97\u5668"))
            return "MagicCalculator";

        return "App";
    }

    private static bool IsLanguageToken(string value) =>
        value.Equals("csharp", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("cs", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("c", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAny(string text, params string[] needles) =>
        needles.Any(needle => text.Contains(needle, StringComparison.OrdinalIgnoreCase));
}
