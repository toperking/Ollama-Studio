using Models.Public;
using System.Collections.ObjectModel;

namespace OllamaModelCreator.Models
{
    public class CodeFileNode : CommonBase
    {
        public string Name { get; init; } = "";
        public string FullPath { get; init; } = "";
        public bool IsDirectory { get; init; }
        public ObservableCollection<CodeFileNode> Children { get; } = new();
    }
}
