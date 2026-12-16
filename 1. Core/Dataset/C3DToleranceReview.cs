using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace MvcVisionSystem
{
    internal enum C3DToleranceMetric
    {
        MaximumHeight = 1, MaximumDepth, Length, ProjectedArea, RaisedVolume, DepressedVolume, NetVolume
    }

    internal enum C3DToleranceEndpoint { Inclusive = 1, Exclusive }
    internal enum C3DToleranceDisposition { Recheck, Pass, Fail }

    internal enum C3DToleranceReason
    {
        VerifyCriteria, VerifyCapture, VerifyUnit, VerifyCalibration, RepeatMeasurement, ReviewUncertainty,
        WithinLimits, OutsideLimits
    }

    internal sealed record C3DToleranceCalibration(
        string Sha256, int Width, int Height, string LengthUnit, double ColumnPitch, double RowPitch, double ZScale,
        DateTimeOffset ValidFrom, DateTimeOffset ExpiresAt);

    /// <summary>Both limits and the absolute uncertainty use the selected metric's unit.</summary>
    internal sealed record C3DToleranceRule(
        string DefectCode, C3DToleranceMetric Metric, string Unit, double Lower, C3DToleranceEndpoint LowerEndpoint,
        double Upper, C3DToleranceEndpoint UpperEndpoint, double Uncertainty, C3DToleranceCalibration Calibration)
    {
        // The caller supplies approval independently. Computing a digest does not grant approval.
        internal string ComputeSha256() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
    }

    internal sealed record C3DToleranceEvidence(
        string DefectCode, string SourceSha256, string CalibrationSha256, string ApprovedRuleSha256,
        DateTimeOffset CapturedAt, DateTimeOffset ReviewedAt);

    /// <summary>Offline disposition with the original immutable measurement, criteria and capture evidence.</summary>
    internal sealed record C3DToleranceReview(
        C3DToleranceDisposition Disposition, C3DToleranceReason Reason, C3DDefectMeasurement Measurement,
        C3DToleranceRule Rule, C3DToleranceEvidence Evidence, double? Value, double? IntervalMinimum, double? IntervalMaximum)
    {
        internal static C3DToleranceReview Evaluate(C3DDefectMeasurement measurement, C3DToleranceRule rule, C3DToleranceEvidence evidence)
        {
            C3DToleranceReview Recheck(C3DToleranceReason reason) =>
                new(C3DToleranceDisposition.Recheck, reason, measurement, rule, evidence, null, null, null);

            if (rule == null || evidence == null || string.IsNullOrWhiteSpace(rule.DefectCode)
                || !Enum.IsDefined(rule.Metric) || !Enum.IsDefined(rule.LowerEndpoint) || !Enum.IsDefined(rule.UpperEndpoint)
                || !double.IsFinite(rule.Lower) || !double.IsFinite(rule.Upper) || rule.Lower >= rule.Upper
                || !double.IsFinite(rule.Uncertainty) || rule.Uncertainty < 0)
                return Recheck(C3DToleranceReason.VerifyCriteria);

            if (measurement == null || measurement.Metrics == null || measurement.Incomplete)
                return Recheck(C3DToleranceReason.RepeatMeasurement);
            if (evidence.DefectCode != rule.DefectCode || !SameDigest(measurement.SourceSha256, evidence.SourceSha256)
                || evidence.CapturedAt == default || evidence.ReviewedAt < evidence.CapturedAt)
                return Recheck(C3DToleranceReason.VerifyCapture);

            var calibration = rule.Calibration;
            if (calibration == null || !SameDigest(calibration.Sha256, evidence.CalibrationSha256)
                || calibration.ValidFrom == default || evidence.CapturedAt < calibration.ValidFrom
                || evidence.ReviewedAt >= calibration.ExpiresAt
                || calibration.Width != measurement.Width || calibration.Height != measurement.Height
                || calibration.ColumnPitch != measurement.ColumnPitch || calibration.RowPitch != measurement.RowPitch
                || calibration.ZScale != measurement.ZScale)
                return Recheck(C3DToleranceReason.VerifyCalibration);

            var metrics = measurement.Metrics;
            var (value, unit) = rule.Metric switch
            {
                C3DToleranceMetric.MaximumHeight => (metrics.MaximumHeight, measurement.HeightUnit),
                C3DToleranceMetric.MaximumDepth => (metrics.MaximumDepth, measurement.HeightUnit),
                C3DToleranceMetric.Length => (metrics.Length, measurement.PlanarUnit),
                C3DToleranceMetric.ProjectedArea => (metrics.ProjectedArea, measurement.AreaUnit),
                C3DToleranceMetric.RaisedVolume => (metrics.RaisedVolume, measurement.VolumeUnit),
                C3DToleranceMetric.DepressedVolume => (metrics.DepressedVolume, measurement.VolumeUnit),
                C3DToleranceMetric.NetVolume => (metrics.NetVolume, measurement.VolumeUnit),
                _ => throw new ArgumentOutOfRangeException(nameof(rule))
            };
            if (measurement.HeightUnit == "raw" || calibration.LengthUnit != measurement.HeightUnit || rule.Unit != unit)
                return Recheck(C3DToleranceReason.VerifyUnit);
            if (!SameDigest(rule.ComputeSha256(), evidence.ApprovedRuleSha256))
                return Recheck(C3DToleranceReason.VerifyCriteria);

            double minimum = value - rule.Uncertainty;
            double maximum = value + rule.Uncertainty;
            if (!double.IsFinite(minimum) || !double.IsFinite(maximum))
                return Recheck(C3DToleranceReason.ReviewUncertainty);

            bool Below(double offset)
            {
                int order = CompareSum(value, offset, rule.Lower);
                return order < 0 || order == 0 && rule.LowerEndpoint == C3DToleranceEndpoint.Exclusive;
            }

            bool Above(double offset)
            {
                int order = CompareSum(value, offset, rule.Upper);
                return order > 0 || order == 0 && rule.UpperEndpoint == C3DToleranceEndpoint.Exclusive;
            }

            var (disposition, reason) = Below(rule.Uncertainty) || Above(-rule.Uncertainty)
                ? (C3DToleranceDisposition.Fail, C3DToleranceReason.OutsideLimits)
                : Below(-rule.Uncertainty) || Above(rule.Uncertainty)
                    ? (C3DToleranceDisposition.Recheck, C3DToleranceReason.ReviewUncertainty)
                    : (C3DToleranceDisposition.Pass, C3DToleranceReason.WithinLimits);

            return new C3DToleranceReview(disposition, reason, measurement, rule, evidence, value, minimum, maximum);
        }

        private static bool SameDigest(string expected, string observed) =>
            expected?.Length == 64 && expected.All(Uri.IsHexDigit) && expected.Any(c => c != '0')
            && string.Equals(expected, observed, StringComparison.OrdinalIgnoreCase);

        // Recover the rounding residual when a nonzero uncertainty rounds onto an endpoint.
        private static int CompareSum(double value, double offset, double limit)
        {
            double sum = value + offset;
            if (sum != limit) return sum.CompareTo(limit);
            double roundedOffset = sum - value;
            return ((value - (sum - roundedOffset)) + (offset - roundedOffset)).CompareTo(0d);
        }
    }
}
