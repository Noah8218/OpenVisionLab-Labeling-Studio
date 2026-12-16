using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace MvcVisionSystem._3._Communication.Integration
{
    public enum C3DFailureCause { InsufficientData, LabelError, SensorFault, ModelLimitation }
    public enum C3DFailureAction { CollectData, ReviewTrainingCandidate, ReviewLabel, LabelRevisionLinked, Recapture, ReviewModel }

    /// <summary>Local investigation of a retained miss. A candidate reference is for human review only.</summary>
    public sealed record C3DFailureReview(
        C3DFailureCause Cause, string Reason, string CauseEvidenceSha256, C3DFailureAction Action,
        string ReportSha256, int CaptureNumber, int EventNumber, string ModelSha256,
        string TruthVersionId, string TruthEvidenceSha256, int Row, int Column, string DefectCode,
        string DatasetVersionId, C3DReviewDatasetEntry TestCapture,
        string LinkedDatasetVersionId, C3DReviewDatasetEntry LinkedCapture)
    {
        public static C3DFailureReview Investigate(LabelingIntegrationReviewInbox inbox,
            ReadOnlySpan<byte> report, int captureNumber, int eventNumber, string modelSha256, C3DEvaluationPlan test,
            C3DOperatingPoint leftPoint, C3DScoredRun left, C3DOperatingPoint rightPoint, C3DScoredRun right,
            C3DFailureCause cause, string reason, string causeEvidenceSha256,
            string linkedDatasetVersionId = null, Guid? trainingCandidate = null)
        {
            if (string.IsNullOrWhiteSpace(reason) || causeEvidenceSha256?.Length != 64 || !causeEvidenceSha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("A failure review requires a reason and an evidence digest.");

            var miss = C3DCaseExport.ReplayMiss(report, captureNumber, eventNumber, modelSha256, test, leftPoint, left, rightPoint, right);
            var dataset = C3DReviewDatasetVersion.Load(inbox, test.DatasetVersionId);
            var source = miss.Judgment.Source;
            var original = Find(dataset, source.TransactionId);
            if (original.Sample.Split != "test" || !C3DEvaluationPlan.Matches(source, original))
                throw new InvalidDataException("The original miss must belong to the retained test split.");
            var book = IndustrialLabelBookService.LoadPinned(IndustrialLabelBookService.GetRecipeDirectory(dataset.Recipe), dataset.LabelBookSha256);
            var saved = ReadSaved(inbox, dataset.Recipe, book, original);
            if (saved.Revision.Source.HandoffSha256 != source.HandoffSha256)
                throw new InvalidDataException("The retained test handoff changed.");

            C3DFailureAction action = (cause, linkedDatasetVersionId, trainingCandidate) switch
            {
                (C3DFailureCause.SensorFault, null, null) => C3DFailureAction.Recapture,
                (C3DFailureCause.ModelLimitation, null, null) => C3DFailureAction.ReviewModel,
                (C3DFailureCause.InsufficientData, null, null) => C3DFailureAction.CollectData,
                (C3DFailureCause.InsufficientData, not null, not null) => C3DFailureAction.ReviewTrainingCandidate,
                (C3DFailureCause.LabelError, null, null) => C3DFailureAction.ReviewLabel,
                (C3DFailureCause.LabelError, not null, null) => C3DFailureAction.LabelRevisionLinked,
                _ => throw new InvalidDataException("The linked review does not match this failure cause.")
            };
            C3DReviewDatasetEntry linked = null;
            if (linkedDatasetVersionId != null)
            {
                var other = C3DReviewDatasetVersion.Load(inbox, linkedDatasetVersionId);
                if (dataset.Recipe != other.Recipe || dataset.LabelBookSha256 != other.LabelBookSha256
                    || dataset.VersionId == other.VersionId || other.UnassignedSplitCount != 0)
                    throw new InvalidDataException("The linked dataset must be distinct, compatible and fully assigned.");
                linked = Find(other, trainingCandidate ?? source.TransactionId);
                if (trainingCandidate.HasValue)
                {
                    RequireIndependentTrainingCapture(inbox, dataset, other, book, linked);
                }
                else
                {
                    var edited = ReadSaved(inbox, dataset.Recipe, book, linked).Revision;
                    if (edited.Source != saved.Revision.Source || edited.Revision <= saved.Revision.Revision
                        || original.Sample != (linked.Sample with { CellsSha256 = original.Sample.CellsSha256, DefectCode = original.Sample.DefectCode })
                        || !ChangesMiss(test, miss.Judgment, (miss.Row, miss.Column, miss.DefectCode), saved.Revision, edited))
                        throw new InvalidDataException("The new test review must change the missed component in the same capture.");
                }
            }

            return new C3DFailureReview(cause, reason, causeEvidenceSha256, action, Convert.ToHexString(SHA256.HashData(report)),
                captureNumber, eventNumber, miss.ModelSha256, test.TruthVersionId, miss.Judgment.EvidenceSha256,
                miss.Row, miss.Column, miss.DefectCode, dataset.VersionId, original, linkedDatasetVersionId, linked);
        }

        private static C3DReviewDatasetEntry Find(C3DReviewDatasetVersion version, Guid transactionId) =>
            version.Entries.SingleOrDefault(entry => entry.TransactionId == transactionId)
                ?? throw new InvalidDataException("The requested capture is missing from the pinned dataset.");

        private static bool ChangesMiss(C3DEvaluationPlan test, C3DTruthJudgment judgment, (int Row, int Column, string Code) miss,
            C3DReviewRevision before, C3DReviewRevision after)
        {
            var source = judgment.Source;
            var eligible = judgment.Cells.Where(c => test.EligibleCells.Contains((source.TransactionId, c.Row, c.Column))).ToArray();
            var components = C3DInspectionScore.LabelDefects(eligible, out _);
            int component = components[miss];
            bool Marked(C3DReviewRevision review, int index) =>
                review.Defect.Code == miss.Code && Array.BinarySearch(review.Cells, index) >= 0;
            foreach (var (cell, label) in components)
            {
                if (label != component) continue;
                int index = checked(cell.Row * source.Width + cell.Column);
                if (Marked(before, index) != Marked(after, index)) return true;
            }
            return false;
        }

        // Use the pinned revision, even when a newer review exists. ReadLatest checks the entire chain before use.
        private static (C3DReviewRevision Revision, IReadOnlyList<string> GroupKeys) ReadSaved(
            LabelingIntegrationReviewInbox inbox, string recipe, IndustrialLabelBookRevision book, C3DReviewDatasetEntry entry)
        {
            var candidate = inbox.ReadC3D(entry.TransactionId);
            var identity = C3DReviewSourceIdentity.From(candidate, recipe);
            C3DReviewRevision pinned = null;
            C3DReviewRevisionStore.ReadLatest(inbox.Configuration.WorkspaceRoot, identity, candidate.Source, book, observeRevision: file =>
            {
                if (file.Sha256 == entry.ReviewSha256) pinned = file.Review;
            });
            if (pinned == null || !C3DEvaluationPlan.Matches(C3DTruthSource.From(candidate), entry)
                || !C3DEvaluationPlan.MatchesFrame(identity, entry.Sample) || pinned.Defect.Code != entry.Sample.DefectCode)
                throw new InvalidDataException("The pinned review or its source does not match the saved capture.");
            return (pinned, candidate.SourceGroupKeys);
        }

        internal static YoloDatasetSplitImage Lineage(LabelingIntegrationReviewInbox inbox, string recipe,
            IndustrialLabelBookRevision book, C3DReviewDatasetEntry entry, C3DTruthSource expectedSource = null)
        {
            var (revision, keys) = ReadSaved(inbox, recipe, book, entry);
            if (expectedSource != null && (revision.Source.HandoffSha256 != expectedSource.HandoffSha256
                || !C3DEvaluationPlan.Matches(expectedSource, entry)))
                throw new InvalidDataException("The frozen test source differs from the saved capture.");
            return new YoloDatasetSplitImage
            {
                GroupKeys = keys.Append("transaction:" + entry.TransactionId).Append("lot:" + entry.Sample.LotId)
                    .Append("content:" + entry.SourceSha256.ToLowerInvariant()).Append(entry.Sample.GridKey).ToArray()
            };
        }

        // A09 separates lots and grids within one version. Include every bridge across both receipts here.
        private static void RequireIndependentTrainingCapture(LabelingIntegrationReviewInbox inbox, C3DReviewDatasetVersion dataset,
            C3DReviewDatasetVersion other, IndustrialLabelBookRevision book, C3DReviewDatasetEntry candidate)
        {
            if (candidate.Sample.Split != "train")
                throw new InvalidDataException("Only an independent training capture can be proposed.");
            var assignments = new Dictionary<YoloDatasetSplitImage, C3DReviewDatasetEntry>();
            foreach (var entry in dataset.Entries.Concat(other.Entries).Distinct())
                assignments.Add(Lineage(inbox, dataset.Recipe, book, entry), entry);
            var connected = YoloDatasetSplitService.BuildConnectedGroups(assignments.Keys, null)
                .Single(group => group.Any(node => assignments[node] == candidate));
            if (connected.Any(node => assignments[node].Sample.Split != "train"))
                throw new InvalidDataException("The training candidate is connected to held-out data.");
        }
    }
}
