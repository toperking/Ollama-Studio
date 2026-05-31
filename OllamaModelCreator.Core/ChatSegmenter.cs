using System.Text.RegularExpressions;

namespace OllamaModelCreator.Core;

public enum ChatSegmentKind
{
    Text,
    Code
}

public sealed record ChatSegment(ChatSegmentKind Kind, string Content, string Language);

public static class ChatSegmenter
{
    private static readonly Regex FenceRegex = new(
        @"(?:`{3,}[ \t]*([a-zA-Z0-9_#+.-]*)[ \t]*\r?\n(.*?)`{3,}|'{3,}[ \t]*([a-zA-Z0-9_#+.-]*)[ \t]*\r?\n(.*?)'{3,})",
        RegexOptions.Singleline | RegexOptions.Compiled);

    public static IReadOnlyList<ChatSegment> Split(string text)
    {
        var segments = new List<ChatSegment>();
        if (string.IsNullOrEmpty(text))
            return segments;

        var pos = 0;
        foreach (Match match in FenceRegex.Matches(text))
        {
            if (match.Index > pos)
                AddText(segments, text[pos..match.Index]);

            var language = (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[3].Value).Trim();
            var content = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[4].Value;
            segments.Add(new ChatSegment(ChatSegmentKind.Code, content, language));

            pos = match.Index + match.Length;
        }

        if (pos < text.Length)
            AddText(segments, text[pos..]);

        return segments;
    }

    private static void AddText(List<ChatSegment> segments, string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length > 0)
            segments.Add(new ChatSegment(ChatSegmentKind.Text, trimmed, ""));
    }
}
