using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OllamaModelCreator
{
    /// <summary>
    /// Persistent powershell.exe process with stdin/stdout redirected.
    /// Output decoded as CP950 (Big5) — matches the system console code page
    /// on Traditional Chinese Windows.
    /// </summary>
    internal sealed class ConPtyTerminal : IDisposable
    {
        private static readonly Regex _promptRe = new(
            @"PS ([A-Za-z]:[^\r\n>]*?)>[ \t]*$",
            RegexOptions.Compiled | RegexOptions.Multiline);

        private static readonly Regex _ensureNewlineRe = new(
            @"(?<!\n)(PS [A-Za-z]:[^\r\n>]*?>[ \t]*)",
            RegexOptions.Compiled);

        // Strip ANSI/VT100 escape sequences (colour, cursor movement, etc.)
        private static readonly Regex _ansiRe = new(
            @"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])",
            RegexOptions.Compiled);

        private Process?    _process;
        private StreamWriter? _stdin;
        private CancellationTokenSource? _cts;
        private bool _disposed;

        public Action<string>? OnOutput     { get; set; }
        public Action<string>? OnCwdChanged { get; set; }
        public bool IsRunning => _process is { HasExited: false } && !_disposed;

        public void Start(string shellCommand, string? workingDir,
                          short cols = 220, short rows = 50)
        {
            DisposeCore();
            _disposed = false;

            // PowerShell banner + prompt are pure ASCII → safe to read as UTF-8 from byte 0.
            // We send the encoding-setup command immediately so that by the time the user
            // runs any command (including dotnet run), PS already outputs UTF-8.
            var psi = new ProcessStartInfo
            {
                FileName               = "powershell.exe",
                Arguments              = "-NoLogo -NoExit",
                WorkingDirectory       = workingDir ?? "",
                UseShellExecute        = false,
                RedirectStandardInput  = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding  = Encoding.UTF8,
            };

            _process = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start powershell.exe");

            _stdin = new StreamWriter(_process.StandardInput.BaseStream,
                                      new UTF8Encoding(false))
                     { AutoFlush = true };

            // Switch PS output to UTF-8 before any user command arrives.
            // Sequential PS processing guarantees this runs first.
            _stdin.WriteLine("[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
                             "$OutputEncoding = [System.Text.Encoding]::UTF8");

            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            Task.Run(() => PumpStream(_process.StandardOutput, token), token);
            Task.Run(() => PumpStream(_process.StandardError,  token), token);
        }

        private void PumpStream(StreamReader reader, CancellationToken token)
        {
            var buf = new char[2048];
            while (!token.IsCancellationRequested)
            {
                int n;
                try { n = reader.Read(buf, 0, buf.Length); }
                catch { break; }
                if (n <= 0) break;

                var text = new string(buf, 0, n);

                // Strip ANSI/VT100 escape sequences
                text = _ansiRe.Replace(text, "");

                // Normalize \r\n → \n, then lone \r → \n
                text = text.Replace("\r\n", "\n").Replace("\r", "\n");

                var m = _promptRe.Match(text);
                if (m.Success)
                    OnCwdChanged?.Invoke(m.Groups[1].Value.Trim());

                // Ensure PS prompt starts on its own line
                text = _ensureNewlineRe.Replace(text, "\n$1");

                OnOutput?.Invoke(text);
            }
        }

        public void SendLine(string line)
        {
            if (_stdin == null || !IsRunning) return;
            try { _stdin.WriteLine(line); }
            catch { }
        }

        public void SendCtrlC()
        {
            if (_process == null || !IsRunning) return;
            try { _stdin?.Write('\x03'); _stdin?.Flush(); }
            catch { }
            // Also kill child processes of the shell
            try { KillChildren(_process.Id); }
            catch { }
        }

        private static void KillChildren(int parentPid)
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (GetParentPid(p) == parentPid)
                    {
                        using var kill = Process.Start(new ProcessStartInfo
                        {
                            FileName        = "taskkill",
                            Arguments       = $"/F /T /PID {p.Id}",
                            CreateNoWindow  = true,
                            UseShellExecute = false,
                        });
                        kill?.WaitForExit(2000);
                    }
                }
                catch { }
            }
        }

        [System.Runtime.InteropServices.DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(
            IntPtr handle, int infoClass,
            ref ProcessBasicInfo info, int size, out int ret);

        [System.Runtime.InteropServices.StructLayout(
            System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct ProcessBasicInfo
        {
            public IntPtr r1, PebBase, r2, r3, Pid, ParentPid;
        }

        private static int GetParentPid(Process p)
        {
            var i = new ProcessBasicInfo();
            try
            {
                NtQueryInformationProcess(p.Handle, 0, ref i,
                    System.Runtime.InteropServices.Marshal.SizeOf(i), out _);
                return i.ParentPid.ToInt32();
            }
            catch { return -1; }
        }

        public void Dispose() => DisposeCore();

        private void DisposeCore()
        {
            if (_disposed) return;
            _disposed = true;
            _cts?.Cancel();
            _cts?.Dispose(); _cts = null;
            try { _stdin?.Close(); }   catch { }
            try { _process?.Kill(entireProcessTree: true); } catch { }
            _stdin?.Dispose();  _stdin   = null;
            _process?.Dispose(); _process = null;
        }
    }
}
