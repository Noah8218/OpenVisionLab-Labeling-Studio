using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed record C3DEvaluationComparison(IReadOnlyList<string> Reasons)
    {
        public bool CanCompare => Reasons.Count == 0;
    }

    /// <summary>Verified evaluation inputs only. An evaluator hash and calibration references are caller declarations.</summary>
    public sealed class C3DEvaluationPlan
    {
        private readonly IReadOnlyDictionary<Guid, C3DReviewDatasetEntry> selected;
        private readonly FrozenDictionary<string, double> boundaryTolerances;
        private readonly string exclusionsSha256;

        public string DatasetVersionId { get; }
        public string TruthVersionId { get; }
        public string Split { get; }
        public string ClassContractSha256 { get; }
        public string EvaluatorCodeSha256 { get; }
        public double? EventIouThreshold { get; }
        public string Fingerprint { get; }
        public IReadOnlyList<C3DTruthJudgment> Judgments { get; }
        public IReadOnlySet<(Guid TransactionId, int Row, int Column)> EligibleCells { get; }
        public IReadOnlySet<string> DefectCodes { get; }
        public IReadOnlyList<string> Issues { get; }
        public bool CanEvaluate => Issues.Count == 0;

        internal bool MatchesCalibration(Guid transactionId, string sha256) =>
            selected.TryGetValue(transactionId, out var entry) && entry.Sample.CalibrationSha256 is string pin
            && pin.Equals(sha256, StringComparison.OrdinalIgnoreCase);

        internal string GridKey(Guid transactionId) => selected[transactionId].Sample.GridKey;

        internal double BoundaryTolerance(string code) => boundaryTolerances[code];

        internal (double? Column, double? Row) VerifiedPitchMm(Guid transactionId, string calibrationSha256)
        {
            var sample = selected[transactionId].Sample;
            if (sample.Unit != "mm" || !MatchesCalibration(transactionId, calibrationSha256))
                return (null, null);
            return (sample.ColumnPitch, sample.RowPitch);
        }

        /// <summary>Load A09 and E01 receipts without updating them. Event matching is opt-in and uses grid components only.</summary>
        public static C3DEvaluationPlan Prepare(LabelingIntegrationReviewInbox inbox, string datasetVersionId,
            string truthVersionId, string split, IReadOnlyList<string> orderedClassNames, string evaluatorCodeSha256,
            IReadOnlyCollection<(Guid TransactionId, int Row, int Column)> excludedCells = null, double? eventIouThreshold = null)
        {
            if (split is not ("valid" or "test"))
                throw new InvalidDataException("C3D evaluation requires a valid or test split.");
            if (evaluatorCodeSha256?.Length != 64 || !evaluatorCodeSha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("The evaluator code requires a SHA-256 digest.");
            if (eventIouThreshold is double threshold && (!double.IsFinite(threshold) || threshold <= 0 || threshold > 1))
                throw new InvalidDataException("The event IoU threshold must be finite and in (0, 1].");

            var dataset = C3DReviewDatasetVersion.Load(inbox, datasetVersionId);
            return new C3DEvaluationPlan(inbox, dataset, truthVersionId, split, orderedClassNames, evaluatorCodeSha256, excludedCells, eventIouThreshold);
        }

        private C3DEvaluationPlan(LabelingIntegrationReviewInbox inbox, C3DReviewDatasetVersion dataset, string truthVersionId, string split,
            IReadOnlyList<string> orderedClassNames, string evaluatorCodeSha256,
            IReadOnlyCollection<(Guid TransactionId, int Row, int Column)> excludedCells, double? eventIouThreshold)
        {
            selected = dataset.Entries.Where(entry => entry.Sample.Split == split).ToDictionary(entry => entry.TransactionId);
            bool frameMismatch = false;
            // Compare the live frame during truth verification without reading each height map a second time.
            var truth = C3DTruthStandard.Load(inbox, truthVersionId, source =>
            {
                if (!selected.TryGetValue(source.TransactionId, out var entry))
                    return;
                frameMismatch |= !MatchesFrame(source, entry.Sample);
            });

            DatasetVersionId = dataset.VersionId;
            TruthVersionId = truth.VersionId;
            Split = split;
            EvaluatorCodeSha256 = evaluatorCodeSha256.ToLowerInvariant();
            EventIouThreshold = eventIouThreshold;
            var issues = new List<string>();
            if (dataset.Recipe != truth.Recipe || dataset.LabelBookSha256 != truth.LabelBookSha256)
                issues.Add("LabelBook");
            var book = IndustrialLabelBookService.LoadPinned(IndustrialLabelBookService.GetRecipeDirectory(truth.Recipe), truth.LabelBookSha256);
            ClassContractSha256 = RecipeDatasetVersionService.ComputeClassContractSha256(orderedClassNames);
            if (book.ClassContractSha256 != ClassContractSha256)
                issues.Add("ClassOrder");
            boundaryTolerances = truth.Rules.Where(rule => rule.Scope == "defect")
                .ToFrozenDictionary(rule => rule.ClassCode, rule => rule.BoundaryToleranceCells, StringComparer.Ordinal);
            DefectCodes = boundaryTolerances.Keys.ToFrozenSet(StringComparer.Ordinal);

            if (frameMismatch)
                issues.Add("CoordinateFrame");
            if (dataset.UnassignedSplitCount != 0)
                issues.Add("UnassignedSplit");
            if (selected.Count == 0)
                issues.Add("EmptySplit");
            if (selected.Values.Any(e => e.Sample.CalibrationSha256 is not { Length: 64 } pin || !pin.All(Uri.IsHexDigit)))
                issues.Add("UnknownCalibration");

            var judgments = truth.Judgments.Where(judgment => selected.ContainsKey(judgment.Source.TransactionId)).ToArray();
            if (judgments.Length != selected.Count || judgments.Any(judgment => !Matches(judgment.Source, selected[judgment.Source.TransactionId])))
                issues.Add("TruthCoverage");
            Judgments = Array.AsReadOnly(judgments);
            var eligible = new HashSet<(Guid TransactionId, int Row, int Column)>();
            foreach (var judgment in judgments.Where(item => item.PartDisposition is "normal" or "defect"))
            {
                foreach (var cell in judgment.Cells.Where(item => item.Disposition is C3DCellDisposition.Normal or C3DCellDisposition.Defect))
                    eligible.Add((judgment.Source.TransactionId, cell.Row, cell.Column));
            }

            var exclusions = excludedCells?.Distinct().OrderBy(cell => cell.TransactionId)
                .ThenBy(cell => cell.Row).ThenBy(cell => cell.Column).ToArray() ?? Array.Empty<(Guid TransactionId, int Row, int Column)>();
            foreach (var cell in exclusions)
            {
                if (!eligible.Remove(cell))
                    throw new InvalidDataException("An additional exclusion must identify an eligible truth cell in this split.");
            }
            // A defective capture without any remaining defect location is excluded by part and event scoring.
            foreach (var judgment in judgments.Where(item => item.PartDisposition == "defect"))
            {
                Guid id = judgment.Source.TransactionId;
                if (judgment.Cells.Any(cell => cell.Disposition == C3DCellDisposition.Defect && eligible.Contains((id, cell.Row, cell.Column))))
                    continue;
                foreach (var cell in judgment.Cells)
                    eligible.Remove((id, cell.Row, cell.Column));
            }
            EligibleCells = eligible.ToFrozenSet();
            if (eligible.Count == 0)
                issues.Add("NoEligibleCells");
            Issues = issues.AsReadOnly();
            exclusionsSha256 = Digest(exclusions.Select(cell => new { cell.TransactionId, cell.Row, cell.Column }));
            Fingerprint = Digest(new
            {
                Schema = "c3d-evaluation-v1", DatasetVersionId, TruthVersionId, Split, ClassContractSha256,
                EvaluatorCodeSha256, exclusionsSha256, EventIouThreshold,
                EventRule = EventIouThreshold.HasValue ? "four-connected-same-defect-code" : null,
                Transactions = selected.Keys.OrderBy(id => id)
            });
        }

        public C3DEvaluationComparison Compare(C3DEvaluationPlan other)
        {
            ArgumentNullException.ThrowIfNull(other);
            var reasons = Issues.Union(other.Issues, StringComparer.Ordinal).ToList();
            if (TruthVersionId != other.TruthVersionId)
                reasons.Add("TruthVersion");
            if (Split != other.Split)
                reasons.Add("Split");
            if (selected.Count != other.selected.Count || selected.Keys.Any(id => !other.selected.ContainsKey(id)))
                reasons.Add("Membership");
            if (selected.Any(pair => other.selected.TryGetValue(pair.Key, out var entry)
                && pair.Value.Sample.CalibrationSha256 != entry.Sample.CalibrationSha256))
                reasons.Add("Calibration");
            if (DatasetVersionId != other.DatasetVersionId && !reasons.Any(reason => reason is "Split" or "Membership" or "Calibration"))
                reasons.Add("DatasetVersion");
            if (ClassContractSha256 != other.ClassContractSha256 && !reasons.Contains("ClassOrder"))
                reasons.Add("ClassOrder");
            if (EvaluatorCodeSha256 != other.EvaluatorCodeSha256)
                reasons.Add("EvaluatorCode");
            if (exclusionsSha256 != other.exclusionsSha256)
                reasons.Add("ExcludedCells");
            if (EventIouThreshold != other.EventIouThreshold)
                reasons.Add("EventIoU");
            return new C3DEvaluationComparison(reasons.AsReadOnly());
        }

        internal static bool MatchesFrame(C3DReviewSourceIdentity source, C3DReviewDatasetSample sample) =>
            source.FrameId == sample.FrameId && source.Unit == sample.Unit && source.CoordinateConvention == sample.CoordinateConvention
            && source.OriginX == sample.OriginX && source.OriginY == sample.OriginY
            && source.ColumnPitch == sample.ColumnPitch && source.RowPitch == sample.RowPitch;

        internal static bool Matches(C3DTruthSource source, C3DReviewDatasetEntry entry)
        {
            var sample = entry.Sample;
            return source.SourceSha256 == entry.SourceSha256 && source.Width == sample.Width && source.Height == sample.Height
                && source.LotId == sample.LotId && source.SpecimenId == sample.SpecimenId
                && source.PartId == sample.PartId && source.CaptureId == sample.CaptureId;
        }

        private static string Digest<T>(T value) =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value))).ToLowerInvariant();
    }
}
