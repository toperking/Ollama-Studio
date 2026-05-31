using System.Text.RegularExpressions;

namespace OllamaModelCreator.Core;

public static class TerminalCommandExtractor
{
    // Pulls an explicit allowed command (e.g. "dotnet run") embedded anywhere in a chat
    // message, so "那請 dotnet run" / "哪請 dotnet run" runs directly instead of going to the
    // slow model path. Arguments are restricted to ASCII so trailing Chinese (a comment or
    // question) is never swallowed as command arguments. At least one argument/subcommand is
    // required, so a bare "dotnet" or "git" is not executed by accident.
    public static bool TryExtractEmbeddedCommand(
        string? text,
        IReadOnlyCollection<string> allowedExecutables,
        out string command)
    {
        command = "";
        if (string.IsNullOrWhiteSpace(text) || allowedExecutables.Count == 0)
            return false;

        // Do not auto-run when the user is clearly asking *about* the command.
        if (text.IndexOfAny(new[] { '?', '？' }) >= 0 || text.Contains('嗎'))
            return false;

        var executablePattern = string.Join("|", allowedExecutables.Select(Regex.Escape));
        var match = Regex.Match(
            text,
            $@"\b(?:{executablePattern})\b(?:\s+[A-Za-z0-9_.:=/\\-]+)+",
            RegexOptions.IgnoreCase);
        if (!match.Success)
            return false;

        var candidate = match.Value.Trim();
        var executable = candidate.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
        if (!allowedExecutables.Any(e => string.Equals(e, executable, StringComparison.OrdinalIgnoreCase)))
            return false;

        command = candidate;
        return true;
    }
}
