namespace OllamaModelCreator.Core;

public static class ToolResultClassifier
{
    // A workspace tool result is worth a follow-up AI analysis when the model read a file
    // (`[OK] read ...`) OR listed a directory (`[OK] list ...`). Listing was previously
    // excluded, so asking to read a folder produced only the raw listing with no analysis.
    public static bool ShouldAnalyzeAfterToolResult(string? resultText)
    {
        if (string.IsNullOrEmpty(resultText))
            return false;

        return resultText.Contains("[OK] read ", StringComparison.OrdinalIgnoreCase) ||
               resultText.Contains("[OK] list ", StringComparison.OrdinalIgnoreCase);
    }
}
