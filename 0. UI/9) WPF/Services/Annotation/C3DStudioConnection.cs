using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MvcVisionSystem
{
    // Only presentation state crosses the process boundary. Lifetime is one open C3D review.
    internal sealed record C3DStudioCamera(double YawDegrees, double PitchDegrees, double Distance, double TargetX,
        double TargetY, double TargetZ, int ProjectionMode, double OrthographicHeight)
    {
        internal static C3DStudioCamera Read(JsonElement message, string sourceSha256)
        {
            if (!string.Equals(message.GetProperty("Sha256").GetString(), sourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The camera belongs to another C3D source.");
            var camera = message.GetProperty("Camera").Deserialize<C3DStudioCamera>();
            if (camera == null || camera.ProjectionMode is < 0 or > 2
                || !double.IsFinite(camera.YawDegrees) || !double.IsFinite(camera.PitchDegrees)
                || !double.IsFinite(camera.TargetX) || !double.IsFinite(camera.TargetY) || !double.IsFinite(camera.TargetZ)
                || !double.IsFinite(camera.Distance) || camera.Distance <= 0
                || !double.IsFinite(camera.OrthographicHeight) || camera.OrthographicHeight <= 0)
                throw new InvalidDataException("Invalid viewer camera.");
            return camera;
        }
    }

    /// <summary>A single isolated .NET 10 viewer. No commands for editing or persisting annotations cross this pipe.</summary>
    internal sealed class C3DStudioConnection
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly SemaphoreSlim writes = new(1, 1);
        private Process child;
        private volatile bool ready;
        private volatile C3DStudioCamera camera;

        private readonly ConcurrentQueue<int?> requestedMarkers = new();
        private volatile string lastMarker;
        private volatile string lastDisplay;
        internal string LastMarker => lastMarker;
        internal string LastDisplay => lastDisplay;
        internal C3DStudioCamera Camera => camera;
        internal int ProcessId { get; private set; }
        internal void Close() => lifetime.Cancel();

        internal async Task RunAsync(IntPtr parent, C3DHeightGridInput source, int? selected, int width, int height,
            C3DStudioCamera previousCamera, (double? Minimum, double? Maximum) range, bool gray, bool edges, Action<string> onReady)
        {
            string folder = Path.Combine(AppContext.BaseDirectory, "ThreeDViewer");
            string path = Path.Combine(Path.GetTempPath(), $"labeling-{Guid.NewGuid():N}.c3d");
            bool ownsSnapshot = false;
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            startup.CancelAfter(TimeSpan.FromSeconds(30));
            var token = startup.Token;
            try
            {
                await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                {
                    ownsSnapshot = true;
                    await source.WriteSnapshotAsync(stream, token).ConfigureAwait(false);
                }

                var start = new ProcessStartInfo(Path.Combine(folder, "Labeling.ThreeDHost.exe"))
                {
                    WorkingDirectory = folder,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    StandardInputEncoding = new UTF8Encoding(false),
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    RedirectStandardError = true
                };
                start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
                token.ThrowIfCancellationRequested();
                child = Process.Start(start) ?? throw new InvalidOperationException("Viewer process creation failed.");
                ProcessId = child.Id;
                child.ErrorDataReceived += (_, args) => { if (args.Data != null) Trace.WriteLine(args.Data); };
                child.BeginErrorReadLine();
                string request = JsonSerializer.Serialize(new
                {
                    Parent = parent.ToInt64(), Width = width, Height = height, Path = path,
                    Sha256 = source.SourceSha256, Columns = source.Width, Rows = source.Height, Cell = selected,
                    Camera = previousCamera, Gray = gray, Edges = edges, HeightMinimum = range.Minimum, HeightMaximum = range.Maximum
                });
                await child.StandardInput.WriteLineAsync(request.AsMemory(), token).ConfigureAwait(false);
                string reply = await child.StandardOutput.ReadLineAsync().WaitAsync(token).ConfigureAwait(false)
                    ?? throw new EndOfStreamException("Viewer closed during startup.");
                using var response = JsonDocument.Parse(reply);
                var data = response.RootElement;
                if (!data.GetProperty("Ready").GetBoolean()
                    || !source.MatchesIdentity(data.GetProperty("Sha256").GetString(), data.GetProperty("Columns").GetInt32(),
                        data.GetProperty("Rows").GetInt32()))
                    throw new InvalidDataException("Viewer did not confirm the active grid. " + reply);

                VerifyMarker(data, source, selected);
                token.ThrowIfCancellationRequested();
                camera = C3DStudioCamera.Read(data, source.SourceSha256);
                if (data.GetProperty("Gray").GetBoolean() != gray || data.GetProperty("Edges").GetBoolean() != edges
                    || data.GetProperty("Auto").GetBoolean() != !range.Minimum.HasValue
                    || (range.Minimum.HasValue && (data.GetProperty("HeightMinimum").GetDouble() != range.Minimum
                        || data.GetProperty("HeightMaximum").GetDouble() != range.Maximum)))
                    throw new InvalidDataException("Viewer display settings differ from the active review.");
                ready = true;
                onReady(reply);
                while (await child.StandardOutput.ReadLineAsync().WaitAsync(lifetime.Token).ConfigureAwait(false) is string line)
                {
                    using var update = JsonDocument.Parse(line);
                    camera = C3DStudioCamera.Read(update.RootElement, source.SourceSha256);
                    if (update.RootElement.TryGetProperty("Display", out var display) && display.GetBoolean())
                        lastDisplay = line;
                    if (update.RootElement.TryGetProperty("MarkerChanged", out var changed) && changed.GetBoolean())
                    {
                        if (!requestedMarkers.TryDequeue(out var expected))
                            throw new InvalidDataException("Unexpected viewer marker.");
                        VerifyMarker(update.RootElement, source, expected);
                        lastMarker = line;
                    }
                }
                if (!lifetime.IsCancellationRequested)
                    throw new IOException("Viewer closed unexpectedly.");
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally
            {
                ready = false;
                try
                {
                    if (child != null)
                    {
                        await writes.WaitAsync().ConfigureAwait(false);
                        try { child.StandardInput.Close(); }
                        catch (IOException) { /* The child can exit before closing its input. */ }
                        finally { writes.Release(); }
                        if (!child.HasExited)
                        {
                            try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                            catch (TimeoutException)
                            {
                                if (!child.HasExited) child.Kill();
                                await child.WaitForExitAsync().ConfigureAwait(false);
                            }
                        }
                    }
                }
                finally
                {
                    child?.Dispose();
                    if (ownsSnapshot)
                        File.Delete(path);
                }
            }
        }

        private static void VerifyMarker(JsonElement data, C3DHeightGridInput source, int? selected)
        {
            var marker = data.GetProperty("Marker");
            if (selected is int cell
                ? marker.GetProperty("Row").GetInt32() != cell / source.Width
                  || marker.GetProperty("Column").GetInt32() != cell % source.Width
                  || !marker.GetProperty("IsValid").GetBoolean()
                  || marker.GetProperty("RawHeight").GetSingle() != source.GetSample(cell / source.Width, cell % source.Width)
                : marker.ValueKind != JsonValueKind.Null)
                throw new InvalidDataException("Viewer position differs from the selected grid cell.");
        }

        internal Task MarkerAsync(int? cell)
        {
            requestedMarkers.Enqueue(cell);
            return SendAsync(JsonSerializer.Serialize(new { Command = "marker", Cell = cell }));
        }

        internal Task ResizeAsync(int width, int height) =>
            SendAsync(FormattableString.Invariant($"size {width} {height}"));

        internal Task DisplayAsync(bool gray, bool edges, (double? Minimum, double? Maximum) range, string view) =>
            SendAsync(JsonSerializer.Serialize(new
            {
                Command = "display", Gray = gray, Edges = edges,
                HeightMinimum = range.Minimum, HeightMaximum = range.Maximum, View = view
            }));

        private async Task SendAsync(string command)
        {
            if (!ready || lifetime.IsCancellationRequested)
                return;
            await writes.WaitAsync().ConfigureAwait(false);
            try
            {
                if (ready && !lifetime.IsCancellationRequested)
                    await child.StandardInput.WriteLineAsync(command).ConfigureAwait(false);
            }
            finally { writes.Release(); }
        }
    }
}
