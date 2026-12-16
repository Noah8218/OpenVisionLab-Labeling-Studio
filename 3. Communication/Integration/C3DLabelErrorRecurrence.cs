using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MvcVisionSystem._3._Communication.Integration
{
    public enum C3DLabelError
    {
        PartClassConfusion, PartMiss, DefectClassConfusion, CompleteDefectOmission, ExtraDefect,
        MissingExtent, ExcessExtent
    }

    public sealed record C3DLabelErrorRate(long Count, long Denominator)
    {
        public double? Fraction => Denominator == 0 ? null : Count / (double)Denominator;
    }

    public sealed record C3DLabelErrorExample(
        C3DLabelError Error, Guid TransactionId, string ReviewerEvidenceSha256, string ExpertEvidenceSha256);

    public sealed record C3DLabelErrorCounts(
        int Captures, int PhysicalParts, int IgnoredParts, long ComparedCells,
        C3DLabelErrorRate PartDeferrals, C3DLabelErrorRate PartClassConfusion, C3DLabelErrorRate PartMiss,
        C3DLabelErrorRate DefectClassConfusion, C3DLabelErrorRate CompleteDefectOmission, C3DLabelErrorRate ExtraDefect,
        C3DLabelErrorRate MissingExtent, C3DLabelErrorRate ExcessExtent);

    public sealed record C3DReviewerLabelErrors(
        string ReviewerId, C3DLabelErrorCounts Before, C3DLabelErrorCounts After,
        IReadOnlyList<C3DLabelErrorExample> BeforeExamples);

    /// <summary>Compare independent blind-review cohorts under equivalent pinned rules. Extent distances are in cells.</summary>
    public sealed record C3DLabelErrorRecurrence(
        string BeforeReviewId, string AfterReviewId, string BeforeLabelBookSha256, string AfterLabelBookSha256,
        IReadOnlyList<IndustrialLabelBookMapping> Mappings, IReadOnlyList<C3DReviewerLabelErrors> Reviewers)
    {
        public static C3DLabelErrorRecurrence Evaluate(LabelingIntegrationReviewInbox inbox, string beforeReviewId,
            string afterReviewId, IReadOnlyList<IndustrialLabelBookMapping> mappings)
        {
            var before = C3DBlindReview.Load(inbox, beforeReviewId);
            var after = C3DBlindReview.Load(inbox, afterReviewId);
            if (before.Expert == null || after.Expert == null)
                throw new InvalidDataException("Both blind reviews require separate expert judgments.");
            if (before.Expert.Recipe != after.Expert.Recipe || before.Expert.LabelBookSha256 == after.Expert.LabelBookSha256)
                throw new InvalidDataException("Recurrence requires the same recipe and distinct pinned Label Books.");

            var readers = new[] { before.First, before.Second };
            var afterReaders = new[] { after.First, after.Second }.ToDictionary(ReviewerId, StringComparer.OrdinalIgnoreCase);
            if (readers.Any(reader => !afterReaders.ContainsKey(ReviewerId(reader))))
                throw new InvalidDataException("Both cohorts must use the same two reviewer identities.");

            var mappingSnapshot = mappings?.ToArray() ?? Array.Empty<IndustrialLabelBookMapping>();
            ValidateMapping(before.Expert, after.Expert, mappingSnapshot);
            var beforeLineage = ReadLineage(inbox, before).ToHashSet();
            var afterLineage = ReadLineage(inbox, after);
            if (YoloDatasetSplitService.BuildConnectedGroups(beforeLineage.Concat(afterLineage).ToArray(), null)
                .Any(group => group.Any(beforeLineage.Contains) && group.Any(node => !beforeLineage.Contains(node))))
                throw new InvalidDataException("The before and after cohorts share a connected source group.");

            var results = readers.Select(reader =>
            {
                string id = ReviewerId(reader);
                var examples = new List<C3DLabelErrorExample>();
                var previous = Count(reader, before.Expert, examples);
                var current = Count(afterReaders[id], after.Expert, null);
                return new C3DReviewerLabelErrors(id, previous, current, examples.AsReadOnly());
            }).ToArray();
            return new C3DLabelErrorRecurrence(before.VersionId, after.VersionId, before.Expert.LabelBookSha256,
                after.Expert.LabelBookSha256, Array.AsReadOnly(mappingSnapshot), Array.AsReadOnly(results));
        }

        private static string ReviewerId(C3DTruthStandard review) => review.Judgments[0].ExpertId.Trim();

        private static void ValidateMapping(C3DTruthStandard before, C3DTruthStandard after, IndustrialLabelBookMapping[] mappings)
        {
            var plan = IndustrialLabelBookService.BuildConversionPlan(before.Recipe, before.LabelBookSha256, after.LabelBookSha256, mappings);
            if (plan.MappingErrors.Count != 0 || mappings.Any(mapping => mapping == null || mapping.TargetCode == null)
                || mappings.Select(mapping => mapping.SourceCode).Distinct(StringComparer.Ordinal).Count() != mappings.Length
                || mappings.Select(mapping => mapping.TargetCode).Distinct(StringComparer.Ordinal).Count() != mappings.Length)
                throw new InvalidDataException("Recurrence requires an explicit one-to-one Label Book mapping.");

            var byCode = mappings.ToDictionary(mapping => mapping.SourceCode, StringComparer.Ordinal);
            foreach (var row in plan.Rows.Where(row => byCode.ContainsKey(row.Source.Code)))
            {
                if (row.Source.IsArchived || row.Target == null || row.Source.Kind != row.Target.Kind)
                    throw new InvalidDataException("Each mapping must identify active classes of the same kind in the two pinned Label Books.");
            }

            var mappedRules = new HashSet<C3DTruthRule>();
            foreach (var rule in before.Rules)
            {
                if (rule.ClassCode == null)
                    mappedRules.Add(rule);
                else if (byCode.TryGetValue(rule.ClassCode, out var mapping))
                    mappedRules.Add(rule with { ClassCode = mapping.TargetCode });
                else
                    throw new InvalidDataException("Every scored class requires an explicit Label Book mapping.");
            }
            if (!mappedRules.SetEquals(after.Rules))
                throw new InvalidDataException("The mapped rules, criteria and boundary tolerances must be identical.");
        }

        private static YoloDatasetSplitImage[] ReadLineage(LabelingIntegrationReviewInbox inbox, C3DBlindResult review)
        {
            var dataset = C3DReviewDatasetVersion.Load(inbox, review.DatasetVersionId);
            if (dataset.Entries.Any(entry => entry.Sample.Split is not ("train" or "valid")))
                throw new InvalidDataException("Cohorts must contain only train or valid captures.");
            var book = IndustrialLabelBookService.LoadPinned(IndustrialLabelBookService.GetRecipeDirectory(dataset.Recipe), dataset.LabelBookSha256);
            var sources = review.Expert.Judgments.ToDictionary(judgment => judgment.Source.TransactionId, judgment => judgment.Source);
            return dataset.Entries.Select(entry => C3DFailureReview.Lineage(inbox, dataset.Recipe, book, entry, sources[entry.TransactionId])).ToArray();
        }

        private static C3DLabelErrorCounts Count(C3DTruthStandard review, C3DTruthStandard expert, List<C3DLabelErrorExample> examples)
        {
            var captures = review.Judgments.Zip(expert.Judgments).ToArray();
            var parts = captures.GroupBy(pair => (pair.Second.Source.LotId, pair.Second.Source.SpecimenId, pair.Second.Source.PartId));
            var tolerances = expert.Rules.Where(rule => rule.Scope == "defect")
                .ToDictionary(rule => rule.ClassCode, rule => rule.BoundaryToleranceCells, StringComparer.Ordinal);
            int physical = 0, comparedParts = 0, expertDefinitive = 0, partDeferrals = 0, ignored = 0;
            int partConfusions = 0, partMisses = 0, expertDefectParts = 0;
            long comparedCells = 0, jointDefects = 0, defectConfusions = 0, omissions = 0, omissionCandidates = 0;
            long extras = 0, extraCandidates = 0, missingExtent = 0, missingCandidates = 0, excessExtent = 0, excessCandidates = 0;

            foreach (var part in parts)
            {
                physical++;
                var eligible = part.Where(pair => IsDefinitive(pair.Second)).ToArray();
                if (eligible.Length == 0)
                {
                    if (part.All(pair => pair.Second.PartDisposition == "ignored"))
                        ignored++;
                    continue;
                }

                expertDefinitive++;
                var common = eligible.Where(pair => IsDefinitive(pair.First)).ToArray();
                if (common.Length == 0)
                {
                    if (eligible.Any(pair => pair.First.PartDisposition == "deferred"))
                        partDeferrals++;
                    else
                        ignored++;
                    continue;
                }

                comparedParts++;
                var (actual, truth) = common[0];
                if (actual.PartCode != truth.PartCode)
                {
                    partConfusions++;
                    AddExample(C3DLabelError.PartClassConfusion, actual, truth);
                }
                if (truth.PartDisposition == "defect")
                {
                    expertDefectParts++;
                    if (actual.PartDisposition == "normal")
                    {
                        partMisses++;
                        AddExample(C3DLabelError.PartMiss, actual, truth);
                    }
                }

                foreach (var (actualCapture, expertCapture) in common)
                {
                    if (actualCapture.DefectLocation == C3DDefectLocation.Unknown || expertCapture.DefectLocation == C3DDefectLocation.Unknown)
                        continue;
                    var actualCells = MarkedCells(actualCapture);
                    var expertCells = MarkedCells(expertCapture);
                    long confusions = 0;
                    foreach (var (point, expected) in expertCells)
                    {
                        if (!actualCells.TryGetValue(point, out var observed))
                            continue;
                        comparedCells++;
                        if (expected.Disposition != C3DCellDisposition.Defect || observed.Disposition != C3DCellDisposition.Defect)
                            continue;
                        jointDefects++;
                        if (expected.DefectCode != observed.DefectCode)
                            confusions++;
                    }
                    defectConfusions += confusions;
                    if (confusions > 0)
                        AddExample(C3DLabelError.DefectClassConfusion, actualCapture, expertCapture);

                    CountComponents(expertCells, actualCells, C3DLabelError.CompleteDefectOmission, C3DLabelError.MissingExtent,
                        ref omissions, ref omissionCandidates, ref missingExtent, ref missingCandidates);
                    CountComponents(actualCells, expertCells, C3DLabelError.ExtraDefect, C3DLabelError.ExcessExtent,
                        ref extras, ref extraCandidates, ref excessExtent, ref excessCandidates);

                    void CountComponents(Dictionary<(int Row, int Column), C3DCellReview> source,
                        Dictionary<(int Row, int Column), C3DCellReview> opposite,
                        C3DLabelError completeError, C3DLabelError extentError,
                        ref long complete, ref long completeCandidates, ref long extent, ref long extentCandidates)
                    {
                        var counts = CountDirection(source, opposite, tolerances);
                        complete += counts.Complete;
                        completeCandidates += counts.CompleteCandidates;
                        extent += counts.Extent;
                        extentCandidates += counts.ExtentCandidates;
                        if (counts.Complete > 0)
                            AddExample(completeError, actualCapture, expertCapture);
                        if (counts.Extent > 0)
                            AddExample(extentError, actualCapture, expertCapture);
                    }
                }
            }

            return new C3DLabelErrorCounts(captures.Length, physical, ignored, comparedCells,
                new(partDeferrals, expertDefinitive), new(partConfusions, comparedParts), new(partMisses, expertDefectParts),
                new(defectConfusions, jointDefects), new(omissions, omissionCandidates), new(extras, extraCandidates),
                new(missingExtent, missingCandidates), new(excessExtent, excessCandidates));

            void AddExample(C3DLabelError error, C3DTruthJudgment actual, C3DTruthJudgment truth) =>
                examples?.Add(new C3DLabelErrorExample(error, truth.Source.TransactionId, actual.EvidenceSha256, truth.EvidenceSha256));
        }

        private static bool IsDefinitive(C3DTruthJudgment judgment) => judgment.PartDisposition is "normal" or "defect";

        private static Dictionary<(int Row, int Column), C3DCellReview> MarkedCells(C3DTruthJudgment judgment) =>
            judgment.Cells.Where(cell => cell.Disposition is C3DCellDisposition.Normal or C3DCellDisposition.Defect)
                .ToDictionary(cell => (cell.Row, cell.Column));

        private static (long Complete, long CompleteCandidates, long Extent, long ExtentCandidates) CountDirection(
            Dictionary<(int Row, int Column), C3DCellReview> source,
            Dictionary<(int Row, int Column), C3DCellReview> opposite, Dictionary<string, double> tolerances)
        {
            var labels = C3DInspectionScore.LabelDefects(source.Values.ToArray(), out _);
            var oppositeLabels = C3DInspectionScore.LabelDefects(opposite.Values.ToArray(), out _);
            var buckets = oppositeLabels.ToLookup(entry => Bucket(entry.Key));
            long complete = 0, completeCandidates = 0, extent = 0, extentCandidates = 0;
            foreach (var component in labels.ToLookup(entry => entry.Value, entry => entry.Key))
            {
                var matches = component.Where(oppositeLabels.ContainsKey).Select(point => oppositeLabels[point]).ToHashSet();
                if (component.All(point => opposite.ContainsKey((point.Row, point.Column))))
                {
                    completeCandidates++;
                    if (component.All(point => opposite[(point.Row, point.Column)].Disposition == C3DCellDisposition.Normal))
                        complete++;
                }
                if (matches.Count == 0)
                    continue;
                foreach (var point in component)
                {
                    if (!opposite.TryGetValue((point.Row, point.Column), out var observed)
                        || observed.Disposition == C3DCellDisposition.Defect && observed.DefectCode != point.Code)
                        continue;
                    extentCandidates++;
                    if (observed.Disposition == C3DCellDisposition.Normal && !WithinTolerance(point, matches))
                        extent++;
                }
            }
            return (complete, completeCandidates, extent, extentCandidates);

            (int Row, int Column, string Code) Bucket((int Row, int Column, string Code) point)
            {
                double size = Math.Max(1, tolerances[point.Code]);
                return ((int)(point.Row / size), (int)(point.Column / size), point.Code);
            }

            bool WithinTolerance((int Row, int Column, string Code) point, HashSet<int> matched)
            {
                double tolerance = tolerances[point.Code];
                if (tolerance < 1)
                    return false;
                double squared = tolerance * tolerance;
                var key = Bucket(point);
                // Only the point's own bucket and adjacent buckets can contain a cell within tolerance.
                for (int row = -1; row <= 1; row++)
                for (int col = -1; col <= 1; col++)
                foreach (var candidate in buckets[(key.Row + row, key.Column + col, point.Code)])
                {
                    if (!matched.Contains(candidate.Value))
                        continue;
                    double dy = point.Row - (double)candidate.Key.Row;
                    double dx = point.Column - (double)candidate.Key.Column;
                    if (dy * dy + dx * dx <= squared)
                        return true;
                }
                return false;
            }
        }
    }
}
