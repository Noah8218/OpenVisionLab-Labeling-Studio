using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MvcVisionSystem._3._Communication.Integration
{
    /// <summary>One predicted event on the original grid. Keep overlapping or duplicate predictions separate.</summary>
    public sealed record C3DDefectPrediction(string DefectCode, IReadOnlyList<(int Row, int Column)> Cells);

    internal sealed record C3DMatchedTruthComponent(int Row, int Column, string Code, int AreaCells, bool Matched);
    internal sealed record C3DScoredCapture(C3DTruthJudgment Truth, bool Included, int Predictions, int ExcludedPredictions, C3DMatchedTruthComponent[] Events);

    /// <summary>Events are per capture. A physical part is positive if any eligible view reports a defect.</summary>
    public sealed record C3DInspectionScore(
        string EvaluationFingerprint, int TruePositiveEvents, int FalsePositiveEvents, int FalseNegativeEvents,
        int TruePositiveParts, int FalsePositiveParts, int FalseNegativeParts, int TrueNegativeParts,
        int ExcludedCaptures, int ExcludedPredictions)
    {
        public double? EventMissRate => Rate(FalseNegativeEvents, TruePositiveEvents);
        public double? PartMissRate => Rate(FalseNegativeParts, TruePositiveParts);
        public double? PartFalseAlarmRate => Rate(FalsePositiveParts, TrueNegativeParts);

        /// <summary>Supply one entry per selected transaction, with an empty array for no detections.</summary>
        public static C3DInspectionScore Evaluate(C3DEvaluationPlan plan, IReadOnlyDictionary<Guid, C3DDefectPrediction[]> predictions) =>
            Evaluate(plan, predictions, null);

        internal static C3DInspectionScore Evaluate(C3DEvaluationPlan plan, IReadOnlyDictionary<Guid, C3DDefectPrediction[]> predictions,
            Action<C3DScoredCapture> observe, Action<Guid, C3DDefectPrediction> falseAlarm = null)
        {
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(predictions);
            if (!plan.CanEvaluate || plan.EventIouThreshold is not double threshold)
                throw new InvalidDataException("C3D scoring needs an eligible plan with a fixed event IoU threshold.");
            if (predictions.Count != plan.Judgments.Count)
                throw new InvalidDataException("The prediction transactions must match the selected split.");

            int matched = 0, actual = 0, predicted = 0, excludedCaptures = 0, excludedPredictions = 0;
            int tp = 0, fp = 0, fn = 0, tn = 0;
            foreach (var part in plan.Judgments.GroupBy(j => (j.Source.LotId, j.Source.SpecimenId, j.Source.PartId)))
            {
                var decisions = part.Where(j => j.PartDisposition is "normal" or "defect")
                    .Select(j => (j.PartCode, j.PartDisposition)).Distinct().ToArray();
                if (decisions.Length > 1)
                    throw new InvalidDataException("Conflicting part judgments across captures.");

                bool inspected = false, reported = false;
                foreach (var judgment in part)
                {
                    var source = judgment.Source;
                    if (!predictions.TryGetValue(source.TransactionId, out var events) || events == null)
                        throw new InvalidDataException("A selected transaction is missing its prediction array.");
                    bool Eligible(int row, int column) => plan.EligibleCells.Contains((source.TransactionId, row, column));
                    var cells = judgment.Cells.Where(c => Eligible(c.Row, c.Column)).ToArray();
                    var labels = LabelDefects(cells, out var areas);
                    bool included = cells.Length > 0 && (judgment.PartDisposition == "normal" || areas.Count > 0);
                    if (!included) excludedCaptures++;
                    inspected |= included;
                    actual += areas.Count;

                    int priorPredicted = predicted;
                    var includedPredictions = falseAlarm == null ? null : new List<int>();
                    var candidates = new List<SegmentationMaskComparisonService.ComponentMatch>();
                    for (int i = 0; i < events.Length; i++)
                    {
                        var prediction = events[i];
                        if (prediction?.Cells == null || prediction.Cells.Count == 0 || !plan.DefectCodes.Contains(prediction.DefectCode))
                            throw new InvalidDataException("A predicted event needs a pinned defect code and nonempty cells.");

                        var unique = new HashSet<(int Row, int Column)>();
                        var intersections = new Dictionary<int, int>();
                        int size = 0;
                        foreach (var cell in prediction.Cells)
                        {
                            if ((uint)cell.Row >= source.Height || (uint)cell.Column >= source.Width || !unique.Add(cell))
                                throw new InvalidDataException("Predicted cells must be distinct and inside the source grid.");
                            if (!included || !Eligible(cell.Row, cell.Column))
                                continue;
                            size++;
                            if (labels.TryGetValue((cell.Row, cell.Column, prediction.DefectCode), out int id))
                                intersections[id] = intersections.GetValueOrDefault(id) + 1;
                        }
                        if (size == 0)
                        {
                            excludedPredictions++;
                            continue;
                        }
                        reported = true;
                        predicted++;
                        includedPredictions?.Add(i);
                        foreach (var (id, overlap) in intersections)
                        {
                            double iou = overlap / ((double)areas[id] + size - overlap);
                            if (iou >= threshold)
                                candidates.Add(new SegmentationMaskComparisonService.ComponentMatch(id, i, iou));
                        }
                    }
                    var matches = SegmentationMaskComparisonService.MatchedComponentIds(candidates, out var matchedPredictions);
                    if (includedPredictions != null)
                    {
                        foreach (int i in includedPredictions)
                        {
                            if (matchedPredictions.Contains(i)) continue;
                            var prediction = events[i];
                            falseAlarm(source.TransactionId, new C3DDefectPrediction(prediction.DefectCode,
                                prediction.Cells.Where(c => Eligible(c.Row, c.Column)).ToArray()));
                        }
                    }
                    matched += matches.Count;
                    if (observe != null)
                    {
                        int kept = predicted - priorPredicted;
                        var outcomes = labels.GroupBy(pair => pair.Value).Select(group =>
                        {
                            var first = group.Min(pair => pair.Key);
                            return new C3DMatchedTruthComponent(first.Row, first.Column, first.Code, areas[group.Key], matches.Contains(group.Key));
                        }).ToArray();
                        observe(new C3DScoredCapture(judgment, included, kept, events.Length - kept, outcomes));
                    }
                }
                if (!inspected) continue;
                if (decisions[0].PartDisposition == "defect")
                {
                    if (reported) tp++;
                    else fn++;
                }
                else if (reported) fp++;
                else tn++;
            }
            return new C3DInspectionScore(plan.Fingerprint, matched, predicted - matched, actual - matched,
                tp, fp, fn, tn, excludedCaptures, excludedPredictions);
        }

        // Only explicit, eligible cells participate. A sparse review does not allocate a full sensor grid.
        internal static Dictionary<(int Row, int Column, string Code), int> LabelDefects(
            C3DCellReview[] cells, out List<int> areas)
        {
            var labels = new Dictionary<(int, int, string), int>();
            var queue = new Queue<(int Row, int Column, string Code)>();
            var remaining = cells.Where(c => c.Disposition == C3DCellDisposition.Defect)
                .Select(c => (c.Row, c.Column, c.DefectCode)).ToHashSet();
            areas = new List<int>();
            foreach (var cell in cells)
            {
                var start = (cell.Row, cell.Column, cell.DefectCode);
                if (!remaining.Remove(start)) continue;
                queue.Enqueue(start);
                int count = 0;
                while (queue.TryDequeue(out var point))
                {
                    labels.Add(point, areas.Count);
                    count++;
                    Visit(point.Row - 1, point.Column, point.Code);
                    Visit(point.Row + 1, point.Column, point.Code);
                    Visit(point.Row, point.Column - 1, point.Code);
                    Visit(point.Row, point.Column + 1, point.Code);
                }
                areas.Add(count);
            }
            return labels;

            void Visit(int row, int column, string code)
            {
                if (remaining.Remove((row, column, code)))
                    queue.Enqueue((row, column, code));
            }
        }

        private static double? Rate(int failures, int successes) =>
            failures + successes == 0 ? null : failures / (double)(failures + successes);
    }
}
