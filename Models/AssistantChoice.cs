namespace OllamaModelCreator.Models
{
    public class AssistantChoice
    {
        public string Label { get; init; } = "";
        public string Prompt { get; init; } = "";
        public string SummaryText { get; init; } = "";
        public string OriginalRequest { get; init; } = "";
        public string ActionKind { get; init; } = "";
        public ChatMessage? SourceMessage { get; set; }
    }
}
