using Models.Public;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;

namespace OllamaModelCreator.ViewModels
{
    public class MainWindowViewModel : BaseViewModel
    {
        private const int MaxModelContext = 32768;
        private const int MaxModelPredict = 32768;

        public override string ViewTitle => "OLLAMA STUDIO";

        // ── Tab navigation ─────────────────────────────────────────────
        public ChatViewModel ChatVM { get; } = new();

        private int _tabIndex = 0;

        public bool IsCreateTab => _tabIndex == 0;
        public bool IsChatTab   => _tabIndex == 1;

        public ICommand SelectCreateTabCommand { get; }
        public ICommand SelectChatTabCommand   { get; }

        private void SwitchTab(int idx)
        {
            if (_tabIndex == idx) return;
            _tabIndex = idx;
            OnPropertyChanged(nameof(IsCreateTab));
            OnPropertyChanged(nameof(IsChatTab));
        }

        private void NotifyCanCreateChanged()
        {
            OnPropertyChanged(nameof(CanCreate));
            CommandManager.InvalidateRequerySuggested();
        }

        // ── File & Model ──────────────────────────────────────────────
        private string _ggufFilePath = "";
        public string GgufFilePath
        {
            get => _ggufFilePath;
            set { SetProperty(ref _ggufFilePath, value); GenerateModelfile(); NotifyCanCreateChanged(); }
        }

        private string _modelName = "";
        public string ModelName
        {
            get => _modelName;
            set { SetProperty(ref _modelName, value); GenerateModelfile(); NotifyCanCreateChanged(); }
        }

        // ── Template ─────────────────────────────────────────────────
        public ObservableCollection<string> Templates { get; } = new()
        {
            "Qwen / ChatML",
            "LLaMA 3",
            "Mistral / Instruct",
            "Phi-3",
            "No Template"
        };

        private string _selectedTemplate = "Qwen / ChatML";
        public string SelectedTemplate
        {
            get => _selectedTemplate;
            set { SetProperty(ref _selectedTemplate, value); ApplyTemplateDefaults(value); GenerateModelfile(); }
        }

        private string _systemPrompt = "";
        public string SystemPrompt
        {
            get => _systemPrompt;
            set { SetProperty(ref _systemPrompt, value); GenerateModelfile(); }
        }

        // ── Parameters ────────────────────────────────────────────────
        private int _numCtx = MaxModelContext;
        public int NumCtx
        {
            get => _numCtx;
            set { SetProperty(ref _numCtx, Math.Clamp(value, 512, MaxModelContext)); GenerateModelfile(); }
        }

        private int _numPredict = 32768;
        public int NumPredict
        {
            get => _numPredict;
            set { SetProperty(ref _numPredict, Math.Clamp(value, 128, MaxModelPredict)); GenerateModelfile(); }
        }

        private double _temperature = 1.0;
        public double Temperature
        {
            get => _temperature;
            set { SetProperty(ref _temperature, value); GenerateModelfile(); }
        }

        private double _topP = 1.0;
        public double TopP
        {
            get => _topP;
            set { SetProperty(ref _topP, value); GenerateModelfile(); }
        }

        private int _topK = 20;
        public int TopK
        {
            get => _topK;
            set { SetProperty(ref _topK, value < 0 ? 0 : value); GenerateModelfile(); }
        }

        private string _stopTokens = "<|im_start|>\n<|im_end|>";
        public string StopTokens
        {
            get => _stopTokens;
            set { SetProperty(ref _stopTokens, value); GenerateModelfile(); }
        }

        // ── Preview ───────────────────────────────────────────────────
        private string _modelfileContent = "";
        public string ModelfileContent
        {
            get => _modelfileContent;
            set => SetProperty(ref _modelfileContent, value);
        }

        // ── Log ───────────────────────────────────────────────────────
        private string _outputLog = "[ OLLAMA STUDIO  v1.0 ]\n[ Ready. Select a GGUF file to begin. ]\n";
        public string OutputLog
        {
            get => _outputLog;
            set => SetProperty(ref _outputLog, value);
        }

        // ── Status ────────────────────────────────────────────────────
        private string _statusText = "READY";
        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        private bool _isCreating = false;
        public bool IsCreating
        {
            get => _isCreating;
            set { SetProperty(ref _isCreating, value); NotifyCanCreateChanged(); }
        }

