using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using Models.Public;
using OllamaModelCreator.Core;
using OllamaModelCreator.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace OllamaModelCreator.ViewModels
{
    public class ChatViewModel : BaseViewModel
    {
        // Qwen3.5 and other reasoning models spend tokens inside <think>…</think> before the
        // visible answer. With a small num_predict the whole budget can be consumed by an
        // unclosed think block, leaving no visible text (the analysis follow-up then fell back
        // to the local summary). These limits give room for reasoning plus the final answer.
        private const int OllamaContextLimit = 8192;
        private const int OllamaResponseLimit = 32768;
        private const int OllamaChatTimeoutSeconds = 600;
        private const string AssistantWaitingText = "正在等待模型回應...";
        private const int MaxMcpContinuationRounds = 2;
        private const int MaxTerminalAutoRepairRounds = 4;
        private const int McpContinuationResponseLimit = 1800;
        private const int McpActionResponseLimit = 700;

        // Embedding-based intent classifier: before the AI module runs, the user message is
        // embedded with nomic-embed-text and matched (cosine) against per-category prototype
        // sentences. The winning intent is shown as a bubble and injected into the AI prompt.
        private const string IntentEmbedModel = "nomic-embed-text:latest";
        // Embedding fallback only fires for messages with no clear command word, and only
        // when it is both high-scoring and clearly ahead of the runner-up.
        private const double IntentConfidenceThreshold = 0.55;
        private const double IntentMarginThreshold = 0.04;
        private float[][]? _intentPrototypeVectors;       // one embedding per prototype sentence
        private string[]? _intentPrototypeLabels;          // category label aligned by index
        private string _lastIntentHint = "";               // injected into BuildFileCommandSystemPrompt
        private string _lastIntentLabel = "";              // gates tool execution (conversational vs file-op)
        private readonly SemaphoreSlim _intentPrototypeLock = new(1, 1);
        private readonly Plugins.McpFilesystemServer _filesystemMcp;
        private readonly Plugins.McpGitHubServer _gitMcp;

        // File-operation intent taxonomy. Prototype sentences seed the bge-m3 embedding
        // fallback; the keyword pass (ClassifyIntentByKeywords) handles the clear cases.
        private static readonly (string Label, string[] Prototypes)[] IntentCategories =
        {
            ("讀取檔案", new[] { "查看、讀取、打開、列出、搜尋檔案內容、查看目錄", "讀取 main.go 的內容", "列出 src 目錄" }),
            ("修改檔案", new[] { "修改檔案內容、替換文字、更新設定、編輯 main.go、調整程式碼", "把 requests 改成 httpx", "調整 package name" }),
            ("新增檔案", new[] { "建立新檔案、新增 README、新增測試檔、新增 config", "產生 utils.py", "建立一個新的類別檔案" }),
            ("刪除檔案", new[] { "刪除檔案、移除檔案、清理暫存檔", "移除 unused.js", "刪除暫存檔" }),
            ("重構程式", new[] { "重構、優化、最佳化、拆分函式、抽出類別、改善架構、改成 async", "優化這段程式", "抽出 service layer", "拆分這個大函式" }),
            ("修復錯誤", new[] { "修正錯誤、編譯錯誤、語法錯誤、undefined、Exception、panic", "修復 Go package 錯誤", "修正 import" }),
            ("AI回覆建議", new[] { "首先、其次、根據建議、請檢查、建議修改、確保符合、以下是", "綜上所述，建議的修改方向如下", "以下是修改後的程式碼" }),
            ("一般對話", new[] { "你好、謝謝、請問、說明一下、這是什麼", "哈囉", "今天過得如何" }),
        };

        public override string ViewTitle => "OLLAMA CHAT";

        private static readonly HttpClient _http = new()
        {
            BaseAddress = new Uri("http://localhost:11434"),
            Timeout     = TimeSpan.FromMinutes(10)
        };
        private static readonly HttpClient _semanticKernelHttp = new()
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        private static readonly SemaphoreSlim _ollamaStartupLock = new(1, 1);
        private static Process? _startedOllamaProcess;
        private static bool _ollamaShutdownHookRegistered;
        private static readonly Regex FileCommandRegex = new(
            "```(?:file-command|file_commands|filecommand|json)\\s*(.*?)```",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex DirectReadRequestRegex = new(
            "^\\s*(?:讀取|读取|打開|打开|開啟|开启|open|read)\\s+(.+?)\\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex TerminalCommandRegex = new(
            "```(?:terminal-command|shell-command|workspace-command)\\s*(.*?)```",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex MemoryCommandRegex = new(
            "```(?:memory-command|memory_commands|memorycommand)\\s*(.*?)```",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex CodeBlockRegex = new(
            "```([a-zA-Z0-9_#+.-]+)\\s*\\r?\\n(.*?)```",
            RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly HashSet<string> ToolBlockLanguages = new(StringComparer.OrdinalIgnoreCase)
        {
            "file-command",
            "file_commands",
            "filecommand",
            "json",
            "terminal-command",
            "shell-command",
            "workspace-command",
            "memory-command",
            "memory_commands",
            "memorycommand",
            "text"
        };
        private static readonly HashSet<string> ExecutableCodeLanguages = new(StringComparer.OrdinalIgnoreCase)
        {
            "bash",
            "sh",
            "shell",
            "zsh",
            "powershell",
            "pwsh",
            "ps1",
            "console",
            "shell-command",
            "terminal"
        };
        private static readonly HashSet<string> AllowedTerminalCommands = new(StringComparer.OrdinalIgnoreCase)
        {
            "dotnet",
            "go",
            "git",
            "rg"
        };

        // ?? Available models ??????????????????????????????????????????
        public ObservableCollection<string> AvailableModels { get; } = new();
        public ObservableCollection<CodeFileNode> WorkspaceItems { get; } = new();

        private string _selectedModel = "";
        public string SelectedModel
        {
            get => _selectedModel;
            set { SetProperty(ref _selectedModel, value); NotifyCanSendChanged(); }
        }

        // ?? Messages ?????????????????????????????????????????????????
        public ObservableCollection<ChatMessage> Messages { get; } = new();

        private string _transcriptText = "";
        public string TranscriptText
        {
            get => _transcriptText;
            set => SetProperty(ref _transcriptText, value);
        }

        private bool _isCodeWorkspace;
        public bool IsCodeWorkspace
        {
            get => _isCodeWorkspace;
            set
            {
                if (SetProperty(ref _isCodeWorkspace, value))
                {
                    OnPropertyChanged(nameof(IsChatWorkspace));
                    OnPropertyChanged(nameof(CodeWorkspaceButtonText));
                }
            }
        }

        public bool IsChatWorkspace => !IsCodeWorkspace;
        public string CodeWorkspaceButtonText => IsCodeWorkspace ? "CHAT" : "CODE";

        private string _workspaceRoot = "";
        public string WorkspaceRoot
        {
            get => _workspaceRoot;
            set => SetProperty(ref _workspaceRoot, value);
        }

        private string _selectedCodePath = "";
        public string SelectedCodePath
        {
            get => _selectedCodePath;
            set
            {
                if (SetProperty(ref _selectedCodePath, value))
                    CommandManager.InvalidateRequerySuggested();
            }
        }

        private string _selectedWorkspacePath = "";
        public string SelectedWorkspacePath
        {
            get => _selectedWorkspacePath;
            set
            {
                if (SetProperty(ref _selectedWorkspacePath, value))
                    CommandManager.InvalidateRequerySuggested();
            }
        }

        private bool _selectedWorkspaceIsDirectory;
        public bool SelectedWorkspaceIsDirectory
        {
            get => _selectedWorkspaceIsDirectory;
            set
            {
                if (SetProperty(ref _selectedWorkspaceIsDirectory, value))
                    CommandManager.InvalidateRequerySuggested();
            }
        }

        private string _copiedWorkspacePath = "";

        private string _codeContent = "";
        public string CodeContent
        {
            get => _codeContent;
            set
            {
                if (SetProperty(ref _codeContent, value))
                    CommandManager.InvalidateRequerySuggested();
            }
        }

        private string _newFileName = "NewFile.txt";
        public string NewFileName
        {
            get => _newFileName;
            set
            {
                if (SetProperty(ref _newFileName, value))
                    CommandManager.InvalidateRequerySuggested();
            }
        }

        private bool _useMemory = true;
        public bool UseMemory
        {
            get => _useMemory;
            set => SetProperty(ref _useMemory, value);
        }

        private string _memoryText = "";
        public string MemoryText
        {
            get => _memoryText;
            set => SetProperty(ref _memoryText, value);
        }

        private bool _allowTerminalCommands;
        public bool AllowTerminalCommands
        {
            get => _allowTerminalCommands;
            set => SetProperty(ref _allowTerminalCommands, value);
        }

        // ── Integrated terminal panel ─────────────────────────────────
        private bool _isTerminalVisible;
        public bool IsTerminalVisible
        {
            get => _isTerminalVisible;
            set => SetProperty(ref _isTerminalVisible, value);
        }

        private string _terminalOutput = "";
        public string TerminalOutput
        {
            get => _terminalOutput;
            set => SetProperty(ref _terminalOutput, value);
        }

        private string _terminalInput = "";
        public string TerminalInput
        {
            get => _terminalInput;
            set => SetProperty(ref _terminalInput, value);
        }

        private string _terminalCwd = "";
        public string TerminalCwd
        {
            get => _terminalCwd;
            set => SetProperty(ref _terminalCwd, value);
        }


        // Orchestration engine selector.
        //   true  → stream a plain reply (real-time), then build & auto-execute a workflow
        //           from the reply content (file/code/terminal/memory commands). Works on
        //           ANY Ollama model because it never sends a tools array.
        //   false → Semantic Kernel native function-calling (requires a tools-capable model;
        //           non-tool models are rejected with HTTP 400 "does not support tools").
        // The stream-then-execute flow is the primary path: it is model-agnostic and gives
        // immediate feedback before any action runs.
        private readonly bool _useLegacyFlow = true;

        // Internal history list sent to Ollama API (avoids reading ObservableCollection off-thread)
        private readonly List<(string role, string content)> _history = new();
        private readonly Dictionary<int, string> _assistantThinkingByHistoryIndex = new();
        private readonly HashSet<string> _readWorkspaceFiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SemaphoreSlim> _fileMutationLocks = new(StringComparer.OrdinalIgnoreCase);
        private bool _isInsideThinkBlock;
        private readonly StringBuilder _thinkTagBuffer = new();
        private readonly StringBuilder _pendingAssistantText = new();
        private readonly object _pendingAssistantTextLock = new();
        private bool _assistantUiUpdateQueued;

        // ?? Input ?????????????????????????????????????????????????????
        private string _inputText = "";
        public string InputText
        {
            get => _inputText;
            set { SetProperty(ref _inputText, value); NotifyCanSendChanged(); }
        }

        // ?? State ?????????????????????????????????????????????????????
        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            set { SetProperty(ref _isBusy, value); NotifyCanSendChanged(); }
        }

        public bool CanSend =>
            !IsBusy &&
            !string.IsNullOrWhiteSpace(InputText) &&
            !string.IsNullOrWhiteSpace(SelectedModel);

        private bool HasSelectedWorkspaceItem =>
            !string.IsNullOrWhiteSpace(SelectedWorkspacePath) &&
            (File.Exists(SelectedWorkspacePath) || Directory.Exists(SelectedWorkspacePath));

        // The new name is now collected via a prompt, so a selected item is all that's needed.
        private bool CanRenameWorkspaceItem => HasSelectedWorkspaceItem;

        private bool CanPasteWorkspaceItem =>
            !string.IsNullOrWhiteSpace(_copiedWorkspacePath) &&
            (File.Exists(_copiedWorkspacePath) || Directory.Exists(_copiedWorkspacePath)) &&
            !string.IsNullOrWhiteSpace(WorkspaceRoot) &&
            Directory.Exists(WorkspaceRoot);

        private void NotifyCanSendChanged()
        {
            OnPropertyChanged(nameof(CanSend));
            CommandManager.InvalidateRequerySuggested();
        }

        private string _statusText = "Select a model  繚  then start chatting";
        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        // ?? Commands ??????????????????????????????????????????????????
        public ICommand SendCommand       { get; }
        public ICommand ClearCommand      { get; }
        public ICommand LoadModelsCommand { get; }
        public ICommand ToggleCodeWorkspaceCommand { get; }
        public ICommand RefreshWorkspaceCommand { get; }
        public ICommand BrowseWorkspaceCommand { get; }
        public ICommand SaveCodeFileCommand { get; }
        public ICommand NewCodeFileCommand { get; }
        public ICommand RenameWorkspaceItemCommand { get; }
        public ICommand DeleteWorkspaceItemCommand { get; }
        public ICommand CopyWorkspaceItemCommand { get; }
        public ICommand PasteWorkspaceItemCommand { get; }
        public ICommand UseCodeInChatCommand { get; }
        public ICommand SaveMemoryCommand { get; }
        public ICommand ReloadMemoryCommand { get; }
        public ICommand CopyCommand { get; }
        public ICommand RunCodeCommand { get; }
        public ICommand RunExecutionPlanCommand { get; }
        public ICommand ContinueMcpCommand { get; }
        public ICommand ToggleTerminalCommand { get; }
        public ICommand RunTerminalInputCommand { get; }
        public ICommand ClearTerminalOutputCommand { get; }
        public ICommand KillTerminalCommand { get; }

        public ChatViewModel()
        {
            RegisterOllamaShutdownHook();
            _filesystemMcp = new Plugins.McpFilesystemServer(ResolveToolRoot, LoadWorkspace);
            _gitMcp = new Plugins.McpGitHubServer(ResolveToolRoot);

            SendCommand       = new RelayCommand<object>(async _ => await SendAsync(), _ => CanSend);
            ClearCommand      = new RelayCommand<object>(_ => ClearChat());
            LoadModelsCommand = new RelayCommand<object>(async _ => await LoadModelsAsync());
            ToggleCodeWorkspaceCommand = new RelayCommand<object>(_ => ToggleCodeWorkspace());
            RefreshWorkspaceCommand = new RelayCommand<object>(_ => LoadWorkspace());
            BrowseWorkspaceCommand = new RelayCommand<object>(_ => BrowseWorkspace());
            SaveCodeFileCommand = new RelayCommand<object>(_ => SaveCodeFile(), _ => !string.IsNullOrWhiteSpace(SelectedCodePath));
            NewCodeFileCommand = new RelayCommand<object>(_ => NewCodeFile());
            RenameWorkspaceItemCommand = new RelayCommand<object>(_ => RenameWorkspaceItem(), _ => CanRenameWorkspaceItem);
            DeleteWorkspaceItemCommand = new RelayCommand<object>(_ => DeleteWorkspaceItem(), _ => HasSelectedWorkspaceItem);
            CopyWorkspaceItemCommand = new RelayCommand<object>(_ => CopyWorkspaceItem(), _ => HasSelectedWorkspaceItem);
            PasteWorkspaceItemCommand = new RelayCommand<object>(_ => PasteWorkspaceItem(), _ => CanPasteWorkspaceItem);
            UseCodeInChatCommand = new RelayCommand<object>(_ => UseCodeInChat(), _ => !string.IsNullOrWhiteSpace(CodeContent));
            SaveMemoryCommand = new RelayCommand<object>(_ => SaveMemory());
            ReloadMemoryCommand = new RelayCommand<object>(_ => LoadMemory());
            CopyCommand = new RelayCommand<object>(p => CopyToClipboard(p as string));
            RunCodeCommand = new RelayCommand<object>(async p => await RunCodeBubbleAsync(p as string));
            RunExecutionPlanCommand = new RelayCommand<object>(async p => await RunCodeBubbleAsync(p as string, autoEnableTerminal: true));
            ContinueMcpCommand = new RelayCommand<object>(async p => await ContinueMcpFromBubbleAsync(p), p => CanContinueMcp(p));
            ToggleTerminalCommand = new RelayCommand<object>(_ => IsTerminalVisible = !IsTerminalVisible);
            RunTerminalInputCommand = new RelayCommand<object>(async _ => await RunTerminalInputAsync(), _ => !string.IsNullOrWhiteSpace(TerminalInput));
            ClearTerminalOutputCommand = new RelayCommand<object>(_ => TerminalOutput = "");
            KillTerminalCommand = new RelayCommand<object>(_ =>
            {
                if (_terminal?.IsRunning == true)
                    _terminal.SendCtrlC();
                else
                {
                    KillTerminalProcess();
                    AppendTerminalLine("[Session ended. Type any command to start a new session.]");
                }
            });
        }

        // Run a shell/command code bubble through the terminal pipeline, honouring the
        // ALLOW TERMINAL gate and the dotnet/go/git/rg allow-list (one command per line).
        private async Task RunCodeBubbleAsync(string? command, bool autoEnableTerminal = false, bool forceWhenBusy = false)
        {
            if (string.IsNullOrWhiteSpace(command) || (IsBusy && !forceWhenBusy)) return;

            if (!AllowTerminalCommands)
            {
                if (autoEnableTerminal)
                    AllowTerminalCommands = true;
                else
                {
                    AppendAssistantSystemMessage("[TERMINAL COMMAND RESULT]\n[ERR] Terminal commands are disabled. Enable ALLOW TERMINAL first.");
                    return;
                }
            }

            var wasBusy = IsBusy;
            IsBusy = true;
            StatusText = "Running command...";
            try
            {
                var result = new StringBuilder();
                result.AppendLine("[TERMINAL COMMAND RESULT]");

                var lines = ExtractExecutableCommandLines(command);

                if (lines.Count == 0)
                {
                    result.AppendLine("[ERR] No command to run.");
                }
                else
                {
                    var workingDirectory = ResolveWorkspacePath("", allowEmpty: true);
                    foreach (var line in lines)
                    {
                        var parts = SplitCommandLine(line);
                        var executable = parts.Count > 0 ? parts[0] : "";
                        if (TryApplyWorkingDirectoryCommand(parts, ref workingDirectory))
                        {
                            result.AppendLine($"[CWD] {workingDirectory}");
                            continue;
                        }

                        if (!AllowedTerminalCommands.Contains(executable))
                        {
                            result.AppendLine($"[ERR] Command '{executable}' is not allowed. Allowed: dotnet, go, git, rg.");
                            continue;
                        }

                        result.AppendLine(await ExecuteTerminalCommandLineAsync(line, workingDirectory));
                    }
                }

                var resultText = result.ToString().TrimEnd();
                _history.Add(("user", resultText));
                AppendAssistantSystemMessage(resultText);

                if (autoEnableTerminal && IsTerminalExecutionFailure(resultText))
                    await ContinueAfterTerminalFailureAsync(command, resultText).ConfigureAwait(false);
                else
                    await ReviewTerminalResultAsync(command, resultText).ConfigureAwait(false);

                StatusText = "READY";
            }
            catch (Exception ex)
            {
                AppendAssistantSystemMessage($"[TERMINAL COMMAND RESULT]\n[ERR] {ex.Message}");
                StatusText = "ERROR";
            }
            finally
            {
                IsBusy = wasBusy && forceWhenBusy;
            }
        }

        private static List<string> ExtractExecutableCommandLines(string command) =>
            (command ?? "").Replace("\r\n", "\n").Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0 && !line.StartsWith("#", StringComparison.Ordinal))
                .ToList();

        private async Task<bool> TryHandleDirectTerminalExecutionAsync(string userText)
        {
            if (!TryParseDirectTerminalExecution(userText, out var command, out var workingDirectory))
                return false;

            var executable = SplitCommandLine(command).FirstOrDefault() ?? "";
            if (!AllowedTerminalCommands.Contains(executable))
                return false;

            AllowTerminalCommands = true;
            await RunCodeBubbleAsync(
                string.IsNullOrWhiteSpace(workingDirectory)
                    ? command
                    : $"cd {QuoteArgumentIfNeeded(workingDirectory)}\n{command}",
                autoEnableTerminal: true,
                forceWhenBusy: true).ConfigureAwait(false);
            return true;
        }

        private bool TryParseDirectTerminalExecution(string text, out string command, out string workingDirectory)
        {
            command = "";
            workingDirectory = "";
            if (string.IsNullOrWhiteSpace(text))
                return false;

            var trimmed = text.Trim();
            var match = Regex.Match(
                trimmed,
                @"^(?:請\s*)?(?:直接\s*)?(?:執行|運行|运行|跑|run)\s+(.+?)\s*$",
                RegexOptions.IgnoreCase);

            if (!match.Success)
                match = Regex.Match(
                    trimmed,
                    @"^(?:請\s*)?(?:直接\s*)?(?:就\s*)?(?:(?:在|到|於)\s*)?(?<dir>.+?)\s*(?:資料夾|目錄|folder|directory)?\s*(?:內|中|裡|里)?\s*(?:執行|運行|运行|跑|run)\s+(?<cmd>.+?)\s*$",
                    RegexOptions.IgnoreCase);

            if (match.Success)
            {
                var candidate = (match.Groups["cmd"].Success ? match.Groups["cmd"].Value : match.Groups[1].Value)
                    .Trim()
                    .Trim('`');
                var executable = SplitCommandLine(candidate).FirstOrDefault() ?? "";
                if (AllowedTerminalCommands.Contains(executable))
                {
                    if (match.Groups["dir"].Success)
                    {
                        var directoryText = match.Groups["dir"].Value.Trim().Trim('`');
                        if (!TryResolveRequestedDirectory(directoryText, out workingDirectory))
                            return false;
                    }

                    command = candidate;
                    return true;
                }
            }

            // Fallback: the message embeds an explicit allowed command anywhere (e.g. "那請 dotnet run")
            // without a leading 執行/跑/run verb. Run it directly instead of going to the slow model path.
            return TerminalCommandExtractor.TryExtractEmbeddedCommand(trimmed, AllowedTerminalCommands, out command);
        }

        private bool TryResolveRequestedDirectory(string directoryText, out string fullPath)
        {
            fullPath = "";
            if (string.IsNullOrWhiteSpace(directoryText))
                return false;

            var normalized = directoryText
                .Replace('\u3000', ' ')
                .Replace("的", "", StringComparison.Ordinal)
                .Replace("App資料夾", "App", StringComparison.OrdinalIgnoreCase)
                .Replace("App 資料夾", "App", StringComparison.OrdinalIgnoreCase)
                .Replace("APP資料夾", "App", StringComparison.OrdinalIgnoreCase)
                .Replace("APP 資料夾", "App", StringComparison.OrdinalIgnoreCase)
                .Replace("資料夾", "", StringComparison.Ordinal)
                .Replace("目錄", "", StringComparison.Ordinal)
                .Replace("內", "", StringComparison.Ordinal)
                .Replace("中", "", StringComparison.Ordinal)
                .Replace("裡", "", StringComparison.Ordinal)
                .Replace("里", "", StringComparison.Ordinal)
                .Trim();

            try
            {
                var direct = ResolveWorkspacePath(normalized, allowEmpty: false);
                if (Directory.Exists(direct))
                {
                    fullPath = direct;
                    return true;
                }
            }
            catch
            {
            }

            if (string.IsNullOrWhiteSpace(WorkspaceRoot) || !Directory.Exists(WorkspaceRoot))
                return false;

            var match = Directory.EnumerateDirectories(WorkspaceRoot, "*", SearchOption.AllDirectories)
                .FirstOrDefault(path =>
                    Path.GetFileName(path).Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
                    Path.GetRelativePath(WorkspaceRoot, path).Equals(normalized, StringComparison.OrdinalIgnoreCase));

            if (match == null)
                return false;

            fullPath = match;
            return true;
        }

        private bool CanContinueMcp(object? parameter) =>
            !IsBusy &&
            (parameter is ChatMessage { HasContinueAction: true } ||
             parameter is AssistantChoice choice &&
             !string.IsNullOrWhiteSpace(choice.Prompt) &&
             !string.IsNullOrWhiteSpace(choice.OriginalRequest));

        private async Task ContinueAfterTerminalFailureAsync(string command, string terminalResult)
        {
            var originalRequest = BuildTerminalFailureOriginalRequest(command, terminalResult);
            var latestResult = terminalResult;

            for (var round = 1; round <= MaxTerminalAutoRepairRounds; round++)
            {
                StatusText = $"AI analyzing terminal error... ({round}/{MaxTerminalAutoRepairRounds})";
                var response = await AskModelForTerminalFailureActionsAsync(
                    command,
                    latestResult,
                    round).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(response))
                {
                    AppendAssistantReply(
                        "執行結果仍有錯誤，但 AI 沒有產生可執行的修正。請確認錯誤訊息或補充目標檔案後再試一次。",
                        originalRequest,
                        forceChoices: true);
                    return;
                }

                if (ExtractFileCommandJsonBlocks(response).Count == 0)
                {
                    AppendAssistantReply(response, originalRequest, forceChoices: true);
                    return;
                }

                _history.Add(("assistant", response));
                var fileCommandResult = await RunFileCommandsFromAssistantAsync(
                    response,
                    continueAfterRead: false,
                    originalRequest: originalRequest).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(fileCommandResult) ||
                    fileCommandResult.Contains("[ERR]", StringComparison.OrdinalIgnoreCase))
                {
                    AppendAssistantReply(
                        "AI 已嘗試修正，但 MCP 工具回傳錯誤或沒有完成修改。\n\n" +
                        (string.IsNullOrWhiteSpace(fileCommandResult) ? latestResult : fileCommandResult),
                        originalRequest,
                        forceChoices: true);
                    return;
                }

                var changedPaths = ExtractMutatedPaths(fileCommandResult);
                if (changedPaths.Count == 0)
                    continue;

                StatusText = $"Re-running command... ({round}/{MaxTerminalAutoRepairRounds})";
                latestResult = await RunCommandLinesForWorkflowAsync(command).ConfigureAwait(false);
                _history.Add(("user", latestResult));
                AppendAssistantSystemMessage(latestResult);

                if (!IsTerminalExecutionFailure(latestResult))
                {
                    await ExplainFileOperationsAsync(changedPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList())
                        .ConfigureAwait(false);
                    return;
                }
            }

            AppendAssistantReply(
                "已嘗試自動修正並重新執行，但結果仍有錯誤。\n\n" +
                "建議先依目前最新錯誤訊息選擇下一步，或指定要優先修正的檔案。",
                originalRequest,
                forceChoices: true);
        }

        private async Task<string> RunCommandLinesForWorkflowAsync(string command)
        {
            var result = new StringBuilder();
            result.AppendLine("[TERMINAL COMMAND RESULT]");

            var lines = ExtractExecutableCommandLines(command);
            if (lines.Count == 0)
            {
                result.AppendLine("[ERR] No command to run.");
                return result.ToString().TrimEnd();
            }

            var workingDirectory = ResolveWorkspacePath("", allowEmpty: true);
            foreach (var line in lines)
            {
                var parts = SplitCommandLine(line);
                var executable = parts.Count > 0 ? parts[0] : "";
                if (TryApplyWorkingDirectoryCommand(parts, ref workingDirectory))
                {
                    result.AppendLine($"[CWD] {workingDirectory}");
                    continue;
                }

                if (!AllowedTerminalCommands.Contains(executable))
                {
                    result.AppendLine($"[ERR] Command '{executable}' is not allowed. Allowed: dotnet, go, git, rg.");
                    continue;
                }

                result.AppendLine(await ExecuteTerminalCommandLineAsync(line, workingDirectory).ConfigureAwait(false));
            }

            return result.ToString().TrimEnd();
        }

        private Task<string> ExecuteTerminalCommandLineAsync(string commandLine, string workingDirectory = "") =>
            ExecuteTerminalCommandAsync(JsonSerializer.SerializeToElement(new { command = commandLine, cwd = workingDirectory }));

        private bool TryApplyWorkingDirectoryCommand(IReadOnlyList<string> parts, ref string workingDirectory)
        {
            if (parts.Count < 2 || !parts[0].Equals("cd", StringComparison.OrdinalIgnoreCase))
                return false;

            var requested = string.Join(" ", parts.Skip(1));
            try
            {
                var candidate = Path.IsPathRooted(requested)
                    ? requested
                    : Path.Combine(workingDirectory, requested);
                var root = Path.GetFullPath(WorkspaceRoot);
                var fullPath = Path.GetFullPath(candidate);
                if (!Directory.Exists(fullPath) || !IsInsideWorkspace(root, fullPath))
                    return false;

                workingDirectory = fullPath;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task<string> AskModelForTerminalFailureActionsAsync(string command, string terminalResult, int round)
        {
            var history = new List<object>
            {
                new
                {
                    role = "system",
                    content =
                        "/no_think\n" +
                        BuildFileCommandSystemPrompt() + "\n\n" +
                        "You are continuing after a user explicitly ran a command and the terminal result failed. " +
                        "Use the terminal error and existing workspace context to fix the project. " +
                        "Output ONLY fenced file-command JSON blocks for the next safe file read/edit/replace/write step. " +
                        "Read missing context first if needed. Prefer minimal edits. Do not output prose, terminal-command, markdown explanations, or code-only blocks. " +
                        "If the error is already resolved or no safe file change is possible, reply in Traditional Chinese with a concise conclusion and choices."
                }
            };
            history.AddRange(ProjectHistoryForPayload());
            history.Add(new
            {
                role = "user",
                content =
                    $"Command that was run:\n{command}\n\n" +
                    $"Terminal result:\n{terminalResult}\n\n" +
                    $"Repair round: {round}/{MaxTerminalAutoRepairRounds}\n" +
                    "Produce the next MCP file action now."
            });

            var payload = JsonSerializer.Serialize(new
            {
                model = SelectedModel,
                messages = history,
                stream = false,
                think = false,
                options = BuildMcpActionOptions()
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                using var resp = await _http.SendAsync(req, timeout.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("message", out var message) &&
                       message.TryGetProperty("content", out var content)
                    ? StripThinkTags(content.GetString() ?? "")
                    : "";
            }
            catch (OperationCanceledException)
            {
                return "";
            }
        }

        private static string BuildTerminalFailureOriginalRequest(string command, string terminalResult) =>
            "使用者已按下執行，請根據 terminal 結果繼續 MCP 修正並重新驗證。\n\n" +
            $"Command:\n{command}\n\nResult:\n{terminalResult}";

        private Task ReviewTerminalResultAsync(string command, string terminalResult) =>
            SendAutomaticFollowupAsync(
                "使用者剛剛執行了一段終端機命令。請用自然的繁體中文判斷結果是否成功、是否有錯誤或警告、接下來是否需要處理。不要產生方案選項或 MCP 確認文字。\n\n" +
                $"Command:\n{command}\n\nResult:\n{terminalResult}");

        private static bool IsTerminalExecutionFailure(string resultText)
        {
            if (string.IsNullOrWhiteSpace(resultText))
                return false;

            if (resultText.Contains("[ERR]", StringComparison.OrdinalIgnoreCase))
                return true;

            foreach (Match match in Regex.Matches(resultText, @"\[EXIT\]\s*(-?\d+)"))
            {
                if (int.TryParse(match.Groups[1].Value, out var exitCode) && exitCode != 0)
                    return true;
            }

            return false;
        }

        private async Task ContinueMcpFromBubbleAsync(object? parameter)
        {
            if (!CanContinueMcp(parameter))
                return;

            var summaryText = parameter switch
            {
                AssistantChoice choice => choice.SummaryText + "\n\n使用者選擇：" + choice.Prompt,
                ChatMessage message => message.ContinueSummaryText,
                _ => ""
            };
            var originalRequest = parameter switch
            {
                AssistantChoice choice => choice.OriginalRequest + "\n\n使用者選擇：" + choice.Prompt,
                ChatMessage message => message.ContinueOriginalRequest,
                _ => ""
            };

            IsBusy = true;
            StatusText = "Preparing MCP workflow...";
            if (parameter is AssistantChoice selectedChoice)
            {
                UpdateUI(() =>
                {
                    Messages.Add(new ChatMessage
                    {
                        Role = "user",
                        Content = selectedChoice.Prompt
                    });
                    _history.Add(("user", selectedChoice.Prompt));
                    selectedChoice.SourceMessage?.SetChoices(new List<AssistantChoice>());
                    CommandManager.InvalidateRequerySuggested();
                    RefreshTranscript();
                });
            }
            else if (parameter is ChatMessage selectedMessage)
            {
                UpdateUI(() =>
                {
                    selectedMessage.SetChoices(new List<AssistantChoice>());
                    CommandManager.InvalidateRequerySuggested();
                    RefreshTranscript();
                });
            }

            try
            {
                if (parameter is AssistantChoice choiceForIntent)
                {
                    StatusText = "Classifying MCP intent...";
                    var intent = await ClassifyIntentAsync(choiceForIntent.Prompt).ConfigureAwait(false);
                    if (intent != null)
                    {
                        _lastIntentLabel = intent.Value.Label;
                        _lastIntentHint = $"{intent.Value.Label} ({(intent.Value.Confidence >= 0.999 ? "keyword" : $"nomic {intent.Value.Confidence:0.00}")})";
                    }
                }

                if (parameter is AssistantChoice { ActionKind: "execute-step" } stepChoice)
                {
                    StatusText = "Preparing MCP approval...";
                    AppendMcpApprovalRequest(stepChoice, summaryText, originalRequest);
                }
                else if (parameter is AssistantChoice { ActionKind: "confirm-mcp" })
                {
                    StatusText = "Continuing MCP workflow...";
                    await TryRunPostSummaryActionPassAsync(
                        summaryText,
                        originalRequest).ConfigureAwait(false);
                }
                else if (parameter is AssistantChoice { ActionKind: "analysis-only-step" })
                {
                    StatusText = "Analyzing selected step...";
                    await SendAutomaticFollowupAsync(
                        "使用者選擇先不要進 MCP。請根據目前上下文與選擇的步驟，直接產生繁體中文分析、建議、結語，並一定提供下一步方案。\n\n" +
                        $"原始內容與選擇：\n{originalRequest}\n\n" +
                        $"目前計畫內容：\n{summaryText}");
                }
                else if (parameter is AssistantChoice { ActionKind: "cancel-step" })
                {
                    AppendAssistantReply(
                        "已取消這個執行步驟。\n\n## 可選下一步\n方案 A：重新規劃處理步驟。\n方案 B：先補更多分析，不修改檔案。",
                        originalRequest,
                        forceChoices: true);
                }
                else if (parameter is AssistantChoice)
                {
                    StatusText = "Planning selected option...";
                    await GenerateExecutionPlanFromChoiceAsync(
                        summaryText,
                        originalRequest).ConfigureAwait(false);
                }
                else
                {
                    StatusText = "Continuing MCP workflow...";
                    await TryRunPostSummaryActionPassAsync(
                        summaryText,
                        originalRequest).ConfigureAwait(false);
                }
            }
            finally
            {
                IsBusy = false;
                StatusText = "READY";
            }
        }

        private void CopyToClipboard(string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                System.Windows.Clipboard.SetText(text);
                StatusText = "Copied to clipboard";
            }
            catch { }
        }

        // Restructure a finished assistant reply so each fenced code block becomes its
        // own code bubble (in order). Tool blocks (file-command/terminal/etc.) are
        // handled by their own pipeline, so they are not turned into display bubbles.
        private void SplitAssistantIntoBubbles(ChatMessage assistantMsg, string fullText)
        {
            var segments = ChatSegmenter.Split(fullText);
            var hasDisplayCode = segments.Any(s =>
                s.Kind == ChatSegmentKind.Code && !ToolBlockLanguages.Contains(s.Language));
            if (!hasDisplayCode)
                return;

            var lastTextSegmentIndex = -1;
            for (var i = segments.Count - 1; i >= 0; i--)
            {
                if (segments[i].Kind == ChatSegmentKind.Text &&
                    !string.IsNullOrWhiteSpace(segments[i].Content))
                {
                    lastTextSegmentIndex = i;
                    break;
                }
            }

            UpdateUI(() =>
            {
                var index = Messages.IndexOf(assistantMsg);
                if (index < 0) return;

                Messages.RemoveAt(index);
                var insertAt = index;
                for (var segmentIndex = 0; segmentIndex < segments.Count; segmentIndex++)
                {
                    var segment = segments[segmentIndex];
                    if (segment.Kind == ChatSegmentKind.Code)
                    {
                        if (ToolBlockLanguages.Contains(segment.Language))
                            continue;

                        Messages.Insert(insertAt++, new ChatMessage
                        {
                            Role = "code",
                            Language = segment.Language,
                            Content = segment.Content.TrimEnd('\r', '\n')
                        });
                    }
                    else
                    {
                        var splitAssistantMsg = new ChatMessage
                        {
                            Role = "assistant",
                            Content = segment.Content,
                            ContinueSummaryText = segmentIndex == lastTextSegmentIndex ? assistantMsg.ContinueSummaryText : "",
                            ContinueOriginalRequest = segmentIndex == lastTextSegmentIndex ? assistantMsg.ContinueOriginalRequest : ""
                        };

                        if (segmentIndex == lastTextSegmentIndex && assistantMsg.Choices.Count > 0)
                        {
                            foreach (var choice in assistantMsg.Choices)
                                choice.SourceMessage = splitAssistantMsg;
                            splitAssistantMsg.SetChoices(assistantMsg.Choices);
                        }

                        Messages.Insert(insertAt++, splitAssistantMsg);
                    }
                }

                if (lastTextSegmentIndex < 0 && assistantMsg.Choices.Count > 0)
                {
                    var choiceHost = new ChatMessage
                    {
                        Role = "assistant",
                        Content = "可選下一步：",
                        ContinueSummaryText = assistantMsg.ContinueSummaryText,
                        ContinueOriginalRequest = assistantMsg.ContinueOriginalRequest
                    };
                    foreach (var choice in assistantMsg.Choices)
                        choice.SourceMessage = choiceHost;
                    choiceHost.SetChoices(assistantMsg.Choices);
                    Messages.Insert(insertAt++, choiceHost);
                }

                RefreshTranscript();
            });
        }

        private void AppendExecutionPlanBubble(string assistantText)
        {
            var commands = ExtractAllowedExecutableCommands(assistantText).ToList();
            if (commands.Count == 0)
                return;

            var commandText = string.Join(Environment.NewLine + Environment.NewLine, commands);
            var blockText = commands.Count == 1
                ? "偵測到 1 個可執行命令區塊。按「執行全部」會執行上方產生的命令。"
                : $"偵測到 {commands.Count} 個可執行命令區塊。按「執行全部」會依照上方順序逐一執行。";

            UpdateUI(() =>
            {
                Messages.Add(new ChatMessage
                {
                    Role = "run-plan",
                    Content = blockText + "\n\n" + commandText,
                    ExecutionCommands = commandText
                });
                RefreshTranscript();
            });
        }

        private static IEnumerable<string> ExtractExecutableCodeBlocks(string assistantText)
        {
            foreach (var segment in ChatSegmenter.Split(assistantText))
            {
                if (segment.Kind != ChatSegmentKind.Code ||
                    ToolBlockLanguages.Contains(segment.Language) ||
                    !ExecutableCodeLanguages.Contains(segment.Language))
                    continue;

                var command = segment.Content.Trim();
                if (command.Length > 0)
                    yield return command;
            }
        }

        private static IEnumerable<string> ExtractAllowedExecutableCommands(string assistantText)
        {
            foreach (var block in ExtractExecutableCodeBlocks(assistantText))
            {
                foreach (var line in block.Replace("\r\n", "\n").Split('\n'))
                {
                    var command = line.Trim();
                    if (command.Length == 0 ||
                        command.StartsWith("#", StringComparison.Ordinal) ||
                        command.StartsWith("//", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (command.Contains("<<", StringComparison.Ordinal) ||
                        command.Equals("EOF", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var parts = SplitCommandLine(command);
                    if (parts.Count == 0 || !AllowedTerminalCommands.Contains(parts[0]))
                        continue;

                    yield return command;
                }
            }
        }

        // ?? Load models ???????????????????????????????????????????????
        // Embedding-only models (used by the intent classifier) cannot serve /api/chat and
        // return HTTP 400 if selected for conversation, so they are hidden from the chat list.
        private static bool IsEmbeddingModel(string name) =>
            name.Contains("embed", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("minilm", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("bge-", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(IntentEmbedModel, StringComparison.OrdinalIgnoreCase);

        private static async Task EnsureOllamaServerAsync()
        {
            if (await CanReachOllamaAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
                return;

            await _ollamaStartupLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (await CanReachOllamaAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
                    return;

                if (_startedOllamaProcess is { HasExited: false })
                    return;

                var exe = FindOllamaExecutable();
                if (string.IsNullOrWhiteSpace(exe))
                    throw new InvalidOperationException("找不到 ollama.exe。請安裝 Ollama，或把 ollama.exe 加到 PATH。");

                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "serve",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory
                };

                _startedOllamaProcess = Process.Start(psi)
                    ?? throw new InvalidOperationException("無法啟動 ollama serve。");

                for (var i = 0; i < 120; i++)
                {
                    if (await CanReachOllamaAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
                        return;

                    if (_startedOllamaProcess.HasExited)
                        throw new InvalidOperationException($"ollama serve 已結束，ExitCode={_startedOllamaProcess.ExitCode}。");

                    await Task.Delay(250).ConfigureAwait(false);
                }

                throw new TimeoutException("ollama serve 已啟動，但 API 沒有在 60 秒內回應。");
            }
            finally
            {
                _ollamaStartupLock.Release();
            }
        }

        private static async Task<bool> CanReachOllamaAsync(TimeSpan timeout)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                using var req = new HttpRequestMessage(HttpMethod.Get, "/api/tags");
                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                return resp.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        private static string FindOllamaExecutable()
        {
            var explicitPath = Environment.GetEnvironmentVariable("OLLAMA_EXE");
            if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
                return explicitPath;

            var candidates = new List<string>
            {
                Path.Combine(AppContext.BaseDirectory, "ollama.exe"),
                Path.Combine(Environment.CurrentDirectory, "ollama.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Ollama", "ollama.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Ollama", "ollama.exe")
            };

            var pathCandidate = FindExecutableOnPath("ollama.exe");
            if (!string.IsNullOrWhiteSpace(pathCandidate))
                candidates.Insert(0, pathCandidate);

            return candidates
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath)
                .FirstOrDefault(File.Exists) ?? "";
        }

        private static string FindExecutableOnPath(string fileName)
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(directory.Trim(), fileName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }

            return "";
        }

        private static void RegisterOllamaShutdownHook()
        {
            if (_ollamaShutdownHookRegistered)
                return;

            _ollamaShutdownHookRegistered = true;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => StopOwnedOllamaProcess();
        }

        private static void StopOwnedOllamaProcess()
        {
            try
            {
                if (_startedOllamaProcess is { HasExited: false })
                    _startedOllamaProcess.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best-effort cleanup only; never block application shutdown.
            }
        }

        public async Task LoadModelsAsync()
        {
            try
            {
                StatusText = "Starting Ollama...";
                await EnsureOllamaServerAsync();

                StatusText = "Loading models from Ollama...";
                var json = await _http.GetStringAsync("/api/tags");
                var doc  = JsonDocument.Parse(json);
                var list = doc.RootElement.GetProperty("models")
                              .EnumerateArray()
                              .Select(m => m.GetProperty("name").GetString() ?? "")
                              .Where(n => !string.IsNullOrEmpty(n) && !IsEmbeddingModel(n))
                              .OrderBy(n => n)
                              .ToList();

                UpdateUI(() =>
                {
                    AvailableModels.Clear();
                    foreach (var m in list) AvailableModels.Add(m);

                    var last = DataServices.LastCreatedModel;
                    if (!string.IsNullOrEmpty(last) && AvailableModels.Contains(last))
                        SelectedModel = last;
                    else if (AvailableModels.Count > 0 &&
                             (string.IsNullOrEmpty(SelectedModel) || !AvailableModels.Contains(SelectedModel)))
                        // Reset when nothing is chosen yet, or when the previous choice is no
                        // longer selectable (e.g. an embedding model that is now filtered out).
                        SelectedModel = AvailableModels[0];
                });

                StatusText = $"{list.Count} model(s) available";
            }
            catch (Exception ex)
            {
                StatusText = $"Cannot reach Ollama  繚  {ex.Message}";
            }
        }

        // ?? Clear ?????????????????????????????????????????????????????
        private void ClearChat()
        {
            Messages.Clear();
            _history.Clear();
            _assistantThinkingByHistoryIndex.Clear();
            _readWorkspaceFiles.Clear();
            RefreshTranscript();
            StatusText = "Conversation cleared.";
        }

        // ?? Send & stream ?????????????????????????????????????????????
        private async Task SendAsync()
        {
            var userText = InputText.Trim();
            InputText = "";
            IsBusy    = true;
            StatusText = $"[ {SelectedModel} ]  thinking...";

            try
            {
                await EnsureOllamaServerAsync();
            }
            catch (Exception ex)
            {
                StatusText = $"Cannot start Ollama - {ex.Message}";
                IsBusy = false;
                InputText = userText;
                return;
            }

            // Add user message
            UpdateUI(() =>
            {
                Messages.Add(new ChatMessage { Role = "user", Content = userText });
                RefreshTranscript();
            });
            _history.Add(("user", userText));

            if (await TryHandleDirectReadRequestAsync(userText))
            {
                StatusText = "READY";
                IsBusy = false;
                return;
            }

            if (await TryHandleCreateProjectAsync(userText))
            {
                StatusText = "READY";
                IsBusy = false;
                return;
            }

            if (await TryHandleDirectTerminalExecutionAsync(userText))
            {
                StatusText = "READY";
                IsBusy = false;
                return;
            }

            if (!_useLegacyFlow)
            {
                await SendViaSemanticKernelAsync();
                StatusText = "READY";
                IsBusy = false;
                return;
            }

            if (await TryHandleCheckRequestAsync(userText))
            {
                StatusText = "READY";
                IsBusy = false;
                return;
            }

            if (await TryHandleModifyRequestAsync(userText))
            {
                StatusText = "READY";
                IsBusy = false;
                return;
            }

            var intent = await ClassifyIntentAsync(userText).ConfigureAwait(false);
            var intentLabel = intent?.Label ?? "";
            _lastIntentLabel = intentLabel;
            _lastIntentHint = intent == null
                ? ""
                : $"{intent.Value.Label} ({(intent.Value.Confidence >= 0.999 ? "keyword" : $"nomic {intent.Value.Confidence:0.00}")})";
            var workspaceWorkflow = IsWorkspaceWorkflowIntent(intentLabel);

            // Placeholder assistant message ??streamed into progressively
            var assistantMsg = new ChatMessage { Role = "assistant", Content = AssistantWaitingText };
            UpdateUI(() =>
            {
                Messages.Add(assistantMsg);
                RefreshTranscript();
            });

            try
            {
                ResetThinkFilter();

                var accumulatedThinking = "";
                var accumulatedText = await Task.Run(async () =>
                {
                    var accumulated = new StringBuilder();
                    var thinking = new StringBuilder();
                    var selectedModel = SelectedModel;
                    var history = BuildChatMessagesForPayload(workspaceWorkflow);

                    var payload = BuildChatPayload(selectedModel, history, workspaceWorkflow);

                    using var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
                    {
                        Content = new StringContent(payload, Encoding.UTF8, "application/json")
                    };

                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(OllamaChatTimeoutSeconds));
                    using var resp = await _http.SendAsync(
                        req,
                        HttpCompletionOption.ResponseHeadersRead,
                        timeout.Token).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();

                    await using var stream = await resp.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    using var reader = new StreamReader(stream);

                    var progressClock = Stopwatch.StartNew();
                    var lastProgressReport = TimeSpan.Zero;

                    await foreach (var line in NdjsonStreamReader.ReadLinesAsync(reader, timeout.Token).ConfigureAwait(false))
                    {
                        var chunk = JsonDocument.Parse(line);

                        if (chunk.RootElement.TryGetProperty("message", out var msg) &&
                            msg.TryGetProperty("thinking", out var thought))
                        {
                            var thinkingText = thought.GetString() ?? "";
                            if (thinkingText.Length > 0)
                                thinking.Append(thinkingText);
                        }

                        if (chunk.RootElement.TryGetProperty("message", out var msgContent) &&
                            msgContent.TryGetProperty("content", out var tok))
                        {
                            var token = tok.GetString() ?? "";
                            var visibleText = FilterThinkContent(token);
                            if (visibleText.Length > 0)
                            {
                                accumulated.Append(visibleText);
                                QueueAssistantText(assistantMsg, visibleText);
                            }
                        }

                        ReportStreamingProgress(progressClock, accumulated.Length, thinking.Length, ref lastProgressReport);

                        if (chunk.RootElement.TryGetProperty("done", out var done) && done.GetBoolean())
                            break;
                    }

                    var remainingText = FlushThinkFilter();
                    if (remainingText.Length > 0)
                    {
                        accumulated.Append(remainingText);
                        QueueAssistantText(assistantMsg, remainingText);
                    }

                    accumulatedThinking = thinking.ToString();
                    return accumulated.ToString();
                });

                accumulatedText = StripThinkTags(accumulatedText);
                FlushAssistantText(assistantMsg);
                if (string.IsNullOrWhiteSpace(accumulatedText))
                {
                    accumulatedText = "模型沒有回傳可顯示內容，請再試一次或換一個模型。";
                    UpdateUI(() =>
                    {
                        assistantMsg.Content = accumulatedText;
                        RefreshTranscript();
                    });
                }
                _history.Add(("assistant", accumulatedText));
                if (!workspaceWorkflow && !string.IsNullOrWhiteSpace(accumulatedThinking))
                    _assistantThinkingByHistoryIndex[_history.Count - 1] = accumulatedThinking;

                // Plain Ollama chat: just show the streamed assistant reply and keep the
                // user/assistant messages as history, matching /api/chat semantics.
                if (!workspaceWorkflow)
                {
                    UpdateUI(() =>
                    {
                        assistantMsg.Content = accumulatedText;
                        RefreshTranscript();
                    });
                    SplitAssistantIntoBubbles(assistantMsg, accumulatedText);
                    AppendExecutionPlanBubble(accumulatedText);
                    StatusText = "READY";
                    return;
                }

                SplitAssistantIntoBubbles(assistantMsg, accumulatedText);
                AppendExecutionPlanBubble(accumulatedText);
                StatusText = "READY";
            }
            catch (Exception ex)
            {
                var errMsg = $"[ERROR]  {ex.Message}\n\n> Make sure Ollama is running:  ollama serve";
                UpdateUI(() =>
                {
                    assistantMsg.Content = errMsg;
                    RefreshTranscript();
                });
                _history.RemoveAt(_history.Count - 1); // remove the user message from history on error
                StatusText = "ERROR";
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task<bool> TryHandleCreateProjectAsync(string userText)
        {
            var parsedRequest = ProjectScaffold.TryParse(userText);
            if (parsedRequest == null)
                return false;

            if (string.IsNullOrWhiteSpace(WorkspaceRoot) || !Directory.Exists(WorkspaceRoot))
            {
                AppendAssistantSystemMessage("[PROJECT RESULT]\n[SKIP] Open a workspace folder first.");
                return true;
            }

            var projectName = ResolveAvailableProjectName(parsedRequest.Name);
            var request = parsedRequest with { Name = projectName };
            StatusText = $"Creating {request.Template} project {request.Name}...";

            var createdByFilesystem = TryCreateProjectWithFilesystem(request, out var createResult);
            if (!createdByFilesystem)
            {
                if (!AllowTerminalCommands)
                {
                    AppendAssistantSystemMessage("[PROJECT RESULT]\n[SKIP] This project type requires ALLOW TERMINAL.");
                    return true;
                }

                createResult = await ExecuteTerminalCommandWithRepairAsync($"dotnet new {request.Template} -n {request.Name}");
            }
            AppendAssistantSystemMessage("[PROJECT]\n" + createResult);
            if (createResult.StartsWith("[ERR]", StringComparison.OrdinalIgnoreCase))
                return true;

            if (AllowTerminalCommands)
            {
                var buildResult = await ExecuteTerminalCommandWithRepairAsync($"dotnet build {request.Name}");
                AppendAssistantSystemMessage("[PROJECT] dotnet build\n" + buildResult);
            }

            // Runnable command as a CODE繚bash bubble (has the ?瑁? button).
            UpdateUI(() =>
            {
                Messages.Add(new ChatMessage
                {
                    Role = "code",
                    Language = "bash",
                    Content = $"dotnet run --project {request.Name}"
                });
                RefreshTranscript();
            });

            AppendAssistantSystemMessage(
                $"[PROJECT RESULT]\n[OK] Created {request.Template} project '{request.Name}' via {(createdByFilesystem ? "filesystem" : "shell")}.\n" +
                $"Next file to inspect: {request.Name}/Program.cs");
            await SendAutomaticFollowupAsync(
                $"請根據剛剛建立的 {request.Template} 專案 `{request.Name}` 做簡短總結，說明結果與下一步。");
            return true;
        }

        private bool TryCreateProjectWithFilesystem(ProjectRequest request, out string result)
        {
            result = "";
            if (request.Template is not ("console" or "classlib"))
                return false;

            var projectDirectory = Path.Combine(WorkspaceRoot, request.Name);
            Directory.CreateDirectory(projectDirectory);
            if (request.Template == "console")
            {
                File.WriteAllText(
                    Path.Combine(projectDirectory, $"{request.Name}.csproj"),
                    BuildConsoleCsproj(),
                    Encoding.UTF8);
                File.WriteAllText(
                    Path.Combine(projectDirectory, "Program.cs"),
                    BuildConsoleProgram(request.Name),
                    Encoding.UTF8);
            }
            else
            {
                File.WriteAllText(
                    Path.Combine(projectDirectory, $"{request.Name}.csproj"),
                    BuildClassLibraryCsproj(),
                    Encoding.UTF8);
                File.WriteAllText(
                    Path.Combine(projectDirectory, "Class1.cs"),
                    $"namespace {request.Name};{Environment.NewLine}{Environment.NewLine}public class Class1{Environment.NewLine}{{{Environment.NewLine}}}{Environment.NewLine}",
                    Encoding.UTF8);
            }

            LoadWorkspace();
            result = $"[OK] created {request.Template} project files in {request.Name}";
            return true;
        }

        private string ResolveAvailableProjectName(string baseName)
        {
            var sanitizedBaseName = string.IsNullOrWhiteSpace(baseName) ? "App" : baseName.Trim();
            var candidate = sanitizedBaseName;
            var suffix = 2;
            while (Directory.Exists(Path.Combine(WorkspaceRoot, candidate)))
            {
                candidate = $"{sanitizedBaseName}{suffix}";
                suffix++;
            }

            return candidate;
        }

        private static string BuildConsoleCsproj() =>
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n\n" +
            "  <PropertyGroup>\n" +
            "    <OutputType>Exe</OutputType>\n" +
            "    <TargetFramework>net8.0</TargetFramework>\n" +
            "    <ImplicitUsings>enable</ImplicitUsings>\n" +
            "    <Nullable>enable</Nullable>\n" +
            "  </PropertyGroup>\n\n" +
            "</Project>\n";

        private static string BuildClassLibraryCsproj() =>
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n\n" +
            "  <PropertyGroup>\n" +
            "    <TargetFramework>net8.0</TargetFramework>\n" +
            "    <ImplicitUsings>enable</ImplicitUsings>\n" +
            "    <Nullable>enable</Nullable>\n" +
            "  </PropertyGroup>\n\n" +
            "</Project>\n";

        private static string BuildConsoleProgram(string projectName)
        {
            if (projectName.Contains("Calculator", StringComparison.OrdinalIgnoreCase))
            {
                return
                    "Console.WriteLine(\"Magic Calculator\");\n" +
                    "Console.WriteLine(\"Enter a calculation, or type 'q' to quit.\");\n\n" +
                    "while (true)\n" +
                    "{\n" +
                    "    var left = ReadNumber(\"First number (or 'q' to quit): \");\n" +
                    "    if (left is null)\n" +
                    "        break;\n\n" +
                    "    var op = ReadOperator(\"Operator (+ - * /): \");\n" +
                    "    if (op is null)\n" +
                    "        break;\n\n" +
                    "    var right = ReadNumber(\"Second number (or 'q' to quit): \");\n" +
                    "    if (right is null)\n" +
                    "        break;\n\n" +
                    "    if (op == \"/\" && right == 0)\n" +
                    "    {\n" +
                    "        Console.WriteLine(\"Error: cannot divide by zero.\");\n" +
                    "        continue;\n" +
                    "    }\n\n" +
                    "    var result = op switch\n" +
                    "    {\n" +
                    "        \"+\" => left + right,\n" +
                    "        \"-\" => left - right,\n" +
                    "        \"*\" => left * right,\n" +
                    "        \"/\" => left / right,\n" +
                    "        _ => double.NaN\n" +
                    "    };\n\n" +
                    "    Console.WriteLine($\"Result: {left} {op} {right} = {result}\");\n" +
                    "}\n\n" +
                    "Console.WriteLine(\"Goodbye!\");\n\n" +
                    "static double? ReadNumber(string prompt)\n" +
                    "{\n" +
                    "    while (true)\n" +
                    "    {\n" +
                    "        Console.Write(prompt);\n" +
                    "        var input = Console.ReadLine();\n" +
                    "        if (input is null || input.Trim().Equals(\"q\", StringComparison.OrdinalIgnoreCase))\n" +
                    "            return null;\n" +
                    "        if (double.TryParse(input, out var value))\n" +
                    "            return value;\n" +
                    "        Console.WriteLine(\"Please enter a valid number.\");\n" +
                    "    }\n" +
                    "}\n\n" +
                    "static string? ReadOperator(string prompt)\n" +
                    "{\n" +
                    "    while (true)\n" +
                    "    {\n" +
                    "        Console.Write(prompt);\n" +
                    "        var input = Console.ReadLine()?.Trim();\n" +
                    "        if (input is null || input.Equals(\"q\", StringComparison.OrdinalIgnoreCase))\n" +
                    "            return null;\n" +
                    "        if (input is \"+\" or \"-\" or \"*\" or \"/\")\n" +
                    "            return input;\n" +
                    "        Console.WriteLine(\"Please enter one of: + - * /\");\n" +
                    "    }\n" +
                    "}\n";
            }

            return "Console.WriteLine(\"Hello, World!\");\n";
        }

        private async Task<bool> TryHandleDirectReadRequestAsync(string userText)
        {
            if (!TryParseDirectReadRequest(userText, out var requestedPath, out var wantsAnalysis))
                return false;

            var path = NormalizeDirectReadPath(requestedPath);
            if (string.IsNullOrWhiteSpace(path))
                return false;

            // A folder target lists its contents instead of failing as a "file not found".
            // Keep direct reads local so opening a file never waits on the Python MCP bridge.
            var commandResult = IsWorkspaceDirectory(path)
                ? ListWorkspacePath(path)
                : ReadWorkspaceFile(path);
            var resultText = "[FILE COMMAND RESULT]\n" + commandResult;
            _history.Add(("user", resultText));

            UpdateUI(() =>
            {
                AddFileCommandResultBubbles(resultText);
                RefreshTranscript();
            });

            if (ToolResultClassifier.ShouldAnalyzeAfterToolResult(resultText))
            {
                await RunReadAnalysisAsync(resultText, userText).ConfigureAwait(false);
            }

            return true;
        }

        private async Task RunReadAnalysisAsync(string resultText, string originalRequest)
        {
            if (string.IsNullOrWhiteSpace(SelectedModel))
            {
                AppendAssistantSystemMessage("[AI ANALYSIS]\n[SKIP] 請先選擇模型，才能產生 AI 分析、建議、結語與方案。");
                return;
            }

            var assistantMsg = new ChatMessage
            {
                Role = "assistant",
                Content = "",
                ContinueSummaryText = "",
                ContinueOriginalRequest = originalRequest
            };
            UpdateUI(() =>
            {
                Messages.Add(assistantMsg);
                RefreshTranscript();
            });

            try
            {
                StatusText = "AI analyzing read result...";
                ResetThinkFilter();
                var analysis = await StreamReadAnalysisAsync(
                    assistantMsg,
                    resultText,
                    originalRequest).ConfigureAwait(false);

                FlushAssistantText(assistantMsg);
                if (string.IsNullOrWhiteSpace(analysis))
                {
                    StatusText = "Retrying compact AI analysis...";
                    analysis = await AskModelForCompactReadAnalysisAsync(resultText, originalRequest).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(analysis))
                    {
                        var errorText = "[AI ANALYSIS]\n[ERR] AI 分析逾時或沒有可見回覆。模型可能仍停在思考段，請換較快模型或再試一次。";
                        UpdateUI(() =>
                        {
                            assistantMsg.Content = errorText;
                            RefreshTranscript();
                        });
                        return;
                    }
                }

                _history.Add(("assistant", analysis));
                UpdateUI(() =>
                {
                    assistantMsg.Content = analysis;
                    RefreshTranscript();
                });
                SplitAssistantIntoBubbles(assistantMsg, analysis);
                AppendExecutionPlanBubble(analysis);
            }
            catch (OperationCanceledException)
            {
                var errMsg = $"[ERROR] 模型回應逾時，已等待 {OllamaChatTimeoutSeconds} 秒。\n\n> Ollama 可能正在載入模型、模型卡在 thinking，或目前資源不足。請再試一次或換較小模型。";
                UpdateUI(() =>
                {
                    assistantMsg.Content = errMsg;
                    RefreshTranscript();
                });
                StatusText = "ERROR";
            }
            catch (Exception ex)
            {
                var errorText = "[AI ANALYSIS]\n[ERR] " + ex.Message;
                UpdateUI(() =>
                {
                    assistantMsg.Content = errorText;
                    RefreshTranscript();
                });
            }
            finally
            {
                StatusText = "READY";
            }
        }

        private async Task InitializeChatAsync()
        {
            await LoadModelsAsync().ConfigureAwait(false);
            try
            {
                await EnsureIntentPrototypesAsync().ConfigureAwait(false);
            }
            catch
            {
                // Intent classification is best-effort; chat and MCP still work without it.
            }
        }

        private async Task<string> AskModelForCompactReadAnalysisAsync(string resultText, string originalRequest)
        {
            var path = ExtractReadPath(resultText);
            var content = CapHistoryContent(ExtractFirstTextBlock(resultText), 3500);
            var prompt =
                "/no_think\n" +
                "不要思考過程，不要 <think>，直接用繁體中文回答。\n" +
                $"使用者要求：{originalRequest}\n" +
                $"檔案：{path}\n" +
                "檔案內容：\n" +
                content + "\n\n" +
                "請像 Ollama 原生回答一樣自然分析這段程式：先簡短確認需求，再說明你看到的主要問題、原因與修復建議。" +
                "如果這是程式碼，請提供優化後的版本或重點修補片段。" +
                "最後自然收尾即可，不要額外加方案選擇或 MCP 確認文字。";

            var payload = JsonSerializer.Serialize(new
            {
                model = SelectedModel,
                messages = new[]
                {
                    new { role = "user", content = prompt }
                },
                stream = false,
                think = false,
                options = new { num_ctx = OllamaContextLimit, num_predict = OllamaResponseLimit }
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(OllamaChatTimeoutSeconds));
                using var resp = await _http.SendAsync(req, timeout.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("message", out var message) &&
                       message.TryGetProperty("content", out var contentElement)
                    ? StripThinkTags(contentElement.GetString() ?? "")
                    : "";
            }
            catch (OperationCanceledException)
            {
                return "";
            }
        }

        private async Task<string> StreamReadAnalysisAsync(ChatMessage assistantMsg, string resultText, string originalRequest)
        {
            var history = new List<object>
            {
                new
                {
                    role = "system",
                    content =
                        "/no_think\n" +
                        "你正在分析已讀取的工作區檔案內容。不要輸出思考過程，只用繁體中文。 " +
                        "請用接近 Ollama 原生的自然回答方式：先自然回應使用者需求，再說明你看到的主要問題、原因與修復建議。 " +
                        "如果內容是程式碼，必須提供優化後版本或可替換的重點程式碼片段，使用正確語言的 code fence。 " +
                        "如果優化後程式碼很長，可以只給關鍵函式或明確標示為片段；每個 code fence 都一定要完整閉合。 " +
                        "如果需要驗證，請提供 bash code fence，例如 dotnet/go/git/rg 指令，讓 UI 可顯示執行與全部執行。 " +
                        "不要輸出 file-command、terminal-command、memory-command 或 raw JSON 工具區塊。 " +
                        "最後自然收尾即可，不要額外加方案選擇或 MCP 確認文字。"
                },
                new
                {
                    role = "user",
                    content =
                        "/no_think\n" +
                        $"Original user request:\n{originalRequest}\n\n" +
                        $"Read result:\n{CapHistoryContent(resultText, 12000)}\n\n" +
                        "請根據上面檔案內容，用自然的 Ollama 風格產生程式分析、修復建議與優化後版本。不要額外加方案選擇。"
                }
            };

            var payload = JsonSerializer.Serialize(new
            {
                model = SelectedModel,
                messages = history,
                stream = true,
                think = false,
                options = BuildReadAnalysisOptions()
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(OllamaChatTimeoutSeconds));
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                await using var stream = await resp.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var reader = new StreamReader(stream);
                var accumulated = new StringBuilder();

                var progressClock = Stopwatch.StartNew();
                var lastProgressReport = TimeSpan.Zero;

                await foreach (var line in NdjsonStreamReader.ReadLinesAsync(reader, timeout.Token).ConfigureAwait(false))
                {
                    using var chunk = JsonDocument.Parse(line);
                    if (chunk.RootElement.TryGetProperty("message", out var message) &&
                        message.TryGetProperty("content", out var content))
                    {
                        var token = content.GetString() ?? "";
                        var visibleText = FilterThinkContent(token);
                        if (visibleText.Length > 0)
                        {
                            accumulated.Append(visibleText);
                            QueueAssistantText(assistantMsg, visibleText);
                        }
                    }

                    ReportStreamingProgress(progressClock, accumulated.Length, 0, ref lastProgressReport);

                    if (chunk.RootElement.TryGetProperty("done", out var done) && done.GetBoolean())
                        break;
                }

                var remaining = FlushThinkFilter();
                if (remaining.Length > 0)
                {
                    accumulated.Append(remaining);
                    QueueAssistantText(assistantMsg, remaining);
                }

                return StripThinkTags(accumulated.ToString());
            }
            catch (OperationCanceledException)
            {
                return "";
            }
        }

        private static object BuildReadAnalysisOptions() => new
        {
            num_ctx = OllamaContextLimit,
            num_predict = OllamaResponseLimit
        };

        // A small model sometimes creates a file without content. For each such case,
        // ask once for the full content and write it (file-command with content, or a
        // complete fenced code block). Returns the paths that were successfully created.
        private async Task<List<string>> RecoverEmptyCreatesAsync(string fileCommandResult)
        {
            var recovered = new List<string>();
            if (string.IsNullOrEmpty(fileCommandResult))
                return recovered;

            foreach (Match match in Regex.Matches(fileCommandResult, @"\[ERR\] create-needs-content: (.+)"))
            {
                var path = match.Groups[1].Value.Trim();
                if (!string.IsNullOrWhiteSpace(path) && await RecoverSingleEmptyCreateAsync(path))
                    recovered.Add(path);
            }

            return recovered;
        }

        private async Task<bool> RecoverSingleEmptyCreateAsync(string path)
        {
            var instruction =
                $"Create complete content for {path}. " +
                "Return either one file-command create block with content or one complete fenced code block for the target language.";

            var response = await AskModelForToolOnlyAsync(instruction);
            if (!string.IsNullOrWhiteSpace(response))
            {
                _history.Add(("assistant", response));

                if (ExtractFileCommandJsonBlocks(response).Count > 0)
                {
                    var commandResult = await RunFileCommandsFromAssistantAsync(response, continueAfterRead: false);
                    return commandResult.Contains("[OK] created ", StringComparison.OrdinalIgnoreCase) ||
                           commandResult.Contains("[OK] wrote ", StringComparison.OrdinalIgnoreCase);
                }

                var content = CodeBlockInterpreter.TryGetFullFileRewrite(response, path);
                if (content != null)
                {
                    var writeResult = CreateWorkspaceFile(path, content);
                    AppendAssistantSystemMessage("[FILE COMMAND RESULT]\n" + writeResult);
                    return writeResult.Contains("[OK] created ", StringComparison.OrdinalIgnoreCase);
                }
            }

            AppendAssistantSystemMessage($"[FILE COMMAND RESULT]\n[ERR] Could not recover complete content for {path}. Please provide the file content explicitly.");
            return false;
        }

        private static List<string> ExtractMutatedPaths(string resultText)
        {
            var paths = new List<string>();
            if (string.IsNullOrEmpty(resultText))
                return paths;

            foreach (Match match in Regex.Matches(resultText, @"\[OK\] (?:created|wrote) (.+)"))
            {
                var path = match.Groups[1].Value.Trim();
                if (path.Length > 0)
                    paths.Add(path);
            }

            foreach (Match match in Regex.Matches(resultText, @"\[OK\] replaced text in (.+)"))
            {
                var path = match.Groups[1].Value.Trim();
                if (path.Length > 0)
                    paths.Add(path);
            }

            foreach (Match match in Regex.Matches(resultText, @"\[OK\] edited \d+ block\(s\) in (.+)"))
            {
                var path = match.Groups[1].Value.Trim();
                if (path.Length > 0)
                    paths.Add(path);
            }

            return paths;
        }

        // After a file is created/written, explain how to use it (build/run/next steps).
        // Runnable commands come back as ```bash blocks ??CODE繚bash bubbles with a ?瑁? button.
        private Task ExplainFileOperationsAsync(IReadOnlyList<string> paths) =>
            SendAutomaticFollowupAsync(
                $"Files changed: {string.Join(", ", paths)}.\n" +
                "請用自然的繁體中文說明剛剛改了什麼、如何使用或驗證，語氣像一般 Ollama 回覆即可。不要額外加方案選擇或 MCP 確認文字。" +
                "Do not output file-command blocks.");

        // Final conclusion for a workflow that ran actions without producing its own summary
        // (e.g. terminal-only flows). Reads and file mutations already conclude themselves.
        private Task ConcludeWorkflowAsync() =>
            SendAutomaticFollowupAsync(
                "請根據上面剛完成的操作結果，用自然的繁體中文說明做了什麼、結果如何，以及使用者接下來可以怎麼做。不要額外加方案選擇或 MCP 確認文字。" +
                "不要輸出任何 file-command 或 terminal-command 區塊。");

        private async Task<bool> TryHandleModifyRequestAsync(string userText)
        {
            if (!IsCodeModifyRequest(userText))
                return false;
            if (string.IsNullOrWhiteSpace(SelectedModel))
                return false;

            var path = ResolveLikelyTargetPath(userText);
            if (string.IsNullOrWhiteSpace(path))
                return false;

            var readResult = "[FILE COMMAND RESULT]\n" + ReadWorkspaceFile(path);
            _history.Add(("user", readResult));

            UpdateUI(() =>
            {
                AddFileCommandResultBubbles(readResult);
                RefreshTranscript();
            });

            var context = BuildModificationContext(path);
            var instruction =
                "User requested this modification: " + userText + "\n\n" +
                context + "\n\n" +
                "Simple workflow mode: output at most one file-command edit/write/replace block. " +
                "Prefer edit with exact oldText/newText. Do not explain.";

            var assistantText = await AskModelForToolOnlyAsync(instruction);
            if (string.IsNullOrWhiteSpace(assistantText) || ExtractFileCommandJsonBlocks(assistantText).Count == 0)
            {
                // Small models often answer a modify request with a full-file code block
                // instead of a file-command. Apply it directly when it is safe to do so.
                var rewrite = string.IsNullOrWhiteSpace(assistantText)
                    ? null
                    : CodeBlockInterpreter.TryGetFullFileRewrite(assistantText, path);
                if (rewrite != null)
                {
                    var writeResult = WriteWorkspaceFile(path, rewrite);
                    AppendAssistantSystemMessage("[WORKFLOW RESULT]\n" + writeResult);
                    if (writeResult.Contains("[OK] wrote ", StringComparison.OrdinalIgnoreCase) && AllowTerminalCommands)
                        await VerifyOnceAfterModificationAsync(path);
                    if (writeResult.Contains("[OK] wrote ", StringComparison.OrdinalIgnoreCase))
                        await ExplainFileOperationsAsync(new[] { path });
                    return true;
                }

                // No actionable command and no safe rewrite: instead of dead-ending,
                // surface concrete optimization suggestions from the file already read.
                await SuggestOptimizationsAsync();
                return true;
            }

            _history.Add(("assistant", assistantText));
            var fileCommandResult = await RunFileCommandsFromAssistantAsync(assistantText, originalRequest: userText);
            if (FileCommandActuallyModified(fileCommandResult) && AllowTerminalCommands)
                await VerifyOnceAfterModificationAsync(path);
            else if (!FileCommandActuallyModified(fileCommandResult))
            {
                // The model explored (e.g. issued a list/read) but produced no actual edit.
                // Don't dead-end — give concrete modification suggestions for the file read.
                AppendAssistantSystemMessage("[WORKFLOW RESULT]\n[INFO] 沒有產生實際修改，以下提供可行的修改建議。");
                await SuggestOptimizationsAsync();
            }

            return true;
        }

        private async Task<bool> TryHandleCheckRequestAsync(string userText)
        {
            if (!IsCodeCheckRequest(userText))
                return false;

            var path = ResolveLikelyTargetPath(userText);
            if (string.IsNullOrWhiteSpace(path))
                return false;

            var result = new StringBuilder();
            result.AppendLine("[CHECK RESULT]");
            var readResult = "[FILE COMMAND RESULT]\n" + ReadWorkspaceFile(path);
            _history.Add(("user", readResult));
            result.AppendLine(BuildLocalReadSummary(readResult));

            if (path.EndsWith(".go", StringComparison.OrdinalIgnoreCase))
            {
                var goMod = Path.Combine(WorkspaceRoot, "go.mod");
                if (File.Exists(goMod))
                {
                    var relativeGoMod = Path.GetRelativePath(WorkspaceRoot, goMod);
                    var goModRead = "[FILE COMMAND RESULT]\n" + ReadWorkspaceFile(relativeGoMod);
                    _history.Add(("user", goModRead));
                    result.AppendLine();
                    result.AppendLine($"[OK] read related file {relativeGoMod}");
                }

                if (AllowTerminalCommands)
                {
                    result.AppendLine();
                    result.AppendLine(await ExecuteTerminalCommandWithRepairAsync("go build ./..."));
                }
                else
                {
                    result.AppendLine();
                    result.AppendLine("[SKIP] Terminal commands are disabled. Enable ALLOW TERMINAL to run go build ./...");
                }
            }

            var resultText = result.ToString().TrimEnd();
            _history.Add(("user", resultText));
            AppendAssistantSystemMessage(resultText);
            await SendAutomaticFollowupAsync(
                "請根據剛剛的 CHECK RESULT 做簡短總結，說明檢查結果、是否需要處理，以及下一步。");
            return true;
        }

        private async Task VerifyOnceAfterModificationAsync(string path)
        {
            var verifyCommand = GetVerifyCommandForPath(path);
            if (string.IsNullOrWhiteSpace(verifyCommand))
                return;

            var verifyResult = await ExecuteTerminalCommandWithRepairAsync(verifyCommand);
            _history.Add(("user", "[VERIFY RESULT]\n" + verifyResult));
            AppendAssistantSystemMessage("[VERIFY RESULT]\n" + verifyResult);
        }

        private string GetVerifyCommandForPath(string path)
        {
            if (path.EndsWith(".go", StringComparison.OrdinalIgnoreCase))
                return "go build ./...";

            if (File.Exists(Path.Combine(WorkspaceRoot, "OllamaModelCreator.sln")))
                return "dotnet build OllamaModelCreator.sln";

            var sln = Directory.EnumerateFiles(WorkspaceRoot, "*.sln", SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (sln != null)
                return "dotnet build " + QuoteArgumentIfNeeded(Path.GetFileName(sln));

            var csproj = Directory.EnumerateFiles(WorkspaceRoot, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (csproj != null)
                return "dotnet build " + QuoteArgumentIfNeeded(Path.GetFileName(csproj));

            return "";
        }

        private string BuildModificationContext(string path)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Target file: {path}");

            var goModPath = Path.Combine(WorkspaceRoot, "go.mod");
            if (path.EndsWith(".go", StringComparison.OrdinalIgnoreCase) && File.Exists(goModPath))
            {
                var relativeGoMod = Path.GetRelativePath(WorkspaceRoot, goModPath);
                sb.AppendLine(ReadWorkspaceFile(relativeGoMod));
            }

            return sb.ToString().TrimEnd();
        }

        private async Task<string> AskModelForToolOnlyAsync(string instruction)
        {
            StatusText = "Planning file edit...";
            var history = new List<object>
            {
                new
                {
                    role = "system",
                    content = BuildFileCommandSystemPrompt() + " Tool-only mode: output only file-command blocks needed to complete the requested edit."
                }
            };
            history.AddRange(ProjectHistoryForPayload());
            history.Add(new { role = "user", content = instruction });

            // think:false keeps a reasoning model from spending its token budget inside a
            // <think> block before emitting the file-command (which produced stray non-edit
            // commands like list, or no command at all).
            var payload = JsonSerializer.Serialize(new
            {
                model = SelectedModel,
                messages = history,
                stream = false,
                think = false,
                options = BuildOllamaOptions()
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                using var resp = await _http.SendAsync(req, timeout.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("message", out var message) &&
                       message.TryGetProperty("content", out var content)
                    ? content.GetString() ?? ""
                    : "";
            }
            catch (OperationCanceledException)
            {
                return "";
            }
        }

        private bool TryParseDirectReadRequest(string userText, out string path, out bool wantsAnalysis)
        {
            path = "";
            wantsAnalysis = false;
            var trimmed = userText.Trim();
            wantsAnalysis = ContainsAnyCodePointSequence(trimmed, "分析", "檢查", "检查", "說明", "说明", "解釋", "解释") ||
                            trimmed.Contains("analyze", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.Contains("check", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.Contains("explain", StringComparison.OrdinalIgnoreCase);

            var directMatch = Regex.Match(
                trimmed,
                @"^(?:請|请|麻煩|麻烦|幫我|帮我|please|可以|可否|能否|能不能|可以幫我|可以帮我)?\s*(?:讀取|读取|查看|看|打開|打开|開啟|开启|open|read)\s*(?:一下|一下子)?\s*(?:(?:並|并|和|與|与|and)\s*(?:分析|檢查|检查|說明|说明|解釋|解释|analyze|check|explain)\s*)?`?([A-Za-z0-9_.\\/:-]+)`?",
                RegexOptions.IgnoreCase);
            if (directMatch.Success)
            {
                path = directMatch.Groups[1].Value;
                return true;
            }

            // Strip leading polite words so direct read requests still parse.
            bool stripped;
            do
            {
                stripped = false;
                foreach (var polite in new[] { "請", "请", "麻煩", "麻烦", "幫我", "帮我", "可以", "可否", "能否", "能不能", "please " })
                {
                    if (trimmed.StartsWith(polite, StringComparison.OrdinalIgnoreCase))
                    {
                        trimmed = trimmed[polite.Length..].TrimStart();
                        stripped = true;
                    }
                }
            } while (stripped);

            foreach (var prefix in new[] { "讀取一下 ", "读取一下 ", "查看一下 ", "看一下 ", "打開一下 ", "打开一下 ", "開啟一下 ", "开启一下 ", "讀取 ", "读取 ", "查看 ", "看 ", "打開 ", "打开 ", "開啟 ", "开启 ", "open ", "read " })
            {
                if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    path = trimmed[prefix.Length..];
                    return true;
                }
            }

            var match = DirectReadRequestRegex.Match(trimmed);
            if (match.Success)
            {
                path = match.Groups[1].Value;
                return true;
            }

            var questionMatch = Regex.Match(
                trimmed,
                @"(?:讀取|读取|查看|看|打開|打开|開啟|开启|open|read)\s*(?:一下|一下子)?\s*(?:(?:並|并|和|與|与|and)\s*(?:分析|檢查|检查|說明|说明|解釋|解释|analyze|check|explain)\s*)?`?([A-Za-z0-9_.\\/:-]+\.(?:go|cs|xaml|json|md|txt|xml|yml|yaml|js|ts|html|css|py))`?",
                RegexOptions.IgnoreCase);
            if (!questionMatch.Success)
                return false;

            path = questionMatch.Groups[1].Value;
            return true;
        }

        private static bool IsModifyRequest(string userText)
        {
            var text = userText.Trim();
            if (IsHowToQuestion(text))
                return false;

            return ContainsAnyCodePointSequence(text, "修改", "修正", "新增", "加入", "最佳化", "重構") ||
                   text.Contains("fix", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("update", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("add", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("optimize", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("refactor", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCheckRequest(string userText)
        {
            var text = userText.Trim();
            return ContainsAnyCodePointSequence(text, "檢查", "检查", "驗證", "验证", "測試", "测试") ||
                   text.Contains("check", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("validate", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsAnyCodePointSequence(string text, params string[] values) =>
            values.Any(value => text.AsSpan().IndexOf(value.AsSpan(), StringComparison.Ordinal) >= 0);

        private static bool IsCodeModifyRequest(string userText)
        {
            var text = userText.Trim();
            if (IsHowToQuestion(text))
                return false;

            return ContainsAnyCodePointSequence(text,
                       "\u4fee\u6539",
                       "\u4fee\u6b63",
                       "\u4fee\u5fa9",
                       "\u4fee\u590d",
                       "\u589e\u52a0",
                       "\u52a0\u5165",
                       "\u65b0\u589e",
                       "\u6539\u6210",
                       "\u512a\u5316",
                       "\u4f18\u5316") ||
                   text.Contains("fix", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("repair", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("update", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("add", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("optimize", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("refactor", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsHowToQuestion(string text) =>
            Regex.IsMatch(text, @"如何|怎麼|怎樣|如何才能|為什麼|為何|是什麼|什麼是", RegexOptions.IgnoreCase);

        private static bool IsCodeCheckRequest(string userText)
        {
            var text = userText.Trim();
            return ContainsAnyCodePointSequence(text,
                       "\u6aa2\u67e5",
                       "\u68c0\u67e5",
                       "\u6709\u6c92\u6709\u554f\u984c",
                       "\u6709\u6ca1\u6709\u95ee\u9898",
                       "\u770b\u770b") ||
                   text.Contains("check", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("validate", StringComparison.OrdinalIgnoreCase);
        }

        private string ResolveLikelyTargetPath(string userText)
        {
            // ASCII-only filename chars: .NET \w matches CJK, so "修改main.go" would otherwise
            // be captured whole and resolve to a non-existent file.
            var explicitPath = Regex.Match(userText, @"[A-Za-z0-9_./\\-]+\.(?:go|cs|xaml|json|md|txt|xml|yml|yaml)", RegexOptions.IgnoreCase);
            if (explicitPath.Success)
                return explicitPath.Value;

            if (!string.IsNullOrWhiteSpace(SelectedCodePath) && File.Exists(SelectedCodePath))
                return Path.GetRelativePath(WorkspaceRoot, SelectedCodePath);

            // No target named in the message and no file open: do not guess/auto-read
            // a default file. The request falls through to normal chat instead.
            return "";
        }

        private static bool IsOptimizeRequest(string userText) =>
            userText.Contains("?芸?", StringComparison.OrdinalIgnoreCase) ||
            userText.Contains("隡?", StringComparison.OrdinalIgnoreCase) ||
            userText.Contains("?渡?", StringComparison.OrdinalIgnoreCase) ||
            userText.Contains("??", StringComparison.OrdinalIgnoreCase) ||
            userText.Contains("refactor", StringComparison.OrdinalIgnoreCase) ||
            userText.Contains("optimize", StringComparison.OrdinalIgnoreCase);

        private static string NormalizeDirectReadPath(string rawPath)
        {
            var path = rawPath.Trim();
            path = path.Trim('`', '"', '\'', '。', '，', ',', '.');

            // Cut a trailing Chinese description that follows the path token, e.g.
            // "App 資料夾內的相關程式" → "App", "main.go 的內容" → "main.go".
            var spaceCjk = Regex.Match(path, @"\s\p{IsCJKUnifiedIdeographs}");
            if (spaceCjk.Success)
                path = path[..spaceCjk.Index].Trim();

            foreach (var suffix in new[] { "的內容", "內容", "檔案", "文件", "資料夾", "目錄" })
            {
                if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    path = path[..^suffix.Length].Trim();
            }

            return path;
        }

        public override void Loaded(object parameter)
        {
            // Do not auto-open a workspace on startup; the user picks one via OPEN FOLDER.
            _ = InitializeChatAsync();
        }
        public override void Unloaded(object parameter)
        {
        }

        public void OpenWorkspaceNode(CodeFileNode? node)
        {
            if (node == null) return;

            SelectedWorkspacePath = node.FullPath;
            SelectedWorkspaceIsDirectory = node.IsDirectory;
            NewFileName = node.Name;

            if (node.IsDirectory)
            {
                SelectedCodePath = "";
                CodeContent = "";
                StatusText = $"Selected folder {node.Name}";
                return;
            }

            try
            {
                SelectedCodePath = node.FullPath;
                CodeContent = File.ReadAllText(node.FullPath, Encoding.UTF8);
                StatusText = $"Opened {node.Name}";
            }
            catch (Exception ex)
            {
                StatusText = $"Cannot open file - {ex.Message}";
            }
        }

        private void ToggleCodeWorkspace()
        {
            IsCodeWorkspace = !IsCodeWorkspace;
            if (IsCodeWorkspace && WorkspaceItems.Count == 0)
                LoadWorkspace();
        }

        private void LoadWorkspace()
        {
            try
            {
                // Only show a tree once the user has chosen a folder via OPEN FOLDER.
                if (string.IsNullOrWhiteSpace(WorkspaceRoot) || !Directory.Exists(WorkspaceRoot))
                {
                    WorkspaceItems.Clear();
                    StatusText = "Open a workspace folder first.";
                    return;
                }

                WorkspaceItems.Clear();

                var root = new DirectoryInfo(WorkspaceRoot);
                foreach (var node in EnumerateNodes(root, depth: 0))
                    WorkspaceItems.Add(node);

                LoadMemory();

                StatusText = $"Workspace: {root.Name}";
            }
            catch (Exception ex)
            {
                StatusText = $"Cannot load workspace - {ex.Message}";
            }
        }

        private void BrowseWorkspace()
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select workspace folder",
                InitialDirectory = Directory.Exists(WorkspaceRoot) ? WorkspaceRoot : Environment.CurrentDirectory
            };

            if (dialog.ShowDialog() != true) return;

                WorkspaceRoot = dialog.FolderName;
                _readWorkspaceFiles.Clear();
                SelectedWorkspacePath = "";
                SelectedWorkspaceIsDirectory = false;
                SelectedCodePath = "";
                CodeContent = "";
                LoadWorkspace();
                LoadMemory();
            }

        private static IEnumerable<CodeFileNode> EnumerateNodes(DirectoryInfo directory, int depth)
        {
            if (depth > 4) yield break;

            IEnumerable<DirectoryInfo> directories = Array.Empty<DirectoryInfo>();
            IEnumerable<FileInfo> files = Array.Empty<FileInfo>();

            try
            {
                directories = directory.EnumerateDirectories()
                    .Where(d => (d.Attributes & FileAttributes.System) == 0 && !ShouldHideWorkspaceDirectory(d))
                    .OrderBy(d => d.Name);
                files = directory.EnumerateFiles()
                    .Where(f => f.Length <= 1024 * 1024)
                    .OrderBy(f => f.Name);
            }
            catch
            {
                yield break;
            }

            foreach (var childDirectory in directories)
            {
                var node = new CodeFileNode
                {
                    Name = childDirectory.Name,
                    FullPath = childDirectory.FullName,
                    IsDirectory = true
                };

                foreach (var child in EnumerateNodes(childDirectory, depth + 1))
                    node.Children.Add(child);

                yield return node;
            }

            foreach (var file in files)
            {
                yield return new CodeFileNode
                {
                    Name = file.Name,
                    FullPath = file.FullName,
                    IsDirectory = false
                };
            }
        }

        private static string FindWorkspaceRoot()
        {
            var probes = new[]
            {
                Environment.CurrentDirectory,
                AppContext.BaseDirectory
            };

            foreach (var probe in probes)
            {
                var dir = new DirectoryInfo(probe);
                while (dir != null)
                {
                    if (dir.EnumerateFiles("*.sln").Any() || dir.EnumerateFiles("*.csproj").Any())
                        return dir.FullName;

                    dir = dir.Parent;
                }
            }

            return Environment.CurrentDirectory;
        }

        private void SaveCodeFile()
        {
            try
            {
                File.WriteAllText(SelectedCodePath, CodeContent, Encoding.UTF8);
                StatusText = $"Saved {Path.GetFileName(SelectedCodePath)}";
                LoadWorkspace();
            }
            catch (Exception ex)
            {
                StatusText = $"Cannot save file - {ex.Message}";
            }
        }

        private void NewCodeFile()
        {
            try
            {
                var relativePath = string.IsNullOrWhiteSpace(NewFileName) ? "NewFile.txt" : NewFileName.Trim();
                var fullPath = Path.GetFullPath(Path.Combine(WorkspaceRoot, relativePath));
                var rootPath = Path.GetFullPath(WorkspaceRoot);

                if (!IsInsideWorkspace(rootPath, fullPath))
                {
                    StatusText = "New file must stay inside workspace";
                    return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                if (File.Exists(fullPath))
                {
                    StatusText = $"File already exists: {Path.GetFileName(fullPath)}";
                    return;
                }

                File.WriteAllText(fullPath, "", Encoding.UTF8);

                SelectedCodePath = fullPath;
                CodeContent = File.ReadAllText(fullPath, Encoding.UTF8);
                LoadWorkspace();
                StatusText = $"Created {Path.GetFileName(fullPath)}";
            }
            catch (Exception ex)
            {
                StatusText = $"Cannot create file - {ex.Message}";
            }
        }

        private void RenameWorkspaceItem()
        {
            try
            {
                if (!HasSelectedWorkspaceItem) return;

                // Prompt for the new name, pre-filled with the current one.
                var currentName = Path.GetFileName(SelectedWorkspacePath);
                var entered = View.InputDialog.Prompt("重新命名", $"將「{currentName}」重新命名為：", currentName);
                if (entered == null)
                    return; // cancelled

                var newName = entered.Trim();
                if (string.IsNullOrWhiteSpace(newName) ||
                    newName.Contains(Path.DirectorySeparatorChar) ||
                    newName.Contains(Path.AltDirectorySeparatorChar))
                {
                    StatusText = "Rename requires a simple file or folder name";
                    return;
                }

                if (string.Equals(newName, currentName, StringComparison.Ordinal))
                    return; // unchanged

                var parent = Path.GetDirectoryName(SelectedWorkspacePath);
                if (string.IsNullOrWhiteSpace(parent))
                    return;

                var destination = Path.Combine(parent, newName);
                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    StatusText = $"Cannot rename - {newName} already exists";
                    return;
                }

                if (SelectedWorkspaceIsDirectory)
                    Directory.Move(SelectedWorkspacePath, destination);
                else
                    File.Move(SelectedWorkspacePath, destination);

                SelectedWorkspacePath = destination;
                if (!SelectedWorkspaceIsDirectory)
                {
                    SelectedCodePath = destination;
                    CodeContent = File.ReadAllText(destination, Encoding.UTF8);
                }

                LoadWorkspace();
                StatusText = $"Renamed to {newName}";
            }
            catch (Exception ex)
            {
                StatusText = $"Cannot rename - {ex.Message}";
            }
        }

        private void DeleteWorkspaceItem()
        {
            try
            {
                if (!HasSelectedWorkspaceItem) return;

                var name = Path.GetFileName(SelectedWorkspacePath);
                var result = System.Windows.MessageBox.Show(
                    $"Delete {name}?",
                    "Confirm delete",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Warning);
                if (result != System.Windows.MessageBoxResult.Yes)
                    return;

                if (SelectedWorkspaceIsDirectory)
                    Directory.Delete(SelectedWorkspacePath, recursive: true);
                else
                    File.Delete(SelectedWorkspacePath);

                SelectedWorkspacePath = "";
                SelectedWorkspaceIsDirectory = false;
                SelectedCodePath = "";
                CodeContent = "";
                LoadWorkspace();
                StatusText = $"Deleted {name}";
            }
            catch (Exception ex)
            {
                StatusText = $"Cannot delete - {ex.Message}";
            }
        }

        private void CopyWorkspaceItem()
        {
            if (!HasSelectedWorkspaceItem) return;

            _copiedWorkspacePath = SelectedWorkspacePath;
            StatusText = $"Copied {Path.GetFileName(_copiedWorkspacePath)}";
            CommandManager.InvalidateRequerySuggested();
        }

        private void PasteWorkspaceItem()
        {
            try
            {
                if (!CanPasteWorkspaceItem) return;

                var targetDirectory = GetPasteTargetDirectory();
                var destination = GetAvailableCopyPath(targetDirectory, Path.GetFileName(_copiedWorkspacePath));
                if (Directory.Exists(_copiedWorkspacePath))
                {
                    var sourceFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_copiedWorkspacePath));
                    var destinationFull = Path.GetFullPath(destination);
                    if (destinationFull.StartsWith(sourceFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        StatusText = "Cannot paste a folder inside itself";
                        return;
                    }

                    CopyDirectory(_copiedWorkspacePath, destination);
                }
                else
                {
                    File.Copy(_copiedWorkspacePath, destination);
                }

                LoadWorkspace();
                SelectedWorkspacePath = destination;
                NewFileName = Path.GetFileName(destination);
                StatusText = $"Pasted {Path.GetFileName(destination)}";
            }
            catch (Exception ex)
            {
                StatusText = $"Cannot paste - {ex.Message}";
            }
        }

        private string GetPasteTargetDirectory()
        {
            if (HasSelectedWorkspaceItem)
            {
                if (SelectedWorkspaceIsDirectory)
                    return SelectedWorkspacePath;

                var parent = Path.GetDirectoryName(SelectedWorkspacePath);
                if (!string.IsNullOrWhiteSpace(parent))
                    return parent;
            }

            return WorkspaceRoot;
        }

        private static string GetAvailableCopyPath(string directory, string sourceName)
        {
            var name = Path.GetFileNameWithoutExtension(sourceName);
            var extension = Path.GetExtension(sourceName);
            var candidate = Path.Combine(directory, sourceName);
            var index = 1;
            while (File.Exists(candidate) || Directory.Exists(candidate))
            {
                candidate = Path.Combine(directory, $"{name} - Copy{(index == 1 ? "" : $" {index}")}{extension}");
                index++;
            }

            return candidate;
        }

        private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
        {
            Directory.CreateDirectory(destinationDirectory);
            foreach (var file in Directory.EnumerateFiles(sourceDirectory))
            {
                var destination = Path.Combine(destinationDirectory, Path.GetFileName(file));
                File.Copy(file, destination);
            }

            foreach (var directory in Directory.EnumerateDirectories(sourceDirectory))
            {
                var destination = Path.Combine(destinationDirectory, Path.GetFileName(directory));
                CopyDirectory(directory, destination);
            }
        }

        private void UseCodeInChat()
        {
            var relativePath = SelectedCodePath;
            if (!string.IsNullOrWhiteSpace(WorkspaceRoot) && !string.IsNullOrWhiteSpace(SelectedCodePath))
                relativePath = Path.GetRelativePath(WorkspaceRoot, SelectedCodePath);

            InputText =
                $"Please use this file content as context: {relativePath}\n\n" +
                "```text\n" +
                CodeContent +
                "\n```";

            StatusText = "File content added to chat input";
        }

        // Workspace tool flows include large file/tool results, so they stay tightly capped.
        // Plain chat follows Ollama's messages[] history model and keeps more turns.
        private const int MaxWorkflowHistoryEntriesForPayload = 4;
        private const int MaxWorkflowHistoryEntryChars = 1200;
        private List<object> BuildChatMessagesForPayload(bool workspaceWorkflow)
        {
            var messages = new List<object>();
            if (workspaceWorkflow)
                messages.Add(new { role = "system", content = BuildOllamaFirstResponseSystemPrompt() });

            messages.AddRange(ProjectHistoryForPayload(workspaceWorkflow));
            return messages;
        }

        private List<object> ProjectHistoryForPayload(bool workspaceWorkflow = true)
        {
            if (!workspaceWorkflow)
                return _history
                    .Select((h, index) => BuildHistoryMessage(h.role, h.content, index))
                    .ToList();

            var maxEntries = workspaceWorkflow
                ? MaxWorkflowHistoryEntriesForPayload
                : _history.Count;
            var maxChars = workspaceWorkflow
                ? MaxWorkflowHistoryEntryChars
                : int.MaxValue;

            var skip = Math.Max(0, _history.Count - maxEntries);
            return _history
                .Skip(skip)
                .Select(h => (object)new { role = h.role, content = CapHistoryContent(h.content, maxChars) })
                .ToList();
        }

        private object BuildHistoryMessage(string role, string content, int index)
        {
            if (role == "assistant" &&
                _assistantThinkingByHistoryIndex.TryGetValue(index, out var thinking) &&
                !string.IsNullOrWhiteSpace(thinking))
            {
                return new { role, content, thinking };
            }

            return new { role, content };
        }

        private static string CapHistoryContent(string content, int maxChars)
        {
            if (string.IsNullOrEmpty(content) || content.Length <= maxChars)
                return content;

            return content[..maxChars] + "\n[TRUNCATED FOR CONTEXT]";
        }

        private static object BuildOllamaOptions() => new
        {
            num_ctx = OllamaContextLimit,
            num_predict = OllamaResponseLimit
        };

        private static string BuildChatPayload(string model, List<object> messages, bool workspaceWorkflow)
        {
            var payload = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["messages"] = messages,
                ["stream"] = true,
                ["think"] = false,
                ["options"] = BuildOllamaOptions()
            };

            return JsonSerializer.Serialize(payload);
        }

        // ── Intent classifier (nomic-embed-text) ──────────────────────────
        // Embed the user message and pick the category whose prototype is most similar.
        // Best-effort: any failure (model missing, offline) returns null and the normal
        // flow continues unchanged.
        private async Task<(string Label, double Confidence)?> ClassifyIntentAsync(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            // Keyword rules first: precise for this app's explicit command vocabulary
            // (讀取/修改/檢查/建立/解釋). nomic-embed-text alone mislabels these because short
            // commands embed by surface tokens, not intent — so embedding is only a fallback.
            var keyword = ClassifyIntentByKeywords(text);
            if (!string.IsNullOrEmpty(keyword))
                return (keyword, 1.0);

            try
            {
                await EnsureIntentPrototypesAsync();
                if (_intentPrototypeVectors is null || _intentPrototypeLabels is null)
                    return null;

                var query = await EmbedTextAsync(text);
                if (query is null)
                    return null;

                // Per-category score = best cosine similarity across its prototypes.
                var best = new Dictionary<string, double>();
                for (var i = 0; i < _intentPrototypeVectors.Length; i++)
                {
                    var label = _intentPrototypeLabels[i];
                    var sim = CosineSimilarity(query, _intentPrototypeVectors[i]);
                    if (!best.TryGetValue(label, out var cur) || sim > cur)
                        best[label] = sim;
                }

                if (best.Count == 0)
                    return null;

                // nomic-embed-text is only loosely accurate on fine-grained intent, so surface
                // a result ONLY when it is both high-scoring and clearly ahead of the runner-up.
                // Otherwise stay silent rather than show a confident-looking wrong label.
                var ranked = best.OrderByDescending(kv => kv.Value).ToList();
                var top = ranked[0];
                var runnerUp = ranked.Count > 1 ? ranked[1].Value : 0.0;

                if (top.Value < IntentConfidenceThreshold || (top.Value - runnerUp) < IntentMarginThreshold)
                    return null;

                return (top.Key, top.Value);
            }
            catch
            {
                return null;
            }
        }

        // High-precision keyword routing for the app's command vocabulary. Returns "" when no
        // clear command word is present (then the embedding fallback runs). Order matters:
        // create is checked before the others, and is suppressed when the message leads with 檢查.
        private static string ClassifyIntentByKeywords(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "";

            bool Has(string pattern) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase);

            // 1) AI reply/suggestion FIRST — these phrases mark generated content even when it
            //    also mentions 修改/建議, so they must win over the file-operation rules.
            if (Has(@"首先|其次|再者|綜上|根據建議|建議修改|請檢查|確保符合|以下是修改|以下是更新|^以下是"))
                return "AI回覆建議";

            // 2) General how-to / what-is questions are conversation. This must run before
            // file-operation words like 建立/新增/修改, otherwise "如何用 Go 建立視窗程式"
            // becomes a workspace mutation instead of normal Ollama-style chat.
            if (IsHowToQuestion(text))
                return "一般對話";

            // 3) Chinese instruction keywords. These are matched against the WHOLE message but
            //    Chinese rarely appears inside pasted source code, so they stay reliable even
            //    when code is pasted alongside the instruction (e.g. code + "優化這段程式").
            if (Has(@"刪除|移除|清理暫存"))
                return "刪除檔案";
            if (Has(@"重構|優化|最佳化|拆分|抽出|抽離|改善架構|改成\s*async"))
                return "重構程式";
            if (Has(@"修復|修正|編譯錯誤|語法錯誤|報錯|錯誤訊息|undefined|exception|panic|stack\s*trace|traceback"))
                return "修復錯誤";
            if (Has(@"新增|建立|建置|產生|新檔"))
                return "新增檔案";
            if (Has(@"修改|更新|替換|調整|改寫|改成|編輯"))
                return "修改檔案";
            // "顯示" needs a file-ish object — bare "顯示窗口" is a how-to question, not a read.
            if (Has(@"讀取|查看|打開|開啟|列出|搜尋|內容|顯示\s*(?:檔案|內容|程式碼|目錄|清單)"))
                return "讀取檔案";

            // 4) English instruction keywords — only for SHORT messages. A long message is
            //    usually pasted code/logs whose tokens (new, create, list…) would false-match.
            if (text.Length <= 60)
            {
                if (Has(@"\bdelete\b|\bremove\b")) return "刪除檔案";
                if (Has(@"\brefactor\b|\boptimi[sz]e\b")) return "重構程式";
                if (Has(@"\bfix\b")) return "修復錯誤";
                if (Has(@"\bcreate\b|scaffold")) return "新增檔案";
                if (Has(@"\bedit\b|\bmodify\b|\bupdate\b")) return "修改檔案";
                if (Has(@"\bread\b|\bopen\b|\blist\b")) return "讀取檔案";
            }

            return "";
        }

        private static bool IsWorkspaceWorkflowIntent(string label) =>
            label is "讀取檔案" or
                     "修改檔案" or
                     "新增檔案" or
                     "刪除檔案" or
                     "重構程式" or
                     "修復錯誤";

        private async Task EnsureIntentPrototypesAsync()
        {
            if (_intentPrototypeVectors is not null)
                return;

            await _intentPrototypeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_intentPrototypeVectors is not null)
                    return;

                var prototypeTexts = new List<string>();
                var vectors = new List<float[]>();
                var labels = new List<string>();
                foreach (var (label, prototypes) in IntentCategories)
                {
                    foreach (var prototype in prototypes)
                    {
                        prototypeTexts.Add(prototype);
                        labels.Add(label);
                    }
                }

                var embedded = await EmbedTextsAsync(prototypeTexts).ConfigureAwait(false);
                if (embedded is null || embedded.Length != prototypeTexts.Count)
                    return; // leave cache null; classification is skipped this round

                vectors.AddRange(embedded);
                _intentPrototypeVectors = vectors.ToArray();
                _intentPrototypeLabels = labels.ToArray();
            }
            finally
            {
                _intentPrototypeLock.Release();
            }
        }

        private async Task<float[]?> EmbedTextAsync(string text)
        {
            var vectors = await EmbedTextsAsync(new[] { text }).ConfigureAwait(false);
            return vectors is { Length: > 0 } ? vectors[0] : null;
        }

        private async Task<float[][]?> EmbedTextsAsync(IReadOnlyList<string> texts)
        {
            if (texts.Count == 0)
                return Array.Empty<float[]>();

            var input = texts.Count == 1 ? (object)texts[0] : texts;
            var payload = JsonSerializer.Serialize(new { model = IntentEmbedModel, input });
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/embed")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var resp = await _http.SendAsync(req, timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var json = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("embeddings", out var embeddings) ||
                embeddings.ValueKind != JsonValueKind.Array ||
                embeddings.GetArrayLength() == 0)
                return null;

            var vectors = new List<float[]>();
            foreach (var item in embeddings.EnumerateArray())
            {
                var vector = new float[item.GetArrayLength()];
                var index = 0;
                foreach (var value in item.EnumerateArray())
                    vector[index++] = value.GetSingle();
                vectors.Add(vector);
            }

            return vectors.ToArray();
        }

        private static double CosineSimilarity(float[] a, float[] b)
        {
            if (a.Length != b.Length || a.Length == 0)
                return 0;

            double dot = 0, normA = 0, normB = 0;
            for (var i = 0; i < a.Length; i++)
            {
                dot += a[i] * b[i];
                normA += a[i] * a[i];
                normB += b[i] * b[i];
            }

            if (normA == 0 || normB == 0)
                return 0;

            return dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
        }

        private string BuildFileCommandSystemPrompt()
        {
            var selectedPath = string.IsNullOrWhiteSpace(SelectedCodePath)
                ? "(none)"
                : Path.GetRelativePath(WorkspaceRoot, SelectedCodePath);

            return
                "You are a local coding assistant. Keep replies short and do one step at a time. " +
                "Always write every explanation, summary, and final answer in Traditional Chinese (繁體中文). " +
                "To work with files, output ONE fenced block labeled file-command containing JSON. " +
                "Actions: read, ls, grep, find, create, write, replace, edit. " +
                "You may also read several files with a plain JSON block like {\"files\":[{\"path\":\"main.go\"},{\"path\":\"go.mod\"}]}. " +
                "Always read a file before you edit it. For an edit, use exact text that matches the file uniquely: " +
                "{\"action\":\"edit\",\"path\":\"main.go\",\"oldText\":\"exact old text\",\"newText\":\"new text\"}. " +
                "Read example: ```file-command\n{\"action\":\"read\",\"path\":\"MainWindow.xaml\"}\n``` " +
                "When you create or write a file you MUST put the COMPLETE file content in the JSON \"content\" field in the same block. Never create an empty file and never split it across turns. " +
                "Create example: ```file-command\n{\"action\":\"create\",\"path\":\"HelloWorld.cs\",\"content\":\"using System;\\n\\nclass Program\\n{\\n    static void Main()\\n    {\\n        Console.WriteLine(\\\"Hello World\\\");\\n    }\\n}\\n\"}\n``` " +
                "When asked to build a program made of several files (e.g. a SOLID design with multiple classes), create EACH file. " +
                "Either output one file-command create block per file, OR write the target file name on its own line immediately before each code block, e.g.\nOrder.cs\n```csharp\n...\n```\nso the file is actually created. Do not output classes only as unlabeled code blocks. " +
                "Paths are relative to the project folder; '..' and delete are forbidden. " +
                "To run a command, output a block labeled terminal-command: {\"command\":\"go build ./...\"} (only dotnet, go, git, rg; may be disabled). " +
                "To save a durable note, output a block labeled memory-command: {\"action\":\"remember\",\"content\":\"...\"}. " +
                $"Project folder: {WorkspaceRoot}; selected file: {selectedPath}." +
                (string.IsNullOrEmpty(_lastIntentHint)
                    ? ""
                    : $"\nClassifier hint — the embedding classifier judged the latest user message intent as: {_lastIntentHint}. Treat it as guidance (not an absolute) when deciding what to do.") +
                (UseMemory ? $"\nMemory (stable facts only):\n{GetMemoryForPrompt()}" : "");
        }

        private string BuildOllamaFirstResponseSystemPrompt()
        {
            var selectedPath = string.IsNullOrWhiteSpace(SelectedCodePath)
                ? "(none)"
                : Path.GetRelativePath(WorkspaceRoot, SelectedCodePath);

            return
                "You are a local coding assistant using an Ollama-style response-first workflow. " +
                "Always write in Traditional Chinese. First stream a complete visible answer for the user in the natural Ollama style; do not execute tools and do not output file-command, terminal-command, memory-command, or raw MCP JSON blocks in this first response. " +
                "For code analysis, do not use a rigid template or checklist tone. Start like a helpful Ollama chat response, then discuss the main problems, why they matter, concrete fixes, and an optimized version of the relevant code or patch-shaped code blocks. " +
                "When you provide executable commands, put them in fenced bash blocks using only dotnet, go, git, or rg commands so the UI can show Execute/Copy/Run All buttons after the response finishes. " +
                "When you provide source code, use the correct language fence such as csharp, go, xml, json, markdown, or bash. " +
                "If the optimized code is long, prefer the key corrected functions or clearly say it is partial; always close every fenced code block before continuing. " +
                "Do not add proposal choices, MCP confirmation choices, or extra workflow options unless the user explicitly asks for alternatives. " +
                $"Project folder: {WorkspaceRoot}; selected file: {selectedPath}." +
                (string.IsNullOrEmpty(_lastIntentHint)
                    ? ""
                    : $"\nClassifier hint: {_lastIntentHint}. Treat it as guidance only.") +
                (UseMemory ? $"\nMemory (stable facts only):\n{GetMemoryForPrompt()}" : "");
        }

        // Used when the classifier labels the message as general conversation. No tool
        // instructions, so the model just chats instead of emitting file/terminal commands.
        private static string BuildConversationalSystemPrompt() =>
            "You are a friendly local assistant. The latest user message is general conversation, " +
            "not a file or coding task. Reply briefly and naturally in Traditional Chinese. " +
            "Do NOT output any file-command, terminal-command, or memory-command blocks, JSON " +
            "commands, or code fences, and do not suggest running any commands.";

        private string GetMemoryPath()
        {
            if (string.IsNullOrWhiteSpace(WorkspaceRoot))
                WorkspaceRoot = FindWorkspaceRoot();

            return Path.Combine(WorkspaceRoot, ".ollama-memory.md");
        }

        private string GetMemoryForPrompt()
        {
            if (!UseMemory || string.IsNullOrWhiteSpace(MemoryText))
                return "(none)";

            return MemoryText.Length <= 1500
                ? MemoryText
                : MemoryText[..1500] + "\n[TRUNCATED]";
        }

        private void LoadMemory()
        {
            try
            {
                var path = GetMemoryPath();
                MemoryText = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
            }
            catch (Exception ex)
            {
                StatusText = $"Cannot load memory - {ex.Message}";
            }
        }

        private void SaveMemory()
        {
            try
            {
                var path = GetMemoryPath();
                File.WriteAllText(path, MemoryText, Encoding.UTF8);
                LoadWorkspace();
                StatusText = "Memory saved";
            }
            catch (Exception ex)
            {
                StatusText = $"Cannot save memory - {ex.Message}";
            }
        }

        private async Task RunMemoryCommandsFromAssistantAsync(string assistantText)
        {
            var matches = MemoryCommandRegex.Matches(assistantText);
            if (matches.Count == 0) return;

            var result = new StringBuilder();
            result.AppendLine("[MEMORY COMMAND RESULT]");

            foreach (Match match in matches)
            {
                var json = match.Groups[1].Value.Trim();
                if (string.IsNullOrWhiteSpace(json)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var command in doc.RootElement.EnumerateArray())
                            result.AppendLine(ExecuteMemoryCommand(command));
                    }
                    else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        result.AppendLine(ExecuteMemoryCommand(doc.RootElement));
                    }
                    else
                    {
                        result.AppendLine("[ERR] memory-command must be a JSON object or array.");
                    }
                }
                catch (Exception ex)
                {
                    result.AppendLine($"[ERR] Invalid memory-command JSON: {ex.Message}");
                }
            }

            SaveMemory();

            var resultText = result.ToString().TrimEnd();
            _history.Add(("user", resultText));
            await Task.CompletedTask;
            UpdateUI(() =>
            {
                Messages.Add(new ChatMessage { Role = "assistant", Content = resultText });
                RefreshTranscript();
            });
        }

        private string ExecuteMemoryCommand(JsonElement command)
        {
            var action = GetCommandString(command, "action").ToLowerInvariant();
            return action switch
            {
                "remember" => RememberMemory(GetCommandString(command, "content")),
                "forget" => ForgetMemory(GetCommandString(command, "text")),
                "clear" => ClearMemory(),
                "list" => ListMemory(),
                _ => $"[ERR] Unsupported memory action '{action}'."
            };
        }

        private string RememberMemory(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return "[ERR] remember requires content.";

            var line = "- " + content.Trim();
            if (!MemoryText.Split('\n').Select(x => x.Trim()).Contains(line, StringComparer.OrdinalIgnoreCase))
                MemoryText = string.IsNullOrWhiteSpace(MemoryText) ? line : MemoryText.TrimEnd() + "\n" + line;

            return "[OK] memory saved";
        }

        private string ForgetMemory(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "[ERR] forget requires text.";

            var lines = MemoryText.Split('\n')
                .Where(line => !line.Contains(text, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            MemoryText = string.Join("\n", lines).Trim();
            return "[OK] memory updated";
        }

        private string ClearMemory()
        {
            MemoryText = "";
            return "[OK] memory cleared";
        }

        private string ListMemory() =>
            string.IsNullOrWhiteSpace(MemoryText) ? "[OK] memory is empty" : "[OK] memory\n" + MemoryText;

        // Create files from fenced code blocks that the model clearly labelled with a target
        // file name (e.g. a line "Order.cs" right before a ```csharp block). This is how a
        // small model usually answers "build a program with SOLID" — many code blocks rather
        // than file-command JSON. Blocks without an explicit file name are left display-only
        // so explanatory snippets never become junk files. Returns the created paths.
        private async Task<List<string>> ApplyCodeBlocksFromAssistantAsync(string assistantText)
        {
            var created = new List<string>();
            if (string.IsNullOrWhiteSpace(WorkspaceRoot) || !Directory.Exists(WorkspaceRoot))
                return created;

            var segments = ChatSegmenter.Split(assistantText);
            string? pendingName = null;

            foreach (var segment in segments)
            {
                if (segment.Kind == ChatSegmentKind.Text)
                {
                    pendingName = ExtractFileNameHint(segment.Content);
                    continue;
                }

                var targetPath = pendingName;
                pendingName = null;

                // Command blocks are handled by their own pipelines; never write them as files.
                if (ToolBlockLanguages.Contains(segment.Language))
                    continue;
                if (string.IsNullOrWhiteSpace(targetPath))
                    continue;

                var content = NormalizeCodeBlockContent(segment.Content);
                if (string.IsNullOrWhiteSpace(content))
                    continue;

                var result = CreateWorkspaceFile(targetPath, content);
                if (result.StartsWith("[OK]", StringComparison.OrdinalIgnoreCase))
                    created.Add(targetPath);
            }

            if (created.Count > 0)
            {
                AppendAssistantSystemMessage(
                    "[FILE COMMAND RESULT]\n" + string.Join("\n", created.Select(p => $"[OK] created {p}")));
                UpdateUI(LoadWorkspace);
            }

            return await Task.FromResult(created);
        }

        // ASCII-only filename chars (.NET \w matches CJK, which would pull Chinese label text
        // into the path and create files with garbled names).
        private static readonly Regex FileNameHintRegex = new(
            @"(?<![A-Za-z0-9./\\-])([A-Za-z0-9_./\\-]+\.(?:cs|go|xaml|json|md|txt|xml|yml|yaml|js|ts|html|css|py))(?![A-Za-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Pull a target file name from the text immediately before a code block. Models label
        // files in many ways: "Order.cs", "**Order.cs**", "// Order.cs", "File: Order.cs",
        // "### 1. Order.cs". Only the last few lines are inspected so a distant mention does
        // not get attached to an unrelated block.
        private static string? ExtractFileNameHint(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            var lines = text.Replace("\r\n", "\n").Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .ToList();
            if (lines.Count == 0)
                return null;

            foreach (var line in lines.AsEnumerable().Reverse().Take(2))
            {
                var match = FileNameHintRegex.Match(line);
                if (match.Success)
                    return match.Groups[1].Value.Replace('\\', '/').TrimStart('/');
            }

            return null;
        }

        private void AppendAssistantSystemMessage(string text)
        {
            _history.Add(("user", text));
            UpdateUI(() =>
            {
                Messages.Add(new ChatMessage { Role = "system", Content = text });
                RefreshTranscript();
            });
        }

        private static string NormalizeCodeBlockContent(string content) =>
            content.Replace("\r\n", "\n").Trim('\n').Replace("\n", Environment.NewLine);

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

        private async Task<string> RunFileCommandsFromAssistantAsync(
            string assistantText,
            bool continueAfterRead = true,
            string originalRequest = "")
        {
            var commands = ExtractFileCommandJsonBlocks(assistantText);
            if (commands.Count == 0) return "";

            var result = new StringBuilder();
            result.AppendLine("[FILE COMMAND RESULT]");

            foreach (var json in commands)
            {
                if (string.IsNullOrWhiteSpace(json)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(json);
                    if (!LooksLikeFileCommand(doc.RootElement))
                        continue;

                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var command in doc.RootElement.EnumerateArray())
                            result.AppendLine(await ExecuteFileCommandAsync(command));
                    }
                    else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        result.AppendLine(await ExecuteFileCommandAsync(doc.RootElement));
                    }
                    else
                    {
                        result.AppendLine("[ERR] file-command must be a JSON object or array.");
                    }
                }
                catch (Exception ex)
                {
                    if (TryExecuteLooseFileCommand(json, out var looseResult))
                        result.AppendLine(looseResult);
                    else
                        result.AppendLine($"[ERR] Invalid file-command JSON: {ex.Message}");
                }
            }

            var resultText = result.ToString().TrimEnd();
            _history.Add(("user", resultText));
            UpdateUI(() =>
            {
                AddFileCommandResultBubbles(resultText);
                RefreshTranscript();
            });

            if (continueAfterRead &&
                ToolResultClassifier.ShouldAnalyzeAfterToolResult(resultText))
                await RunReadAnalysisAsync(resultText, originalRequest).ConfigureAwait(false);

            return resultText;
        }

        private static bool ShouldContinueMcpAfterRead(string originalRequest)
        {
            if (string.IsNullOrWhiteSpace(originalRequest))
                return false;

            return ContainsAnyCodePointSequence(originalRequest,
                       "分析",
                       "檢查",
                       "检查",
                       "說明",
                       "说明",
                       "解釋",
                       "解释",
                       "修改",
                       "修正",
                       "修復",
                       "修复",
                       "優化",
                       "优化",
                       "最佳化",
                       "重構",
                       "重构",
                       "新增",
                       "加入",
                       "改成") ||
                   originalRequest.Contains("analyze", StringComparison.OrdinalIgnoreCase) ||
                   originalRequest.Contains("check", StringComparison.OrdinalIgnoreCase) ||
                   originalRequest.Contains("explain", StringComparison.OrdinalIgnoreCase) ||
                   originalRequest.Contains("fix", StringComparison.OrdinalIgnoreCase) ||
                   originalRequest.Contains("repair", StringComparison.OrdinalIgnoreCase) ||
                   originalRequest.Contains("optimize", StringComparison.OrdinalIgnoreCase) ||
                   originalRequest.Contains("refactor", StringComparison.OrdinalIgnoreCase) ||
                   originalRequest.Contains("update", StringComparison.OrdinalIgnoreCase) ||
                   originalRequest.Contains("modify", StringComparison.OrdinalIgnoreCase) ||
                   originalRequest.Contains("change", StringComparison.OrdinalIgnoreCase) ||
                   originalRequest.Contains("add", StringComparison.OrdinalIgnoreCase);
        }

        private async Task ContinueMcpWorkflowUntilSummaryAsync(
            string latestToolResult,
            string originalRequest,
            string fallbackText = "")
        {
            if (string.IsNullOrWhiteSpace(SelectedModel))
            {
                if (!string.IsNullOrWhiteSpace(fallbackText))
                    AppendAssistantSystemMessage(fallbackText);
                return;
            }

            var toolResult = latestToolResult;
            for (var round = 1; round <= MaxMcpContinuationRounds; round++)
            {
                StatusText = $"Analyzing MCP result... ({round}/{MaxMcpContinuationRounds})";
                var response = await AskModelForMcpContinuationAsync(originalRequest, round).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(response))
                {
                    AppendAssistantReply(string.IsNullOrWhiteSpace(fallbackText)
                        ? "[WARN] The model returned an empty response after MCP tools completed."
                        : fallbackText,
                        originalRequest,
                        forceChoices: true);
                    return;
                }

                if (ExtractFileCommandJsonBlocks(response).Count == 0 &&
                    ExtractTerminalCommandJsonBlocks(response).Count == 0)
                {
                    AppendAssistantReply(response, originalRequest, forceChoices: true);
                    return;
                }

                _history.Add(("assistant", response));
                toolResult = await RunFileCommandsFromAssistantAsync(
                    response,
                    continueAfterRead: false,
                    originalRequest: originalRequest).ConfigureAwait(false);
                var ranTerminal = await RunTerminalCommandsFromAssistantAsync(response).ConfigureAwait(false);
                var changedPaths = ExtractMutatedPaths(toolResult)
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (string.IsNullOrWhiteSpace(toolResult) ||
                    toolResult.Contains("[ERR]", StringComparison.OrdinalIgnoreCase))
                {
                    if (ranTerminal)
                    {
                        await ConcludeWorkflowAsync().ConfigureAwait(false);
                        return;
                    }

                    AppendAssistantReply(
                        "已完成 MCP 工具嘗試，但工具回傳錯誤或沒有可用結果。\n\n" +
                        (string.IsNullOrWhiteSpace(fallbackText) ? "請確認檔案路徑與工作區設定後再試一次。" : fallbackText),
                        originalRequest,
                        forceChoices: true);
                    return;
                }

                if (changedPaths.Count > 0)
                {
                    if (AllowTerminalCommands && !ranTerminal)
                        await VerifyOnceAfterModificationAsync(changedPaths[0]).ConfigureAwait(false);

                    await ExplainFileOperationsAsync(changedPaths).ConfigureAwait(false);
                    return;
                }

                if (ranTerminal)
                {
                    await ConcludeWorkflowAsync().ConfigureAwait(false);
                    return;
                }
            }

            AppendAssistantReply(
                "已達 MCP 連續檢查上限，先根據目前取得的內容做總結：\n\n" +
                (string.IsNullOrWhiteSpace(fallbackText) ? BuildLocalReadSummary(toolResult) : fallbackText),
                originalRequest,
                forceChoices: true);
        }

        private async Task<string> AskModelForMcpContinuationAsync(string originalRequest, int round)
        {
            var history = new List<object>
            {
                new
                {
                    role = "system",
                    content =
                        BuildFileCommandSystemPrompt() + "\n\n" +
                        "You are in an MCP continuation loop. Analyze the MCP tool results already in the conversation. " +
                        "If more workspace context is required, output ONLY fenced file-command JSON blocks. " +
                        "Prefer read/list/grep/find for more context. Mutating commands are allowed only when the user's original request explicitly asks to modify, fix, create, or optimize code and you have enough evidence. " +
                        "If enough information is available, answer in Traditional Chinese with a natural Ollama-style explanation instead of a rigid report template. " +
                        "Do not add proposal choices or MCP confirmation choices unless the user explicitly asks for alternatives. " +
                        "Final answers must not include file-command, terminal-command, JSON, or executable code blocks."
                }
            };
            history.AddRange(ProjectHistoryForPayload());
            history.Add(new
            {
                role = "user",
                content =
                    $"Original user request: {originalRequest}\n" +
                    $"MCP continuation round: {round}/{MaxMcpContinuationRounds}\n" +
                    "Decide whether another MCP file-command is needed. If not, provide a natural final answer and next-step choices now."
            });

            var payload = JsonSerializer.Serialize(new
            {
                model = SelectedModel,
                messages = history,
                stream = false,
                think = false,
                options = BuildMcpActionOptions()
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                using var resp = await _http.SendAsync(req, timeout.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("message", out var message) &&
                       message.TryGetProperty("content", out var content)
                    ? StripThinkTags(content.GetString() ?? "")
                    : "";
            }
            catch (OperationCanceledException)
            {
                return "";
            }
        }

        private async Task TryRunPostSummaryActionPassAsync(string summaryText, string originalRequest)
        {
            if (!ShouldRunPostSummaryActionPass(summaryText, originalRequest))
            {
                await SendAutomaticFollowupAsync(
                    "使用者已選擇一個回覆後續，但目前不需要執行檔案或終端工具。\n\n" +
                    $"原始內容：\n{originalRequest}\n\n" +
                    $"目前內容：\n{summaryText}\n\n" +
                    "請用自然的繁體中文補充目前判斷與建議，不要額外加方案選擇或 MCP 確認文字。");
                return;
            }

            var response = await AskModelForPostSummaryActionsAsync(summaryText, originalRequest).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(response))
            {
                response = BuildFallbackMcpReadAction(originalRequest);
                if (string.IsNullOrWhiteSpace(response))
                {
                    AppendAssistantReply(
                        "[MCP]\n[ERR] AI 沒有回覆，且 MCP 找不到可先讀取的目標檔案。請指定檔案或改用文字補充需求。",
                        originalRequest,
                        forceChoices: true);
                    return;
                }
            }

            if (ExtractFileCommandJsonBlocks(response).Count == 0 &&
                ExtractTerminalCommandJsonBlocks(response).Count == 0)
            {
                AppendAssistantReply(response, originalRequest, forceChoices: true);
                return;
            }

            _history.Add(("assistant", response));

            var fileCommandResult = await RunFileCommandsFromAssistantAsync(
                response,
                continueAfterRead: false,
                originalRequest: originalRequest).ConfigureAwait(false);

            if (fileCommandResult.Contains("[ERR]", StringComparison.OrdinalIgnoreCase))
            {
                var replanned = await AskModelToReplanAfterMcpErrorAsync(
                    summaryText,
                    originalRequest,
                    fileCommandResult).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(replanned) &&
                    (ExtractFileCommandJsonBlocks(replanned).Count > 0 ||
                     ExtractTerminalCommandJsonBlocks(replanned).Count > 0))
                {
                    _history.Add(("assistant", replanned));
                    fileCommandResult = await RunFileCommandsFromAssistantAsync(
                        replanned,
                        continueAfterRead: false,
                        originalRequest: originalRequest).ConfigureAwait(false);
                }
            }

            var mutatedPaths = ExtractMutatedPaths(fileCommandResult);
            mutatedPaths.AddRange(await ApplyCodeBlocksFromAssistantAsync(response).ConfigureAwait(false));

            var ranTerminal = await RunTerminalCommandsFromAssistantAsync(response).ConfigureAwait(false);
            var changedPaths = mutatedPaths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (ToolResultClassifier.ShouldAnalyzeAfterToolResult(fileCommandResult) &&
                changedPaths.Count == 0)
            {
                if (IsAnalysisOnlySelection(originalRequest, summaryText))
                {
                    await RunReadAnalysisAsync(fileCommandResult, originalRequest).ConfigureAwait(false);
                    return;
                }

                await ContinueMcpWorkflowUntilSummaryAsync(
                    fileCommandResult,
                    originalRequest,
                    fallbackText: BuildLocalReadSummary(fileCommandResult)).ConfigureAwait(false);
                return;
            }

            if (changedPaths.Count > 0 && AllowTerminalCommands && !ranTerminal)
                await VerifyOnceAfterModificationAsync(changedPaths[0]).ConfigureAwait(false);

            if (changedPaths.Count > 0)
                await ExplainFileOperationsAsync(changedPaths).ConfigureAwait(false);
            else if (ranTerminal)
                await ConcludeWorkflowAsync().ConfigureAwait(false);
        }

        private async Task GenerateExecutionPlanFromChoiceAsync(string summaryText, string originalRequest)
        {
            var assistantMsg = new ChatMessage { Role = "assistant", Content = AssistantWaitingText };
            UpdateUI(() =>
            {
                Messages.Add(assistantMsg);
                RefreshTranscript();
            });

            var plan = await StreamSelectedChoiceProposalAsync(
                assistantMsg,
                summaryText,
                originalRequest).ConfigureAwait(false);

            FlushAssistantText(assistantMsg);
            if (string.IsNullOrWhiteSpace(plan))
            {
                plan = BuildSelectedChoiceFallbackProposal(summaryText, originalRequest);
                UpdateUI(() =>
                {
                    assistantMsg.Content = plan;
                    RefreshTranscript();
                });
            }

            _history.Add(("assistant", plan));
            SplitAssistantIntoBubbles(assistantMsg, plan);
            AppendExecutionPlanBubble(plan);
        }

        private void AppendMcpApprovalRequest(AssistantChoice selectedStep, string summaryText, string originalRequest)
        {
            var text =
                "## MCP 執行確認\n" +
                "即將執行使用者選擇的步驟。依 Codex 類似的工作流，工具動作不直接執行，會先讓你確認。\n\n" +
                $"**選擇內容**\n{selectedStep.Prompt}\n\n" +
                "**執行方式**\n" +
                "- 進入 MCP 後，AI 會先判斷是否需要讀取檔案、修改檔案、執行 Git 或終端驗證。\n" +
                "- 如果需要修改或執行命令，會依目前工具規則產生對應動作與結果。\n" +
                "- 執行結果會再回到 AI 判斷，產生分析、建議、結語與下一步。\n\n" +
                "## 可選下一步\n" +
                "方案 A：確認進入 MCP 執行此步驟。\n" +
                "方案 B：不要進 MCP，先只針對此步驟產生分析與建議。\n" +
                "方案 C：取消此步驟，回到重新規劃。";

            var assistantMsg = new ChatMessage
            {
                Role = "assistant",
                Content = text,
                ContinueSummaryText = text,
                ContinueOriginalRequest = originalRequest,
                Choices = new List<AssistantChoice>()
            };

            assistantMsg.SetChoices(new List<AssistantChoice>
            {
                new()
                {
                    Label = "方案 A",
                    Prompt = "確認進入 MCP 執行此步驟：" + selectedStep.Prompt,
                    SummaryText = summaryText + "\n\nMCP 執行確認：使用者確認進入 MCP。\n" + selectedStep.Prompt,
                    OriginalRequest = originalRequest,
                    ActionKind = "confirm-mcp",
                    SourceMessage = assistantMsg
                },
                new()
                {
                    Label = "方案 B",
                    Prompt = "先不要進 MCP，請針對這一步用自然方式說明判斷、風險和建議：" + selectedStep.Prompt,
                    SummaryText = summaryText + "\n\nMCP 執行確認：使用者選擇只分析，不進 MCP。\n" + selectedStep.Prompt,
                    OriginalRequest = originalRequest,
                    ActionKind = "analysis-only-step",
                    SourceMessage = assistantMsg
                },
                new()
                {
                    Label = "方案 C",
                    Prompt = "取消此步驟，回到重新規劃。",
                    SummaryText = summaryText,
                    OriginalRequest = originalRequest,
                    ActionKind = "cancel-step",
                    SourceMessage = assistantMsg
                }
            });

            _history.Add(("assistant", text));
            UpdateUI(() =>
            {
                Messages.Add(assistantMsg);
                RefreshTranscript();
            });
            StatusText = "READY";
        }

        private async Task<string> StreamSelectedChoiceProposalAsync(
            ChatMessage assistantMsg,
            string summaryText,
            string originalRequest)
        {
            StatusText = "Streaming Ollama proposal...";
            ResetThinkFilter();

            var history = BuildSelectedChoiceProposalHistory(summaryText, originalRequest);
            try
            {
                return await StreamOllamaChatContentAsync(assistantMsg, history, think: true).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (IsBadRequestError(ex))
            {
                StatusText = "Retrying Ollama proposal without thinking...";
                ResetThinkFilter();
                UpdateUI(() =>
                {
                    assistantMsg.Content = AssistantWaitingText;
                    RefreshTranscript();
                });
                return await StreamOllamaChatContentAsync(assistantMsg, history, think: false).ConfigureAwait(false);
            }
        }

        private async Task<string> StreamOllamaChatContentAsync(
            ChatMessage assistantMsg,
            List<object> history,
            bool think)
        {
            var payload = JsonSerializer.Serialize(new
            {
                model = SelectedModel,
                messages = history,
                stream = true,
                think,
                options = BuildOllamaOptions()
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(OllamaChatTimeoutSeconds));
            using var resp = await _http.SendAsync(
                req,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var accumulated = new StringBuilder();
            await using var stream = await resp.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream);

            await foreach (var line in NdjsonStreamReader.ReadLinesAsync(reader, timeout.Token).ConfigureAwait(false))
            {
                using var chunk = JsonDocument.Parse(line);
                if (chunk.RootElement.TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var tok))
                {
                    var token = tok.GetString() ?? "";
                    var visibleText = FilterThinkContent(token);
                    if (visibleText.Length > 0)
                    {
                        accumulated.Append(visibleText);
                        QueueAssistantText(assistantMsg, visibleText);
                    }
                }

                if (chunk.RootElement.TryGetProperty("done", out var done) && done.GetBoolean())
                    break;
            }

            var remainingText = FlushThinkFilter();
            if (remainingText.Length > 0)
            {
                accumulated.Append(remainingText);
                QueueAssistantText(assistantMsg, remainingText);
            }

            return StripThinkTags(accumulated.ToString());
        }

        private static bool IsBadRequestError(HttpRequestException ex) =>
            ex.StatusCode == HttpStatusCode.BadRequest ||
            ex.Message.Contains("400", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("Bad Request", StringComparison.OrdinalIgnoreCase);

        private List<object> BuildSelectedChoiceProposalHistory(string summaryText, string originalRequest)
        {
            var history = new List<object>
            {
                new
                {
                    role = "system",
                    content =
                        "You are a local coding assistant using an Ollama-style response-first workflow. " +
                        "Do not execute tools yet and do not output file-command or terminal-command blocks. " +
                        "Stream a complete visible proposal in Traditional Chinese before any execution decision, using the natural Ollama style rather than a rigid template or checklist tone. " +
                        "For code tasks, acknowledge the request, identify the main problems, explain why they matter, provide concrete recommendations, and include an optimized version of the relevant code or patch-shaped code blocks. " +
                        "If the optimized code is long, provide the key corrected functions or clearly say it is partial; always close every fenced code block before continuing. " +
                        "When useful, include verification commands in bash fences. " +
                        "Do not add selectable proposal choices or MCP confirmation text unless the user explicitly asks for alternatives."
                }
            };
            history.AddRange(ProjectHistoryForPayload());
            history.Add(new
            {
                role = "user",
                content =
                    $"Original user request and selected option:\n{originalRequest}\n\n" +
                    $"Latest assistant summary plus selection:\n{summaryText}\n\n" +
                    "Produce the pre-execution proposal now. No tool blocks."
            });
            return history;
        }

        private async Task<string> AskModelForSelectedChoicePlanAsync(string summaryText, string originalRequest)
        {
            StatusText = "AI planning selected option...";
            var history = new List<object>
            {
                new
                {
                    role = "system",
                    content =
                        "You are a local coding assistant using an Ollama-style agent workflow. " +
                        "Do not execute tools yet and do not output file-command or terminal-command blocks. " +
                        "First produce visible content for the user: detailed analysis, likely problems, proposed code changes, verification plan, and risks. " +
                        "This is a pre-execution proposal, similar to a model explaining what it wants to do before the application decides whether to call tools. " +
                        "Use Traditional Chinese. Be concrete and code-oriented. " +
                        "If the current context is insufficient, say what context must be read before modification, but still provide the best analysis from the current summary. " +
                        "Do not add selectable proposal choices or MCP confirmation text unless the user explicitly asks for alternatives."
                }
            };
            history.AddRange(ProjectHistoryForPayload());
            history.Add(new
            {
                role = "user",
                content =
                    $"Original user request and selected option:\n{originalRequest}\n\n" +
                    $"Latest assistant summary plus selection:\n{summaryText}\n\n" +
                    "Produce the pre-execution proposal now. Include analysis before options. No tool blocks."
            });

            var payload = JsonSerializer.Serialize(new
            {
                model = SelectedModel,
                messages = history,
                stream = false,
                think = true,
                options = BuildMcpActionOptions()
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                using var resp = await _http.SendAsync(req, timeout.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("message", out var message) &&
                       message.TryGetProperty("content", out var content)
                    ? StripThinkTags(content.GetString() ?? "")
                    : "";
            }
            catch (OperationCanceledException)
            {
                return "";
            }
        }

        private static string BuildSelectedChoiceFallbackProposal(string summaryText, string originalRequest)
        {
            var selected = ExtractSelectedChoiceLine(originalRequest + "\n" + summaryText);
            if (string.IsNullOrWhiteSpace(selected))
                selected = "目前選擇的方案";

            return
                "## 執行前提案\n" +
                $"使用者選擇：{selected}\n\n" +
                "## 目前判斷\n" +
                "- 這一步不應直接修改檔案，應先確認相關檔案內容與目前程式狀態。\n" +
                "- 若需求涉及修改，MCP 應先讀取目標檔案，再由 AI 根據實際內容決定是 edit、replace、write 或只回覆分析。\n" +
                "- 若需求涉及驗證，應在修改後執行相對應的 build/test/run 指令，並把結果交回 AI 判斷。\n\n" +
                "## 建議處理方向\n" +
                "1. 先讀取必要上下文，避免只憑方案文字修改。\n" +
                "2. 產生具體修改建議與風險說明。\n" +
                "3. 使用者如果要執行，再另外按程式碼或命令泡泡上的執行按鈕。\n" +
                "4. 執行結果再交回 AI 做自然說明。\n\n" +
                "目前先停在分析與建議，不額外加入方案選擇。";
        }

        private static string ExtractSelectedChoiceLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "";

            var match = Regex.Match(
                text,
                @"(?:使用者選擇|選擇方案|執行步驟)[:：]\s*(.+)",
                RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value.Trim() : "";
        }

        private static bool ShouldRunPostSummaryActionPass(string summaryText, string originalRequest)
        {
            if (string.IsNullOrWhiteSpace(summaryText) || string.IsNullOrWhiteSpace(originalRequest))
                return false;

            if (!IsCodeModifyRequest(originalRequest) && !IsReadRelatedRequest(originalRequest))
                return false;

            if (ExtractFileCommandJsonBlocks(summaryText).Count > 0 ||
                ExtractTerminalCommandJsonBlocks(summaryText).Count > 0)
            {
                return false;
            }

            return ContainsAnyCodePointSequence(
                       summaryText,
                       "修改",
                       "修正",
                       "修復",
                       "新增",
                       "建立",
                       "完整",
                       "方案",
                       "選擇",
                       "選哪個",
                       "生成",
                       "編寫",
                       "測試") ||
                   summaryText.Contains("modify", StringComparison.OrdinalIgnoreCase) ||
                   summaryText.Contains("fix", StringComparison.OrdinalIgnoreCase) ||
                   summaryText.Contains("create", StringComparison.OrdinalIgnoreCase) ||
                   summaryText.Contains("test", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAnalysisOnlySelection(string originalRequest, string summaryText)
        {
            var combined = (originalRequest ?? "") + "\n" + (summaryText ?? "");

            return ContainsAnyCodePointSequence(
                       combined,
                       "先不要修改",
                       "不要修改",
                       "暫不修改",
                       "先補更多分析",
                       "補更多分析",
                       "更完整的分析",
                       "繼續讀取必要上下文",
                       "只分析",
                       "先分析") ||
                   combined.Contains("do not modify", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("analysis only", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("read more context", StringComparison.OrdinalIgnoreCase);
        }

        private string BuildFallbackMcpReadAction(string originalRequest)
        {
            var path = ResolveLikelyTargetPath(originalRequest);
            if (string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(SelectedCodePath))
                path = Path.GetRelativePath(WorkspaceRoot, SelectedCodePath);

            if (string.IsNullOrWhiteSpace(path))
            {
                var goMain = Path.Combine(WorkspaceRoot, "main.go");
                if (File.Exists(goMain))
                    path = "main.go";
            }

            if (string.IsNullOrWhiteSpace(path))
                return "";

            return "```file-command\n" +
                   JsonSerializer.Serialize(new Dictionary<string, object?>
                   {
                       ["action"] = "read",
                       ["path"] = path,
                       ["offset"] = 1,
                       ["limit"] = 0
                   }) +
                   "\n```";
        }

        private async Task<string> AskModelToReplanAfterMcpErrorAsync(
            string summaryText,
            string originalRequest,
            string toolError)
        {
            var history = new List<object>
            {
                new
                {
                    role = "system",
                    content =
                        BuildFileCommandSystemPrompt() + "\n\n" +
                        "The previous MCP tool action failed. Output only a corrected fenced file-command block. " +
                        "If create was rejected, do not create a new file. Read the existing target, then use edit/write/replace. " +
                        "If the correct target is unclear, output a read/list/grep/find command first. Do not write prose."
                },
                new
                {
                    role = "user",
                    content =
                        $"Original request:\n{originalRequest}\n\n" +
                        $"Summary/choice:\n{summaryText}\n\n" +
                        $"Tool error:\n{toolError}\n\n" +
                        "Replan one safe MCP step now."
                }
            };

            var payload = JsonSerializer.Serialize(new
            {
                model = SelectedModel,
                messages = history,
                stream = false,
                think = false,
                options = BuildMcpActionOptions()
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                using var resp = await _http.SendAsync(req, timeout.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("message", out var message) &&
                       message.TryGetProperty("content", out var content)
                    ? StripThinkTags(content.GetString() ?? "")
                    : "";
            }
            catch (OperationCanceledException)
            {
                return "";
            }
        }

        private static bool IsReadRelatedRequest(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            return ContainsAnyCodePointSequence(
                       text,
                       "讀取",
                       "读取",
                       "查看",
                       "打開",
                       "打开",
                       "開啟",
                       "开启",
                       "列出",
                       "搜尋",
                       "搜索",
                       "內容",
                       "分析",
                       "說明",
                       "说明",
                       "檢查",
                       "检查") ||
                   text.Contains("read", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("open", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("list", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("search", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("analyze", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("explain", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<string> AskModelForPostSummaryActionsAsync(string summaryText, string originalRequest)
        {
            StatusText = "Converting summary to MCP actions...";
            var history = new List<object>
            {
                new
                {
                    role = "system",
                    content =
                        BuildFileCommandSystemPrompt() + "\n\n" +
                        "You are in a one-shot post-summary action pass. " +
                        "Use the original request, the workspace context, and the latest assistant summary to finish the user's coding task. " +
                        "Prefer fenced file-command blocks for file changes and terminal-command JSON blocks only for allowed verification commands. " +
                        "If the user's selected option is only a design/analysis choice and no file action is safe yet, reply in Traditional Chinese with analysis, recommendation, conclusion, and new choices. " +
                        "For every selected option, first decide whether current file context is sufficient. If not, output read/list/grep/find before mutating anything. " +
                        "If the summary offered several choices and the original request asked for a modification, choose the smallest reasonable implementation. " +
                        "Do not create new files unless the original user request or selected choice explicitly asks to create a new file/document. For modify/configure flows, read and edit existing files instead. " +
                        "If the selected choice asks for more analysis, prefer read/list/grep/find and then summarize again. " +
                        "Always read before editing unless the needed read result is already present in the conversation. " +
                        "After mutating code, include one verification terminal-command when appropriate, such as go test ./..., go build ./..., dotnet test, or dotnet build. " +
                        "If there is not enough evidence to modify safely, return no tool blocks."
                }
            };
            history.AddRange(ProjectHistoryForPayload());
            history.Add(new
            {
                role = "user",
                content =
                    $"Original user request:\n{originalRequest}\n\n" +
                    $"Latest assistant summary:\n{summaryText}\n\n" +
                    "Produce the next MCP action blocks now."
            });

            var payload = JsonSerializer.Serialize(new
            {
                model = SelectedModel,
                messages = history,
                stream = false,
                think = false,
                options = BuildMcpActionOptions()
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                using var resp = await _http.SendAsync(req, timeout.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("message", out var message) &&
                       message.TryGetProperty("content", out var content)
                    ? StripThinkTags(content.GetString() ?? "")
                    : "";
            }
            catch (OperationCanceledException)
            {
                return "";
            }
        }

        private static object BuildMcpContinuationOptions() => new
        {
            num_ctx = OllamaContextLimit,
            num_predict = McpContinuationResponseLimit
        };

        private static object BuildMcpActionOptions() => new
        {
            num_ctx = OllamaContextLimit,
            num_predict = McpActionResponseLimit
        };

        private void AppendAssistantReply(
            string text,
            string originalRequest = "",
            bool forceChoices = false,
            string choiceActionKind = "")
        {
            _history.Add(("assistant", text));
            var assistantMsg = new ChatMessage
            {
                Role = "assistant",
                Content = text,
                ContinueSummaryText = "",
                ContinueOriginalRequest = "",
                Choices = new List<AssistantChoice>()
            };
            UpdateUI(() =>
            {
                Messages.Add(assistantMsg);
                RefreshTranscript();
            });
            SplitAssistantIntoBubbles(assistantMsg, text);
            AppendExecutionPlanBubble(text);
            StatusText = "READY";
        }

        private static IReadOnlyList<AssistantChoice> BuildAssistantChoices(
            string summaryText,
            string originalRequest,
            ChatMessage sourceMessage,
            bool forceChoices = false,
            string choiceActionKind = "")
        {
            var choices = ExtractAssistantChoices(summaryText, originalRequest, sourceMessage, choiceActionKind).ToList();
            if (choices.Count > 0)
            {
                if (string.Equals(choiceActionKind, "execute-step", StringComparison.OrdinalIgnoreCase))
                {
                    choices.Add(new AssistantChoice
                    {
                        Label = "全部執行",
                        Prompt = "依照上方處理步驟依序執行；每一步先交給 AI 判斷是否需要進 MCP，再執行必要的讀取、修改、測試與結果分析。",
                        SummaryText = summaryText,
                        OriginalRequest = originalRequest,
                        ActionKind = choiceActionKind,
                        SourceMessage = sourceMessage
                    });
                }

                return choices;
            }

            if (!forceChoices && !ShouldRunPostSummaryActionPass(summaryText, originalRequest))
                return new List<AssistantChoice>();

            return new List<AssistantChoice>
            {
                new()
                {
                    Label = "採用建議繼續",
                    Prompt = "採用上面比較穩妥的下一步，先讓 AI 判斷是否需要進 MCP，再決定要讀取、修改或驗證。",
                    SummaryText = summaryText,
                    OriginalRequest = originalRequest,
                    ActionKind = choiceActionKind,
                    SourceMessage = sourceMessage
                },
                new()
                {
                    Label = "先補更多分析",
                    Prompt = "先不要修改檔案，請多看一點必要上下文，再用自然方式補充分析、建議和下一步。",
                    SummaryText = summaryText,
                    OriginalRequest = originalRequest,
                    ActionKind = choiceActionKind,
                    SourceMessage = sourceMessage
                }
            };
        }

        private static IEnumerable<AssistantChoice> ExtractAssistantChoices(
            string summaryText,
            string originalRequest,
            ChatMessage sourceMessage,
            string choiceActionKind = "")
        {
            var lines = summaryText.Replace("\r\n", "\n").Split('\n');
            string? currentKey = null;
            var currentText = new StringBuilder();

            AssistantChoice? FlushChoice()
            {
                if (string.IsNullOrWhiteSpace(currentKey))
                    return null;

                var text = NormalizeAssistantChoiceText(currentText.ToString());
                if (string.IsNullOrWhiteSpace(text))
                    return null;

                var isExecutableStep = string.Equals(choiceActionKind, "execute-step", StringComparison.OrdinalIgnoreCase);
                return new AssistantChoice
                {
                    Label = isExecutableStep ? $"步驟 {currentKey}" : $"方案 {currentKey}",
                    Prompt = isExecutableStep ? $"執行步驟 {currentKey}：{text}" : $"選擇方案 {currentKey}：{text}",
                    SummaryText = summaryText,
                    OriginalRequest = originalRequest,
                    ActionKind = choiceActionKind,
                    SourceMessage = sourceMessage
                };
            }

            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim().TrimStart('*', '-', ' ', '\t');
                if (line.Length == 0)
                    continue;

                var match = Regex.Match(
                    line,
                    @"^(?:\*\*)?(?:方案|選項|Option)\s*([A-Da-d])(?:\*\*)?\s*[:：\-)]?\s*(.*)$",
                    RegexOptions.IgnoreCase);

                if (match.Success)
                {
                    var previous = FlushChoice();
                    if (previous != null)
                        yield return previous;

                    currentKey = match.Groups[1].Value.ToUpperInvariant();
                    currentText.Clear();
                    var firstText = match.Groups[2].Value;
                    if (!string.IsNullOrWhiteSpace(firstText))
                        currentText.AppendLine(firstText);
                    continue;
                }

                if (currentKey == null)
                    continue;

                if (IsAssistantChoiceSectionBoundary(line))
                {
                    var previous = FlushChoice();
                    if (previous != null)
                        yield return previous;
                    currentKey = null;
                    currentText.Clear();
                    continue;
                }

                currentText.AppendLine(line);
            }

            var last = FlushChoice();
            if (last != null)
                yield return last;
        }

        private static string NormalizeAssistantChoiceText(string text)
        {
            var cleaned = Regex.Replace(text ?? "", @"\*\*|`", "").Trim();
            cleaned = Regex.Replace(cleaned, @"^[：:\-)\s]+", "").Trim();
            cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
            return cleaned;
        }

        private static bool IsAssistantChoiceSectionBoundary(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return false;

            return Regex.IsMatch(
                line.Trim(),
                @"^(?:#{1,6}\s*)?(內容摘要|摘要|分析|建議|建议|結語|结语|可選下一步|可选下一步)\s*[:：]?\s*$",
                RegexOptions.IgnoreCase);
        }

        private static bool FileCommandActuallyModified(string resultText) =>
            resultText.Contains("[OK] created ", StringComparison.OrdinalIgnoreCase) ||
            resultText.Contains("[OK] wrote ", StringComparison.OrdinalIgnoreCase) ||
            resultText.Contains("[OK] replaced text in ", StringComparison.OrdinalIgnoreCase) ||
            resultText.Contains("[OK] edited ", StringComparison.OrdinalIgnoreCase);

        private static List<string> ExtractFileCommandJsonBlocks(string assistantText)
        {
            var commands = FileCommandRegex.Matches(assistantText)
                .Cast<Match>()
                .Select(match => match.Groups[1].Value.Trim())
                .Where(json => !string.IsNullOrWhiteSpace(json) && TryLooksLikeBareFileCommand(json))
                .ToList();

            if (commands.Count > 0)
                return commands;

            var trimmed = assistantText.Trim();
            if (TryLooksLikeBareFileCommand(trimmed))
                commands.Add(trimmed);

            return commands;
        }

        private static bool TryLooksLikeBareFileCommand(string text)
        {
            if (!((text.StartsWith("{", StringComparison.Ordinal) && text.EndsWith("}", StringComparison.Ordinal)) ||
                  (text.StartsWith("[", StringComparison.Ordinal) && text.EndsWith("]", StringComparison.Ordinal))))
            {
                return false;
            }

            try
            {
                using var doc = JsonDocument.Parse(text);
                return LooksLikeFileCommand(doc.RootElement);
            }
            catch
            {
                return false;
            }
        }

        private static bool ContainsMutatingFileCommand(string assistantText)
        {
            foreach (var json in ExtractFileCommandJsonBlocks(assistantText))
            {
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array &&
                        doc.RootElement.EnumerateArray().Any(IsMutatingFileCommand))
                    {
                        return true;
                    }

                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        IsMutatingFileCommand(doc.RootElement))
                    {
                        return true;
                    }
                }
                catch
                {
                    continue;
                }
            }

            return false;
        }

        private static bool IsMutatingFileCommand(JsonElement command)
        {
            if (!command.TryGetProperty("action", out var actionElement))
                return false;

            var action = NormalizeFileAction(actionElement.ValueKind == JsonValueKind.String
                ? actionElement.GetString() ?? ""
                : actionElement.ToString());

            return action is "create" or "write" or "replace" or "edit";
        }

        // Render a file-command result. Any fenced block (e.g. the ```text content of a read)
        // becomes its own monospace code bubble with a COPY button; the surrounding status
        // lines stay in a plain SYSTEM bubble. Must be called on the UI thread.
        private void AddFileCommandResultBubbles(string resultText)
        {
            var segments = ChatSegmenter.Split(resultText);
            if (!segments.Any(s => s.Kind == ChatSegmentKind.Code))
            {
                Messages.Add(new ChatMessage { Role = "system", Content = resultText });
                return;
            }

            var language = InferCodeLanguage(ExtractReadPath(resultText));
            foreach (var segment in segments)
            {
                if (segment.Kind == ChatSegmentKind.Code)
                {
                    var content = segment.Content.TrimEnd('\r', '\n');
                    if (content.Length == 0)
                        continue;
                    Messages.Add(new ChatMessage { Role = "code", Language = language, Content = content });
                }
                else
                {
                    var text = segment.Content.Trim();
                    if (text.Length == 0)
                        continue;
                    Messages.Add(new ChatMessage { Role = "system", Content = text });
                }
            }
        }

        // Map a file path to a display language for the code bubble. Shell extensions are
        // deliberately mapped to "text" so read-only file content never shows a 執行 button.
        private static string InferCodeLanguage(string path)
        {
            var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            return ext switch
            {
                "cs" => "csharp",
                "go" => "go",
                "py" => "python",
                "js" => "javascript",
                "ts" => "typescript",
                "json" => "json",
                "xml" or "xaml" => "xml",
                "md" => "markdown",
                "yml" or "yaml" => "yaml",
                "" => "text",
                "sh" or "bash" or "ps1" or "zsh" or "cmd" or "bat" => "text",
                _ => ext
            };
        }

        private static string BuildLocalReadSummary(string resultText)
        {
            var path = ExtractReadPath(resultText);
            var content = ExtractFirstTextBlock(resultText);
            if (string.IsNullOrWhiteSpace(content))
                return $"Read complete: {path}. No text content was returned for analysis.";

            var normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
            var lines = normalized.Split('\n');
            var nonEmpty = lines.Count(line => !string.IsNullOrWhiteSpace(line));
            var imports = ExtractGoImports(lines).ToList();
            var funcs = lines
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("func ", StringComparison.Ordinal))
                .Take(8)
                .ToList();

            var sb = new StringBuilder();
            sb.AppendLine($"Read summary: {path}");
            sb.AppendLine($"- {lines.Length} lines, {nonEmpty} non-empty.");
            if (imports.Count > 0)
                sb.AppendLine($"- Imports: {string.Join(", ", imports)}");
            if (funcs.Count > 0)
                sb.AppendLine($"- Functions: {string.Join("; ", funcs)}");
            if (normalized.Contains("_ = ", StringComparison.Ordinal))
                sb.AppendLine("- Note: Go blank identifier usage was found.");

            sb.AppendLine("- Next: inspect related files before editing.");
            return sb.ToString().TrimEnd();
        }

        private static string ExtractReadPath(string resultText)
        {
            var line = resultText
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)
                .FirstOrDefault(item => item.StartsWith("[OK] read ", StringComparison.OrdinalIgnoreCase));

            return string.IsNullOrWhiteSpace(line) ? "(unknown)" : line["[OK] read ".Length..].Trim();
        }

        private static string ExtractFirstTextBlock(string text)
        {
            const string startMarker = "```text";
            var start = text.IndexOf(startMarker, StringComparison.OrdinalIgnoreCase);
            if (start < 0) return "";

            start = text.IndexOf('\n', start);
            if (start < 0) return "";
            start++;

            var end = text.IndexOf("```", start, StringComparison.Ordinal);
            return end < 0 ? text[start..] : text[start..end];
        }

        private static IEnumerable<string> ExtractGoImports(string[] lines)
        {
            var inImportBlock = false;
            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.StartsWith("import (", StringComparison.Ordinal))
                {
                    inImportBlock = true;
                    continue;
                }

                if (inImportBlock)
                {
                    if (line == ")")
                    {
                        inImportBlock = false;
                        continue;
                    }

                    var importPath = line.Trim('"');
                    if (!string.IsNullOrWhiteSpace(importPath))
                        yield return importPath;
                    continue;
                }

                if (line.StartsWith("import ", StringComparison.Ordinal))
                {
                    var importPath = line["import ".Length..].Trim().Trim('"');
                    if (!string.IsNullOrWhiteSpace(importPath))
                        yield return importPath;
                }
            }
        }

        private Task SuggestOptimizationsAsync() =>
            SendAutomaticFollowupAsync(
                "請用繁體中文，根據剛讀取的檔案內容，提出 2-5 個簡潔的優化或重構方向。" +
                "最後自然收尾，不要額外加方案選擇或 MCP 確認文字。" +
                "不要輸出 file-command 或 terminal-command 區塊。");

        // Semantic Kernel engine: connect to Ollama via its OpenAI-compatible endpoint
        // and register in-process native plugins. SK drives the function-calling loop.
        private Kernel BuildKernel()
        {
            var builder = Kernel.CreateBuilder();
#pragma warning disable SKEXP0010
            builder.AddOpenAIChatCompletion(
                modelId: SelectedModel,
                endpoint: new Uri("http://localhost:11434/v1"),
                apiKey: "ollama",
                httpClient: _semanticKernelHttp);
#pragma warning restore SKEXP0010

            var kernel = builder.Build();
            kernel.Plugins.AddFromObject(new Plugins.McpFilesystemServer(ResolveToolRoot, LoadWorkspace), "filesystem");
            kernel.Plugins.AddFromObject(new Plugins.McpGitHubServer(ResolveToolRoot), "github");
            kernel.Plugins.AddFromObject(new Plugins.ShellPlugin(ResolveToolRoot, () => AllowTerminalCommands), "shell");
            return kernel;
        }

        private string ResolveToolRoot() =>
            !string.IsNullOrWhiteSpace(WorkspaceRoot) && Directory.Exists(WorkspaceRoot)
                ? WorkspaceRoot
                : "";

        private async Task SendViaSemanticKernelAsync()
        {
            Kernel kernel;
            try
            {
                StatusText = "Preparing kernel...";
                kernel = BuildKernel();
            }
            catch (Exception ex)
            {
                AppendAssistantSystemMessage($"[SK]\n[ERR] Could not prepare Semantic Kernel: {ex.Message}");
                return;
            }

            StatusText = $"[ {SelectedModel} ]  (SK) thinking...";

            var chat = kernel.GetRequiredService<IChatCompletionService>();
#pragma warning disable SKEXP0010
            var settings = new OpenAIPromptExecutionSettings
            {
                FunctionChoiceBehavior = FunctionChoiceBehavior.Auto(),
                MaxTokens = OllamaResponseLimit,
                ExtraBody = new Dictionary<string, object?>
                {
                    ["options"] = BuildOllamaOptions()
                }
            };
#pragma warning restore SKEXP0010

            var history = new ChatHistory();
            history.AddSystemMessage(
                "You are a helpful coding assistant with access to tools. " +
                "Use the filesystem tools for workspace files. Use github tools for repository context. " +
                "Use shell tools only when the user enables terminal access and a command is truly needed. " +
                "Call a tool when it helps fulfil the request, then give a concise final answer in Traditional Chinese. " +
                "Do not reveal your private reasoning.");

            foreach (var (role, content) in _history.Skip(Math.Max(0, _history.Count - 12)))
            {
                if (role == "user") history.AddUserMessage(content);
                else if (role == "assistant") history.AddAssistantMessage(content);
            }

            try
            {
                var result = await GetChatWithToolFallbackAsync(chat, history, settings, kernel);
                var text = ThinkFilter.Strip(result.Content ?? "");
                if (string.IsNullOrWhiteSpace(text))
                    text = "(The model returned an empty response.)";

                var originalRequest = _history.LastOrDefault(h => h.role == "user").content;
                var fileCommandResult = await RunFileCommandsFromAssistantAsync(text, originalRequest: originalRequest);
                if (!string.IsNullOrWhiteSpace(fileCommandResult) &&
                    FileCommandActuallyModified(fileCommandResult))
                {
                    await SendAutomaticFollowupAsync(
                        "Summarize the file changes you just made in Traditional Chinese. Keep it short.");
                }

                _history.Add(("assistant", text));
                var assistantMsg = new ChatMessage { Role = "assistant", Content = text };
                UpdateUI(() =>
                {
                    Messages.Add(assistantMsg);
                    RefreshTranscript();
                });
                SplitAssistantIntoBubbles(assistantMsg, text);
                AppendExecutionPlanBubble(text);
            }
            catch (TaskCanceledException ex)
            {
                AppendAssistantSystemMessage(
                    $"[SK]\n[ERR] {ex.Message}\n\n> Request timed out. The Ollama/SK timeout is now 10 minutes; if this still appears, the model may be stalled, overloaded, or waiting on a very large context.");
            }
            catch (Exception ex)
            {
                var hint = IsOllamaModelInitializationError(ex.Message)
                    ? "The selected Ollama model failed during initialization. Try another model, or re-pull/recreate this model before using Semantic Kernel tool calls."
                    : "Check that Ollama is running and the selected model supports tool calls.";

                AppendAssistantSystemMessage($"[SK]\n[ERR] {ex.Message}\n\n> {hint}");
            }
        }

        private static bool IsOllamaModelInitializationError(string message) =>
            message.Contains("failed to initialize model", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("missing attn_", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("missing attn_qkv", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("missing attn_gate", StringComparison.OrdinalIgnoreCase);

        // Some Ollama models cannot do function calling and reject any request that
        // carries a tools array with HTTP 400 "does not support tools".
        private static bool IsToolsUnsupportedError(string message) =>
            message.Contains("does not support tools", StringComparison.OrdinalIgnoreCase) ||
            (message.Contains("400", StringComparison.OrdinalIgnoreCase) &&
             message.Contains("tools", StringComparison.OrdinalIgnoreCase));

        // Try the request with tools enabled; if the model rejects tools, transparently
        // retry once as a plain chat completion (no tools advertised) so chatting still works.
        private async Task<ChatMessageContent> GetChatWithToolFallbackAsync(
            IChatCompletionService chat,
            ChatHistory history,
            OpenAIPromptExecutionSettings settings,
            Kernel kernel)
        {
            try
            {
                return await chat.GetChatMessageContentAsync(history, settings, kernel);
            }
            catch (Exception ex) when (IsToolsUnsupportedError(ex.Message))
            {
                AppendAssistantSystemMessage(
                    "[SK]\n[INFO] 此模型不支援 tools，已改用一般對話模式（無工具呼叫）繼續。");

                // Leave FunctionChoiceBehavior unset so Semantic Kernel sends no tools array.
#pragma warning disable SKEXP0010
                var noToolSettings = new OpenAIPromptExecutionSettings
                {
                    MaxTokens = settings.MaxTokens,
                    ExtraBody = settings.ExtraBody
                };
#pragma warning restore SKEXP0010
                return await chat.GetChatMessageContentAsync(history, noToolSettings, kernel);
            }
        }

        private async Task SendAutomaticFollowupAsync(string instruction, string fallbackText = "")
        {
            var assistantMsg = new ChatMessage { Role = "assistant", Content = "" };
            UpdateUI(() =>
            {
                Messages.Add(assistantMsg);
                RefreshTranscript();
            });

            try
            {
                ResetThinkFilter();
                StatusText = "Analyzing file...";
                _history.Add(("user", instruction));

                var accumulatedText = await Task.Run(async () =>
                {
                    var accumulated = new StringBuilder();
                    var selectedModel = SelectedModel;
                    var history = new List<object>
                    {
                        new
                        {
                            role = "system",
                            content = "/no_think\n" +
                                "You are analyzing file contents already provided by tool results. Reply in Traditional Chinese using a natural Ollama-style explanation: acknowledge the task, identify the main problems, explain fixes, and include optimized code or patch-shaped snippets when the task is about code. Do not add proposal choices, MCP confirmation choices, file-command, terminal-command, memory-command, or raw JSON tool blocks."
                        }
                    };
                    history.AddRange(ProjectHistoryForPayload());

                    // Disable thinking for internal analysis: a reasoning model can otherwise
                    // spend the whole token budget inside an unclosed <think> block, leaving no
                    // visible answer (which then fell back to a generic warning/summary).
                    var payload = JsonSerializer.Serialize(new
                    {
                        model = selectedModel,
                        messages = history,
                        stream = true,
                        think = false,
                        options = BuildOllamaOptions()
                    });

                    using var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
                    {
                        Content = new StringContent(payload, Encoding.UTF8, "application/json")
                    };

                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(OllamaChatTimeoutSeconds));
                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();

                    await using var stream = await resp.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    using var reader = new StreamReader(stream);

                    var progressClock = Stopwatch.StartNew();
                    var lastProgressReport = TimeSpan.Zero;

                    await foreach (var line in NdjsonStreamReader.ReadLinesAsync(reader, timeout.Token).ConfigureAwait(false))
                    {
                        var chunk = JsonDocument.Parse(line);
                        if (chunk.RootElement.TryGetProperty("message", out var msg) &&
                            msg.TryGetProperty("content", out var tok))
                        {
                            var token = tok.GetString() ?? "";
                            var visibleText = FilterThinkContent(token);
                            if (visibleText.Length > 0)
                            {
                                accumulated.Append(visibleText);
                                QueueAssistantText(assistantMsg, visibleText);
                            }
                        }

                        ReportStreamingProgress(progressClock, accumulated.Length, 0, ref lastProgressReport);

                        if (chunk.RootElement.TryGetProperty("done", out var done) && done.GetBoolean())
                            break;
                    }

                    var remainingText = FlushThinkFilter();
                    if (remainingText.Length > 0)
                    {
                        accumulated.Append(remainingText);
                        QueueAssistantText(assistantMsg, remainingText);
                    }

                    return accumulated.ToString();
                });

                FlushAssistantText(assistantMsg);
                if (string.IsNullOrWhiteSpace(accumulatedText))
                {
                    accumulatedText = string.IsNullOrWhiteSpace(fallbackText)
                        ? "[WARN] The model returned an empty response. Try a shorter prompt or read fewer files."
                        : fallbackText;
                    UpdateUI(() =>
                    {
                        assistantMsg.Content = accumulatedText;
                        RefreshTranscript();
                    });
                }

                _history.Add(("assistant", accumulatedText));
                SplitAssistantIntoBubbles(assistantMsg, accumulatedText);
                AppendExecutionPlanBubble(accumulatedText);
                StatusText = "READY";
            }
            catch (Exception ex)
            {
                var errorText = $"[ERROR] Auto analysis failed: {ex.Message}";
                UpdateUI(() =>
                {
                    assistantMsg.Content = errorText;
                    RefreshTranscript();
                });
                StatusText = "ERROR";
            }
        }

        private async Task<bool> RunTerminalCommandsFromAssistantAsync(string assistantText)
        {
            var commands = ExtractTerminalCommandJsonBlocks(assistantText);
            if (commands.Count == 0) return false;

            var result = new StringBuilder();
            result.AppendLine("[TERMINAL COMMAND RESULT]");

            foreach (var json in commands)
            {
                if (string.IsNullOrWhiteSpace(json)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var command in doc.RootElement.EnumerateArray())
                            result.AppendLine(await ExecuteTerminalCommandAsync(command));
                    }
                    else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        result.AppendLine(await ExecuteTerminalCommandAsync(doc.RootElement));
                    }
                    else
                    {
                        result.AppendLine("[ERR] terminal-command must be a JSON object or array.");
                    }
                }
                catch (Exception ex)
                {
                    result.AppendLine($"[ERR] Invalid terminal-command JSON: {ex.Message}");
                }
            }

            var resultText = result.ToString().TrimEnd();
            _history.Add(("user", resultText));
            UpdateUI(() =>
            {
                Messages.Add(new ChatMessage { Role = "system", Content = resultText });
                RefreshTranscript();
            });
            return true;
        }

        private static List<string> ExtractTerminalCommandJsonBlocks(string assistantText)
        {
            var commands = TerminalCommandRegex.Matches(assistantText)
                .Cast<Match>()
                .Select(match => match.Groups[1].Value.Trim())
                .Where(json => !string.IsNullOrWhiteSpace(json))
                .ToList();

            if (commands.Count > 0)
                return commands;

            var jsonBlocks = Regex.Matches(
                    assistantText,
                    "```json\\s*(.*?)```",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline)
                .Cast<Match>()
                .Select(match => match.Groups[1].Value.Trim());

            foreach (var json in jsonBlocks)
            {
                if (TryLooksLikeTerminalCommand(json))
                    commands.Add(json);
            }

            var trimmed = assistantText.Trim();
            if (commands.Count == 0 && TryLooksLikeTerminalCommand(trimmed))
                commands.Add(trimmed);

            return commands;
        }

        private static bool TryLooksLikeTerminalCommand(string text)
        {
            if (!((text.StartsWith("{", StringComparison.Ordinal) && text.EndsWith("}", StringComparison.Ordinal)) ||
                  (text.StartsWith("[", StringComparison.Ordinal) && text.EndsWith("]", StringComparison.Ordinal))))
            {
                return false;
            }

            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    return doc.RootElement.TryGetProperty("command", out _);
                return doc.RootElement.ValueKind == JsonValueKind.Array &&
                       doc.RootElement.EnumerateArray().Any(item =>
                           item.ValueKind == JsonValueKind.Object &&
                           item.TryGetProperty("command", out _));
            }
            catch
            {
                return false;
            }
        }

        private async Task<string> ExecuteTerminalCommandAsync(JsonElement command)
        {
            var commandText = GetCommandString(command, "command").Trim();
            if (string.IsNullOrWhiteSpace(commandText))
                return "[ERR] terminal-command requires command.";

            var parts = SplitCommandLine(commandText);
            if (parts.Count == 0)
                return "[ERR] terminal-command requires command.";

            var executable = parts[0];
            var workingDirectory = GetCommandString(command, "cwd").Trim();
            if (executable.Equals("git", StringComparison.OrdinalIgnoreCase) &&
                TryExecuteGitMcpCommand(commandText, out var gitTask))
            {
                return await gitTask.ConfigureAwait(false);
            }

            if (!AllowTerminalCommands)
                return "[ERR] Terminal commands are disabled. Enable ALLOW TERMINAL first. Safe git status/diff/branch/remote/log commands are handled by Git MCP.";

            if (!AllowedTerminalCommands.Contains(executable))
                return $"[ERR] Command '{executable}' is not allowed. Allowed: dotnet, go, git, rg.";

            return await ExecuteTerminalCommandWithRepairAsync(commandText, workingDirectory);
        }

        private bool TryExecuteGitMcpCommand(string commandText, out Task<string> task)
        {
            task = Task.FromResult("");
            var parts = SplitCommandLine(commandText);
            if (parts.Count < 2 || !parts[0].Equals("git", StringComparison.OrdinalIgnoreCase))
                return false;

            var subcommand = parts[1].ToLowerInvariant();
            switch (subcommand)
            {
                case "status":
                    task = _gitMcp.GetRepositoryStatus();
                    return true;
                case "remote" when parts.Count >= 3 && parts[2].Equals("-v", StringComparison.OrdinalIgnoreCase):
                    task = _gitMcp.ListRemotes();
                    return true;
                case "branch" when parts.Count >= 3 && parts[2].Equals("--show-current", StringComparison.OrdinalIgnoreCase):
                    task = _gitMcp.GetCurrentBranch();
                    return true;
                case "diff" when parts.Count == 2 || parts.Skip(2).All(p => p is "--stat" or "--shortstat"):
                    task = _gitMcp.GetDiffSummary();
                    return true;
                case "log":
                    task = _gitMcp.ListRecentCommits(ExtractGitLogLimit(parts));
                    return true;
                default:
                    return false;
            }
        }

        private static int ExtractGitLogLimit(IReadOnlyList<string> parts)
        {
            for (var i = 2; i < parts.Count; i++)
            {
                var part = parts[i];
                if (part == "-n" && i + 1 < parts.Count && int.TryParse(parts[i + 1], out var splitLimit))
                    return splitLimit;
                if (part.StartsWith("-n", StringComparison.Ordinal) &&
                    int.TryParse(part[2..], out var inlineLimit))
                    return inlineLimit;
                if (part.StartsWith("--max-count=", StringComparison.Ordinal) &&
                    int.TryParse(part["--max-count=".Length..], out var maxCount))
                    return maxCount;
            }

            return 5;
        }

        private async Task<string> ExecuteTerminalCommandWithRepairAsync(string commandText, string workingDirectory = "")
        {
            var first = await RunTerminalProcessAsync(commandText, workingDirectory);
            if (!ShouldAttemptGoModuleRepair(commandText, first))
                return first;

            var modules = ExtractMissingGoModules(first).ToList();
            if (modules.Count == 0)
                return first;

            var output = new StringBuilder();
            output.AppendLine(first);
            output.AppendLine();
            output.AppendLine("[AUTO REPAIR] Detected missing Go modules. Running go get...");

            foreach (var module in modules.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var repairCommand = $"go get {module}";
                output.AppendLine(await RunTerminalProcessAsync(repairCommand, workingDirectory));
            }

            output.AppendLine();
            output.AppendLine("[AUTO RETRY] Re-running original command...");
            output.AppendLine(await RunTerminalProcessAsync(commandText, workingDirectory));
            return output.ToString().TrimEnd();
        }

        private async Task<string> RunTerminalProcessAsync(string commandText, string workingDirectory = "")
        {
            var parts = SplitCommandLine(commandText);
            if (parts.Count == 0)
                return "[ERR] terminal-command requires command.";

            var executable = parts[0];
            var arguments = string.Join(" ", parts.Skip(1).Select(QuoteArgumentIfNeeded));
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                    ? ResolveWorkspacePath("", allowEmpty: true)
                    : workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // dotnet/go/git/rg all emit UTF-8 when redirected; without this .NET decodes
                // with the console code page (e.g. CP950) and localized output becomes mojibake.
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };

            using var process = new Process { StartInfo = psi };
            var output = new StringBuilder();

            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            var exited = await Task.Run(() => process.WaitForExit(30000));
            if (!exited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return $"[ERR] Command timed out: {commandText}";
            }

            output.AppendLine($"[CMD] {commandText}");
            output.AppendLine($"[EXIT] {process.ExitCode}");

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (!string.IsNullOrWhiteSpace(stdout))
                output.AppendLine(TrimCommandOutput(stdout));
            if (!string.IsNullOrWhiteSpace(stderr))
                output.AppendLine(TrimCommandOutput(stderr));

            return output.ToString().TrimEnd();
        }

        private static bool ShouldAttemptGoModuleRepair(string commandText, string output)
        {
            var normalized = commandText.Trim().ToLowerInvariant();
            return (normalized.StartsWith("go run ", StringComparison.Ordinal) ||
                    normalized.StartsWith("go build", StringComparison.Ordinal) ||
                    normalized.StartsWith("go test", StringComparison.Ordinal)) &&
                   output.Contains("no required module provides package", StringComparison.OrdinalIgnoreCase) &&
                   output.Contains("go get ", StringComparison.OrdinalIgnoreCase);
        }

        private static IEnumerable<string> ExtractMissingGoModules(string output)
        {
            var matches = Regex.Matches(output, @"go get\s+([^\s\r\n]+)");
            foreach (Match match in matches)
            {
                var module = match.Groups[1].Value.Trim();
                if (!string.IsNullOrWhiteSpace(module))
                    yield return module;
            }
        }

        private static List<string> SplitCommandLine(string commandText)
        {
            var parts = new List<string>();
            var current = new StringBuilder();
            var inQuotes = false;

            foreach (var ch in commandText)
            {
                if (ch == '"')
                {
                    inQuotes = !inQuotes;
                    continue;
                }

                if (char.IsWhiteSpace(ch) && !inQuotes)
                {
                    if (current.Length > 0)
                    {
                        parts.Add(current.ToString());
                        current.Clear();
                    }
                    continue;
                }

                current.Append(ch);
            }

            if (current.Length > 0)
                parts.Add(current.ToString());

            return parts;
        }

        private static string QuoteArgumentIfNeeded(string argument)
        {
            if (!argument.Any(char.IsWhiteSpace) && !argument.Contains('"'))
                return argument;

            return "\"" + argument.Replace("\"", "\\\"") + "\"";
        }

        private static string TrimCommandOutput(string text)
        {
            const int maxLength = 12000;
            if (text.Length <= maxLength) return text.TrimEnd();
            return text[..maxLength].TrimEnd() + "\n[TRUNCATED]";
        }

        private async Task<string> ExecuteFileCommandAsync(JsonElement command)
        {
            try
            {
                var shortcutResult = TryExecuteFilesShortcut(command);
                if (shortcutResult != null)
                    return shortcutResult;

                var action = NormalizeFileAction(GetCommandString(command, "action"));
                var path = GetCommandPath(command);

                // Models often label an edit as "write"/"create" but supply oldText/newText
                // (and no content). Coerce it to a replace so the change actually applies.
                if (action is "write" or "create" &&
                    !string.IsNullOrEmpty(GetCommandString(command, "oldText")) &&
                    string.IsNullOrEmpty(GetCommandString(command, "content")))
                {
                    action = "replace";
                }

                return action switch
                {
                    "ls" or "list" => ExecuteFilesystemMcpList(path, GetCommandInt(command, "limit")),
                    "read" => ExecuteFilesystemMcpRead(path, GetCommandInt(command, "offset"), GetCommandInt(command, "limit")),
                    "grep" => ExecuteFilesystemMcpSearch(command),
                    "find" => ExecuteFilesystemMcpFind(command),
                    "create" => ExecuteFilesystemMcpCreate(path, GetCommandString(command, "content")),
                    "write" => ExecuteFilesystemMcpWrite(path, GetCommandString(command, "content")),
                    "replace" => ExecuteFilesystemMcpReplace(
                        path,
                        GetCommandString(command, "oldText"),
                        GetCommandString(command, "newText")),
                    "edit" => ExecuteFilesystemMcpEdit(path, command),
                    _ => $"[ERR] Unsupported action '{action}'."
                };
            }
            catch (Exception ex)
            {
                return $"[ERR] {ex.Message}";
            }
        }

        private string ExecuteFilesystemMcpList(string path, int? limit) =>
            _filesystemMcp.ListDirectory(string.IsNullOrWhiteSpace(path) ? "." : path, limit ?? 500);

        private string ExecuteFilesystemMcpRead(string path, int? offset, int? limit)
        {
            var result = _filesystemMcp.ReadFile(path, offset ?? 1, limit ?? 0);
            MarkMcpFileRead(path, result);
            return result;
        }

        private string ExecuteFilesystemMcpFind(JsonElement command)
        {
            var pattern = GetCommandString(command, "pattern");
            if (string.IsNullOrWhiteSpace(pattern))
                pattern = GetCommandString(command, "glob");
            var path = GetCommandPath(command);
            return _filesystemMcp.FindFiles(
                pattern,
                string.IsNullOrWhiteSpace(path) ? "." : path,
                GetCommandInt(command, "limit") ?? 1000);
        }

        private string ExecuteFilesystemMcpSearch(JsonElement command)
        {
            var path = GetCommandPath(command);
            return _filesystemMcp.SearchText(
                GetCommandString(command, "pattern"),
                string.IsNullOrWhiteSpace(path) ? "." : path,
                GetCommandString(command, "glob"),
                GetCommandBool(command, "literal"),
                GetCommandBool(command, "ignoreCase"),
                GetCommandInt(command, "limit") ?? 100);
        }

        private string ExecuteFilesystemMcpCreate(string path, string content)
        {
            if (!IsCreateAllowedByCurrentRequest())
            {
                return $"[ERR] create not allowed for this request: {path}. " +
                       "The user selected a modify/configure flow, so MCP must read an existing target and use edit/write/replace, " +
                       "or ask for explicit create/new-file confirmation.";
            }

            if (string.IsNullOrWhiteSpace(content))
                return $"[ERR] create-needs-content: {path}";

            return _filesystemMcp.CreateFile(path, content);
        }

        private string ExecuteFilesystemMcpWrite(string path, string content)
        {
            var result = _filesystemMcp.WriteFile(path, content);
            result = RetryMcpMutationAfterKnownRead(path, result, () => _filesystemMcp.WriteFile(path, content));
            SyncSelectedCodeFileFromMcp(path, result);
            return result;
        }

        private string ExecuteFilesystemMcpReplace(string path, string oldText, string newText)
        {
            var result = _filesystemMcp.ReplaceText(path, oldText, newText);
            result = RetryMcpMutationAfterKnownRead(path, result, () => _filesystemMcp.ReplaceText(path, oldText, newText));
            SyncSelectedCodeFileFromMcp(path, result);
            return result;
        }

        private string ExecuteFilesystemMcpEdit(string path, JsonElement command)
        {
            if (!TryGetEdits(command, out var edits, out var error))
                return error;

            var output = new StringBuilder();
            foreach (var (oldText, newText) in edits)
            {
                var result = _filesystemMcp.ReplaceText(path, oldText, newText);
                result = RetryMcpMutationAfterKnownRead(path, result, () => _filesystemMcp.ReplaceText(path, oldText, newText));
                output.AppendLine(result);
                if (result.Contains("[ERR]", StringComparison.OrdinalIgnoreCase))
                    break;
            }

            var resultText = output.ToString().TrimEnd();
            SyncSelectedCodeFileFromMcp(path, resultText);
            return resultText;
        }

        private string RetryMcpMutationAfterKnownRead(string path, string result, Func<string> retry)
        {
            if (!result.Contains("Read required before modifying existing file", StringComparison.OrdinalIgnoreCase))
                return result;

            try
            {
                var fullPath = Path.GetFullPath(ResolveWorkspacePath(path));
                if (!_readWorkspaceFiles.Contains(fullPath))
                    return result;

                var readResult = _filesystemMcp.ReadFile(path);
                return readResult.Contains("[OK] read ", StringComparison.OrdinalIgnoreCase)
                    ? retry()
                    : result;
            }
            catch
            {
                return result;
            }
        }

        private void MarkMcpFileRead(string path, string result)
        {
            if (!result.Contains("[OK] read ", StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                _readWorkspaceFiles.Add(Path.GetFullPath(ResolveWorkspacePath(path)));
            }
            catch
            {
                // Best effort; Filesystem MCP already recorded its own read session.
            }
        }

        private void SyncSelectedCodeFileFromMcp(string path, string result)
        {
            if (!FileCommandActuallyModified(result))
                return;

            try
            {
                var fullPath = ResolveWorkspacePath(path);
                _readWorkspaceFiles.Add(Path.GetFullPath(fullPath));
                if (File.Exists(fullPath) &&
                    string.Equals(fullPath, SelectedCodePath, StringComparison.OrdinalIgnoreCase))
                {
                    CodeContent = File.ReadAllText(fullPath, Encoding.UTF8);
                }
            }
            catch
            {
                // UI sync is best-effort; the MCP operation result remains authoritative.
            }
        }

        private string? TryExecuteFilesShortcut(JsonElement command)
        {
            if (command.ValueKind != JsonValueKind.Object ||
                !command.TryGetProperty("files", out var filesElement))
            {
                return null;
            }

            if (filesElement.ValueKind != JsonValueKind.Array)
            {
                return "[ERR] files must be an array of paths or {path, offset, limit} objects.";
            }

            var output = new StringBuilder();
            foreach (var item in filesElement.EnumerateArray())
            {
                var path = item.ValueKind switch
                {
                    JsonValueKind.String => item.GetString() ?? "",
                    JsonValueKind.Object => GetCommandPath(item),
                    _ => ""
                };

                if (string.IsNullOrWhiteSpace(path))
                {
                    output.AppendLine("[ERR] files item requires path.");
                    continue;
                }

                var offset = item.ValueKind == JsonValueKind.Object ? GetCommandInt(item, "offset") : null;
                var limit = item.ValueKind == JsonValueKind.Object ? GetCommandInt(item, "limit") : null;
                output.AppendLine(ReadWorkspaceFile(path, offset, limit));
            }

            return output.Length == 0
                ? "[ERR] files must contain at least one path."
                : output.ToString().TrimEnd();
        }

        private static string GetCommandString(JsonElement command, string propertyName)
        {
            if (!command.TryGetProperty(propertyName, out var value))
                return "";

            return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString();
        }

        private bool IsWorkspaceDirectory(string relativePath)
        {
            try { return Directory.Exists(ResolveWorkspacePath(relativePath, allowEmpty: true)); }
            catch { return false; }
        }

        private static string GetCommandPath(JsonElement command)
        {
            // Small models use varied key names for the target path.
            foreach (var key in new[] { "path", "file_path", "file", "filename", "filepath" })
            {
                var value = GetCommandString(command, key);
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }
            return "";
        }

        private static int? GetCommandInt(JsonElement command, string propertyName)
        {
            if (!command.TryGetProperty(propertyName, out var value))
                return null;

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
                return number;

            return int.TryParse(value.ToString(), out var parsed) ? parsed : null;
        }

        private static bool GetCommandBool(JsonElement command, string propertyName)
        {
            if (!command.TryGetProperty(propertyName, out var value))
                return false;

            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return value.GetBoolean();

            return bool.TryParse(value.ToString(), out var parsed) && parsed;
        }

        private static bool LooksLikeFileCommand(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
                return element.TryGetProperty("action", out _) ||
                       element.TryGetProperty("files", out _);

            return element.ValueKind == JsonValueKind.Array &&
                   element.EnumerateArray().Any(item =>
                       LooksLikeFileCommand(item));
        }

        private static string NormalizeFileAction(string action)
        {
            var normalized = action.Trim().ToLowerInvariant().Replace("_", "-");
            return normalized switch
            {
                "file-list" => "list",
                "file-ls" => "ls",
                "file-read" => "read",
                "file-grep" => "grep",
                "file-find" => "find",
                "search" => "grep",
                "file-search" => "grep",
                "file-create" => "create",
                "file-write" => "write",
                "file-replace" => "replace",
                "file-edit" => "edit",
                _ => normalized
            };
        }

        private bool TryExecuteLooseFileCommand(string json, out string result)
        {
            result = "";

            if (!TryReadJsonStringProperty(json, "action", allowUnterminated: false, out var actionText))
                return false;

            var action = NormalizeFileAction(actionText);
            if (action is not ("ls" or "list" or "read" or "grep" or "find" or "create" or "write" or "replace" or "edit"))
                return false;

            if (!TryReadJsonStringProperty(json, "path", allowUnterminated: false, out var path))
            {
                result = "[ERR] file-command requires path.";
                return true;
            }

            try
            {
                result = action switch
                {
                    "ls" => ExecuteFilesystemMcpList(path, null),
                    "list" => ExecuteFilesystemMcpList(path, null),
                    "read" => ExecuteFilesystemMcpRead(path, null, null),
                    "create" => ExecuteFilesystemMcpCreate(path, ReadLooseContent(json, "content")),
                    "write" => ExecuteFilesystemMcpWrite(path, ReadLooseContent(json, "content")),
                    "replace" => ExecuteFilesystemMcpReplace(
                        path,
                        ReadLooseContent(json, "oldText"),
                        ReadLooseContent(json, "newText")),
                    "edit" => "[ERR] Loose edit requires valid JSON with edits[]. Use replace for simple loose commands.",
                    _ => $"[ERR] Unsupported action '{action}'."
                };
            }
            catch (Exception ex)
            {
                result = $"[ERR] {ex.Message}";
            }

            return true;
        }

        private static string ReadLooseContent(string json, string propertyName)
        {
            if (!TryReadJsonStringProperty(json, propertyName, allowUnterminated: true, out var value))
                return "";

            return value;
        }

        private static bool TryReadJsonStringProperty(string json, string propertyName, bool allowUnterminated, out string value)
        {
            value = "";

            var propertyPattern = $"\"{Regex.Escape(propertyName)}\"";
            var match = Regex.Match(json, propertyPattern, RegexOptions.IgnoreCase);
            if (!match.Success) return false;

            var i = match.Index + match.Length;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            if (i >= json.Length || json[i] != ':') return false;
            i++;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            if (i >= json.Length || json[i] != '"') return false;
            i++;

            var start = i;
            var escaped = false;
            for (; i < json.Length; i++)
            {
                var ch = json[i];
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (ch == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (ch == '"')
                {
                    value = DecodeJsonStringFragment(json[start..i]);
                    return true;
                }
            }

            if (!allowUnterminated) return false;

            value = DecodeJsonStringFragment(json[start..].TrimEnd());
            return true;
        }

        private static string DecodeJsonStringFragment(string fragment)
        {
            try
            {
                return JsonSerializer.Deserialize<string>($"\"{fragment}\"") ?? "";
            }
            catch
            {
                return Regex.Unescape(fragment);
            }
        }

        private string ResolveWorkspacePath(string relativePath, bool allowEmpty = false)
        {
            if (string.IsNullOrWhiteSpace(WorkspaceRoot))
                WorkspaceRoot = FindWorkspaceRoot();

            if (string.IsNullOrWhiteSpace(relativePath))
            {
                if (allowEmpty) return Path.GetFullPath(WorkspaceRoot);
                throw new InvalidOperationException("path is required.");
            }

            var root = Path.GetFullPath(WorkspaceRoot);
            var commandPath = NormalizeProjectRelativeCommandPath(relativePath);
            var normalizedInput = commandPath.Replace('\\', Path.DirectorySeparatorChar);
            if (normalizedInput.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Contains(".."))
                throw new InvalidOperationException("path must not contain '..'.");

            var fullPath = Path.GetFullPath(Path.IsPathRooted(commandPath)
                ? commandPath
                : Path.Combine(root, commandPath));

            if (!IsInsideWorkspace(root, fullPath))
                throw new InvalidOperationException("path escapes workspace.");

            return fullPath;
        }

        private static string NormalizeProjectRelativeCommandPath(string path)
        {
            var normalized = NormalizeUnicodeSpaces(path.Trim());
            if (normalized.StartsWith("@", StringComparison.Ordinal))
                normalized = normalized[1..];

            if (normalized.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(normalized, UriKind.Absolute, out var fileUri) &&
                fileUri.IsFile)
            {
                normalized = fileUri.LocalPath;
            }

            if (normalized == "~")
                normalized = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            else if (normalized.StartsWith("~/", StringComparison.Ordinal))
                normalized = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    normalized[2..]);

            normalized = normalized.Replace('\\', '/');
            while (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized[2..];

            if (normalized.StartsWith("workspace/", StringComparison.OrdinalIgnoreCase))
                normalized = normalized["workspace/".Length..];

            return normalized.Replace('/', Path.DirectorySeparatorChar);
        }

        private static string NormalizeUnicodeSpaces(string value) =>
            Regex.Replace(value, "[\\u00A0\\u2000-\\u200A\\u202F\\u205F\\u3000]", " ");

        private string ListWorkspacePath(string relativePath, int? limit = null)
        {
            var fullPath = ResolveWorkspacePath(relativePath, allowEmpty: true);
            if (!Directory.Exists(fullPath))
                return $"[ERR] Directory not found: {relativePath}";

            var effectiveLimit = Math.Clamp(limit ?? 500, 1, 5000);
            var items = Directory.EnumerateDirectories(fullPath)
                .Select(p => Path.GetFileName(p) + Path.DirectorySeparatorChar)
                .Concat(Directory.EnumerateFiles(fullPath).Select(Path.GetFileName).Where(name => !string.IsNullOrEmpty(name))!)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Take(effectiveLimit + 1)
                .ToList();

            var truncated = items.Count > effectiveLimit;
            if (truncated)
                items = items.Take(effectiveLimit).ToList();

            if (items.Count == 0)
                return $"[OK] list {NormalizeCommandPath(relativePath)}\n(empty directory)";

            var output = $"[OK] list {NormalizeCommandPath(relativePath)}\n" + string.Join("\n", items);
            if (truncated)
                output += $"\n\n[{effectiveLimit} entries limit reached. Use limit={effectiveLimit * 2} for more.]";

            return output;
        }

        private string ReadWorkspaceFile(string relativePath, int? offset = null, int? limit = null)
        {
            var fullPath = ResolveWorkspacePath(relativePath);
            if (!File.Exists(fullPath))
                return $"[ERR] File not found: {relativePath}";

            var info = new FileInfo(fullPath);
            if (info.Length > 1024 * 1024)
                return $"[ERR] File too large to read: {relativePath}";

            var content = File.ReadAllText(fullPath, Encoding.UTF8);
            _readWorkspaceFiles.Add(Path.GetFullPath(fullPath));
            var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var startLine = Math.Max(1, offset ?? 1);
            if (startLine > lines.Length)
                return $"[ERR] Offset {startLine} is beyond end of file ({lines.Length} lines total): {relativePath}";

            var selectedLines = lines.Skip(startLine - 1);
            if (limit is > 0)
                selectedLines = selectedLines.Take(limit.Value);

            var selectedContent = string.Join(Environment.NewLine, selectedLines);
            var endLine = startLine + selectedContent.Replace("\r\n", "\n").Split('\n').Length - 1;
            var range = offset.HasValue || limit.HasValue ? $" lines {startLine}-{Math.Min(endLine, lines.Length)} of {lines.Length}" : "";
            if (limit is > 0 && startLine + limit.Value <= lines.Length)
                selectedContent += $"{Environment.NewLine}{Environment.NewLine}[More lines available. Use offset={startLine + limit.Value} to continue.]";

            return $"[OK] read {relativePath}{range}\n```text\n{selectedContent}\n```";
        }

        private string FindWorkspace(JsonElement command)
        {
            var pattern = GetCommandString(command, "pattern");
            if (string.IsNullOrWhiteSpace(pattern))
                pattern = GetCommandString(command, "glob");
            if (string.IsNullOrWhiteSpace(pattern))
                return "[ERR] find requires pattern.";

            var path = GetCommandPath(command);
            var root = ResolveWorkspacePath(path, allowEmpty: true);
            if (!Directory.Exists(root))
                return $"[ERR] Directory not found: {NormalizeCommandPath(path)}";

            var effectiveLimit = Math.Clamp(GetCommandInt(command, "limit") ?? 1000, 1, 10000);
            var regex = GlobToRegex(pattern);
            var results = EnumerateWorkspaceFiles(root)
                .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
                .Where(relative => regex.IsMatch(relative) || regex.IsMatch(Path.GetFileName(relative)))
                .OrderBy(relative => relative, StringComparer.OrdinalIgnoreCase)
                .Take(effectiveLimit + 1)
                .ToList();

            var truncated = results.Count > effectiveLimit;
            if (truncated)
                results = results.Take(effectiveLimit).ToList();

            if (results.Count == 0)
                return "[OK] find\nNo files found matching pattern";

            var output = "[OK] find\n" + string.Join("\n", results);
            if (truncated)
                output += $"\n\n[{effectiveLimit} results limit reached. Use limit={effectiveLimit * 2} for more, or refine pattern.]";
            return output;
        }

        private string GrepWorkspace(JsonElement command)
        {
            var pattern = GetCommandString(command, "pattern");
            if (string.IsNullOrWhiteSpace(pattern))
                return "[ERR] grep requires pattern.";

            var path = GetCommandPath(command);
            var fullPath = ResolveWorkspacePath(path, allowEmpty: true);
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
                return $"[ERR] Path not found: {NormalizeCommandPath(path)}";

            var glob = GetCommandString(command, "glob");
            var ignoreCase = GetCommandBool(command, "ignoreCase");
            var literal = GetCommandBool(command, "literal");
            var context = Math.Clamp(GetCommandInt(command, "context") ?? 0, 0, 20);
            var effectiveLimit = Math.Clamp(GetCommandInt(command, "limit") ?? 100, 1, 5000);
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var regexOptions = ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None;
            Regex? regex = null;
            if (!literal)
            {
                try
                {
                    regex = new Regex(pattern, regexOptions | RegexOptions.Compiled);
                }
                catch (Exception ex)
                {
                    return $"[ERR] Invalid grep regex: {ex.Message}";
                }
            }

            var files = File.Exists(fullPath)
                ? new[] { fullPath }
                : EnumerateWorkspaceFiles(fullPath).ToArray();
            if (!string.IsNullOrWhiteSpace(glob))
            {
                var globRegex = GlobToRegex(glob);
                files = files
                    .Where(file =>
                    {
                        var relative = Path.GetRelativePath(fullPath, file).Replace('\\', '/');
                        return globRegex.IsMatch(relative) || globRegex.IsMatch(Path.GetFileName(file));
                    })
                    .ToArray();
            }

            var outputLines = new List<string>();
            var matchCount = 0;
            var truncatedLine = false;
            foreach (var file in files.OrderBy(file => file, StringComparer.OrdinalIgnoreCase))
            {
                if (matchCount >= effectiveLimit)
                    break;
                if (IsProbablyBinary(file))
                    continue;

                string[] lines;
                try
                {
                    lines = File.ReadAllText(file, Encoding.UTF8)
                        .Replace("\r\n", "\n")
                        .Replace('\r', '\n')
                        .Split('\n');
                }
                catch
                {
                    continue;
                }

                for (var i = 0; i < lines.Length && matchCount < effectiveLimit; i++)
                {
                    var line = lines[i];
                    var matched = literal
                        ? line.Contains(pattern, comparison)
                        : regex!.IsMatch(line);
                    if (!matched)
                        continue;

                    matchCount++;
                    var start = context > 0 ? Math.Max(0, i - context) : i;
                    var end = context > 0 ? Math.Min(lines.Length - 1, i + context) : i;
                    var relativePath = Path.GetRelativePath(Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath)!, file).Replace('\\', '/');
                    for (var current = start; current <= end; current++)
                    {
                        var marker = current == i ? ":" : "-";
                        var text = TruncateLine(lines[current], out var wasTruncated);
                        truncatedLine |= wasTruncated;
                        outputLines.Add($"{relativePath}{marker}{current + 1}{marker} {text}");
                    }
                }
            }

            if (outputLines.Count == 0)
                return "[OK] grep\nNo matches found";

            var output = "[OK] grep\n" + string.Join("\n", outputLines);
            if (matchCount >= effectiveLimit)
                output += $"\n\n[{effectiveLimit} matches limit reached. Use limit={effectiveLimit * 2} for more, or refine pattern.]";
            if (truncatedLine)
                output += "\n[Some lines truncated. Use read to inspect full lines.]";

            return output;
        }

        private string CreateWorkspaceFile(string relativePath, string content)
        {
            var fullPath = ResolveWorkspacePath(relativePath);
            if (File.Exists(fullPath))
                return $"[ERR] File already exists: {relativePath}";

            // A create with no content would silently produce an empty file. Refuse it
            // with a structured marker so the workflow can ask the model for the content.
            if (string.IsNullOrWhiteSpace(content))
                return $"[ERR] create-needs-content: {relativePath}";

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content, Encoding.UTF8);
            LoadWorkspace();
            return $"[OK] created {relativePath}";
        }

        private string CreateWorkspaceFileForCommand(string relativePath, string content)
        {
            if (!IsCreateAllowedByCurrentRequest())
            {
                return $"[ERR] create not allowed for this request: {relativePath}. " +
                       "The user selected a modify/configure flow, so MCP must read an existing target and use edit/write/replace, " +
                       "or ask for explicit create/new-file confirmation.";
            }

            return CreateWorkspaceFile(relativePath, content);
        }

        private bool IsCreateAllowedByCurrentRequest()
        {
            if (string.Equals(_lastIntentLabel, "新增檔案", StringComparison.OrdinalIgnoreCase))
                return true;

            if (!string.IsNullOrWhiteSpace(_lastIntentLabel) &&
                _lastIntentLabel is "修改檔案" or "重構程式" or "修復錯誤" or "讀取檔案")
            {
                return false;
            }

            var latestUser = _history
                .LastOrDefault(item => item.role == "user")
                .content ?? "";

            return ContainsAnyCodePointSequence(
                       latestUser,
                       "新增檔",
                       "新增文件",
                       "建立檔",
                       "建立文件",
                       "創建檔",
                       "創建文件",
                       "创建文件",
                       "產生新",
                       "新檔",
                       "新文件",
                       "README") ||
                   latestUser.Contains("create", StringComparison.OrdinalIgnoreCase) ||
                   latestUser.Contains("new file", StringComparison.OrdinalIgnoreCase) ||
                   latestUser.Contains("scaffold", StringComparison.OrdinalIgnoreCase);
        }

        private string WriteWorkspaceFile(string relativePath, string content)
        {
            var fullPath = ResolveWorkspacePath(relativePath);
            if (!CanModifyWorkspaceFile(relativePath, fullPath, out var readRequiredError))
                return readRequiredError;

            return WithFileMutationLock(fullPath, () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                WriteUtf8PreservingBom(fullPath, content);
                _readWorkspaceFiles.Add(Path.GetFullPath(fullPath));
                LoadWorkspace();

                if (string.Equals(fullPath, SelectedCodePath, StringComparison.OrdinalIgnoreCase))
                    CodeContent = content;

                return $"[OK] wrote {relativePath}";
            });
        }

        private string ReplaceWorkspaceText(string relativePath, string oldText, string newText)
        {
            if (string.IsNullOrEmpty(oldText))
                return "[ERR] replace requires oldText.";

            var fullPath = ResolveWorkspacePath(relativePath);
            if (!File.Exists(fullPath))
                return $"[ERR] File not found: {relativePath}";
            if (!CanModifyWorkspaceFile(relativePath, fullPath, out var readRequiredError))
                return readRequiredError;

            return WithFileMutationLock(fullPath, () =>
            {
                var content = File.ReadAllText(fullPath, Encoding.UTF8);
                var updated = ApplySingleReplacement(content, oldText, newText, relativePath);
                WriteUtf8PreservingBom(fullPath, updated);
                _readWorkspaceFiles.Add(Path.GetFullPath(fullPath));

                if (string.Equals(fullPath, SelectedCodePath, StringComparison.OrdinalIgnoreCase))
                    CodeContent = updated;

                return $"[OK] replaced text in {relativePath}";
            });
        }

        private string EditWorkspaceText(string relativePath, JsonElement command)
        {
            var fullPath = ResolveWorkspacePath(relativePath);
            if (!File.Exists(fullPath))
                return $"[ERR] File not found: {relativePath}";
            if (!CanModifyWorkspaceFile(relativePath, fullPath, out var readRequiredError))
                return readRequiredError;

            if (!TryGetEdits(command, out var edits, out var error))
                return error;

            return WithFileMutationLock(fullPath, () =>
            {
                var original = File.ReadAllText(fullPath, Encoding.UTF8);
                var updated = ApplyEditsToOriginalContent(original, edits, relativePath);
                WriteUtf8PreservingBom(fullPath, updated);
                _readWorkspaceFiles.Add(Path.GetFullPath(fullPath));

                if (string.Equals(fullPath, SelectedCodePath, StringComparison.OrdinalIgnoreCase))
                    CodeContent = updated;

                return $"[OK] edited {edits.Count} block(s) in {relativePath}";
            });
        }

        private static bool TryGetEdits(JsonElement command, out List<(string OldText, string NewText)> edits, out string error)
        {
            edits = new List<(string OldText, string NewText)>();
            error = "";

            if (command.TryGetProperty("edits", out var editsElement))
            {
                if (editsElement.ValueKind == JsonValueKind.String)
                {
                    try
                    {
                        using var parsed = JsonDocument.Parse(editsElement.GetString() ?? "");
                        editsElement = parsed.RootElement.Clone();
                    }
                    catch
                    {
                        error = "[ERR] edit requires edits as an array of {oldText,newText}.";
                        return false;
                    }
                }

                if (editsElement.ValueKind != JsonValueKind.Array)
                {
                    error = "[ERR] edit requires edits as an array of {oldText,newText}.";
                    return false;
                }

                foreach (var item in editsElement.EnumerateArray())
                {
                    var oldText = GetCommandString(item, "oldText");
                    var newText = GetCommandString(item, "newText");
                    if (string.IsNullOrEmpty(oldText))
                    {
                        error = "[ERR] each edit requires oldText.";
                        return false;
                    }
                    edits.Add((oldText, newText));
                }
            }
            else
            {
                var oldText = GetCommandString(command, "oldText");
                if (string.IsNullOrEmpty(oldText))
                {
                    error = "[ERR] edit requires edits[] or oldText/newText.";
                    return false;
                }
                edits.Add((oldText, GetCommandString(command, "newText")));
            }

            if (edits.Count == 0)
            {
                error = "[ERR] edit requires at least one replacement.";
                return false;
            }

            return true;
        }

        private static int CountOccurrences(string content, string oldText)
        {
            if (string.IsNullOrEmpty(oldText))
                return 0;

            var count = 0;
            var index = 0;
            while ((index = content.IndexOf(oldText, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += oldText.Length;
            }
            return count;
        }

        private string WithFileMutationLock(string fullPath, Func<string> action)
        {
            var key = Path.GetFullPath(fullPath);
            SemaphoreSlim fileLock;
            lock (_fileMutationLocks)
            {
                if (!_fileMutationLocks.TryGetValue(key, out fileLock!))
                {
                    fileLock = new SemaphoreSlim(1, 1);
                    _fileMutationLocks[key] = fileLock;
                }
            }

            fileLock.Wait();
            try
            {
                return action();
            }
            finally
            {
                fileLock.Release();
            }
        }

        private static string ApplySingleReplacement(string content, string oldText, string newText, string path)
        {
            var updated = ApplyEditsToOriginalContent(content, new List<(string OldText, string NewText)>
            {
                (oldText, newText)
            }, path);

            return updated;
        }

        private static string ApplyEditsToOriginalContent(
            string original,
            List<(string OldText, string NewText)> edits,
            string path)
        {
            var bom = original.StartsWith('\uFEFF') ? "\uFEFF" : "";
            var content = bom.Length > 0 ? original[1..] : original;
            var lineEnding = DetectLineEnding(content);
            var normalizedContent = NormalizeToLf(content);
            var normalizedEdits = edits
                .Select(edit => (OldText: NormalizeToLf(edit.OldText), NewText: NormalizeToLf(edit.NewText)))
                .ToList();

            var matches = new List<(int Index, int Length, string NewText, int EditIndex)>();
            for (var i = 0; i < normalizedEdits.Count; i++)
            {
                var edit = normalizedEdits[i];
                if (string.IsNullOrEmpty(edit.OldText))
                    throw new InvalidOperationException($"edits[{i}].oldText must not be empty in {path}.");

                var (index, length) = LocateEdit(normalizedContent, edit.OldText, path);
                matches.Add((index, length, edit.NewText, i));
            }

            matches.Sort((a, b) => a.Index.CompareTo(b.Index));
            for (var i = 1; i < matches.Count; i++)
            {
                var previous = matches[i - 1];
                var current = matches[i];
                if (previous.Index + previous.Length > current.Index)
                    throw new InvalidOperationException($"edits[{previous.EditIndex}] and edits[{current.EditIndex}] overlap in {path}. Merge them into one edit.");
            }

            var updated = normalizedContent;
            for (var i = matches.Count - 1; i >= 0; i--)
            {
                var match = matches[i];
                updated = updated[..match.Index] + match.NewText + updated[(match.Index + match.Length)..];
            }

            if (updated == normalizedContent)
                throw new InvalidOperationException($"No changes made to {path}.");

            return bom + RestoreLineEndings(updated, lineEnding);
        }

        // Exact match wins; otherwise fall back to a whitespace-tolerant per-line
        // match so an approximate oldText from a small model still applies.
        private static (int Index, int Length) LocateEdit(string normalizedContent, string oldText, string path)
        {
            var occurrences = CountOccurrences(normalizedContent, oldText);
            if (occurrences == 1)
                return (normalizedContent.IndexOf(oldText, StringComparison.Ordinal), oldText.Length);
            if (occurrences > 1)
                throw new InvalidOperationException($"oldText is not unique in {path} ({occurrences} matches). Provide more context.");

            if (TryMatchByTrimmedLines(normalizedContent, oldText, out var index, out var length, out var matchCount))
                return (index, length);

            if (matchCount > 1)
                throw new InvalidOperationException($"oldText is not unique in {path} ({matchCount} whitespace-insensitive matches). Provide more context.");

            throw new InvalidOperationException($"oldText not found in {path}");
        }

        private static bool TryMatchByTrimmedLines(string content, string oldText, out int index, out int length, out int matchCount)
        {
            index = 0;
            length = 0;
            matchCount = 0;

            var target = oldText.Split('\n').Select(line => line.Trim()).ToList();
            while (target.Count > 0 && target[0].Length == 0) target.RemoveAt(0);
            while (target.Count > 0 && target[^1].Length == 0) target.RemoveAt(target.Count - 1);
            if (target.Count == 0) return false;

            var lines = new List<(int Start, int End)>();
            var lineStart = 0;
            for (var i = 0; i <= content.Length; i++)
                if (i == content.Length || content[i] == '\n')
                {
                    lines.Add((lineStart, i));
                    lineStart = i + 1;
                }

            var firstStart = 0;
            var lastEnd = 0;
            for (var start = 0; start + target.Count <= lines.Count; start++)
            {
                var allMatch = true;
                for (var k = 0; k < target.Count; k++)
                {
                    var lineText = content[lines[start + k].Start..lines[start + k].End];
                    if (!lineText.Trim().Equals(target[k], StringComparison.Ordinal))
                    {
                        allMatch = false;
                        break;
                    }
                }

                if (!allMatch) continue;

                matchCount++;
                if (matchCount == 1)
                {
                    firstStart = lines[start].Start;
                    lastEnd = lines[start + target.Count - 1].End;
                }
            }

            if (matchCount != 1) return false;

            index = firstStart;
            length = lastEnd - firstStart;
            return true;
        }

        private static string DetectLineEnding(string content)
        {
            var crlfIndex = content.IndexOf("\r\n", StringComparison.Ordinal);
            var lfIndex = content.IndexOf('\n');
            if (lfIndex < 0 || crlfIndex < 0)
                return "\n";

            return crlfIndex <= lfIndex ? "\r\n" : "\n";
        }

        private static string NormalizeToLf(string text) =>
            text.Replace("\r\n", "\n").Replace('\r', '\n');

        private static string RestoreLineEndings(string text, string lineEnding) =>
            lineEnding == "\r\n" ? text.Replace("\n", "\r\n") : text;

        private static void WriteUtf8PreservingBom(string path, string content)
        {
            var hasBom = File.Exists(path)
                ? File.ReadAllBytes(path).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF })
                : content.StartsWith('\uFEFF');
            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: hasBom);
            File.WriteAllText(path, content.TrimStart('\uFEFF'), encoding);
        }

        private bool CanModifyWorkspaceFile(string relativePath, string fullPath, out string error)
        {
            error = "";

            if (!File.Exists(fullPath))
                return true;

            if (_readWorkspaceFiles.Contains(Path.GetFullPath(fullPath)))
                return true;

            error = $"[ERR] Read required before modifying existing file: {relativePath}. Run a read action for this exact path first, inspect the content, then write or replace.";
            return false;
        }

        private static string NormalizeCommandPath(string path) =>
            string.IsNullOrWhiteSpace(path) ? "." : path;

        private static IEnumerable<string> EnumerateWorkspaceFiles(string root)
        {
            var stack = new Stack<string>();
            stack.Push(root);

            while (stack.Count > 0)
            {
                var directory = stack.Pop();
                IEnumerable<string> children;
                try
                {
                    children = Directory.EnumerateFileSystemEntries(directory);
                }
                catch
                {
                    continue;
                }

                foreach (var child in children)
                {
                    var name = Path.GetFileName(child);
                    if (ShouldSkipSearchEntry(name))
                        continue;

                    if (Directory.Exists(child))
                    {
                        stack.Push(child);
                    }
                    else if (File.Exists(child))
                    {
                        yield return child;
                    }
                }
            }
        }

        private static bool ShouldSkipSearchEntry(string name) =>
            name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("node_modules", StringComparison.OrdinalIgnoreCase);

        // Keep build/IDE/hidden folders (bin, obj, .vs, .claude, .git, ?? out of the
        // workspace tree so it only shows source the user cares about.
        private static bool ShouldHideWorkspaceDirectory(DirectoryInfo directory) =>
            ShouldSkipSearchEntry(directory.Name) ||
            directory.Name.StartsWith(".", StringComparison.Ordinal) ||
            (directory.Attributes & FileAttributes.Hidden) != 0;

        private static Regex GlobToRegex(string glob)
        {
            var pattern = glob.Replace('\\', '/');
            var regex = new StringBuilder("^");
            for (var i = 0; i < pattern.Length; i++)
            {
                var ch = pattern[i];
                if (ch == '*')
                {
                    if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                    {
                        regex.Append(".*");
                        i++;
                    }
                    else
                    {
                        regex.Append("[^/]*");
                    }
                }
                else if (ch == '?')
                {
                    regex.Append("[^/]");
                }
                else
                {
                    regex.Append(Regex.Escape(ch.ToString()));
                }
            }
            regex.Append("$");
            return new Regex(regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }

        private static bool IsProbablyBinary(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                var buffer = new byte[Math.Min(1024, (int)stream.Length)];
                var read = stream.Read(buffer, 0, buffer.Length);
                return buffer.Take(read).Any(b => b == 0);
            }
            catch
            {
                return true;
            }
        }

        private static string TruncateLine(string line, out bool wasTruncated)
        {
            const int maxLength = 500;
            wasTruncated = line.Length > maxLength;
            return wasTruncated ? line[..maxLength] + "..." : line;
        }

        private static bool IsInsideWorkspace(string root, string fullPath)
        {
            var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var normalizedPath = Path.GetFullPath(fullPath);

            return normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                   normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private void ResetThinkFilter()
        {
            _isInsideThinkBlock = false;
            _thinkTagBuffer.Clear();
            lock (_pendingAssistantTextLock)
            {
                _pendingAssistantText.Clear();
                _assistantUiUpdateQueued = false;
            }
        }

        private string FilterThinkContent(string chunk) => DrainThinkFilter(chunk, final: false);

        private string FlushThinkFilter() => DrainThinkFilter("", final: true);

        // Final safety net: a reasoning model occasionally leaks a stray <think>/</think> tag
        // that the streaming filter can't pair up. Strip well-formed blocks and any lone tags.
        private static string StripThinkTags(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            var cleaned = Regex.Replace(text, "<think>.*?</think>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, "<think>.*$", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, "</?think>", "", RegexOptions.IgnoreCase);
            return cleaned.Trim();
        }

        private string DrainThinkFilter(string chunk, bool final)
        {
            var visible = new StringBuilder();

            foreach (var ch in chunk)
                DrainThinkFilterChar(ch, visible);

            if (final && !_isInsideThinkBlock && _thinkTagBuffer.Length > 0)
            {
                visible.Append(_thinkTagBuffer);
                _thinkTagBuffer.Clear();
            }

            return visible.ToString();
        }

        private void DrainThinkFilterChar(char ch, StringBuilder visible)
        {
            var tag = _isInsideThinkBlock ? "</think>" : "<think>";

            if (_thinkTagBuffer.Length > 0 || ch == '<')
            {
                _thinkTagBuffer.Append(ch);
                var candidate = _thinkTagBuffer.ToString();

                if (tag.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
                {
                    if (candidate.Length == tag.Length)
                    {
                        _thinkTagBuffer.Clear();
                        _isInsideThinkBlock = !_isInsideThinkBlock;
                    }
                    return;
                }

                if (!_isInsideThinkBlock)
                    visible.Append(candidate);

                _thinkTagBuffer.Clear();
                return;
            }

            if (!_isInsideThinkBlock)
                visible.Append(ch);
        }

        private void QueueAssistantText(ChatMessage assistantMsg, string text)
        {
            lock (_pendingAssistantTextLock)
            {
                _pendingAssistantText.Append(text);
                if (_assistantUiUpdateQueued) return;
                _assistantUiUpdateQueued = true;
            }

            _ = Task.Run(async () =>
            {
                await Task.Delay(25);
                FlushAssistantText(assistantMsg);
            });
        }

        private void FlushAssistantText(ChatMessage assistantMsg)
        {
            string text;
            lock (_pendingAssistantTextLock)
            {
                if (_pendingAssistantText.Length == 0)
                {
                    _assistantUiUpdateQueued = false;
                    return;
                }

                text = _pendingAssistantText.ToString();
                _pendingAssistantText.Clear();
                _assistantUiUpdateQueued = false;
            }

            UpdateBeginUI(() =>
            {
                if (assistantMsg.Content == AssistantWaitingText)
                    assistantMsg.Content = "";
                assistantMsg.Content += text;
                RefreshTranscript();
            });
        }

        // Throttled streaming progress so a long generation never looks frozen: shows elapsed
        // seconds and how much has been produced (thinking chars before the first visible token,
        // visible chars afterwards). Updated at most every 400ms to avoid flooding the dispatcher.
        private void ReportStreamingProgress(
            Stopwatch stopwatch,
            int visibleChars,
            int thinkingChars,
            ref TimeSpan lastReport)
        {
            var elapsed = stopwatch.Elapsed;
            if (elapsed - lastReport < TimeSpan.FromMilliseconds(400))
                return;
            lastReport = elapsed;

            var seconds = (int)elapsed.TotalSeconds;
            var status = visibleChars == 0 && thinkingChars > 0
                ? $"思考中… {seconds}s · {thinkingChars} 字"
                : $"生成中… {seconds}s · {visibleChars} 字";
            UpdateBeginUI(() => StatusText = status);
        }

        private void RefreshTranscript()
        {
            var sb = new StringBuilder();
            foreach (var message in Messages)
            {
                var role = message.IsUser ? "USER" : "ASSISTANT";
                sb.AppendLine($"{role}:");
                sb.AppendLine(message.Content);
                sb.AppendLine();
            }

            TranscriptText = sb.ToString().TrimEnd();
        }

        // ── Integrated terminal panel (PowerShell SDK Runspace) ────────────

        private ConPtyTerminal? _terminal;

        // Command history for up/down navigation
        private readonly List<string> _terminalHistory = new();
        private int _terminalHistoryIndex = -1;

        public string NavigateTerminalHistory(int direction)
        {
            if (_terminalHistory.Count == 0) return TerminalInput;
            _terminalHistoryIndex = Math.Clamp(
                _terminalHistoryIndex + direction, 0, _terminalHistory.Count - 1);
            return _terminalHistory[_terminalHistory.Count - 1 - _terminalHistoryIndex];
        }

        public void ResetTerminalHistoryIndex() => _terminalHistoryIndex = -1;

        private void EnsureTerminal()
        {
            if (_terminal?.IsRunning == true) return;
            _terminal?.Dispose();

            var cwd = string.IsNullOrEmpty(TerminalCwd)
                ? (string.IsNullOrEmpty(WorkspaceRoot) ? Environment.CurrentDirectory : WorkspaceRoot)
                : TerminalCwd;

            _terminal = new ConPtyTerminal();
            _terminal.OnOutput     = text => UpdateUI(() => TerminalOutput += text);
            _terminal.OnCwdChanged = cwd  => UpdateUI(() => TerminalCwd    = cwd);
            _terminal.Start("powershell.exe -NoLogo", cwd);
        }

        private void KillTerminalProcess()
        {
            _terminal?.Dispose();
            _terminal = null;
        }

        private Task RunTerminalInputAsync()
        {
            var cmd = TerminalInput.Trim();
            if (string.IsNullOrWhiteSpace(cmd)) return Task.CompletedTask;
            TerminalInput = "";
            ResetTerminalHistoryIndex();

            if (cmd.Equals("cls", StringComparison.OrdinalIgnoreCase) ||
                cmd.Equals("clear", StringComparison.OrdinalIgnoreCase))
            {
                TerminalOutput = "";
                return Task.CompletedTask;
            }

            // Push to history (no duplicates at top)
            if (_terminalHistory.Count == 0 || _terminalHistory[^1] != cmd)
                _terminalHistory.Add(cmd);

            EnsureTerminal();
            AppendTerminalLine($"PS> {cmd}");
            _terminal!.SendLine(cmd);
            return Task.CompletedTask;
        }

        private void AppendTerminalLine(string text)
        {
            UpdateUI(() =>
            {
                if (string.IsNullOrEmpty(TerminalOutput))
                    TerminalOutput = text + "\n";
                else if (TerminalOutput.EndsWith('\n'))
                    TerminalOutput = TerminalOutput + text + "\n";
                else
                    TerminalOutput = TerminalOutput + "\n" + text + "\n";
            });
        }

        private static System.Text.Encoding ResolveTerminalEncoding() => System.Text.Encoding.UTF8;

        private static string BuildPowerShellEncodingSetup() =>
            "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; $OutputEncoding = [System.Text.Encoding]::UTF8";
    }
}
