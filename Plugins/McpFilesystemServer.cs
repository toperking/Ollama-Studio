using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.SemanticKernel;

namespace OllamaModelCreator.Plugins
{
    // In-process MCP-style filesystem server. It exposes stable tool contracts to
    // Semantic Kernel while keeping all paths confined to the selected workspace.
    public sealed class McpFilesystemServer
    {
        private readonly Func<string> _root;
        private readonly Action? _workspaceChanged;
        private readonly HashSet<string> _readFiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

        public McpFilesystemServer(Func<string> root, Action? workspaceChanged = null)
        {
            _root = root;
            _workspaceChanged = workspaceChanged;
        }

        [KernelFunction, Description("List files and folders under the current workspace.")]
        public string ListDirectory(
            [Description("Relative directory path. Use '.' for the workspace root.")] string directory = ".",
            [Description("Maximum number of entries to return.")] int limit = 500)
        {
            var fullPath = Resolve(directory, allowEmpty: true);
            if (!Directory.Exists(fullPath))
                return $"[ERR] Directory not found: {NormalizePath(directory)}";

            var effectiveLimit = Math.Clamp(limit, 1, 5000);
            var items = Directory.EnumerateDirectories(fullPath)
                .Select(path => Path.GetFileName(path) + Path.DirectorySeparatorChar)
                .Concat(Directory.EnumerateFiles(fullPath).Select(Path.GetFileName).Where(name => !string.IsNullOrEmpty(name))!)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Take(effectiveLimit + 1)
                .ToList();

            var truncated = items.Count > effectiveLimit;
            if (truncated)
                items = items.Take(effectiveLimit).ToList();

            var output = items.Count == 0
                ? $"[OK] list {NormalizePath(directory)}\n(empty directory)"
                : $"[OK] list {NormalizePath(directory)}\n{string.Join("\n", items)}";

            return truncated
                ? output + $"\n\n[{effectiveLimit} entries limit reached. Increase limit or refine the path.]"
                : output;
        }

        [KernelFunction, Description("Read a UTF-8 text file under the workspace.")]
        public string ReadFile(
            [Description("Relative file path.")] string path,
            [Description("1-based start line.")] int offset = 1,
            [Description("Maximum lines to return. Use 0 for the rest of the file.")] int limit = 0)
        {
            var fullPath = Resolve(path);
            if (!File.Exists(fullPath))
                return $"[ERR] File not found: {path}";

            var info = new FileInfo(fullPath);
            if (info.Length > 1024 * 1024)
                return $"[ERR] File too large to read: {path}";

            var content = File.ReadAllText(fullPath, Encoding.UTF8);
            _readFiles.Add(Path.GetFullPath(fullPath));

            var lines = NormalizeToLf(content).Split('\n');
            var startLine = Math.Max(1, offset);
            if (startLine > lines.Length)
                return $"[ERR] Offset {startLine} is beyond end of file ({lines.Length} lines total): {path}";

            var selectedLines = lines.Skip(startLine - 1);
            if (limit > 0)
                selectedLines = selectedLines.Take(limit);

            var selectedContent = string.Join(Environment.NewLine, selectedLines);
            var selectedLineCount = selectedContent.Length == 0 ? 0 : NormalizeToLf(selectedContent).Split('\n').Length;
            var endLine = Math.Min(lines.Length, startLine + Math.Max(0, selectedLineCount - 1));
            var range = offset > 1 || limit > 0 ? $" lines {startLine}-{endLine} of {lines.Length}" : "";

            if (limit > 0 && startLine + limit <= lines.Length)
                selectedContent += $"{Environment.NewLine}{Environment.NewLine}[More lines available. Use offset={startLine + limit} to continue.]";

            return $"[OK] read {path}{range}\n```text\n{selectedContent}\n```";
        }

