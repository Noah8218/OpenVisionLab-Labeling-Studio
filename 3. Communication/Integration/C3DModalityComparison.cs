using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MvcVisionSystem._3._Communication.Integration
{
    /// <summary>RGB predictions are already mapped onto the eligible source grid, never screen coordinates.</summary>
    public sealed record C3DRgbGridBinding(Guid RgbTransaction, string RgbSha256, string CalibrationSha256);

    public sealed record C3DModalityCounts(string DefectCode, int BothDetected, int RgbOnlyDetected,
        int HeightOnlyDetected, int BothMissed, int BothFalseAlarms, int RgbOnlyFalseAlarms, int HeightOnlyFalseAlarms);

    // Error is a declared displacement on the registered grid. All outputs remain on the original truth grid.
    internal sealed record C3DFusionStep(double ErrorPixels, C3DPairedRun Rgb, C3DPairedRun Height,
        C3DPairedRun Fusion, IReadOnlyDictionary<Guid, C3DRgbGridBinding> Bindings);

    internal sealed record C3DModalityChange(string DefectCode, int GainedDetections, int LostDetections,
        int AddedFalseAlarms, int RemovedFalseAlarms);

    internal sealed record C3DFusionResult(double ErrorPixels, string RgbRun, string FusionRun,
        IReadOnlyList<C3DModalityCounts> RgbAndHeight, IReadOnlyList<C3DModalityChange> FusionVsRgb,
        IReadOnlyList<C3DModalityChange> FusionVsHeight, IReadOnlyList<C3DModalityChange> RgbVsZero,
        IReadOnlyList<C3DModalityChange> FusionVsZero);

    internal sealed record C3DFusionSweep(string EvaluationFingerprint, string HeightRun, int EligibleCaptures,
        IReadOnlyList<C3DFusionResult> Steps, string HoldReason);

    public sealed record C3DModalityComparison(string EvaluationFingerprint, string RgbRun, string HeightRun,
        int EligibleCaptures, IReadOnlyList<C3DModalityCounts> Counts, string HoldReason)
    {
        public bool CanCompare => HoldReason == null;

        /// <summary>Do not select a favorable subset when one of the planned pairs is missing.</summary>
        public static C3DModalityComparison Evaluate(LabelingIntegrationReviewInbox inbox,
            IEnumerable<C3DAcquisitionMeasurement> measurements, C3DAcquisitionLimits limits,
            C3DEvaluationPlan plan, C3DPairedRun rgb, C3DPairedRun height,
            IReadOnlyDictionary<Guid, C3DRgbGridBinding> rgbBindings) =>
            Compare(C3DAcquisitionPairing.Evaluate(inbox, measurements, limits), plan, rgb, height, rgbBindings);

        internal static C3DModalityComparison Compare(C3DAcquisitionPairingResult pairing,
            C3DEvaluationPlan plan, C3DPairedRun rgb, C3DPairedRun height,
            IReadOnlyDictionary<Guid, C3DRgbGridBinding> rgbBindings)
        {
            ArgumentNullException.ThrowIfNull(plan);
            C3DModalityComparison Hold(string reason) => new(plan.Fingerprint, rgb?.RunSha256, height?.RunSha256,
                0, Array.Empty<C3DModalityCounts>(), reason);

            string issue = Validate(pairing, plan, rgb, height, rgbBindings);
            if (issue != null) return Hold(issue);
            var left = Score(plan, rgb);
            var right = Score(plan, height);
            if (left.Included == 0) return Hold("No eligible captures.");
            return new(plan.Fingerprint, rgb.RunSha256, height.RunSha256, left.Included, CountEvents(plan, left, right), null);
        }

        /// <summary>Compare all prescribed offsets or none. The height baseline is invariant under RGB displacement.</summary>
        internal static C3DFusionSweep CompareFusion(C3DAcquisitionPairingResult pairing, C3DEvaluationPlan plan,
            IReadOnlyList<double> plannedPixels, IReadOnlyList<C3DFusionStep> steps)
        {
            C3DFusionSweep Hold(string reason) => new(plan?.Fingerprint, null, 0, [], reason);
            if (plan == null || plannedPixels is not { Count: >= 2 } || plannedPixels[0] != 0
                || steps?.Count != plannedPixels.Count)
                return Hold("A complete sweep starting at zero is required.");

            var runs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<C3DFusionResult>(steps.Count);
            Outcomes height = null, rgbZero = null, fusionZero = null;
            try
            {
                for (int i = 0; i < steps.Count; i++)
                {
                    var step = steps[i];
                    if (step == null || !double.IsFinite(step.ErrorPixels) || step.ErrorPixels != plannedPixels[i]
                        || (i > 0 && step.ErrorPixels <= plannedPixels[i - 1]))
                        return Hold("Missing, duplicate or out-of-order displacement.");
                    string issue = Validate(pairing, plan, step.Rgb, step.Height, step.Bindings);
                    if (issue != null) return Hold(issue);
                    if (i == 0) runs.Add(step.Height.RunSha256);
                    else if (!SameHeight(steps[0].Height, step.Height))
                        return Hold("The height baseline changed.");
                    if (!Ready(plan, step.Fusion) || !runs.Add(step.Rgb.RunSha256) || !runs.Add(step.Fusion.RunSha256))
                        return Hold("Each displacement requires distinct complete RGB and fusion runs.");

                    height ??= Score(plan, step.Height);
                    if (height.Included == 0) return Hold("No eligible captures.");
                    var rgb = Score(plan, step.Rgb);
                    var fusion = Score(plan, step.Fusion);
                    rgbZero ??= rgb;
                    fusionZero ??= fusion;
                    rows.Add(new(step.ErrorPixels, step.Rgb.RunSha256, step.Fusion.RunSha256,
                        CountEvents(plan, rgb, height), Change(rgb, fusion), Change(height, fusion),
                        Change(rgbZero, rgb), Change(fusionZero, fusion)));
                }
            }
            catch (InvalidDataException error) { return Hold(error.Message); }
            return new(plan.Fingerprint, steps[0].Height.RunSha256, height.Included, rows.AsReadOnly(), null);

            C3DModalityChange[] Change(Outcomes before, Outcomes after) =>
                CountEvents(plan, before, after).Select(c => new C3DModalityChange(c.DefectCode, c.HeightOnlyDetected,
                    c.RgbOnlyDetected, c.HeightOnlyFalseAlarms, c.RgbOnlyFalseAlarms)).ToArray();
        }

        private static bool SameHeight(C3DPairedRun baseline, C3DPairedRun run)
        {
            if (!string.Equals(baseline.RunSha256, run.RunSha256, StringComparison.OrdinalIgnoreCase)
                || baseline.Predictions.Count != run.Predictions.Count) return false;
            foreach (var (id, expected) in baseline.Predictions)
            {
                if (!run.Predictions.TryGetValue(id, out var actual) || actual?.Length != expected.Length) return false;
                for (int i = 0; i < expected.Length; i++)
                    if (actual[i]?.Cells == null || actual[i].DefectCode != expected[i].DefectCode
                        || !expected[i].Cells.SequenceEqual(actual[i].Cells)) return false;
            }
            return true;
        }

        private static bool Ready(C3DEvaluationPlan plan, C3DPairedRun run) => run?.HasCompletePredictions == true
            && run.Predictions != null && run.EvaluationFingerprint == plan.Fingerprint
            && run.RunSha256?.Length == 64 && run.RunSha256.All(Uri.IsHexDigit);

        private static string Validate(C3DAcquisitionPairingResult pairing, C3DEvaluationPlan plan, C3DPairedRun rgb,
            C3DPairedRun height, IReadOnlyDictionary<Guid, C3DRgbGridBinding> rgbBindings)
        {
            if (!plan.CanEvaluate || plan.EventIouThreshold is null)
                return "Evaluation plan or event threshold unavailable.";
            if (pairing == null || pairing.Quarantined is not { Count: 0 } || pairing.Pairs is not { Count: > 0 }
                || pairing.Pairs.Count != plan.Judgments.Count || rgbBindings?.Count != plan.Judgments.Count)
                return "Incomplete synchronized acquisition set.";
            if (!Ready(plan, rgb) || !Ready(plan, height) || string.Equals(rgb.RunSha256, height.RunSha256, StringComparison.OrdinalIgnoreCase))
                return "Distinct complete runs on the same evaluation split are required.";

            var pairs = new Dictionary<Guid, C3DAcquisitionPair>();
            var rgbIds = new HashSet<Guid>();
            foreach (var pair in pairing.Pairs)
                if (pair?.Height == null || pair.Rgb == null || pair.Identity == null
                    || !pairs.TryAdd(pair.Height.TransactionId, pair) || !rgbIds.Add(pair.Rgb.TransactionId))
                    return "Reused acquisition.";
            foreach (var judgment in plan.Judgments)
            {
                var source = judgment.Source;
                Guid id = source.TransactionId;
                if (!pairs.TryGetValue(id, out var pair) || !rgbBindings.TryGetValue(id, out var binding) || binding == null
                    || pair.Identity.LotId != source.LotId || pair.Identity.SpecimenId != source.SpecimenId
                    || pair.Identity.PartId != source.PartId || pair.Identity.CaptureId != source.CaptureId
                    || !string.Equals(pair.Height.SourceSha256, source.SourceSha256, StringComparison.OrdinalIgnoreCase)
                    || pair.Rgb.TransactionId != binding.RgbTransaction
                    || !string.Equals(pair.Rgb.SourceSha256, binding.RgbSha256, StringComparison.OrdinalIgnoreCase)
                    || !plan.MatchesCalibration(id, binding.CalibrationSha256))
                    return "Capture, source or calibration mismatch.";
            }

            return null;
        }

        private static Outcomes Score(C3DEvaluationPlan plan, C3DPairedRun run)
        {
            var result = new Outcomes();
            C3DInspectionScore.Evaluate(plan, run.Predictions, capture =>
            {
                if (!capture.Included) return;
                result.Included++;
                foreach (var item in capture.Events)
                    result.Events.Add((capture.Truth.Source.TransactionId, item.Code, item.Row, item.Column), item.Matched);
            }, (id, prediction) => result.Errors[id, prediction.DefectCode].Add(prediction.Cells));
            return result;
        }

        private static IReadOnlyList<C3DModalityCounts> CountEvents(C3DEvaluationPlan plan, Outcomes left, Outcomes right)
        {
            var rows = new List<C3DModalityCounts>();
            foreach (string code in plan.DefectCodes.Order(StringComparer.Ordinal))
            {
                int both = 0, rgbOnly = 0, heightOnly = 0, missed = 0;
                foreach (var (key, detected) in left.Events)
                {
                    if (key.Code != code) continue;
                    if (right.Events[key])
                    {
                        if (detected) both++;
                        else heightOnly++;
                    }
                    else if (detected) rgbOnly++;
                    else missed++;
                }

                int commonFalse = 0, rgbFalse = 0, heightFalse = 0;
                foreach (var judgment in plan.Judgments)
                {
                    Guid id = judgment.Source.TransactionId;
                    var first = left.Errors[id, code];
                    var second = right.Errors[id, code];
                    rgbFalse += first.Count;
                    heightFalse += second.Count;
                    commonFalse += SharedErrors(first, second, plan.EventIouThreshold.Value);
                }
                rows.Add(new(code, both, rgbOnly, heightOnly, missed, commonFalse, rgbFalse - commonFalse, heightFalse - commonFalse));
            }
            return rows.AsReadOnly();
        }

        private sealed class Outcomes
        {
            internal int Included;
            internal readonly Dictionary<(Guid Id, string Code, int Row, int Column), bool> Events = new();
            internal readonly FalseAlarms Errors = new();
        }

        private sealed class FalseAlarms
        {
            private readonly Dictionary<(Guid, string), List<IReadOnlyList<(int Row, int Column)>>> groups = new();
            internal List<IReadOnlyList<(int Row, int Column)>> this[Guid id, string code]
            {
                get
                {
                    if (!groups.TryGetValue((id, code), out var items))
                        groups[(id, code)] = items = new();
                    return items;
                }
            }
        }

        private static int SharedErrors(List<IReadOnlyList<(int Row, int Column)>> first,
            List<IReadOnlyList<(int Row, int Column)>> second, double threshold)
        {
            if (first.Count == 0 || second.Count == 0) return 0;
            var matches = new List<SegmentationMaskComparisonService.ComponentMatch>();
            for (int i = 0; i < first.Count; i++)
            {
                var cells = first[i].ToHashSet();
                for (int j = 0; j < second.Count; j++)
                {
                    int intersection = second[j].Count(cells.Contains);
                    double iou = intersection / ((double)cells.Count + second[j].Count - intersection);
                    if (iou >= threshold) matches.Add(new(i, j, iou));
                }
            }
            return SegmentationMaskComparisonService.CountComponentMatches(matches);
        }
    }
}
