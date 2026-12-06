// The summary engine: llama.cpp's llama-server (in engine\summary next to KUDUTEXT), started for one summary and
// reached only from this PC (127.0.0.1, a free port), then closed.
// lang.py: only Lang.T texts
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Kudutext.Core
{
    /// <summary>
    /// Runs llama-server with the summary model for as long as one summary takes. It listens only on 127.0.0.1, so
    /// nothing outside this PC can reach it, and it's closed when the summary is done or stopped.
    /// </summary>
    public sealed class SummaryEngine : IDisposable
    {
        /// <summary>The engine's program.</summary>
        private readonly Process _process;
        /// <summary>Talks to the engine.</summary>
        private readonly HttpClient _http;
        /// <summary>Its address on this PC.</summary>
        private readonly string _address;
        /// <summary>What the engine said last (shown when it stops by itself).</summary>
        private readonly StringBuilder _said = new StringBuilder();

        /// <summary>The arguments for llama-server: the model, this PC only, the port, the room, threads, no thinking, no web page.</summary>
        public static List<string> Arguments(string model, int port, int threads) => new List<string>
        {
            "-m", model,
            "--host", "127.0.0.1",
            "--port", port.ToString(),
            "-c", Summarizer.Context.ToString(),
            "-np", "1",
            "-t", Math.Max(1, threads).ToString(),
            "--reasoning", "off",
            "--no-webui",
            "--offline"
        };

        /// <summary>A port nobody uses on this PC.</summary>
        public static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            try { return ((IPEndPoint)l.LocalEndpoint).Port; }
            finally { l.Stop(); }
        }

        private SummaryEngine(Process process, int port)
        {
            _process = process;
            _address = "http://127.0.0.1:" + port;
            // The proxy settings of the PC are never used: the engine is on this PC.
            _http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
        }

        /// <summary>
        /// Starts the engine with a model and waits until it has read it. Throws SummaryException with a plain reason.
        /// </summary>
        public static async Task<SummaryEngine> Start(string exe, string model, CancellationToken cancel)
        {
            if (!File.Exists(exe)) throw new SummaryException(Lang.T("The summary engine is missing. Installing KUDUTEXT again puts it back."));
            var port = FreePort();
            var psi = new ProcessStartInfo(exe, Args.Join(Arguments(Whisper.SafePath(model), port, Whisper.Threads)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardErrorEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty
            };
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var engine = new SummaryEngine(p, port);
            p.ErrorDataReceived += (s, e) => engine.Heard(e.Data);
            p.OutputDataReceived += (s, e) => engine.Heard(e.Data);
            try
            {
                p.Start();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
            {
                engine.Dispose();
                throw new SummaryException(Lang.T("The summary engine couldn't be started: {0}", ex.Message), ex);
            }
            CloseWithApp.Add(p);
            p.BeginErrorReadLine();
            p.BeginOutputReadLine();
            try
            {
                // Reading the model takes a few seconds (longer on a slow disk); the engine answers 503 until then.
                var until = DateTime.UtcNow.AddMinutes(5);
                while (true)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (p.HasExited) throw new SummaryException(Lang.T("The summary engine stopped: {0}", engine.LastWords()));
                    try
                    {
                        using (var r = await engine._http.GetAsync(engine._address + "/health", cancel).ConfigureAwait(false))
                            if (r.IsSuccessStatusCode) return engine;
                    }
                    catch (HttpRequestException)
                    {
                        // Not listening yet.
                    }
                    if (DateTime.UtcNow > until) throw new SummaryException(Lang.T("The summary engine took too long to start."));
                    await Task.Delay(300, cancel).ConfigureAwait(false);
                }
            }
            catch
            {
                engine.Dispose();
                throw;
            }
        }

        /// <summary>Keeps the engine's last lines.</summary>
        private void Heard(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            lock (_said)
            {
                _said.AppendLine(line);
                if (_said.Length > 4000) _said.Remove(0, _said.Length - 4000);
            }
        }

        /// <summary>The engine's last line, to say why it stopped.</summary>
        private string LastWords()
        {
            lock (_said)
            {
                var lines = _said.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                return lines.Length > 0 ? lines[lines.Length - 1].Trim() : Lang.T("no reason given");
            }
        }

        /// <summary>Asks the model (see <see cref="Summarizer.AskFn"/>).</summary>
        public async Task<string> Ask(string instructions, string text, int most, CancellationToken cancel)
        {
            var body = new StringContent(ChatJson.Ask(instructions, text, most), Encoding.UTF8, "application/json");
            HttpResponseMessage r;
            try
            {
                r = await _http.PostAsync(_address + "/v1/chat/completions", body, cancel).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new SummaryException(Lang.T("The summary engine stopped: {0}", _process.HasExited ? LastWords() : ex.Message), ex);
            }
            using (r)
            {
                var json = await r.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!r.IsSuccessStatusCode) throw new SummaryException(Lang.T("The summary engine said {0}: {1}", (int)r.StatusCode, LastWords()));
                return ChatJson.Words(json) ?? throw new SummaryException(Lang.T("The summary engine's answer couldn't be read."));
            }
        }

        /// <summary>Closes the engine.</summary>
        public void Dispose()
        {
            _http.Dispose();
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill();
                    _process.WaitForExit(5000); // Kill only asks; wait until it has gone, so its files are free
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
            {
                // It wasn't started, or it has just stopped.
            }
            _process.Dispose();
        }

        /// <summary>The summary engine's program, next to KUDUTEXT.</summary>
        public static string ExePath => Path.Combine(Path.GetDirectoryName(AppInfo.ExePath) ?? ".", "engine", "summary", "llama-server.exe");

        /// <summary>
        /// Makes the summary of a transcript with the model on this PC: starts the engine, asks, closes it.
        /// </summary>
        public static async Task<string> Summarize(Transcript t, string model, Action<int, int> progress, CancellationToken cancel)
        {
            using (var engine = await Start(ExePath, model, cancel).ConfigureAwait(false))
            using (cancel.Register(() => { try { engine._process.Kill(); } catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { } }))
            {
                try
                {
                    return await Summarizer.Run(t, engine.Ask, progress, cancel).ConfigureAwait(false);
                }
                catch (SummaryException) when (cancel.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancel);
                }
            }
        }
    }

    /// <summary>
    /// Programs KUDUTEXT starts that must never outlive it: they're put in a Windows job that closes them when KUDUTEXT
    /// ends, even if it ends without tidying up.
    /// </summary>
    public static class CloseWithApp
    {
        /// <summary>The job (kept open for as long as KUDUTEXT runs).</summary>
        private static IntPtr _job;

        /// <summary>Puts a started program in the job (nothing happens where Windows' jobs aren't there).</summary>
        public static void Add(Process p)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            try
            {
                if (_job == IntPtr.Zero)
                {
                    var job = CreateJobObject(IntPtr.Zero, null);
                    if (job == IntPtr.Zero) return;
                    var info = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = KillOnJobClose } };
                    var size = Marshal.SizeOf(typeof(ExtendedLimits));
                    var ptr = Marshal.AllocHGlobal(size);
                    try
                    {
                        Marshal.StructureToPtr(info, ptr, false);
                        if (!SetInformationJobObject(job, ExtendedLimitInformation, ptr, (uint)size)) return;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(ptr);
                    }
                    _job = job;
                }
                AssignProcessToJobObject(_job, p.Handle);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception || ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                // The program still runs; it's closed when the summary ends.
            }
        }

        private const int ExtendedLimitInformation = 9;
        private const uint KillOnJobClose = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimits
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            public BasicLimits Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    }
}
