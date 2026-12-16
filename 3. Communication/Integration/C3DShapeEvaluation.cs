using System;
using System.Collections.Generic;
using System.Linq;

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed record C3DShapeComparison(Guid TransactionId, string DefectCode, double BoundaryToleranceCells,
        double? ColumnPitchMm, double? RowPitchMm, C3DShapeMetrics Metrics);

    /// <summary>Eligible mask unions by capture and class. Event matching still counts distinct and duplicate predictions.</summary>
    public sealed record C3DShapeEvaluation(C3DInspectionScore Events, IReadOnlyList<C3DShapeComparison> Comparisons)
    {
        public static C3DShapeEvaluation Evaluate(C3DEvaluationPlan plan, IReadOnlyDictionary<Guid, C3DDefectPrediction[]> predictions,
            IReadOnlyDictionary<Guid, string> calibrationHashes = null)
        {
            var comparisons = new List<C3DShapeComparison>();
            var events = C3DInspectionScore.Evaluate(plan, predictions, capture =>
            {
                if (!capture.Included)
                    return;

                Guid id = capture.Truth.Source.TransactionId;
                string calibration = null;
                calibrationHashes?.TryGetValue(id, out calibration);
                var pitch = plan.VerifiedPitchMm(id, calibration);
                var truth = capture.Truth.Cells
                    .Where(c => c.Disposition == C3DCellDisposition.Defect && plan.EligibleCells.Contains((id, c.Row, c.Column)))
                    .ToLookup(c => c.DefectCode, c => (c.Row, c.Column));
                var reported = predictions[id].ToLookup(item => item.DefectCode);
                foreach (string code in plan.DefectCodes.Order(StringComparer.Ordinal))
                {
                    var expected = truth[code].ToArray();
                    var predicted = reported[code].SelectMany(item => item.Cells)
                        .Where(c => plan.EligibleCells.Contains((id, c.Row, c.Column))).ToHashSet();
                    if (expected.Length == 0 && predicted.Count == 0)
                        continue;

                    double tolerance = plan.BoundaryTolerance(code);
                    var metrics = C3DShapeMetrics.Compare(expected, predicted, tolerance, pitch.Column, pitch.Row);
                    comparisons.Add(new C3DShapeComparison(id, code, tolerance, pitch.Column, pitch.Row, metrics));
                }
            });
            return new C3DShapeEvaluation(events, comparisons.AsReadOnly());
        }
    }
}
