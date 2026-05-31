using System.Text.RegularExpressions;

namespace OllamaModelCreator.Core;

public static class CodeBlockInterpreter
{
    private static readonly Regex CodeBlockRegex = new(
        "```([a-zA-Z0-9_#+.-]+)\\s*\\r?\\n(.*?)```",
        RegexOptions.Singleline | RegexOptions.Compiled);

    public static string? TryGetFullFileRewrite(string assistantText, string targetPath)
    {
        var fileLanguage = GetLanguageForPath(targetPath);
        if (string.IsNullOrEmpty(fileLanguage))
            return null;

        var blocks = CodeBlockRegex.Matches(assistantText)
            .Select(m => (Lang: m.Groups[1].Value, Content: m.Groups[2].Value))
            .Where(b => IsCompatibleCodeBlock(b.Lang, fileLanguage))
            .ToList();

        if (blocks.Count != 1)
            return null;

        var content = blocks[0].Content;
        if (!LooksLikeCompleteFile(content, fileLanguage))
            return null;

        return content;
    }

    // A small model often emits only the changed lines. Overwriting the file with a
    // snippet would destroy it, so only accept a block that carries the language's
    // structural file marker. Unknown languages are refused (conservative).
    private static bool LooksLikeCompleteFile(string content, string fileLanguage)
    {
        return fileLanguage switch
        {
            "go" => Regex.IsMatch(content, @"(^|\n)\s*package\s+\w+"),
            "csharp" => Regex.IsMatch(content, @"\b(namespace|class|struct|interface|record|enum)\s+\w"),
            _ => false
        };
    }

    private static string GetLanguageForPath(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".go" => "go",
            ".cs" => "csharp",
            ".xaml" => "xml",
            ".xml" => "xml",
            ".json" => "json",
            ".md" => "markdown",
            ".yml" or ".yaml" => "yaml",
            ".js" => "javascript",
            ".ts" => "typescript",
            ".html" => "html",
            ".css" => "css",
            ".py" => "python",
            ".txt" => "text",
            _ => ""
        };
    }

    private static bool IsCompatibleCodeBlock(string blockLanguage, string fileLanguage)
    {
        if (string.IsNullOrWhiteSpace(blockLanguage) || string.IsNullOrWhiteSpace(fileLanguage))
            return false;

        var lang = blockLanguage.ToLowerInvariant();
        if (lang == fileLanguage) return true;

        return fileLanguage switch
        {
            "csharp" => lang is "cs" or "c#",
            "xml" => lang is "xaml",
            "javascript" => lang is "js",
            "typescript" => lang is "ts",
            "markdown" => lang is "md",
            "yaml" => lang is "yml",
            _ => false
        };
    }
}
