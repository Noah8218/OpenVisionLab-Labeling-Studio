using MvcVisionSystem._1._Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MvcVisionSystem
{
    /// <summary>
    /// Owns one Python worker and one in-flight Smart Mask request. The workflow serializes requests
    /// and resets the idle transport after the prompt session ends.
    /// </summary>
    internal sealed class MobileSamWorkerSession : IDisposable
    {
        private const string ReplyPrefix = "OVL_SMART_MASK ";
        private const int MaxReplyCharacters = 256 * 1024;
        private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private RunningWorker worker;
        private long nextRequestId;

        public async Task<ExternalProcessRunResult> RunAsync(
            MobileSamBoxPromptRequest request, ProcessStartInfo startInfo, TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout > TimeSpan.Zero) deadline.CancelAfter(timeout);

            bool started = false;
            bool keepWorker = false;
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                string scriptHash;
                using (FileStream script = File.OpenRead(request.WorkerScriptPath))
                    scriptHash = Convert.ToHexString(SHA256.HashData(script));

                var identity = (request.PythonExecutablePath, request.WorkerScriptPath, scriptHash,
                    request.ImagePath, request.WeightsPath, request.Device);
                if (worker == null || worker.Process.HasExited || worker.Identity != identity)
                {
                    Reset();
                    worker = new RunningWorker(CreateSessionStartInfo(startInfo), identity);
                }

                started = true;
                RunningWorker activeWorker = worker;
                using CancellationTokenRegistration stopOnCancel = deadline.Token.Register(activeWorker.Stop);
                long id = ++nextRequestId;
                string command = JsonConvert.SerializeObject(new { id, args = startInfo.ArgumentList.Skip(1).ToArray() });
                await activeWorker.Process.StandardInput.WriteLineAsync(command.AsMemory(), deadline.Token).ConfigureAwait(false);
                await activeWorker.Process.StandardInput.FlushAsync(deadline.Token).ConfigureAwait(false);

                while (true)
                {
                    string line = await activeWorker.Process.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                    if (line == null) throw new EndOfStreamException("Smart Mask worker exited before replying.");
                    if (!line.StartsWith(ReplyPrefix, StringComparison.Ordinal)) continue;
                    if (line.Length > MaxReplyCharacters) throw new InvalidDataException("Smart Mask worker reply is too large.");

                    JObject response = JObject.Parse(line.Substring(ReplyPrefix.Length));
                    if (!JToken.DeepEquals(response["id"], new JValue(id))
                        || response["payload"] is not JObject payload
                        || payload["success"]?.Type != JTokenType.Boolean)
                    {
                        throw new InvalidDataException("Smart Mask worker returned an invalid or mismatched reply.");
                    }

                    string output = payload.ToString(Formatting.None);
                    deadline.Token.ThrowIfCancellationRequested();
                    keepWorker = payload.Value<bool>("success");
                    return new ExternalProcessRunResult(keepWorker ? 0 : 1, output, string.Empty, true, false, false);
                }
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException
                or InvalidDataException or Win32Exception or UnauthorizedAccessException or JsonException)
            {
                bool canceled = cancellationToken.IsCancellationRequested;
                bool timedOut = !canceled && deadline.IsCancellationRequested;
                string stderr = worker?.ReadError();
                return new ExternalProcessRunResult(-1, string.Empty,
                    string.IsNullOrWhiteSpace(stderr) ? error.Message : error.Message + Environment.NewLine + stderr,
                    started, timedOut, canceled);
            }
            finally
            {
                if (!keepWorker || deadline.IsCancellationRequested)
                {
                    Reset();
                }
            }
        }

        public void Reset()
        {
            RunningWorker previousWorker = worker;
            worker = null;
            previousWorker?.Dispose();
        }

        public void Dispose() => Reset();

        private static ProcessStartInfo CreateSessionStartInfo(ProcessStartInfo singleRun)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = singleRun.FileName,
                WorkingDirectory = singleRun.WorkingDirectory,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Utf8,
                StandardOutputEncoding = Utf8,
                StandardErrorEncoding = Utf8
            };
            startInfo.Environment.Clear();
            foreach (var variable in singleRun.Environment)
                startInfo.Environment[variable.Key] = variable.Value;

            startInfo.ArgumentList.Add("-X");
            startInfo.ArgumentList.Add("utf8");
            startInfo.ArgumentList.Add("-u");
            startInfo.ArgumentList.Add(singleRun.ArgumentList[0]);
            startInfo.ArgumentList.Add("--session");
            return startInfo;
        }

        private sealed class RunningWorker : IDisposable
        {
            private const int ErrorTailLimit = 4096;
            private readonly StringBuilder errorTail = new StringBuilder(ErrorTailLimit);
            private readonly ProcessTreeLifetime processTree;
            private int stopped;

            public RunningWorker(ProcessStartInfo startInfo,
                (string Python, string Script, string ScriptHash, string Image, string Weights, string Device) identity)
            {
                Identity = identity;
                Process = new Process { StartInfo = startInfo };
                try
                {
                    if (!Process.Start()) throw new InvalidOperationException("Smart Mask worker could not be started.");
                    processTree = new ProcessTreeLifetime(Process);
                    _ = DrainErrorAsync(Process.StandardError);
                }
                catch
                {
                    Stop();
                    Process.Dispose();
                    throw;
                }
            }

            public Process Process { get; }

            public (string Python, string Script, string ScriptHash, string Image, string Weights, string Device) Identity { get; }

            public void Stop()
            {
                if (Interlocked.Exchange(ref stopped, 1) != 0) return;
                try
                {
                    if (!Process.HasExited) Process.Kill(entireProcessTree: true);
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception or AggregateException)
                {
                    // Closing the job also stops owned processes if the root just exited.
                }
                finally
                {
                    processTree?.Dispose();
                }
            }

            public string ReadError()
            {
                lock (errorTail) return errorTail.ToString();
            }

            public void Dispose()
            {
                Stop();
                // Close the input pipe without flushing any buffered command after cancellation.
                Process.StandardInput.BaseStream.Dispose();
                Process.StandardOutput.Dispose();
                Process.StandardError.Dispose();
                Process.Dispose();
            }

            private async Task DrainErrorAsync(StreamReader reader)
            {
                char[] buffer = new char[1024];
                try
                {
                    int read;
                    while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0)
                    {
                        lock (errorTail)
                        {
                            int excess = errorTail.Length + read - ErrorTailLimit;
                            if (excess > 0) errorTail.Remove(0, excess);
                            errorTail.Append(buffer, 0, read);
                        }
                    }
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException)
                {
                    // Reset closes the pipe while a read may be pending.
                }
            }
        }
    }
}
