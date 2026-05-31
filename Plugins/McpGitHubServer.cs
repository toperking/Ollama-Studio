using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.SemanticKernel;

namespace OllamaModelCreator.Plugins
{
    // In-process MCP-style GitHub server. The first pass is deliberately read-only:
    // it exposes local repository/GitHub context without committing, pushing, or
    // opening PRs. Mutating GitHub workflows can be added behind explicit UI consent.
    public sealed class McpGitHubServer
    {
        private readonly Func<string> _root;

        public McpGitHubServer(Func<string> root) => _root = root;

        [KernelFunction, Description("Return local git repository status for the workspace.")]
        public Task<string> GetRepositoryStatus() =>
            RunGitAsync("status --short --branch");

        [KernelFunction, Description("Return configured git remotes for the workspace.")]
        public Task<string> ListRemotes() =>
            RunGitAsync("remote -v");

        [KernelFunction, Description("Return the current git branch name.")]
        public Task<string> GetCurrentBranch() =>
            RunGitAsync("branch --show-current");

        [KernelFunction, Description("Return recent local commits.")]
        public Task<string> ListRecentCommits(
            [Description("Maximum number of commits to return.")] int limit = 5) =>
            RunGitAsync($"log --oneline -n {Math.Clamp(limit, 1, 20)}");

        [KernelFunction, Description("Show local diff summary for the workspace.")]
        public Task<string> GetDiffSummary() =>
            RunGitAsync("diff --stat");

        [KernelFunction, Description("Return GitHub repository metadata using the gh CLI.")]
        public Task<string> GetGitHubRepository() =>
            RunGhAsync("repo view --json nameWithOwner,description,url,defaultBranchRef");

        [KernelFunction, Description("List open GitHub issues using the gh CLI.")]
        public Task<string> ListOpenIssues(
            [Description("Maximum number of issues to return.")] int limit = 10) =>
            RunGhAsync($"issue list --limit {Math.Clamp(limit, 1, 50)}");

        [KernelFunction, Description("List open GitHub pull requests using the gh CLI.")]
        public Task<string> ListOpenPullRequests(
            [Description("Maximum number of pull requests to return.")] int limit = 10) =>
            RunGhAsync($"pr list --limit {Math.Clamp(limit, 1, 50)}");

        [KernelFunction, Description("Explain available GitHub write actions. This server is currently read-only.")]
        public string ExplainWriteWorkflow() =>
            "[GITHUB]\nThis GitHub MCP-style server is read-only for now. " +
            "To add write actions safely, implement explicit UI approval before commit, push, issue creation, or PR creation.";

        private async Task<string> RunGitAsync(string arguments)
        {
            var root = ResolveRoot();
            if (string.IsNullOrWhiteSpace(root))
                return "[ERR] Open a workspace folder first.";
            if (!Directory.Exists(Path.Combine(root, ".git")))
                return "[ERR] Workspace is not a git repository.";

            var parts = SplitArguments(arguments);
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var part in parts)
                psi.ArgumentList.Add(part);

            using var process = new Process { StartInfo = psi };
            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!await Task.Run(() => process.WaitForExit(30000)))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return $"[ERR] git command timed out: git {arguments}";
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var output = new StringBuilder();
            output.AppendLine($"[GIT] git {arguments}");
            output.AppendLine($"[EXIT] {process.ExitCode}");
            if (!string.IsNullOrWhiteSpace(stdout))
                output.AppendLine(stdout.Trim());
            if (!string.IsNullOrWhiteSpace(stderr))
                output.AppendLine(stderr.Trim());
            return output.ToString().TrimEnd();
        }

        private async Task<string> RunGhAsync(string arguments)
        {
            var root = ResolveRoot();
            if (string.IsNullOrWhiteSpace(root))
                return "[ERR] Open a workspace folder first.";
            if (!Directory.Exists(Path.Combine(root, ".git")))
                return "[ERR] Workspace is not a git repository.";

            var parts = SplitArguments(arguments);
            var psi = new ProcessStartInfo
            {
                FileName = "gh",
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var part in parts)
                psi.ArgumentList.Add(part);

            try
            {
                using var process = new Process { StartInfo = psi };
                process.Start();
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                if (!await Task.Run(() => process.WaitForExit(30000)))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return $"[ERR] gh command timed out: gh {arguments}";
                }

                var stdout = await stdoutTask;
                var stderr = await stderrTask;
                var output = new StringBuilder();
                output.AppendLine($"[GH] gh {arguments}");
                output.AppendLine($"[EXIT] {process.ExitCode}");
                if (!string.IsNullOrWhiteSpace(stdout))
                    output.AppendLine(stdout.Trim());
                if (!string.IsNullOrWhiteSpace(stderr))
                    output.AppendLine(stderr.Trim());
                return output.ToString().TrimEnd();
            }
            catch (Exception ex)
            {
                return $"[ERR] Unable to run gh. Install GitHub CLI and run 'gh auth login'. Details: {ex.Message}";
            }
        }

        private string ResolveRoot()
        {
            var root = _root();
            return string.IsNullOrWhiteSpace(root) ? "" : Path.GetFullPath(root);
        }

        private static string[] SplitArguments(string arguments)
        {
            var parts = new System.Collections.Generic.List<string>();
            var current = new StringBuilder();
            var inQuotes = false;

            foreach (var ch in arguments ?? "")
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

            return parts.ToArray();
        }
    }
}
