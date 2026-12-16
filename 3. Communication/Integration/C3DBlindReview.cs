using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed record C3DBlindAssignment(string ReviewerId, string Recipe, string LabelBookSha256,
        string CriteriaSha256, IReadOnlyList<C3DTruthRule> Rules, IReadOnlyList<C3DTruthSource> Sources);

    public sealed record C3DBlindSample(C3DHeightGridInput Grid, string CalibrationSha256, string FrameId,
        string Unit, string CoordinateConvention, double OriginX, double OriginY, double ColumnPitch, double RowPitch);

    public sealed record C3DBlindComparison(int MatchedParts, int ComparedParts, long MatchedCells, long ComparedCells)
    {
        public double? PartFraction => ComparedParts == 0 ? null : (double)MatchedParts / ComparedParts;
        public double? CellFraction => ComparedCells == 0 ? null : (double)MatchedCells / ComparedCells;
    }

    public sealed record C3DBlindResult(string VersionId, string DatasetVersionId, string CriteriaVersionId,
        C3DTruthStandard First, IReadOnlyList<Guid> FirstOrder, C3DTruthStandard Second, IReadOnlyList<Guid> SecondOrder,
        C3DTruthStandard Final, C3DBlindComparison Agreement, C3DTruthStandard Expert,
        C3DBlindComparison FirstAccuracy, C3DBlindComparison SecondAccuracy, C3DBlindComparison FinalAccuracy);

    /// <summary>Local coordinator. Give each reviewer only their assignment and raw samples.
    /// Reviewer IDs, independence, calibration and evidence provenance are caller declarations.</summary>
    public sealed class C3DBlindReview
    {
        private const string Prefix = "c3d-blind-v1-";
        private const string SubmissionInProgress = "";
        private sealed record Receipt(string Dataset, string Criteria, string First, Guid[] FirstOrder,
            string Second, Guid[] SecondOrder, string Final, string Expert);

        private readonly LabelingIntegrationReviewInbox inbox;
        private readonly C3DReviewDatasetVersion dataset;
        private readonly Dictionary<Guid, C3DReviewDatasetEntry> entries;
        private readonly C3DTruthStandard criteria;
        private readonly C3DTruthSource[] sources;
        private string firstVersion;
        private string secondVersion;

        private C3DBlindReview(LabelingIntegrationReviewInbox inbox, string datasetVersionId, string criteriaVersionId)
        {
            this.inbox = inbox;
            dataset = C3DReviewDatasetVersion.Load(inbox, datasetVersionId);
            entries = dataset.Entries.ToDictionary(entry => entry.TransactionId);
            if (entries.Values.Any(entry => entry.Sample.CalibrationSha256 is not { Length: 64 } pin || !pin.All(Uri.IsHexDigit)))
                throw new InvalidDataException("Each blind sample requires a pinned calibration reference.");
            criteria = C3DTruthStandard.Load(inbox, criteriaVersionId, CheckFrame);
            sources = criteria.Judgments.Select(item => item.Source).ToArray();
            if (dataset.Recipe != criteria.Recipe || dataset.LabelBookSha256 != criteria.LabelBookSha256
                || sources.Length != entries.Count || sources.Any(source => !C3DEvaluationPlan.Matches(source, entries[source.TransactionId])))
                throw new InvalidDataException("Blind review requires the same captures, recipe and Label Book as the criteria.");
        }

        public C3DBlindAssignment First { get; private set; }
        public C3DBlindAssignment Second { get; private set; }

        public static C3DBlindReview Prepare(LabelingIntegrationReviewInbox inbox, string datasetVersionId,
            string criteriaVersionId, string firstReviewer, string secondReviewer)
        {
            RequireDistinct(firstReviewer, secondReviewer);
            var review = new C3DBlindReview(inbox, datasetVersionId, criteriaVersionId);
            review.First = review.Assign(firstReviewer);
            review.Second = review.Assign(secondReviewer);
            return review;
        }

        public C3DBlindSample ReadSample(C3DTruthSource source)
        {
            if (source == null || !entries.TryGetValue(source.TransactionId, out var entry) || !sources.Contains(source))
                throw new InvalidDataException("The sample is outside this blind review.");
            var candidate = inbox.ReadC3D(source.TransactionId);
            if (source != C3DTruthSource.From(candidate))
                throw new InvalidDataException("The blind source has changed.");
            CheckFrame(C3DReviewSourceIdentity.From(candidate, dataset.Recipe));
            var sample = entry.Sample;
            return new C3DBlindSample(candidate.Source, sample.CalibrationSha256, sample.FrameId, sample.Unit,
                sample.CoordinateConvention, sample.OriginX, sample.OriginY, sample.ColumnPitch, sample.RowPitch);
        }

        public string Submit(C3DBlindAssignment assignment, IReadOnlyList<C3DTruthJudgment> judgments)
        {
            bool first = ReferenceEquals(assignment, First);
            ref string slot = ref (first ? ref firstVersion : ref secondVersion);
            if ((!first && !ReferenceEquals(assignment, Second))
                || Interlocked.CompareExchange(ref slot, SubmissionInProgress, null) != null)
                throw new InvalidDataException("Unknown or already submitted blind assignment.");
            try
            {
                if (judgments == null || !judgments.Select(item => item?.Source).SequenceEqual(assignment.Sources)
                    || judgments.Any(item => item.ExpertId != assignment.ReviewerId))
                    throw new InvalidDataException("Reviewer, source and order must match the assignment.");
                string version = Record(judgments).VersionId;
                Volatile.Write(ref slot, version);
                return version;
            }
            catch
            {
                Volatile.Write(ref slot, null);
                throw;
            }
        }

        public (C3DTruthStandard First, C3DTruthStandard Second) OpenPair()
        {
            string first = Volatile.Read(ref firstVersion);
            string second = Volatile.Read(ref secondVersion);
            if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second))
                throw new InvalidDataException("Both blind reviews are required before adjudication.");
            return (Read(first), Read(second));
        }

        public C3DBlindResult Adjudicate(IReadOnlyList<C3DTruthJudgment> decisions, string expertVersionId = null)
        {
            var (first, second) = OpenPair();
            if (decisions == null || !decisions.Select(item => item?.Source).OrderBy(source => source?.TransactionId).SequenceEqual(sources))
                throw new InvalidDataException("Adjudication requires the exact assigned sources.");
            var expert = CheckRoles(first, second, decisions, expertVersionId);
            var final = Record(decisions);
            var receipt = new Receipt(dataset.VersionId, criteria.VersionId, firstVersion, Order(First),
                secondVersion, Order(Second), final.VersionId, expertVersionId);
            var snapshot = new LabelingIntegrationFileSnapshot(JsonSerializer.SerializeToUtf8Bytes(receipt));
            string versionId = Prefix + snapshot.Sha256.ToLowerInvariant();
            string path = ReceiptPath(inbox, versionId);
            try
            {
                AnnotationFilePersistence.WriteAtomically(path, snapshot.WriteNew, overwriteExisting: false);
            }
            catch (IOException error) when (File.Exists(path))
            {
                if (!snapshot.MatchesFile(path))
                    throw new InvalidDataException("The existing blind receipt differs from its version.", error);
            }
            return Result(versionId, receipt, first, second, final, expert);

            static Guid[] Order(C3DBlindAssignment assignment) => assignment.Sources.Select(source => source.TransactionId).ToArray();
        }

        public static C3DBlindResult Load(LabelingIntegrationReviewInbox inbox, string versionId)
        {
            if (versionId == null || !versionId.StartsWith(Prefix, StringComparison.Ordinal)
                || versionId.Length != Prefix.Length + 64 || !versionId[Prefix.Length..].All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid blind review version.");
            var snapshot = LabelingIntegrationFileSnapshot.Read(ReceiptPath(inbox, versionId));
            if (versionId != Prefix + snapshot.Sha256.ToLowerInvariant())
                throw new InvalidDataException("The blind receipt differs from its version.");
            var receipt = JsonSerializer.Deserialize<Receipt>(snapshot.GetBytes());
            if (receipt == null || !snapshot.GetBytes().AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt)))
                throw new InvalidDataException("Invalid blind receipt.");
            var review = new C3DBlindReview(inbox, receipt.Dataset, receipt.Criteria);
            if (!ValidOrder(receipt.FirstOrder) || !ValidOrder(receipt.SecondOrder))
                throw new InvalidDataException("Invalid blind assignment order.");
            var first = review.Read(receipt.First);
            var second = review.Read(receipt.Second);
            var final = review.Read(receipt.Final);
            var expert = review.CheckRoles(first, second, final.Judgments, receipt.Expert);
            return Result(versionId, receipt, first, second, final, expert);

            bool ValidOrder(Guid[] order) => order != null && order.Order().SequenceEqual(review.sources.Select(source => source.TransactionId));
        }

        private C3DBlindAssignment Assign(string reviewer)
        {
            var order = sources.ToArray();
            RandomNumberGenerator.Shuffle(order.AsSpan());
            return new C3DBlindAssignment(reviewer, dataset.Recipe, dataset.LabelBookSha256, criteria.CriteriaSha256,
                criteria.Rules, Array.AsReadOnly(order));
        }

        private void CheckFrame(C3DReviewSourceIdentity source)
        {
            if (!entries.TryGetValue(source.TransactionId, out var entry) || !C3DEvaluationPlan.MatchesFrame(source, entry.Sample))
                throw new InvalidDataException("The capture or coordinate frame differs from the dataset.");
        }

        private C3DTruthStandard Record(IReadOnlyList<C3DTruthJudgment> judgments)
        {
            CheckParts(judgments);
            return C3DTruthStandard.Record(inbox, dataset.Recipe, dataset.LabelBookSha256, criteria.Rules, judgments);
        }

        private C3DTruthStandard Read(string versionId)
        {
            var standard = C3DTruthStandard.Load(inbox, versionId, CheckFrame);
            if (standard.CriteriaSha256 != criteria.CriteriaSha256
                || !standard.Judgments.Select(item => item.Source).SequenceEqual(sources))
                throw new InvalidDataException("The criteria or source set differs from the blind assignment.");
            CheckParts(standard.Judgments);
            return standard;
        }

        private static void CheckParts(IReadOnlyList<C3DTruthJudgment> judgments)
        {
            foreach (var part in judgments.Where(j => j.PartDisposition is "normal" or "defect")
                .GroupBy(j => (j.Source.LotId, j.Source.SpecimenId, j.Source.PartId)))
            {
                if (part.Select(j => (j.PartCode, j.PartDisposition)).Distinct().Skip(1).Any())
                    throw new InvalidDataException("Conflicting part judgments across captures.");
            }
        }

        private C3DTruthStandard CheckRoles(C3DTruthStandard first, C3DTruthStandard second,
            IReadOnlyList<C3DTruthJudgment> decisions, string expertVersionId)
        {
            string[] ids = { Reviewer(first.Judgments), Reviewer(second.Judgments), Reviewer(decisions) };
            RequireDistinct(ids);
            if (decisions.Any(item => string.IsNullOrWhiteSpace(item.PartReason)))
                throw new InvalidDataException("Each adjudication requires an explicit reason.");
            if (expertVersionId == null)
                return null;
            var expert = Read(expertVersionId);
            if (expert.Judgments.Any(item => ids.Any(id => id.Trim().Equals(item.ExpertId.Trim(), StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("Expert accuracy requires a separate reviewer.");
            return expert;

            static string Reviewer(IReadOnlyList<C3DTruthJudgment> items) =>
                items.All(item => item.ExpertId == items[0].ExpertId) ? items[0].ExpertId : null;
        }

        private static void RequireDistinct(params string[] ids)
        {
            if (ids.Any(string.IsNullOrWhiteSpace) || ids.Select(id => id.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Length)
                throw new InvalidDataException("Distinct reviewer identities are required.");
        }

        private static C3DBlindResult Result(string id, Receipt receipt, C3DTruthStandard first, C3DTruthStandard second,
            C3DTruthStandard final, C3DTruthStandard expert) =>
            new(id, receipt.Dataset, receipt.Criteria, first, Array.AsReadOnly(receipt.FirstOrder), second, Array.AsReadOnly(receipt.SecondOrder),
                final, Compare(first, second), expert, Compare(first, expert), Compare(second, expert), Compare(final, expert));

        internal static C3DBlindComparison Compare(C3DTruthStandard left, C3DTruthStandard right)
        {
            if (right == null)
                return null;
            int matchedParts = 0;
            var parts = new HashSet<(string Lot, string Specimen, string Part)>();
            long matchedCells = 0, cells = 0;
            // E01 sorts both sets by transaction. Unmarked locations never supply a negative label.
            foreach (var (a, b) in left.Judgments.Zip(right.Judgments))
            {
                if (a.PartDisposition is not ("defect" or "normal") || b.PartDisposition is not ("defect" or "normal"))
                    continue;
                if (parts.Add((a.Source.LotId, a.Source.SpecimenId, a.Source.PartId))
                    && a.PartCode == b.PartCode && a.PartDisposition == b.PartDisposition)
                    matchedParts++;
                if (a.DefectLocation == C3DDefectLocation.Unknown || b.DefectLocation == C3DDefectLocation.Unknown)
                    continue;
                foreach (var (x, y) in Explicit(a).Join(Explicit(b), x => (x.Row, x.Column), y => (y.Row, y.Column), (x, y) => (x, y)))
                {
                    cells++;
                    if (x.Disposition == y.Disposition && x.DefectCode == y.DefectCode)
                        matchedCells++;
                }
            }
            return new C3DBlindComparison(matchedParts, parts.Count, matchedCells, cells);

            static IEnumerable<C3DCellReview> Explicit(C3DTruthJudgment judgment) =>
                judgment.Cells.Where(cell => cell.Disposition is C3DCellDisposition.Normal or C3DCellDisposition.Defect);
        }

        private static string ReceiptPath(LabelingIntegrationReviewInbox inbox, string id) =>
            LabelingIntegrationExchange.RequireContainedPath(inbox.Configuration.WorkspaceRoot, $"c3d-reviews/blind.versions/{id}.json");
    }
}
