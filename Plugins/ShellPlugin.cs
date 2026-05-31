using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.SemanticKernel;

namespace OllamaModelCreator.Plugins
{
    // In-process shell/project tools for Semantic Kernel. Commands run in the workspace
    // folder and are restricted to a small allow-list; gated by the ALLOW TERMINAL toggle.
    public sealed class ShellPlugin
    {
        private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
        {
            "dotnet", "go", "git", "rg"
        };

        private readonly Func<string> _root;
        private readonly Func<bool> _terminalAllowed;

        public ShellPlugin(Func<string> root, Func<bool> terminalAllowed)
        {
            _root = root;
            _terminalAllowed = terminalAllowed;
        }

        [KernelFunction, Description("Run a shell command in the workspace. Only dotnet, go, git, rg are allowed.")]
        public Task<string> RunCommand([Description("Command line, e.g. 'dotnet build'")] string command)
        {
            if (!_terminalAllowed())
                return Task.FromResult("[ERR] 終端機未啟用，請勾選 ALLOW TERMINAL。");
            return RunAsync(command);
        }

        [KernelFunction, Description("Create a runnable .NET project (dotnet new) in the workspace.")]
        public Task<string> CreateProject(
            [Description("Template: console, wpf, or classlib")] string template,
            [Description("Project name (identifier)")] string name)
        {
            if (!_terminalAllowed())
                return Task.FromResult("[ERR] 終端機未啟用，請勾選 ALLOW TERMINAL。");
            if (!Regex.IsMatch(name ?? "", "^[A-Za-z_][A-Za-z0-9_]*$"))
                return Task.FromResult("[ERR] 專案名稱無效（需為英數識別字）。");

            var resolved = (template ?? "").ToLowerInvariant() switch
            {
                "wpf" => "wpf",
                "classlib" => "classlib",
                _ => "console"
            };
            return RunAsync($"dotnet new {resolved} -n {name}");
        }

        private async Task<string> RunAsync(string command)
        {
            var root = _root();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return "[ERR] 尚未選擇工作資料夾，請先 OPEN FOLDER。";

            var parts = SplitCommandLine(command);
            if (parts.Count == 0)
                return "[ERR] empty command.";
            if (!Allowed.Contains(parts[0]))
                return $"[ERR] '{parts[0]}' 不在允許清單（dotnet/go/git/rg）。";

            var psi = new ProcessStartInfo
            {
                FileName = parts[0],
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in parts.Skip(1))
                psi.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = psi };
            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!await Task.Run(() => process.WaitForExit(60000)))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return $"[ERR] command timed out: {command}";
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var output = new StringBuilder();
            output.AppendLine($"[CMD] {command}");
            output.AppendLine($"[EXIT] {process.ExitCode}");
            if (!string.IsNullOrWhiteSpace(stdout))
                output.AppendLine(stdout.Trim());
            if (!string.IsNullOrWhiteSpace(stderr))
                output.AppendLine(stderr.Trim());
            return output.ToString().TrimEnd();
        }

        private static List<string> SplitCommandLine(string commandText)
        {
            var parts = new List<string>();
            var current = new StringBuilder();
            var inQuotes = false;

            foreach (var ch in commandText ?? "")
            {
                if (ch == '"') { inQuotes = !inQuotes; continue; }
                if (char.IsWhiteSpace(ch) && !inQuotes)
                {
                    if (current.Length > 0) { parts.Add(current.ToString()); current.Clear(); }
                    continue;
                }
                current.Append(ch);
            }
            if (current.Length > 0) parts.Add(current.ToString());
            return parts;
        }
    }
}
