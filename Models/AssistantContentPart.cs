namespace OllamaModelCreator.Models
{
    public class AssistantContentPart
    {
        public string Text { get; init; } = "";
        public AssistantChoice? Choice { get; init; }
        public bool IsChoice => Choice != null;
        public bool IsText => Choice == null;
    }
}
