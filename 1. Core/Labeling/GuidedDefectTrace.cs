using OpenCvSharp;
using OpenVisionLab.Vision2D;
using OpenVisionLab.Vision2D.Property;
using OpenVisionLab.Vision2D.Tool;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace MvcVisionSystem._1._Core
{
    internal enum TraceHold { None, Gap, Branch, Truncated, ExcessWidth, WeakContrast, Disconnected }

    /// <summary>First and last foreground pixel centers on a row or column crossing the guide.</summary>
    internal readonly record struct TraceStation(Point2d Guide, Point2d? First, Point2d? Last, TraceHold Hold)
    {
        internal Point2d? Center => First is Point2d a && Last is Point2d b
            ? new Point2d((a.X + b.X) / 2, (a.Y + b.Y) / 2) : null;
    }

    /// <summary>Constant planar pitch for a rectified source frame. Approval is supplied separately.</summary>
    internal sealed record TracePixelCalibration(string FrameId, int Width, int Height, double ColumnMm, double RowMm,
        DateTimeOffset ValidFrom, DateTimeOffset ExpiresAt)
    {
        internal string ComputeSha256() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
    }

    internal sealed record TraceComparison(int ReferenceLinks, int MatchedLinks, int FalseLinks,
        double? MeanCenterErrorPixels, double LengthErrorPixels)
    {
        internal double? Continuity => ReferenceLinks == 0 ? null : (double)MatchedLinks / ReferenceLinks;
    }

    internal enum TraceCorrectionMethod { Manual = 1, IntelligentScissors, Guided }
    internal enum TraceCorrectionOutcome { Approved = 1, Cancelled }
    internal enum TraceCorrectionTiming { OperatorMeasured = 1, Automated }

    /// <summary>Caller-declared independent evidence and review centers at the original guide stations.</summary>
    internal sealed record TraceCorrectionReference(string ReviewerId, bool IndependentlyRecorded, string EvidenceSha256,
        string FrameId, string SourceSha256, string GuideSha256, IReadOnlyList<Point2d?> Centers);

    internal sealed record TraceCorrectionTrial(string TrialId, TraceCorrectionMethod Method, TraceCorrectionOutcome Outcome,
        string OperatorId, string FrameId, string SourceSha256, string GuideSha256, TraceCorrectionTiming Timing,
        double MeasuredSeconds, IReadOnlyList<Point2d?> Centers);

    internal sealed record TraceCorrectionTrialResult(string TrialId, TraceCorrectionMethod Method, TraceCorrectionOutcome Outcome,
        double MeasuredSeconds, TraceComparison Quality);

    /// <summary>Compared method minus baseline, available only for two approved trials.</summary>
    internal sealed record TraceCorrectionDelta(double Seconds, double? Continuity, int FalseLinks,
        double? MeanCenterErrorPixels, double LengthErrorPixels);

    internal sealed record TraceCorrectionPair(TraceCorrectionMethod Baseline, TraceCorrectionMethod Compared,
        TraceCorrectionDelta Delta);

    internal sealed record TraceCorrectionComparison(string OperatorId, string ReferenceReviewerId, string ReferenceEvidenceSha256,
        string FrameId, string SourceSha256, string GuideSha256, IReadOnlyList<TraceCorrectionTrialResult> Trials,
        IReadOnlyList<TraceCorrectionPair> Pairs);

    /// <summary>Read-only preview for a thin stripe along a monotone, visible source-image guide.</summary>
    internal sealed class GuidedDefectTrace
    {
        private readonly bool alongX;

        private GuidedDefectTrace(string frameId, LandmarkAnnotation guide, bool alongX, TraceStation[] stations)
        {
            FrameId = frameId;
            Guide = guide;
            this.alongX = alongX;
            Stations = Array.AsReadOnly(stations);
            RequiresReview = stations.Any(s => s.Hold != TraceHold.None);
            ObservedLengthPixels = Length(1, 1);
        }

        internal string FrameId { get; }
        internal LandmarkAnnotation Guide { get; }
        internal string GuideSha256 => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Guide.ToJson())));
        internal IReadOnlyList<TraceStation> Stations { get; }
        internal bool RequiresReview { get; }
        internal double ObservedLengthPixels { get; }
        internal double? LengthPixels => RequiresReview ? null : ObservedLengthPixels;

        internal static GuidedDefectTrace Trace(
            string frameId, Mat mono8, LandmarkAnnotation guide, int radius, int maximumWidth,
            byte foregroundLimit, bool bright, byte minimumContrast, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(frameId);
            ArgumentNullException.ThrowIfNull(mono8);
            ArgumentNullException.ThrowIfNull(guide);
            if (mono8.Empty() || mono8.Type() != MatType.CV_8UC1 || mono8.Width != guide.ImageSize.Width || mono8.Height != guide.ImageSize.Height)
                throw new ArgumentException("The Mono8 source must match the guide frame.", nameof(mono8));
            if (guide.Kind != LandmarkAnnotationKind.Polyline || guide.Points.Any(p => p.Visibility != LandmarkVisibility.Visible))
                throw new ArgumentException("A fully observed polyline guide is required.", nameof(guide));
            if (radius < 1 || radius > Math.Max(mono8.Width, mono8.Height))
                throw new ArgumentOutOfRangeException(nameof(radius));
            if (maximumWidth < 1 || maximumWidth >= 2L * radius)
                throw new ArgumentOutOfRangeException(nameof(maximumWidth));
            ArgumentOutOfRangeException.ThrowIfZero(minimumContrast);
            cancellationToken.ThrowIfCancellationRequested();

            var knots = guide.Points.Select(p => p.Position.Value).ToArray();
            bool alongX = Math.Abs(knots[^1].X - knots[0].X) >= Math.Abs(knots[^1].Y - knots[0].Y);
            double Axis(Point2d p) => alongX ? p.X : p.Y;
            double Across(Point2d p) => alongX ? p.Y : p.X;
            bool reverse = Axis(knots[0]) > Axis(knots[^1]);
            if (reverse) Array.Reverse(knots);
            for (int i = 0; i < knots.Length; i++)
                if (Axis(knots[i]) != Math.Truncate(Axis(knots[i])) || (i > 0 && Axis(knots[i]) <= Axis(knots[i - 1])))
                    throw new ArgumentException("Use increasing or decreasing pixel stations along the guide's major axis.", nameof(guide));

            // Vision2D owns segmentation. No closing, interpolation across missing pixels or writes to the source.
            using var tool = new ThresholdTool();
            tool.SetProperty(new ThresholdToolProperty
            {
                Mode = ThresholdToolMode.Range,
                RangeMin = bright ? foregroundLimit : 0,
                RangeMax = bright ? 255 : foregroundLimit
            });
            using var result = tool.Execute(mono8);
            if (!result.Success)
                throw new InvalidOperationException(result.Message);

            int start = (int)Axis(knots[0]);
            var stations = new TraceStation[(int)Axis(knots[^1]) - start + 1];
            int segment = 1;
            for (int i = 0; i < stations.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int axis = start + i;
                while (axis > Axis(knots[segment])) segment++;
                Point2d a = knots[segment - 1], b = knots[segment];
                double t = (axis - Axis(a)) / (Axis(b) - Axis(a));
                double cross = Across(a) + t * (Across(b) - Across(a));
                stations[i] = Snap(mono8, result.ResultImage, axis, cross, alongX, radius, maximumWidth, minimumContrast);
            }

            if (reverse) Array.Reverse(stations);
            for (int i = 1; i < stations.Length; i++)
            {
                if (stations[i - 1].Center is Point2d a && stations[i].Center is Point2d b && Math.Abs(Across(b) - Across(a)) > 1)
                    stations[i] = stations[i] with { Hold = TraceHold.Disconnected };
            }
            return new GuidedDefectTrace(frameId, guide, alongX, stations);
        }

        private static TraceStation Snap(
            Mat image, Mat mask, int station, double cross, bool alongX, int radius, int maximumWidth, int minimumContrast)
        {
            Point2d At(double x) => alongX ? new Point2d(station, x) : new Point2d(x, station);
            byte Read(Mat mat, int x) => alongX ? mat.At<byte>(x, station) : mat.At<byte>(station, x);
            TraceStation Hold(TraceHold reason) => new(At(cross), null, null, reason);
            int limit = (alongX ? image.Height : image.Width) - 1;
            int center = (int)Math.Round(cross, MidpointRounding.AwayFromZero);
            int low = Math.Max(0, center - radius), high = (int)Math.Min(limit, (long)center + radius);
            int first = -1, last = -1;
            for (int i = low; i <= high; i++)
            {
                if (Read(mask, i) == 0) continue;
                if (first < 0) first = i;
                else if (last + 1 != i) return Hold(TraceHold.Branch);
                last = i;
            }
            if (first < 0) return Hold(TraceHold.Gap);
            if (first == low || last == high) return Hold(TraceHold.Truncated);
            if (last - first + 1 > maximumWidth) return Hold(TraceHold.ExcessWidth);
            if (Math.Abs(Read(image, first) - Read(image, first - 1)) < minimumContrast
                || Math.Abs(Read(image, last) - Read(image, last + 1)) < minimumContrast)
                return Hold(TraceHold.WeakContrast);
            return new TraceStation(At(cross), At(first), At(last), TraceHold.None);
        }

        internal double? LengthMm(TracePixelCalibration calibration, string captureCalibrationSha256, DateTimeOffset capturedAt)
        {
            if (RequiresReview || calibration == null || calibration.FrameId != FrameId
                || calibration.Width != Guide.ImageSize.Width || calibration.Height != Guide.ImageSize.Height
                || !double.IsFinite(calibration.ColumnMm) || calibration.ColumnMm <= 0
                || !double.IsFinite(calibration.RowMm) || calibration.RowMm <= 0
                || capturedAt < calibration.ValidFrom || capturedAt >= calibration.ExpiresAt
                || !string.Equals(captureCalibrationSha256, calibration.ComputeSha256(), StringComparison.OrdinalIgnoreCase))
                return null;
            double value = Length(calibration.ColumnMm, calibration.RowMm);
            return value > 0 && double.IsFinite(value) ? value : null;
        }

        private double Length(double columnPitch, double rowPitch)
        {
            double length = 0;
            for (int i = 1; i < Stations.Count; i++)
                if (Stations[i].Hold != TraceHold.Disconnected && Stations[i - 1].Center is Point2d a && Stations[i].Center is Point2d b)
                    length += double.Hypot((a.X - b.X) * columnPitch, (a.Y - b.Y) * rowPitch);
            return length;
        }

        /// <summary>
        /// Compare equally sampled paths in source order. Null truth marks unresolved stations.
        /// False links touch unsupported truth. Matched links require both endpoints within tolerance.
        /// Length error compares the observed fragments, never bridges over missing stations.
        /// </summary>
        internal TraceComparison Compare(
            IReadOnlyList<Point2d?> truth, double tolerancePixels, IReadOnlyList<Point2d?> alternative = null)
        {
            ArgumentNullException.ThrowIfNull(truth);
            if (truth.Count != Stations.Count || (alternative != null && alternative.Count != Stations.Count))
                throw new ArgumentException("Paths must use the same source stations.");
            if (!double.IsFinite(tolerancePixels) || tolerancePixels < 0)
                throw new ArgumentOutOfRangeException(nameof(tolerancePixels));

            int observedCount = 0, supported = 0, matched = 0, falseLinks = 0;
            double error = 0, truthLength = 0, observedLength = 0;
            bool previousMatch = false;
            Point2d? previousTarget = null, previousPoint = null;
            double Distance(Point2d a, Point2d b) => double.Hypot(a.X - b.X, a.Y - b.Y);
            for (int i = 0; i < Stations.Count; i++)
            {
                TraceStation station = Stations[i];
                Point2d? target = truth[i], point = alternative == null ? station.Center : alternative[i];
                ValidateStation(target, station.Guide);
                ValidateStation(point, station.Guide);
                bool match = false;
                if (target.HasValue && point.HasValue)
                {
                    double distance = Distance(target.Value, point.Value);
                    match = distance <= tolerancePixels;
                    error += distance;
                    observedCount++;
                }
                bool expected = target.HasValue && previousTarget.HasValue;
                if (expected)
                {
                    supported++;
                    truthLength += Distance(previousTarget.Value, target.Value);
                }
                if (point.HasValue && previousPoint.HasValue && (alternative != null || station.Hold != TraceHold.Disconnected))
                {
                    observedLength += Distance(previousPoint.Value, point.Value);
                    if (!expected) falseLinks++;
                    else if (match && previousMatch) matched++;
                }
                previousPoint = point;
                previousTarget = target;
                previousMatch = match;
            }
            return new TraceComparison(supported, matched, falseLinks, observedCount == 0 ? null : error / observedCount,
                Math.Abs(observedLength - truthLength));
        }

        /// <summary>Compare a single recorded operator's three trials against separately supplied source-station evidence.</summary>
        internal TraceCorrectionComparison CompareCorrections(TraceCorrectionReference reference,
            IReadOnlyList<TraceCorrectionTrial> trials, double tolerancePixels)
        {
            ArgumentNullException.ThrowIfNull(reference);
            ArgumentNullException.ThrowIfNull(trials);
            if (!double.IsFinite(tolerancePixels) || tolerancePixels < 0)
                throw new ArgumentOutOfRangeException(nameof(tolerancePixels));
            string guideSha256 = GuideSha256;
            if (string.IsNullOrWhiteSpace(reference.ReviewerId) || !reference.IndependentlyRecorded
                || reference.EvidenceSha256 is not { Length: 64 } evidenceSha256 || !evidenceSha256.All(Uri.IsHexDigit)
                || reference.FrameId != FrameId
                || reference.SourceSha256 is not { Length: 64 } sourceSha256 || !sourceSha256.All(Uri.IsHexDigit)
                || !string.Equals(reference.GuideSha256, guideSha256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The independent reference must identify the source frame and original guide.", nameof(reference));
            ValidateRecordedStations(reference.Centers);

            if (trials.Count != 3)
                throw new ArgumentException("Provide one manual, one Intelligent Scissors and one guided trial.", nameof(trials));
            var trialIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var methods = new HashSet<TraceCorrectionMethod>();
            string operatorId = trials[0]?.OperatorId?.Trim();
            string reviewerId = reference.ReviewerId.Trim();
            if (string.IsNullOrEmpty(operatorId) || string.Equals(operatorId, reviewerId, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The operator and independent reference reviewer must be distinct.", nameof(trials));

            var results = new List<TraceCorrectionTrialResult>(trials.Count);
            foreach (var trial in trials)
            {
                if (trial == null || string.IsNullOrWhiteSpace(trial.TrialId) || !trialIds.Add(trial.TrialId.Trim())
                    || !Enum.IsDefined(trial.Method) || !methods.Add(trial.Method)
                    || !string.Equals(trial.OperatorId?.Trim(), operatorId, StringComparison.OrdinalIgnoreCase)
                    || trial.FrameId != FrameId || !string.Equals(trial.SourceSha256, sourceSha256, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(trial.GuideSha256, guideSha256, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Trials require distinct IDs and methods and the same operator, source frame and guide.", nameof(trials));
                if (!Enum.IsDefined(trial.Outcome) || trial.Timing != TraceCorrectionTiming.OperatorMeasured
                    || !double.IsFinite(trial.MeasuredSeconds) || trial.MeasuredSeconds <= 0)
                    throw new ArgumentException("Each trial needs an explicit outcome and positive, finite operator-measured time.", nameof(trials));

                TraceComparison quality = null;
                if (trial.Outcome == TraceCorrectionOutcome.Approved)
                {
                    ArgumentNullException.ThrowIfNull(trial.Centers);
                    quality = Compare(reference.Centers, tolerancePixels, trial.Centers);
                }
                else if (trial.Centers != null)
                    ValidateRecordedStations(trial.Centers);
                results.Add(new TraceCorrectionTrialResult(trial.TrialId, trial.Method, trial.Outcome, trial.MeasuredSeconds, quality));
            }

            TraceCorrectionTrialResult[] ordered = results.OrderBy(item => item.Method).ToArray();
            TraceCorrectionPair[] pairs = [Pair(ordered[0], ordered[1]), Pair(ordered[0], ordered[2]), Pair(ordered[1], ordered[2])];
            return new TraceCorrectionComparison(operatorId, reviewerId, evidenceSha256.ToUpperInvariant(), FrameId,
                sourceSha256.ToUpperInvariant(), guideSha256, Array.AsReadOnly(ordered), Array.AsReadOnly(pairs));

            static TraceCorrectionPair Pair(TraceCorrectionTrialResult baseline, TraceCorrectionTrialResult compared)
            {
                var a = baseline.Quality;
                var b = compared.Quality;
                TraceCorrectionDelta delta = a == null || b == null ? null : new TraceCorrectionDelta(
                    compared.MeasuredSeconds - baseline.MeasuredSeconds, b.Continuity - a.Continuity,
                    b.FalseLinks - a.FalseLinks, b.MeanCenterErrorPixels - a.MeanCenterErrorPixels,
                    b.LengthErrorPixels - a.LengthErrorPixels);
                return new TraceCorrectionPair(baseline.Method, compared.Method, delta);
            }
        }

        private void ValidateRecordedStations(IReadOnlyList<Point2d?> centers)
        {
            ArgumentNullException.ThrowIfNull(centers);
            if (centers.Count != Stations.Count)
                throw new ArgumentException("Paths must use the same source stations.", nameof(centers));
            for (int i = 0; i < Stations.Count; i++)
                ValidateStation(centers[i], Stations[i].Guide);
        }

        private void ValidateStation(Point2d? sample, Point2d guide)
        {
            if (sample is Point2d p && (!(p.X >= 0 && p.X < Guide.ImageSize.Width && p.Y >= 0 && p.Y < Guide.ImageSize.Height)
                || (alongX ? p.X != guide.X : p.Y != guide.Y)))
                throw new ArgumentException("Each observation must lie on its source guide station.");
        }
    }
}