        public bool CanCreate =>
            !IsCreating &&
            !string.IsNullOrWhiteSpace(GgufFilePath) &&
            !string.IsNullOrWhiteSpace(ModelName);

        // ── Commands ──────────────────────────────────────────────────
        public ICommand BrowseGgufCommand    { get; }
        public ICommand CreateModelCommand   { get; }
        public ICommand HalveCtxCommand      { get; }
        public ICommand DoubleCtxCommand     { get; }
        public ICommand HalvePredCommand     { get; }
        public ICommand DoublePredCommand    { get; }

        public MainWindowViewModel()
        {
            SelectCreateTabCommand = new RelayCommand<object>(_ => SwitchTab(0));
            SelectChatTabCommand   = new RelayCommand<object>(_ => SwitchTab(1));
            BrowseGgufCommand      = new RelayCommand<object>(_ => BrowseGguf());
            CreateModelCommand   = new RelayCommand<object>(async _ => await CreateModel(), _ => CanCreate);
            HalveCtxCommand      = new RelayCommand<object>(_ => NumCtx  = Math.Max(512,    NumCtx   / 2));
            DoubleCtxCommand     = new RelayCommand<object>(_ => NumCtx  = Math.Min(MaxModelContext, NumCtx   * 2));
            HalvePredCommand     = new RelayCommand<object>(_ => NumPredict = Math.Max(512, NumPredict / 2));
            DoublePredCommand    = new RelayCommand<object>(_ => NumPredict = Math.Min(MaxModelPredict, NumPredict * 2));
            GenerateModelfile();
        }

