using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MvcVisionSystem
{
    internal sealed record PointSamResult(HashSet<uint> Ids, bool Retried, bool Conflict);
    internal sealed record PointSamCandidate(string SourceSha256, string InputSha256, string ProfileRoot,
        string WorkerSha256, IReadOnlyList<PointCloudClick> Clicks, PointSamResult Result);

    /// <summary>One serialized, reusable Point-SAM worker per cloud session.</summary>
    internal sealed class PointSamClient : IDisposable
    {
        internal const int MinimumPointCount = 1024;
        private const int RowBytes = 28;
        private const int HeaderLimit = 65536;
        private static readonly string Script = WorkerScriptPath(AppContext.BaseDirectory);
        private readonly object gate = new();
        private readonly CancellationTokenSource lifetime = new();
        private Process worker;
        private string workerRoot;
        private string workerSha256;
        private int closing;

        internal static bool IsConfigured => ProfileRoot() != null;

        internal static string ConfiguredProfileRoot => Environment.GetEnvironmentVariable("OPENVISIONLAB_POINT_SAM_ROOT")
            ?? AppContext.GetData("OpenVisionLab.PointSamRoot") as string;

        internal static string WorkerScriptPath(string applicationRoot) =>
            Path.Combine(applicationRoot, "Runtime", "Python", "openvisionlab_point_sam_worker.py");

        private static string ProfileRoot()
        {
            string root = ConfiguredProfileRoot;
            return Path.IsPathFullyQualified(root ?? "") && File.Exists(Path.Combine(root, "venv", "Scripts", "python.exe"))
                && File.Exists(Path.Combine(root, "model.safetensors")) && File.Exists(Script) ? root : null;
        }

        internal PointSamCandidate Predict(PointCloudInput source, IReadOnlyList<PointCloudClick> prompts,
            Func<int, bool> include, PointSamCandidate previous, CancellationToken token)
        {
            while (!Monitor.TryEnter(gate, 50))
                token.ThrowIfCancellationRequested();
            try
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(Volatile.Read(ref closing) != 0, this);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromMinutes(2));
                try
                {
                    var result = Exchange(source, prompts, include, previous, deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                    return result;
                }
                catch (Exception error)
                {
                    Stop();
                    token.ThrowIfCancellationRequested();
                    lifetime.Token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException(deadline.IsCancellationRequested
                        ? "Point-SAM timed out." : "Point-SAM prediction failed.", error);
                }
            }
            finally
            {
                Monitor.Exit(gate);
            }
        }

        private PointSamCandidate Exchange(PointCloudInput source, IReadOnlyList<PointCloudClick> prompts,
            Func<int, bool> include, PointSamCandidate previous, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string root = ProfileRoot() ?? throw new InvalidOperationException("Point-SAM is unavailable.");
            if (!source.HasStablePointIds || source.PointCount is < MinimumPointCount or > 1_000_000
                || prompts.Count is < 1 or > 1024 || !prompts[0].Positive)
                throw new InvalidDataException("Invalid Point-SAM input.");

            var signs = new Dictionary<uint, bool>();
            var clicks = new object[prompts.Count][];
            for (int i = 0; i < clicks.Length; i++)
            {
                var click = prompts[i];
                if (!signs.TryAdd(click.PointId, click.Positive))
                    throw new InvalidDataException("Duplicate Point-SAM click.");
                clicks[i] = new object[] { click.PointId, click.Positive };
            }

            // Keep the exact filtered order in the packet, including sparse uint IDs.
            var packet = new byte[checked(source.PointCount * RowBytes)];
            int count = 0, matched = 0;
            for (int row = 0; row < source.PointCount; row++)
            {
                token.ThrowIfCancellationRequested();
                if (!include(row)) continue;
                uint id = source.GetPointId(row).Value;
                if (signs.ContainsKey(id)) matched++;
                var (x, y, z) = source.GetPosition(row);
                var record = packet.AsSpan(count++ * RowBytes, RowBytes);
                BinaryPrimitives.WriteUInt32LittleEndian(record, id);
                BinaryPrimitives.WriteDoubleLittleEndian(record[4..], x);
                BinaryPrimitives.WriteDoubleLittleEndian(record[12..], y);
                BinaryPrimitives.WriteDoubleLittleEndian(record[20..], z);
            }
            if (count < MinimumPointCount || matched != signs.Count)
                throw new InvalidDataException("Insufficient eligible points or out-of-scope click.");

            string request = Guid.NewGuid().ToString("N");
            string digest = Convert.ToHexString(SHA256.HashData(packet.AsSpan(0, count * RowBytes)));
            // The worker validates the weights and source against its pinned manifest at startup.
            string scriptSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Script)));
            if (previous != null && !previous.Result.Conflict && previous.SourceSha256 == source.SourceSha256
                && previous.InputSha256 == digest && previous.ProfileRoot == root && previous.WorkerSha256 == scriptSha
                && previous.Clicks.SequenceEqual(prompts))
                return previous;
            byte[] header = JsonSerializer.SerializeToUtf8Bytes(new { v = 1, request, source = source.SourceSha256, digest, count, clicks });
            if (header.Length >= HeaderLimit) throw new InvalidDataException("Point-SAM header too long.");
            token.ThrowIfCancellationRequested();
            if (worker == null || worker.HasExited || workerRoot != root || workerSha256 != scriptSha)
            {
                Stop();
                worker = Start(root);
                workerRoot = root;
                workerSha256 = scriptSha;
                _ = worker.StandardError.BaseStream.CopyToAsync(Stream.Null);
            }

            // Windows redirected pipes can block even during a write. Drain output concurrently
            // and close the owned venv launcher and interpreter on cancellation or timeout.
            var child = worker;
            using var registration = token.Register(() => Kill(child));
            var input = child.StandardInput.BaseStream;
            var output = child.StandardOutput.BaseStream;
            var reply = Task.Run(() => ReadReply(output, request, digest, count, packet, signs, token));
            input.Write(header);
            input.WriteByte((byte)'\n');
            input.Write(packet, 0, count * RowBytes);
            input.Flush();
            var result = reply.WaitAsync(token).GetAwaiter().GetResult();
            return new(source.SourceSha256, digest, root, scriptSha, prompts.ToArray(), result);
        }

        private static PointSamResult ReadReply(Stream output, string request, string digest, int count,
            byte[] packet, Dictionary<uint, bool> signs, CancellationToken token)
        {
            var header = new byte[HeaderLimit];
            int length = 0;
            while (true)
            {
                int value = output.ReadByte();
                if (value < 0 || value > 127 || length >= HeaderLimit)
                    throw new InvalidDataException("Invalid Point-SAM response header.");
                if (value == '\n') break;
                header[length++] = (byte)value;
            }

            using var document = JsonDocument.Parse(header.AsMemory(0, length));
            var root = document.RootElement;
            int fields = 0;
            foreach (var property in root.EnumerateObject()) fields++;
            if (fields != 5 || root.GetProperty("v").GetInt32() != 1 || root.GetProperty("request").GetString() != request
                || !string.Equals(root.GetProperty("digest").GetString(), digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unmatched Point-SAM response.");
            string status = root.GetProperty("status").GetString();
            int size = root.GetProperty("count").GetInt32();
            if (status == "conflict" && size == 0) return new(new(), true, true);
            if (status is not ("ok" or "retry") || size != count)
                throw new InvalidDataException("No valid Point-SAM response.");

            var mask = new byte[count];
            output.ReadExactly(mask);
            var ids = new HashSet<uint>();
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (mask[i] > 1) throw new InvalidDataException("Invalid Point-SAM mask.");
                if (mask[i] == 1) ids.Add(BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(i * RowBytes)));
            }
            foreach (var (id, positive) in signs)
                if (ids.Contains(id) != positive) throw new InvalidDataException("Point-SAM mask conflicts with a click.");
            return new(ids, status == "retry", false);
        }

        private static Process Start(string root)
        {
            var start = new ProcessStartInfo(Path.Combine(root, "venv", "Scripts", "python.exe"))
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                StandardInputEncoding = new UTF8Encoding(false),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "-I", "-B", "-u", Script, root }
            };
            var env = start.Environment;
            env.Clear();
            env["SystemRoot"] = env["WINDIR"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            env["PATH"] = Environment.SystemDirectory;
            env["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
            env["HOME"] = env["USERPROFILE"] = Path.Combine(root, "home");
            env["APPDATA"] = Path.Combine(root, "home", "roaming");
            env["LOCALAPPDATA"] = Path.Combine(root, "home", "local");
            env["TMP"] = env["TEMP"] = Directory.CreateDirectory(Path.Combine(root, "temp")).FullName;
            string cache = Path.Combine(root, "cache");
            env["XDG_CACHE_HOME"] = cache;
            env["CUDA_CACHE_PATH"] = Path.Combine(cache, "cuda");
            env["TORCH_HOME"] = Path.Combine(cache, "torch");
            env["TORCH_EXTENSIONS_DIR"] = Path.Combine(cache, "ext");
            env["TORCHINDUCTOR_CACHE_DIR"] = Path.Combine(cache, "inductor");
            env["HF_HOME"] = Path.Combine(cache, "hf");
            env["HF_HUB_OFFLINE"] = "1";
            env["MPLCONFIGDIR"] = Path.Combine(cache, "mpl");
            return Process.Start(start) ?? throw new InvalidOperationException("Point-SAM startup failed.");
        }

        private static void Kill(Process child)
        {
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private void Stop()
        {
            if (worker == null) return;
            Kill(worker);
            if (!worker.WaitForExit(3000)) throw new InvalidOperationException("Point-SAM did not exit.");
            worker.Dispose();
            worker = null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closing, 1) != 0) return;
            lifetime.Cancel();
            lock (gate)
            {
                Stop();
                lifetime.Dispose();
            }
        }
    }
}
