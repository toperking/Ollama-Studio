using Models.Public;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace OllamaModelCreator.Models
{
    public class ChatMessage : CommonBase
    {
        public string Role { get; init; } = "";
        public bool IsUser      => Role == "user";
        public bool IsAssistant => Role == "assistant";
        public bool IsSystem    => Role == "system";
        public bool IsCode      => Role == "code";
        public bool IsIntent    => Role == "intent";   // compact intent-classification chip
        public bool IsRunPlan   => Role == "run-plan";
        public bool HasContinueAction =>
            IsAssistant &&
            !string.IsNullOrWhiteSpace(ContinueSummaryText) &&
            !string.IsNullOrWhiteSpace(ContinueOriginalRequest);
        public bool HasChoices => IsAssistant && Choices.Count > 0;
        public IReadOnlyList<AssistantContentPart> ContentParts => BuildAssistantContentParts();

        public string Language { get; init; } = "";
        public string ExecutionCommands { get; init; } = "";
        public string ContinueSummaryText { get; set; } = "";
        public string ContinueOriginalRequest { get; set; } = "";
        private IReadOnlyList<AssistantChoice> _choices = new List<AssistantChoice>();
        public IReadOnlyList<AssistantChoice> Choices
        {
            get => _choices;
            init
            {
                _choices = value;
                OnPropertyChanged(nameof(Choices));
                OnPropertyChanged(nameof(HasChoices));
                OnPropertyChanged(nameof(ContentParts));
            }
        }

        public void SetChoices(IReadOnlyList<AssistantChoice> choices)
        {
            _choices = choices;
            OnPropertyChanged(nameof(Choices));
            OnPropertyChanged(nameof(HasChoices));
            OnPropertyChanged(nameof(ContentParts));
        }
        public string CodeHeader => string.IsNullOrWhiteSpace(Language) ? "CODE" : $"CODE · {Language}";

        private static readonly string[] ShellLanguages =
            { "bash", "sh", "shell", "zsh", "powershell", "pwsh", "ps1", "console", "shell-command", "terminal" };

        // Shell/command code blocks can be executed via the terminal pipeline.
        public bool IsShellCode =>
            IsCode && System.Array.Exists(ShellLanguages,
                lang => lang.Equals(Language, System.StringComparison.OrdinalIgnoreCase));

        private string _content = "";
        public string Content
        {
            get => _content;
            set
            {
                if (SetProperty(ref _content, value))
                    OnPropertyChanged(nameof(ContentParts));
            }
        }

        private IReadOnlyList<AssistantContentPart> BuildAssistantContentParts()
        {
            if (!IsAssistant || Choices.Count == 0 || string.IsNullOrWhiteSpace(Content))
                return new[] { new AssistantContentPart { Text = Content } };

            var parts = new List<AssistantContentPart>();
            var matchedChoices = new HashSet<AssistantChoice>();
            var textBuffer = new StringBuilder();
            var choiceBuffer = new StringBuilder();
            AssistantChoice? currentChoice = null;

            void FlushText()
            {
                if (textBuffer.Length == 0)
                    return;

                parts.Add(new AssistantContentPart
                {
                    Text = textBuffer.ToString().TrimEnd()
                });
                textBuffer.Clear();
            }

            void FlushChoice()
            {
                if (currentChoice == null)
                    return;

                parts.Add(new AssistantContentPart
                {
                    Text = choiceBuffer.ToString().TrimEnd(),
                    Choice = currentChoice
                });
                matchedChoices.Add(currentChoice);
                currentChoice = null;
                choiceBuffer.Clear();
            }

            foreach (var rawLine in Content.Replace("\r\n", "\n").Split('\n'))
            {
                var match = Regex.Match(
                    rawLine.TrimStart('*', '-', ' ', '\t'),
                    @"^(?:\*\*)?(?:方案|選項|Option)\s*([A-Da-d])(?:\*\*)?\s*[:：\-)]?.*$",
                    RegexOptions.IgnoreCase);

                if (match.Success)
                {
                    FlushChoice();
                    FlushText();
                    var key = match.Groups[1].Value.ToUpperInvariant();
                    currentChoice = Choices.FirstOrDefault(choice =>
                        choice.Label.Equals($"方案 {key}", System.StringComparison.OrdinalIgnoreCase));
                    if (currentChoice != null)
                    {
                        choiceBuffer.AppendLine(rawLine);
                        continue;
                    }
                }

                if (currentChoice != null)
                {
                    var nextLooksLikeSection = Regex.IsMatch(
                        rawLine.Trim(),
                        @"^(?:#{1,6}\s*)?(內容摘要|摘要|分析|建議|建议|結語|结语|可選下一步|可选下一步)\s*[:：]?\s*$",
                        RegexOptions.IgnoreCase);

                    if (nextLooksLikeSection)
                    {
                        FlushChoice();
                        textBuffer.AppendLine(rawLine);
                    }
                    else
                    {
                        choiceBuffer.AppendLine(rawLine);
                    }
                }
                else
                {
                    textBuffer.AppendLine(rawLine);
                }
            }

            FlushChoice();
            FlushText();
            foreach (var choice in Choices.Where(choice => !matchedChoices.Contains(choice)))
            {
                parts.Add(new AssistantContentPart
                {
                    Text = choice.Prompt,
                    Choice = choice
                });
            }

            return parts.Count == 0
                ? new[] { new AssistantContentPart { Text = Content } }
                : parts;
        }
    }
}
