using MvcVisionSystem._1._Core;
using MvcVisionSystem._3._Communication.TCP;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MvcVisionSystem
{
    public class MobileSamBoxPromptRequest
    {
        public string PythonExecutablePath { get; init; } = string.Empty;
        public string WorkerScriptPath { get; init; } = string.Empty;
        public string WeightsPath { get; init; } = string.Empty;
        public string ImagePath { get; init; } = string.Empty;
        public Rectangle PromptBounds { get; init; }
        public int? ClassId { get; init; }
        public string ClassName { get; init; } = string.Empty;
        public string Device { get; init; } = "cpu";
        public IReadOnlyList<WpfSmartMaskPromptPoint> PromptPoints { get; init; } = Array.Empty<WpfSmartMaskPromptPoint>();
        public int MaximumPolygonPoints { get; init; } = 96;
        public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
        public bool IsValid => Errors.Count == 0;
    }

    public class MobileSamBoxPromptResult
    {
        public bool Succeeded { get; init; }
        public string Summary { get; init; } = string.Empty;
        public string Error { get; init; } = string.Empty;
        public string ErrorCode { get; init; } = string.Empty;
        public string WeightsSha256 { get; init; } = string.Empty;
        public string RuntimeSummary { get; init; } = string.Empty;
        public double ElapsedMilliseconds { get; init; }
        public int MaskArea { get; init; }
        public YoloWorkerSmokeCandidate Candidate { get; init; }
        public YoloWorkerSmokeCandidate AlternativeCandidate { get; init; }
    }

    public class MobileSamBoxPromptService
    {
        private const string ApprovedLocalMobileSamRuntimeRoot = @"C:\Git\AI\yolov8";
        private readonly ExternalProcessRunner processRunner;

        public MobileSamBoxPromptService(ExternalProcessRunner processRunner = null)
        {
            this.processRunner = processRunner ?? new ExternalProcessRunner();
        }

        public MobileSamBoxPromptRequest BuildRequest(
            PythonModelSettings currentSettings,
            string imagePath,
            Rectangle promptBounds,
            int? classId,
            string className,
            IReadOnlyList<WpfSmartMaskPromptPoint> promptPoints = null,
            int maximumPolygonPoints = 96)
        {
            currentSettings ??= new PythonModelSettings();
            PythonModelRuntimePathResolver.ApplyPathDefaults(currentSettings);
            string normalizedImagePath = string.IsNullOrWhiteSpace(imagePath)
                ? string.Empty
                : Path.GetFullPath(imagePath);
            string runtimeRoot = ResolveRuntimeRoot(currentSettings);
            string pythonPath = string.IsNullOrWhiteSpace(runtimeRoot)
                ? string.Empty
                : Path.Combine(runtimeRoot, ".venv", "Scripts", "python.exe");
            string weightsPath = string.IsNullOrWhiteSpace(runtimeRoot)
                ? string.Empty
                : Path.Combine(runtimeRoot, "mobile_sam.pt");
            string workerPath = PythonModelRuntimeBundledWorkerService.ResolveMobileSamBoxPromptWorkerScriptPath();
            var errors = new List<string>();
            if (!File.Exists(pythonPath))
            {
                errors.Add(OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Error.PythonMissing"));
            }
            if (!File.Exists(weightsPath))
            {
                errors.Add(OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Error.ModelMissing"));
            }
            if (!File.Exists(workerPath))
            {
                errors.Add(OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Error.ScriptMissing"));
            }
            if (string.IsNullOrWhiteSpace(normalizedImagePath) || !File.Exists(normalizedImagePath))
            {
                errors.Add(OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Input.ImageMissing"));
            }
            if (promptBounds.Width <= 0 || promptBounds.Height <= 0)
            {
                errors.Add(OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Input.BoxMissing"));
            }

            return new MobileSamBoxPromptRequest
            {
                PythonExecutablePath = pythonPath,
                WorkerScriptPath = workerPath,
                WeightsPath = weightsPath,
                ImagePath = normalizedImagePath,
                PromptBounds = promptBounds,
                ClassId = classId,
                ClassName = string.IsNullOrWhiteSpace(className) ? "Defect" : className.Trim(),
                Device = "cpu",
                PromptPoints = promptPoints ?? Array.Empty<WpfSmartMaskPromptPoint>(),
                MaximumPolygonPoints = Math.Clamp(maximumPolygonPoints, 16, 1024),
                Errors = errors
            };
        }

        public Task<MobileSamBoxPromptResult> RunAsync(
            MobileSamBoxPromptRequest request,
            CancellationToken cancellationToken = default)
            => RunAsync(request, null, cancellationToken);

        internal async Task<MobileSamBoxPromptResult> RunAsync(
            MobileSamBoxPromptRequest request,
            MobileSamWorkerSession session,
            CancellationToken cancellationToken)
        {
            if (request?.IsValid != true)
            {
                session?.Reset();
                return Failure("InvalidInput", string.Join(" ", request?.Errors ?? Array.Empty<string>()));
            }

            ProcessStartInfo startInfo = CreateStartInfo(request);
            TimeSpan timeout = TimeSpan.FromSeconds(45);
            ExternalProcessRunResult processResult = session == null
                ? await processRunner.RunAsync(startInfo, timeout, cancellationToken).ConfigureAwait(false)
                : await session.RunAsync(request, startInfo, timeout, cancellationToken).ConfigureAwait(false);
            if (processResult.Canceled)
            {
                return Failure("Canceled", OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Error.Canceled"));
            }

            if (processResult.TimedOut)
            {
                return Failure("Timeout", OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Error.Timeout"));
            }

            if (!processResult.Started)
            {
                return Failure("ProcessStartFailed", processResult.Error);
            }

            return ParseResult(processResult.ExitCode, processResult.Output, processResult.Error, request);
        }

        public MobileSamBoxPromptResult ParseResult(
            int exitCode,
            string stdout,
            string stderr,
            MobileSamBoxPromptRequest request)
        {
            JObject payload = ParseLastJsonObject(exitCode == 0 ? stdout : stderr)
                ?? ParseLastJsonObject(stdout)
                ?? ParseLastJsonObject(stderr);
            return ParsePayload(exitCode, payload, stderr, stdout, request);
        }

        private static MobileSamBoxPromptResult ParsePayload(int exitCode, JObject payload, string stderr, string stdout,
            MobileSamBoxPromptRequest request)
        {
            if (payload?.Value<string>("errorCode") == "EmptyMask")
                return Failure("EmptyMask", OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.NoResult"));
            if (exitCode != 0 || payload?.Value<bool?>("success") != true)
            {
                return Failure(
                    payload?.Value<string>("errorCode") ?? "WorkerFailed",
                    payload?.Value<string>("error") ?? FirstNonEmpty(stderr, stdout, OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Error.Failed")));
            }

            // Treat the worker's foreground count as an independent guard before accepting a contour.
            if (payload["maskArea"]?.Type != JTokenType.Integer
                || !int.TryParse(payload["maskArea"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out int maskArea))
                return Failure("InvalidMask", OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.NoResult"));
            if (maskArea == 0)
                return Failure("EmptyMask", OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.NoResult"));

            IReadOnlyList<DetectionPolygonPoint> polygon = (payload["polygon"] as JArray)?
                .OfType<JObject>()
                .Select(point => new DetectionPolygonPoint
                {
                    X = point.Value<float?>("x") ?? 0F,
                    Y = point.Value<float?>("y") ?? 0F
                })
                .ToList() ?? new List<DetectionPolygonPoint>();
            if (polygon.Count < 3)
            {
                return Failure("InvalidMask", OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Error.InvalidContour"));
            }

            JObject bounds = payload["bounds"] as JObject;
            var candidate = new YoloWorkerSmokeCandidate
            {
                Index = 1,
                ClassId = request.ClassId,
                ClassName = request.ClassName,
                Confidence = 1D,
                X = bounds?.Value<double?>("x") ?? 0D,
                Y = bounds?.Value<double?>("y") ?? 0D,
                Width = Math.Max(1D, bounds?.Value<double?>("width") ?? 0D),
                Height = Math.Max(1D, bounds?.Value<double?>("height") ?? 0D),
                CandidateType = "smart-mask",
                PredictionType = "segmentation-assist",
                SegmentationType = "polygon",
                PolygonPoints = polygon
            };
            double elapsed = payload.Value<double?>("elapsedMs") ?? 0D;
            string runtime = string.Join(
                " / ",
                new[]
                {
                    payload.Value<string>("model"),
                    "Ultralytics " + (payload.Value<string>("ultralyticsVersion") ?? "-"),
                    "Torch " + (payload.Value<string>("torchVersion") ?? "-"),
                    payload.Value<string>("device")
                }.Where(value => !string.IsNullOrWhiteSpace(value)));
            return new MobileSamBoxPromptResult
            {
                Succeeded = true,
                Candidate = candidate,
                AlternativeCandidate = ReadAlternative(payload, request),
                ElapsedMilliseconds = elapsed,
                MaskArea = maskArea,
                WeightsSha256 = payload.Value<string>("weightsSha256") ?? string.Empty,
                RuntimeSummary = runtime,
                Summary = string.Format(CultureInfo.CurrentCulture, OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Result.Summary"), request.PromptPoints.Count(point => point.Kind == WpfSmartMaskPointKind.Positive), request.PromptPoints.Count(point => point.Kind == WpfSmartMaskPointKind.Negative), polygon.Count, elapsed.ToString("N0", CultureInfo.CurrentCulture))
            };
        }

        private static YoloWorkerSmokeCandidate ReadAlternative(JObject primary, MobileSamBoxPromptRequest request)
        {
            if (primary["alternative"] is not JObject other || other["alternative"] != null
                || request.PromptPoints.Count == 0 || other["success"]?.Type != JTokenType.Boolean
                || other["success"].Value<bool>() != true)
                return null;

            // An optional second contour belongs to this exact inference and cannot replace its primary.
            foreach (string key in new[] { "imagePath", "imageWidth", "imageHeight", "weightsSha256", "promptBox",
                "promptPoints", "maximumPolygonPoints", "device" })
            {
                if (primary[key] == null || !JToken.DeepEquals(primary[key], other[key])) return null;
            }
            if (other["polygon"] is not JArray polygon || polygon.Count < 3 || polygon.Count > 1024)
                return null;

            try
            {
                int width = other.Value<int>("imageWidth"), height = other.Value<int>("imageHeight");
                foreach (var vertex in polygon)
                {
                    if (vertex is not JObject point || point["x"]?.Type is not (JTokenType.Integer or JTokenType.Float)
                        || point["y"]?.Type is not (JTokenType.Integer or JTokenType.Float)) return null;
                    double x = point.Value<double>("x"), y = point.Value<double>("y");
                    if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || x >= width || y < 0 || y >= height)
                        return null;
                }
                return ParsePayload(0, other, string.Empty, string.Empty, request).Candidate;
            }
            catch (Exception error) when (error is InvalidCastException or FormatException or OverflowException or ArgumentException)
            {
                return null;
            }
        }

        private static ProcessStartInfo CreateStartInfo(MobileSamBoxPromptRequest request)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = request.PythonExecutablePath,
                WorkingDirectory = Path.GetDirectoryName(request.WorkerScriptPath) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add(request.WorkerScriptPath);
            AddArgument(startInfo, "--weights", request.WeightsPath);
            AddArgument(startInfo, "--image", request.ImagePath);
            AddArgument(startInfo, "--x", request.PromptBounds.X.ToString(CultureInfo.InvariantCulture));
            AddArgument(startInfo, "--y", request.PromptBounds.Y.ToString(CultureInfo.InvariantCulture));
            AddArgument(startInfo, "--width", request.PromptBounds.Width.ToString(CultureInfo.InvariantCulture));
            AddArgument(startInfo, "--height", request.PromptBounds.Height.ToString(CultureInfo.InvariantCulture));
            AddArgument(startInfo, "--device", request.Device);
            AddArgument(startInfo, "--max-polygon-points", request.MaximumPolygonPoints.ToString(CultureInfo.InvariantCulture));
            foreach (WpfSmartMaskPromptPoint point in request.PromptPoints)
            {
                AddArgument(
                    startInfo,
                    "--point",
                    string.Join(
                        ",",
                        point.Position.X.ToString(CultureInfo.InvariantCulture),
                        point.Position.Y.ToString(CultureInfo.InvariantCulture),
                        point.Label.ToString(CultureInfo.InvariantCulture)));
            }
            return startInfo;
        }

        private static void AddArgument(ProcessStartInfo startInfo, string name, string value)
        {
            startInfo.ArgumentList.Add(name);
            startInfo.ArgumentList.Add(value ?? string.Empty);
        }

        private static JObject ParseLastJsonObject(string text)
        {
            foreach (string line in (text ?? string.Empty)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Reverse())
            {
                try
                {
                    return JObject.Parse(line.Trim());
                }
                catch
                {
                }
            }

            return null;
        }

        private static string ResolveRuntimeRoot(PythonModelSettings settings)
        {
            foreach (string source in new[]
            {
                settings?.ProjectRootPath,
                Environment.CurrentDirectory,
                AppContext.BaseDirectory,
                ApprovedLocalMobileSamRuntimeRoot
            })
            {
                string candidate = PythonModelRuntimeConnectionService.ResolveKnownLocalRuntimeFolder(source, "yolov8");
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    return candidate;
                }
            }

            return string.Empty;
        }

        private static string FirstNonEmpty(params string[] values)
            => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;

        private static MobileSamBoxPromptResult Failure(string code, string message)
            => new MobileSamBoxPromptResult
            {
                ErrorCode = code ?? string.Empty,
                Error = message ?? string.Empty,
                Summary = message ?? string.Empty
            };

    }

    [Obsolete("Use MobileSamBoxPromptService.", false)]
    public sealed class WpfMobileSamBoxPromptService : MobileSamBoxPromptService
    {
        public WpfMobileSamBoxPromptService(ExternalProcessRunner processRunner = null)
            : base(processRunner)
        {
        }

        public new WpfMobileSamBoxPromptRequest BuildRequest(
            PythonModelSettings currentSettings,
            string imagePath,
            Rectangle promptBounds,
            int? classId,
            string className,
            IReadOnlyList<WpfSmartMaskPromptPoint> promptPoints = null,
            int maximumPolygonPoints = 96)
        {
            return WpfMobileSamBoxPromptRequest.FromCanonical(base.BuildRequest(
                currentSettings,
                imagePath,
                promptBounds,
                classId,
                className,
                promptPoints,
                maximumPolygonPoints));
        }

        public async Task<WpfMobileSamBoxPromptResult> RunAsync(
            WpfMobileSamBoxPromptRequest request,
            CancellationToken cancellationToken = default)
        {
            MobileSamBoxPromptResult result = await base.RunAsync(request, cancellationToken).ConfigureAwait(false);
            return WpfMobileSamBoxPromptResult.FromCanonical(result);
        }

        public WpfMobileSamBoxPromptResult ParseResult(
            int exitCode,
            string stdout,
            string stderr,
            WpfMobileSamBoxPromptRequest request)
        {
            return WpfMobileSamBoxPromptResult.FromCanonical(base.ParseResult(exitCode, stdout, stderr, request));
        }
    }

    [Obsolete("Use MobileSamBoxPromptRequest.", false)]
    public sealed class WpfMobileSamBoxPromptRequest : MobileSamBoxPromptRequest
    {
        internal static WpfMobileSamBoxPromptRequest FromCanonical(MobileSamBoxPromptRequest source)
        {
            if (source == null)
            {
                return null;
            }

            return new WpfMobileSamBoxPromptRequest
            {
                PythonExecutablePath = source.PythonExecutablePath,
                WorkerScriptPath = source.WorkerScriptPath,
                WeightsPath = source.WeightsPath,
                ImagePath = source.ImagePath,
                PromptBounds = source.PromptBounds,
                ClassId = source.ClassId,
                ClassName = source.ClassName,
                Device = source.Device,
                PromptPoints = source.PromptPoints,
                MaximumPolygonPoints = source.MaximumPolygonPoints,
                Errors = source.Errors
            };
        }
    }

    [Obsolete("Use MobileSamBoxPromptResult.", false)]
    public sealed class WpfMobileSamBoxPromptResult : MobileSamBoxPromptResult
    {
        internal static WpfMobileSamBoxPromptResult FromCanonical(MobileSamBoxPromptResult source)
        {
            if (source == null)
            {
                return null;
            }

            return new WpfMobileSamBoxPromptResult
            {
                Succeeded = source.Succeeded,
                Summary = source.Summary,
                Error = source.Error,
                ErrorCode = source.ErrorCode,
                WeightsSha256 = source.WeightsSha256,
                RuntimeSummary = source.RuntimeSummary,
                ElapsedMilliseconds = source.ElapsedMilliseconds,
                MaskArea = source.MaskArea,
                Candidate = source.Candidate
            };
        }
    }
}