        [KernelFunction, Description("Create a new UTF-8 file. Refuses to overwrite an existing file.")]
        public string CreateFile(
            [Description("Relative file path.")] string path,
            [Description("Complete file content.")] string content)
        {
            var fullPath = Resolve(path);
            if (File.Exists(fullPath))
                return $"[ERR] File already exists: {path}";
            if (string.IsNullOrWhiteSpace(content))
                return $"[ERR] create requires complete content: {path}";

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content, Encoding.UTF8);
            _readFiles.Add(Path.GetFullPath(fullPath));
            _workspaceChanged?.Invoke();
            return $"[OK] created {path}";
        }

        [KernelFunction, Description("Overwrite a UTF-8 text file. Existing files must be read first in this tool session.")]
        public string WriteFile(
            [Description("Relative file path.")] string path,
            [Description("Complete file content.")] string content)
        {
            var fullPath = Resolve(path);
            if (!CanModify(path, fullPath, out var error))
                return error;

            return WithLock(fullPath, () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                WriteUtf8PreservingBom(fullPath, content ?? "");
                _readFiles.Add(Path.GetFullPath(fullPath));
                _workspaceChanged?.Invoke();
                return $"[OK] wrote {path}";
            });
        }

        [KernelFunction, Description("Replace one unique text block in a file. Existing files must be read first.")]
        public string ReplaceText(
            [Description("Relative file path.")] string path,
            [Description("Exact text to replace. Must match once.")] string oldText,
            [Description("Replacement text.")] string newText)
        {
            if (string.IsNullOrEmpty(oldText))
                return "[ERR] replace requires oldText.";

            var fullPath = Resolve(path);
            if (!File.Exists(fullPath))
                return $"[ERR] File not found: {path}";
            if (!CanModify(path, fullPath, out var error))
                return error;

            return WithLock(fullPath, () =>
            {
                var original = File.ReadAllText(fullPath, Encoding.UTF8);
                var updated = ApplySingleReplacement(original, oldText, newText ?? "", path);
                WriteUtf8PreservingBom(fullPath, updated);
                _readFiles.Add(Path.GetFullPath(fullPath));
                return $"[OK] replaced text in {path}";
            });
        }

        [KernelFunction, Description("Rename a file or folder under the workspace.")]
        public string RenamePath(
            [Description("Relative source path.")] string path,
            [Description("New file or folder name only, not a path.")] string newName)
        {
            if (string.IsNullOrWhiteSpace(newName) ||
                newName.Contains(Path.DirectorySeparatorChar) ||
                newName.Contains(Path.AltDirectorySeparatorChar))
            {
                return "[ERR] rename requires a simple new name.";
            }

            var source = Resolve(path);
            if (IsWorkspaceRoot(source))
                return "[ERR] Cannot rename the workspace root.";
            if (!File.Exists(source) && !Directory.Exists(source))
                return $"[ERR] Path not found: {path}";

            var parent = Path.GetDirectoryName(source);
            if (string.IsNullOrWhiteSpace(parent))
                return "[ERR] Cannot resolve parent directory.";

            var destination = Path.Combine(parent, newName);
            if (File.Exists(destination) || Directory.Exists(destination))
                return $"[ERR] Destination already exists: {newName}";

            if (Directory.Exists(source))
                Directory.Move(source, destination);
            else
                File.Move(source, destination);

            _workspaceChanged?.Invoke();
            return $"[OK] renamed {path} to {newName}";
        }

        [KernelFunction, Description("Copy a file or folder under the workspace.")]
        public string CopyPath(
            [Description("Relative source path.")] string sourcePath,
            [Description("Relative destination path.")] string destinationPath)
        {
            var source = Resolve(sourcePath);
            var destination = Resolve(destinationPath);
            if (IsWorkspaceRoot(source))
                return "[ERR] Cannot copy the workspace root.";
            if (!File.Exists(source) && !Directory.Exists(source))
                return $"[ERR] Path not found: {sourcePath}";
            if (File.Exists(destination) || Directory.Exists(destination))
                return $"[ERR] Destination already exists: {destinationPath}";

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (Directory.Exists(source))
            {
                var sourceFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
                var destinationFull = Path.GetFullPath(destination);
                if (destinationFull.StartsWith(sourceFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return "[ERR] Cannot copy a folder inside itself.";

                CopyDirectory(source, destination);
            }
            else
            {
                File.Copy(source, destination);
            }

            _workspaceChanged?.Invoke();
            return $"[OK] copied {sourcePath} to {destinationPath}";
        }

        [KernelFunction, Description("Delete a file or folder under the workspace. Use only when the user explicitly asks to delete.")]
        public string DeletePath([Description("Relative path to delete.")] string path)
        {
            var fullPath = Resolve(path);
            if (IsWorkspaceRoot(fullPath))
                return "[ERR] Cannot delete the workspace root.";
            if (Directory.Exists(fullPath))
                Directory.Delete(fullPath, recursive: true);
            else if (File.Exists(fullPath))
                File.Delete(fullPath);
            else
                return $"[ERR] Path not found: {path}";

            _workspaceChanged?.Invoke();
            return $"[OK] deleted {path}";
        }

        [KernelFunction, Description("Find files by glob under the workspace.")]
        public string FindFiles(
            [Description("Glob pattern, e.g. '*.cs' or '**/*.go'.")] string pattern,
            [Description("Relative directory to search.")] string directory = ".",
            [Description("Maximum results.")] int limit = 1000)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                return "[ERR] find requires pattern.";

            var root = Resolve(directory, allowEmpty: true);
            if (!Directory.Exists(root))
                return $"[ERR] Directory not found: {NormalizePath(directory)}";

            var effectiveLimit = Math.Clamp(limit, 1, 10000);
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
            return truncated
                ? output + $"\n\n[{effectiveLimit} results limit reached. Increase limit or refine pattern.]"
                : output;
        }

        [KernelFunction, Description("Search text in files under the workspace.")]
        public string SearchText(
            [Description("Text or regex pattern to search for.")] string pattern,
            [Description("Relative file or directory path.")] string path = ".",
            [Description("Optional glob filter.")] string glob = "",
            [Description("Treat pattern as literal text instead of regex.")] bool literal = false,
            [Description("Case-insensitive search.")] bool ignoreCase = false,
            [Description("Maximum matches.")] int limit = 100)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                return "[ERR] search requires pattern.";

            var fullPath = Resolve(path, allowEmpty: true);
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
                return $"[ERR] Path not found: {NormalizePath(path)}";

            var effectiveLimit = Math.Clamp(limit, 1, 5000);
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
                    return $"[ERR] Invalid search regex: {ex.Message}";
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
                        var relative = Path.GetRelativePath(Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath)!, file).Replace('\\', '/');
                        return globRegex.IsMatch(relative) || globRegex.IsMatch(Path.GetFileName(file));
                    })
                    .ToArray();
            }

            var outputLines = new List<string>();
            var matchCount = 0;
            foreach (var file in files.OrderBy(file => file, StringComparer.OrdinalIgnoreCase))
            {
                if (matchCount >= effectiveLimit || IsProbablyBinary(file))
                    continue;

                string[] lines;
                try
                {
                    lines = NormalizeToLf(File.ReadAllText(file, Encoding.UTF8)).Split('\n');
                }
                catch
                {
                    continue;
                }

                for (var i = 0; i < lines.Length && matchCount < effectiveLimit; i++)
                {
                    var line = lines[i];
                    var matched = literal ? line.Contains(pattern, comparison) : regex!.IsMatch(line);
                    if (!matched)
                        continue;

                    matchCount++;
                    var relative = Path.GetRelativePath(Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath)!, file).Replace('\\', '/');
                    outputLines.Add($"{relative}:{i + 1}: {TruncateLine(line)}");
                }
            }

            if (outputLines.Count == 0)
                return "[OK] search\nNo matches found";

            var output = "[OK] search\n" + string.Join("\n", outputLines);
            return matchCount >= effectiveLimit
                ? output + $"\n\n[{effectiveLimit} matches limit reached. Increase limit or refine pattern.]"
                : output;
        }

        private string Resolve(string relativePath, bool allowEmpty = false)
        {
            var root = _root();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                throw new InvalidOperationException("Open a workspace folder first.");

            var path = string.IsNullOrWhiteSpace(relativePath)
                ? (allowEmpty ? "." : relativePath)
                : relativePath.Trim();
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidOperationException("Path is required.");

            path = path.Trim('"', '\'').Replace('/', Path.DirectorySeparatorChar);
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var full = Path.GetFullPath(Path.Combine(rootFull, path));
            if (!full.Equals(rootFull, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Path escapes the workspace.");
            }

            return full;
        }

        private bool IsWorkspaceRoot(string fullPath)
        {
            var root = _root();
            if (string.IsNullOrWhiteSpace(root))
                return false;

            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
            return normalized.Equals(rootFull, StringComparison.OrdinalIgnoreCase);
        }

        private bool CanModify(string path, string fullPath, out string error)
        {
            error = "";
            if (!File.Exists(fullPath))
                return true;
            if (_readFiles.Contains(Path.GetFullPath(fullPath)))
                return true;

            error = $"[ERR] Read required before modifying existing file: {path}.";
            return false;
        }

        private string WithLock(string fullPath, Func<string> action)
        {
            var key = Path.GetFullPath(fullPath);
            SemaphoreSlim fileLock;
            lock (_locks)
            {
                if (!_locks.TryGetValue(key, out fileLock!))
                {
                    fileLock = new SemaphoreSlim(1, 1);
                    _locks[key] = fileLock;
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

        private static string ApplySingleReplacement(string original, string oldText, string newText, string path)
        {
            var bom = original.StartsWith('\uFEFF') ? "\uFEFF" : "";
            var content = bom.Length > 0 ? original[1..] : original;
            var lineEnding = DetectLineEnding(content);
            var normalizedContent = NormalizeToLf(content);
            var normalizedOld = NormalizeToLf(oldText);
            var normalizedNew = NormalizeToLf(newText);
            var occurrences = CountOccurrences(normalizedContent, normalizedOld);
            if (occurrences == 0)
                throw new InvalidOperationException($"oldText not found in {path}.");
            if (occurrences > 1)
                throw new InvalidOperationException($"oldText is not unique in {path} ({occurrences} matches).");

            var updated = normalizedContent.Replace(normalizedOld, normalizedNew);
            return bom + RestoreLineEndings(updated, lineEnding);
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
                    if (ShouldSkip(name))
                        continue;

                    if (Directory.Exists(child))
                        stack.Push(child);
                    else if (File.Exists(child))
                        yield return child;
                }
            }
        }

        private static bool ShouldSkip(string name) =>
            name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("node_modules", StringComparison.OrdinalIgnoreCase);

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
                return buffer.Take(read).Any(value => value == 0);
            }
            catch
            {
                return true;
            }
        }

        private static string NormalizePath(string path) =>
            string.IsNullOrWhiteSpace(path) ? "." : path;

        private static string NormalizeToLf(string text) =>
            text.Replace("\r\n", "\n").Replace('\r', '\n');

        private static string DetectLineEnding(string content)
        {
            var crlfIndex = content.IndexOf("\r\n", StringComparison.Ordinal);
            var lfIndex = content.IndexOf('\n');
            if (lfIndex < 0 || crlfIndex < 0)
                return "\n";

            return crlfIndex <= lfIndex ? "\r\n" : "\n";
        }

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

        private static string TruncateLine(string line)
        {
            const int maxLength = 500;
            return line.Length > maxLength ? line[..maxLength] + "..." : line;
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
    }
}
