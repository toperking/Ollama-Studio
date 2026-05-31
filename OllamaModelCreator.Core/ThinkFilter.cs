using System.Text.RegularExpressions;

namespace OllamaModelCreator.Core;

public static class ThinkFilter
{
    private static readonly Regex ThinkBlock = new(
        "<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UnclosedThink = new(
        "<think>.*$", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Remove <think>...</think> reasoning so it never shows in a chat bubble.
    public static string Strip(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var withoutClosed = ThinkBlock.Replace(text, "");
        return UnclosedThink.Replace(withoutClosed, "");
    }
}
