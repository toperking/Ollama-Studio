# OllamaModelCreator

A Windows WPF desktop application that integrates local Ollama AI chat, code workspace management, and a built-in PowerShell terminal panel.

## Features

### AI Chat

- Connects to a local Ollama instance via [Microsoft Semantic Kernel](https://github.com/microsoft/semantic-kernel)
- Multi-turn conversations with model switching
- Automatic `<think>…</think>` block filtering (Qwen / reasoning models)
- Markdown code block parsing and syntax highlighting

### Code Workspace

- Open a local folder as a workspace with a tree-view file browser
- Preview source files directly in the side panel
- AI can read workspace files to assist with development

### Integrated Terminal

- Built-in PowerShell terminal panel (collapsible at the bottom)
- Full UTF-8 output support (encoding switched automatically on startup)
- Up/Down arrow keys to browse command history
- `Ctrl+C` to interrupt a running process
- `Ctrl+L` to clear terminal output
- Auto-detects and displays the current working directory (CWD)

### MCP Tool Plugins

- **Filesystem Server** — lets the AI read and write workspace files
- **GitHub Server** — lets the AI query GitHub repositories
- **Shell Plugin** — lets the AI execute terminal commands

---

## Requirements

- Windows 10 / 11 (x64)
- [.NET 8 Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)
- [Ollama](https://ollama.com/) running locally with at least one model loaded (default endpoint: `http://localhost:11434`)

---

## Build

```powershell
cd CreateOllama
dotnet build OllamaModelCreator.csproj -c Release
```

## Run

```powershell
dotnet run --project OllamaModelCreator.csproj
```

Or launch the compiled executable directly:
`bin\Release\net8.0-windows\OllamaModelCreator.exe`

---

## Getting Started

### 1. Install and Start Ollama

Download and install Ollama from [https://ollama.com](https://ollama.com), then pull a model:

```powershell
ollama pull llama3
```

Make sure the Ollama service is running before launching the app. You can verify it is up by opening `http://localhost:11434` in a browser — it should return `Ollama is running`.

### 2. Launch the App

Run the application. A splash screen will appear briefly while it initialises.

### 3. Select a Model

At the top of the chat panel, open the model dropdown and select the model you pulled (e.g. `llama3`). The list is fetched live from your local Ollama instance.

### 4. Start Chatting

Type a message in the input box at the bottom and press **Enter** to send.
Press **Shift+Enter** to insert a newline without sending.

The AI response streams in real time. Code blocks inside the response are automatically formatted.

---

## Using the Code Workspace

1. Click the **CODE** button in the top bar to switch to Code Workspace mode.
2. Click **Open Folder** (or the folder icon) and select a project directory.
3. The left panel shows the file tree. Click any file to preview its contents.
4. Ask the AI questions about the code — it can read files in the workspace to give context-aware answers, suggest edits, explain logic, and more.

Example prompts:

- *"Explain what `ChatViewModel.cs` does."*
- *"Find all places where `TerminalOutput` is modified."*
- *"Refactor the `AppendTerminalLine` method to be thread-safe."*

---

## Using the Integrated Terminal

Click the **TERMINAL** button (or the terminal icon) to open the built-in PowerShell panel at the bottom of the window.

### Basic Usage

- Type a command in the input box and press **Enter** to run it.
- The terminal starts in the workspace directory automatically.
- All standard PowerShell commands work (`ls`, `cd`, `dotnet`, `git`, etc.).

### Running a .NET App

```powershell
cd D:\MyProject
dotnet run
```

The terminal will stream output in real time. Chinese characters and Unicode box-drawing characters are supported.

### Stopping a Running Process

Press **Ctrl+C** in the terminal input box, or click the **STOP** button in the terminal title bar. This sends an interrupt signal and kills any child processes started by the command.

### Command History

- Press **↑** to go back through previously run commands.
- Press **↓** to go forward through the history.

### Clearing the Screen

Press **Ctrl+L** or click the **CLEAR** button to wipe the terminal output.

### Closing the Terminal

Click **✕** in the terminal title bar to hide the panel. The PowerShell session keeps running in the background and resumes when you reopen the panel.

---

## Terminal Keyboard Shortcuts

| Key           | Action                    |
| ------------- | ------------------------- |
| `Enter`       | Run command               |
| `Shift+Enter` | New line in chat input    |
| `↑` / `↓`     | Navigate command history  |
| `Ctrl+C`      | Interrupt running process |
| `Ctrl+L`      | Clear terminal output     |

---

## Project Structure

```
OllamaModelCreator/          # Main WPF project
  View/                      # XAML views
  ViewModels/                # MVVM ViewModels (ChatViewModel)
  Models/                    # Data models
  Plugins/                   # MCP / Shell tool plugins
  ConPtyTerminal.cs          # Embedded PowerShell terminal engine
OllamaModelCreator.Core/     # Core logic (code parsing, project scaffold)
OllamaModelCreator.Tests/    # Unit tests
```

---

## Troubleshooting

**Model list is empty**
Make sure Ollama is running (`ollama serve`) and at least one model has been pulled (`ollama pull <model>`).

**Garbled characters in the terminal**
The terminal automatically switches PowerShell to UTF-8 on startup. If you still see garbled output, ensure your app writes to stdout with UTF-8 encoding (`Console.OutputEncoding = Encoding.UTF8`).

**Terminal does not start**
Check that `powershell.exe` is available on your `PATH`. Windows 10/11 includes it by default at `C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe`.

**App crashes on startup**
Make sure .NET 8 Desktop Runtime is installed. Download it from [https://dotnet.microsoft.com/download/dotnet/8.0](https://dotnet.microsoft.com/download/dotnet/8.0).
