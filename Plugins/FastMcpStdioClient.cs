using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OllamaModelCreator.Plugins
{
    public sealed class FastMcpStdioClient : IDisposable
    {
        private readonly string _workspaceRoot;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private Process? _process;
        private int _nextId;
        private bool _initialized;

        public FastMcpStdioClient(string workspaceRoot)
        {
            _workspaceRoot = workspaceRoot;
        }

        public async Task<string> CallToolAsync(string toolName, Dictionary<string, object?> arguments)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await EnsureStartedAsync().ConfigureAwait(false);
                using var doc = await SendRequestAsync("tools/call", new
                {
                    name = toolName,
                    arguments
                }).ConfigureAwait(false);

                if (doc.RootElement.TryGetProperty("error", out var error))
                    return "[ERR] MCP " + error.ToString();

                var result = doc.RootElement.GetProperty("result");
                if (result.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True)
                    return "[ERR] MCP tool returned error: " + ExtractMcpContent(result);

                return ExtractMcpContent(result);
            }
            catch (Exception ex)
            {
                return "[ERR] MCP " + ex.Message;
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task EnsureStartedAsync()
        {
            if (_initialized && _process is { HasExited: false })
                return;

            DisposeProcess();

            var script = ResolveServerScript();
            var python = ResolvePythonExecutable();
            var psi = new ProcessStartInfo
            {
                FileName = python,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(script) ?? Environment.CurrentDirectory
            };
            psi.ArgumentList.Add(script);
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["OLLAMA_MODEL_CREATOR_WORKSPACE"] = _workspaceRoot;

            _process = Process.Start(psi)
                ?? throw new InvalidOperationException("Unable to start FastMCP server.");

            using var init = await SendRequestAsync("initialize", new
            {
                protocolVersion = "2025-11-25",
                capabilities = new { },
                clientInfo = new { name = "OllamaModelCreator", version = "1.0" }
            }).ConfigureAwait(false);

            if (init.RootElement.TryGetProperty("error", out var error))
                throw new InvalidOperationException("MCP initialize failed: " + error.ToString());

            await SendNotificationAsync("notifications/initialized", new { }).ConfigureAwait(false);
            _initialized = true;
        }

        private static string ResolveServerScript()
        {
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "Tools", "FastMcp", "server.py"),
                Path.Combine(Environment.CurrentDirectory, "Tools", "FastMcp", "server.py"),
                Path.Combine(FindProjectRoot(), "Tools", "FastMcp", "server.py")
            };

            return candidates.FirstOrDefault(File.Exists)
                ?? throw new FileNotFoundException("FastMCP server.py not found.");
        }

        private static string FindProjectRoot()
        {
            var dir = new DirectoryInfo(Environment.CurrentDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "OllamaModelCreator.sln")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            return Environment.CurrentDirectory;
        }

        private static string ResolvePythonExecutable()
        {
            var explicitPath = Environment.GetEnvironmentVariable("PYTHON_EXE");
            if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
                return explicitPath;
            return "python";
        }

        private async Task<JsonDocument> SendRequestAsync(string method, object parameters)
        {
            var id = Interlocked.Increment(ref _nextId);
            await WriteMessageAsync(new
            {
                jsonrpc = "2.0",
                id,
                method,
                @params = parameters
            }).ConfigureAwait(false);

            while (true)
            {
                var doc = await ReadMessageAsync().ConfigureAwait(false);
                if (!doc.RootElement.TryGetProperty("id", out var responseId) ||
                    responseId.ValueKind == JsonValueKind.Null)
                {
                    doc.Dispose();
                    continue;
                }

                if (responseId.TryGetInt32(out var value) && value == id)
                    return doc;

                doc.Dispose();
            }
        }

        private Task SendNotificationAsync(string method, object parameters) =>
            WriteMessageAsync(new
            {
                jsonrpc = "2.0",
                method,
                @params = parameters
            });

        private async Task WriteMessageAsync(object message)
        {
            var process = _process ?? throw new InvalidOperationException("MCP process is not running.");
            var json = JsonSerializer.Serialize(message);
            var bytes = Encoding.UTF8.GetBytes(json);
            var header = Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n");
            await process.StandardInput.BaseStream.WriteAsync(header, 0, header.Length).ConfigureAwait(false);
            await process.StandardInput.BaseStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync().ConfigureAwait(false);
        }

        private async Task<JsonDocument> ReadMessageAsync()
        {
            var process = _process ?? throw new InvalidOperationException("MCP process is not running.");
            var stream = process.StandardOutput.BaseStream;
            var headerBytes = new List<byte>();
            var marker = Encoding.ASCII.GetBytes("\r\n\r\n");

            while (!EndsWith(headerBytes, marker))
            {
                var value = stream.ReadByte();
                if (value < 0)
                    throw new InvalidOperationException("MCP server closed stdout. " + await ReadStderrAsync().ConfigureAwait(false));
                headerBytes.Add((byte)value);
            }

            var header = Encoding.ASCII.GetString(headerBytes.ToArray());
            var length = header
                .Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(':', 2))
                .Where(parts => parts.Length == 2 &&
                                parts[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                .Select(parts => int.TryParse(parts[1].Trim(), out var parsed) ? parsed : 0)
                .FirstOrDefault();

            if (length <= 0)
                throw new InvalidOperationException("MCP response missing Content-Length.");

            var buffer = new byte[length];
            var read = 0;
            while (read < length)
            {
                var count = await stream.ReadAsync(buffer, read, length - read).ConfigureAwait(false);
                if (count == 0)
                    throw new InvalidOperationException("MCP server ended response early.");
                read += count;
            }

            return JsonDocument.Parse(Encoding.UTF8.GetString(buffer));
        }

        private static bool EndsWith(List<byte> bytes, byte[] suffix)
        {
            if (bytes.Count < suffix.Length)
                return false;

            for (var i = 0; i < suffix.Length; i++)
            {
                if (bytes[bytes.Count - suffix.Length + i] != suffix[i])
                    return false;
            }

            return true;
        }

        private async Task<string> ReadStderrAsync()
        {
            if (_process == null)
                return "";
            try
            {
                await Task.Delay(50).ConfigureAwait(false);
                return _process.StandardError.Peek() >= 0
                    ? await _process.StandardError.ReadToEndAsync().ConfigureAwait(false)
                    : "";
            }
            catch
            {
                return "";
            }
        }

        private static string ExtractMcpContent(JsonElement result)
        {
            if (!result.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Array)
            {
                return result.ToString();
            }

            var parts = new List<string>();
            foreach (var item in content.EnumerateArray())
            {
                if (item.TryGetProperty("text", out var text))
                    parts.Add(text.GetString() ?? "");
                else
                    parts.Add(item.ToString());
            }

            return string.Join(Environment.NewLine, parts).Trim();
        }

        private void DisposeProcess()
        {
            try
            {
                if (_process is { HasExited: false })
                    _process.Kill(entireProcessTree: true);
            }
            catch { }
            finally
            {
                _process?.Dispose();
                _process = null;
                _initialized = false;
            }
        }

        public void Dispose()
        {
            DisposeProcess();
            _gate.Dispose();
        }
    }
}