        // ── File browse ───────────────────────────────────────────────
        private void BrowseGguf()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "GGUF Files (*.gguf)|*.gguf|All Files (*.*)|*.*",
                Title  = "Select GGUF Model File"
            };
            if (dlg.ShowDialog() != true) return;
            GgufFilePath = dlg.FileName;
            if (string.IsNullOrEmpty(ModelName))
            {
                ModelName = Path.GetFileNameWithoutExtension(dlg.FileName)
                    .ToLower().Replace(" ", "-").Replace("_", "-");
            }
        }

        // ── Template defaults ─────────────────────────────────────────
        private void ApplyTemplateDefaults(string template)
        {
            StopTokens = template switch
            {
                "Qwen / ChatML"      => "<|im_start|>\n<|im_end|>",
                "LLaMA 3"            => "<|eot_id|>\n<|end_of_text|>",
                "Mistral / Instruct" => "[INST]\n[/INST]",
                "Phi-3"              => "<|end|>",
                _                    => ""
            };
        }

        // ── Modelfile generation ──────────────────────────────────────
        private void GenerateModelfile()
        {
            var sb = new StringBuilder();
            string fromPath = string.IsNullOrWhiteSpace(GgufFilePath) ? "./model.gguf" : GgufFilePath;
            sb.AppendLine($"FROM {fromPath}");
            sb.AppendLine();

            string tpl = GetTemplate(SelectedTemplate);
            if (!string.IsNullOrEmpty(tpl))
            {
                sb.Append("TEMPLATE \"\"\"");
                sb.Append(tpl);
                sb.AppendLine("\"\"\"");
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(SystemPrompt))
            {
                sb.AppendLine($"SYSTEM \"\"\"{SystemPrompt}\"\"\"");
                sb.AppendLine();
            }

            foreach (var line in StopTokens.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (!string.IsNullOrWhiteSpace(line))
                    sb.AppendLine($"PARAMETER stop \"{line.Trim()}\"");

            sb.AppendLine($"PARAMETER temperature {Temperature:F2}");
            sb.AppendLine($"PARAMETER top_p {TopP:F2}");
            sb.AppendLine($"PARAMETER top_k {TopK}");
            sb.AppendLine($"PARAMETER num_ctx {NumCtx}");
            sb.AppendLine($"PARAMETER num_predict {NumPredict}");

            ModelfileContent = sb.ToString();
        }

        private static string GetTemplate(string name) => name switch
        {
            "Qwen / ChatML"      => QWEN_TEMPLATE,
            "LLaMA 3"            => LLAMA3_TEMPLATE,
            "Mistral / Instruct" => MISTRAL_TEMPLATE,
            "Phi-3"              => PHI3_TEMPLATE,
            _                    => ""
        };

        private void AppendLog(string text) =>
            UpdateUI(() => OutputLog += text + "\n");

        // ── Create model ──────────────────────────────────────────────
        private async Task CreateModel()
        {
            if (string.IsNullOrWhiteSpace(GgufFilePath))
            {
                StatusText = "SELECT GGUF FILE";
                AppendLog("[!] Select a GGUF file before creating a model.");
                return;
            }

            if (string.IsNullOrWhiteSpace(ModelName))
            {
                StatusText = "ENTER MODEL NAME";
                AppendLog("[!] Enter a model name before creating a model.");
                return;
            }

            if (!File.Exists(GgufFilePath))
            {
                StatusText = "GGUF FILE NOT FOUND";
                AppendLog($"[!] GGUF file not found: {GgufFilePath}");
                return;
            }

            if (IsCreating) return;
            IsCreating = true;
            StatusText = "CREATING...";

            string modelfilePath = Path.Combine(Path.GetTempPath(), $"Modelfile_{ModelName}");
            try
            {
                File.WriteAllText(modelfilePath, ModelfileContent);
                AppendLog($"\n[>>] Modelfile  →  {modelfilePath}");
                AppendLog($"[>>] ollama create {ModelName} -f \"{modelfilePath}\"");
                AppendLog("──────────────────────────────────────────────────");

                var psi = new ProcessStartInfo
                {
                    FileName               = "ollama",
                    Arguments              = $"create {ModelName} -f \"{modelfilePath}\"",
                    UseShellExecute        = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding  = Encoding.UTF8,
                    CreateNoWindow         = true,
                    WorkingDirectory       = Path.GetDirectoryName(GgufFilePath) ?? Path.GetTempPath()
                };

                using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                proc.OutputDataReceived += (_, e) => { if (e.Data != null) AppendLog(e.Data); };
                proc.ErrorDataReceived  += (_, e) => { if (e.Data != null) AppendLog(e.Data); };

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                await proc.WaitForExitAsync();

                AppendLog("──────────────────────────────────────────────────");
                if (proc.ExitCode == 0)
                {
                    // Share model name with Chat tab
                    DataServices.LastCreatedModel = ModelName;
                    AppendLog($"[OK] Model '{ModelName}' created successfully!");
                    StatusText = "MODEL CREATED";
                }
                else
                {
                    AppendLog($"[ERR] Exit code {proc.ExitCode}");
                    StatusText = "ERROR";
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[ERR] {ex.Message}");
                if (ex.Message.Contains("cannot find") || ex.Message.Contains("No such"))
                    AppendLog("[!] Ensure 'ollama' is installed and in your PATH.");
                StatusText = "ERROR";
            }
            finally
            {
                IsCreating = false;
            }
        }

        public override void Loaded(object parameter)   => GenerateModelfile();
        public override void Unloaded(object parameter) { }

        // ── Template constants ────────────────────────────────────────
        private const string QWEN_TEMPLATE =
@"{{- if .System }}<|im_start|>system
{{ .System }}<|im_end|>
{{ end }}{{- if .Tools }}<|im_start|>system
# Tools

You may call one or more functions to assist with the user query.

Available tools:
{{- range .Tools }}
{{- . | json }}
{{- end }}<|im_end|>
{{ end }}{{- range .Messages }}{{- if eq .Role ""tool"" }}<|im_start|>user
<tool_response>
{{ .Content }}
</tool_response><|im_end|>
{{- else }}<|im_start|>{{ .Role }}
{{- if .ToolCalls }}
{{- range .ToolCalls }}
<tool_call>
{{- . | json }}
</tool_call>
{{- end }}
{{- else }} {{ .Content }}{{- end }}<|im_end|>
{{- end }}
{{ end }}<|im_start|>assistant
";

        private const string LLAMA3_TEMPLATE =
@"{{- if .System }}<|start_header_id|>system<|end_header_id|>

{{ .System }}<|eot_id|>{{ end }}{{- range .Messages }}<|start_header_id|>{{ .Role }}<|end_header_id|>

{{ .Content }}<|eot_id|>{{ end }}<|start_header_id|>assistant<|end_header_id|>

";

        private const string MISTRAL_TEMPLATE =
@"[INST] {{- if .System }}{{ .System }} {{ end }}{{ .Prompt }} [/INST]
";

        private const string PHI3_TEMPLATE =
@"{{- if .System }}<|system|>
{{ .System }}<|end|>
{{ end }}{{- range .Messages }}<|{{ .Role }}|>
{{ .Content }}<|end|>
{{ end }}<|assistant|>
";
    }
}
