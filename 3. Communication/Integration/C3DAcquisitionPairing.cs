using MvcVisionSystem.Yolo;
using OpenVisionLab.Integration.Contracts;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MvcVisionSystem._3._Communication.Integration
{
    public enum C3DAcquisitionKind { Rgb, Height }

    public sealed record C3DAcquisitionMeasurement(Guid TransactionId, string SourceSha256, C3DAcquisitionKind Kind,
        string TriggerId, string ClockDomain, DateTimeOffset? AcquiredAt, string StageFrameId, double StageXmm, double StageYmm, double StageZmm);

    /// <summary>Operator-supplied limits and references to time synchronization and stage calibration evidence.</summary>
    public sealed record C3DAcquisitionLimits(TimeSpan MaxSkew, double MaxTravelMm,
        string ClockSyncEvidenceSha256, string StageCalibrationEvidenceSha256);

    public enum C3DAcquisitionHold
    {
        InvalidLimits, MissingTrigger, MissingCounterpart, DuplicateTrigger, ReusedTransaction, InvalidMeasurement,
        UnverifiedInput, SourceHashMismatch, MissingIndustrialIdentity, InvalidCounterpart, IndustrialIdentityMismatch,
        ClockDomainMismatch, StageFrameMismatch, SkewExceeded, StageTravelExceeded
    }

    public sealed record C3DAcquisitionPair(int RgbIndex, C3DAcquisitionMeasurement Rgb, int HeightIndex,
        C3DAcquisitionMeasurement Height, YoloDatasetIndustrialIdentity Identity, TimeSpan Skew, double TravelMm);

    public sealed record C3DAcquisitionQuarantine(int InputIndex, C3DAcquisitionMeasurement Measurement, C3DAcquisitionHold Reason,
        TimeSpan? Skew, double? TravelMm, string Detail);

    public sealed record C3DAcquisitionPairingResult(C3DAcquisitionLimits Limits,
        IReadOnlyList<C3DAcquisitionPair> Pairs, IReadOnlyList<C3DAcquisitionQuarantine> Quarantined);

    /// <summary>Checks a read-only batch against supplied measurements and evidence references.
    /// The measurement stamps and RGB transaction-local sidecar are caller/local metadata.</summary>
    public static class C3DAcquisitionPairing
    {
        private sealed record Row(int Index, C3DAcquisitionMeasurement Measurement)
        {
            public string TriggerId => Measurement?.TriggerId;
        }

        private sealed record Verification(YoloDatasetIndustrialIdentity Identity, C3DAcquisitionHold? Hold = null, string Detail = null);

        public static C3DAcquisitionPairingResult Evaluate(LabelingIntegrationReviewInbox inbox,
            IEnumerable<C3DAcquisitionMeasurement> measurements, C3DAcquisitionLimits limits)
        {
            ArgumentNullException.ThrowIfNull(inbox);
            ArgumentNullException.ThrowIfNull(measurements);
            var rows = measurements.Select((measurement, index) => new Row(index, measurement)).ToArray();
            var pairs = new List<C3DAcquisitionPair>();
            var quarantined = new List<C3DAcquisitionQuarantine>();
            void Hold(Row row, C3DAcquisitionHold reason, TimeSpan? skew = null, double? travel = null, string detail = null) =>
                quarantined.Add(new C3DAcquisitionQuarantine(row.Index, row.Measurement, reason, skew, travel, detail));

            if (limits == null || limits.MaxSkew < TimeSpan.Zero || !double.IsFinite(limits.MaxTravelMm) || limits.MaxTravelMm < 0
                || !IsSha256(limits.ClockSyncEvidenceSha256) || !IsSha256(limits.StageCalibrationEvidenceSha256))
            {
                foreach (Row row in rows) Hold(row, C3DAcquisitionHold.InvalidLimits);
                return new(limits, pairs.AsReadOnly(), quarantined.AsReadOnly());
            }

            // Count raw declarations first so a failed source check cannot make a duplicate trigger look unique.
            var reused = rows.Where(row => row.Measurement != null && row.Measurement.TransactionId != Guid.Empty)
                .GroupBy(row => row.Measurement.TransactionId)
                .Where(group => group.Select(row => row.TriggerId).Distinct(StringComparer.Ordinal).Skip(1).Any())
                .Select(group => group.Key).ToHashSet();

            foreach (var trigger in rows.GroupBy(row => row.TriggerId, StringComparer.Ordinal))
            {
                Row[] group = trigger.ToArray();
                C3DAcquisitionHold? groupHold = CheckGroup(trigger.Key, group, reused);
                if (groupHold is { } reason)
                {
                    foreach (Row row in group) Hold(row, reason);
                    continue;
                }

                Row rgb = group.Single(row => row.Measurement.Kind == C3DAcquisitionKind.Rgb);
                Row height = group.Single(row => row.Measurement.Kind == C3DAcquisitionKind.Height);
                Verification rgbInput = Verify(inbox, rgb.Measurement);
                Verification heightInput = Verify(inbox, height.Measurement);
                if (rgbInput.Hold.HasValue || heightInput.Hold.HasValue)
                {
                    Hold(rgb, rgbInput.Hold ?? C3DAcquisitionHold.InvalidCounterpart, detail: rgbInput.Detail);
                    Hold(height, heightInput.Hold ?? C3DAcquisitionHold.InvalidCounterpart, detail: heightInput.Detail);
                    continue;
                }

                bool sameClock = rgb.Measurement.ClockDomain == height.Measurement.ClockDomain;
                bool sameStage = rgb.Measurement.StageFrameId == height.Measurement.StageFrameId;
                TimeSpan? skew = sameClock ? (rgb.Measurement.AcquiredAt.Value - height.Measurement.AcquiredAt.Value).Duration() : null;
                double? travel = sameStage ? Distance(rgb.Measurement, height.Measurement) : null;
                C3DAcquisitionHold? pairHold = null;
                if (rgbInput.Identity != heightInput.Identity) pairHold = C3DAcquisitionHold.IndustrialIdentityMismatch;
                else if (!sameClock) pairHold = C3DAcquisitionHold.ClockDomainMismatch;
                else if (!sameStage) pairHold = C3DAcquisitionHold.StageFrameMismatch;
                else if (skew.Value > limits.MaxSkew) pairHold = C3DAcquisitionHold.SkewExceeded;
                else if (!double.IsFinite(travel.Value) || travel.Value > limits.MaxTravelMm) pairHold = C3DAcquisitionHold.StageTravelExceeded;

                if (pairHold is { } pairReason)
                {
                    double? finiteTravel = travel is double value && double.IsFinite(value) ? value : null;
                    foreach (Row row in group) Hold(row, pairReason, skew, finiteTravel);
                    continue;
                }

                pairs.Add(new C3DAcquisitionPair(rgb.Index, rgb.Measurement, height.Index, height.Measurement,
                    rgbInput.Identity, skew.Value, travel.Value));
            }

            return new(limits, pairs.AsReadOnly(), quarantined.OrderBy(row => row.InputIndex).ToList().AsReadOnly());
        }

        private static C3DAcquisitionHold? CheckGroup(string triggerId, Row[] group, HashSet<Guid> reused)
        {
            if (string.IsNullOrWhiteSpace(triggerId)) return C3DAcquisitionHold.MissingTrigger;
            if (group.Any(row => reused.Contains(row.Measurement.TransactionId))) return C3DAcquisitionHold.ReusedTransaction;
            if (group.Length == 1) return C3DAcquisitionHold.MissingCounterpart;
            if (group.Length > 2 || group[0].Measurement.Kind == group[1].Measurement.Kind)
                return C3DAcquisitionHold.DuplicateTrigger;
            if (group[0].Measurement.TransactionId == group[1].Measurement.TransactionId)
                return C3DAcquisitionHold.ReusedTransaction;
            if (!group.All(row => Enum.IsDefined(row.Measurement.Kind))) return C3DAcquisitionHold.InvalidMeasurement;
            return null;
        }

        private static Verification Verify(LabelingIntegrationReviewInbox inbox, C3DAcquisitionMeasurement measurement)
        {
            if (measurement.TransactionId == Guid.Empty || !IsSha256(measurement.SourceSha256)
                || string.IsNullOrWhiteSpace(measurement.ClockDomain) || !measurement.AcquiredAt.HasValue
                || string.IsNullOrWhiteSpace(measurement.StageFrameId) || !double.IsFinite(measurement.StageXmm)
                || !double.IsFinite(measurement.StageYmm) || !double.IsFinite(measurement.StageZmm))
                return new(null, C3DAcquisitionHold.InvalidMeasurement);

            try
            {
                string sha256;
                YoloDatasetIndustrialIdentity identity;
                if (measurement.Kind == C3DAcquisitionKind.Height)
                {
                    C3DReviewCandidate height = inbox.ReadC3D(measurement.TransactionId);
                    sha256 = height.Source.SourceSha256;
                    identity = height.IndustrialIdentity;
                }
                else
                {
                    LabelingIntegrationReviewInput rgb = LabelingIntegrationExchange.ReadReviewInput(
                        inbox.Configuration.ExchangeRoot, measurement.TransactionId, inbox.Configuration.ConsumerBuild);
                    IntegrationHandoffV2 handoff = rgb.Handoff;
                    if (handoff.Context.Modality != IntegrationInspectionModality.Ai
                        || handoff.Context.InputKind != IntegrationInspectionInputKind.Image)
                        return new(null, C3DAcquisitionHold.UnverifiedInput, "Expected an Ai/Image handoff.");
                    sha256 = rgb.SourceImage.Sha256;
                    identity = ResolveRgbIdentity(rgb.ExchangeRoot, handoff);
                }

                if (!string.Equals(measurement.SourceSha256, sha256, StringComparison.OrdinalIgnoreCase))
                    return new(null, C3DAcquisitionHold.SourceHashMismatch);
                if (identity == null)
                    return new(null, C3DAcquisitionHold.MissingIndustrialIdentity);
                return new(identity);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or ArgumentException or JsonException or Newtonsoft.Json.JsonException or IntegrationContractException)
            {
                return new(null, C3DAcquisitionHold.UnverifiedInput, error.Message);
            }
        }

        private static YoloDatasetIndustrialIdentity ResolveRgbIdentity(string exchangeRoot, IntegrationHandoffV2 handoff)
        {
            string transaction = LabelingIntegrationExchange.RequireContainedPath(exchangeRoot,
                Path.Combine(IntegrationTransactionLayout.TransactionsDirectoryName, handoff.TransactionId.ToString("D")));
            LabelingIntegrationExchange.RequireContainedPath(transaction, YoloDatasetSourceGroupService.FileName);
            string sourcePath = handoff.Context.Artifacts.Single(artifact => artifact.Role == IntegrationArtifactRoles.InspectionSource).RelativePath;
            var sidecar = YoloDatasetSourceGroupService.LoadForDatasetRoot(transaction);
            var resolution = YoloDatasetSourceGroupService.Resolve(sidecar, sourcePath);
            return resolution.IsKnown && resolution.IndustrialIdentity?.CaptureId == handoff.Context.AcquisitionId
                ? resolution.IndustrialIdentity
                : null;
        }

        private static bool IsSha256(string value) => value?.Length == 64 && value.All(Uri.IsHexDigit);

        private static double Distance(C3DAcquisitionMeasurement left, C3DAcquisitionMeasurement right) =>
            double.Hypot(double.Hypot(left.StageXmm - right.StageXmm, left.StageYmm - right.StageYmm), left.StageZmm - right.StageZmm);
    }
}
