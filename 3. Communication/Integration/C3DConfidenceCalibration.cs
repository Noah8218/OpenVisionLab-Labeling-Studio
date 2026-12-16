using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MvcVisionSystem._3._Communication.Integration
{
    /// <summary>Equal-width bin. The upper bound is exclusive except at 1.</summary>
    public sealed record C3DConfidenceBin(double LowerBound, double UpperBound, int Count, double? MeanProbability, double? DefectFraction);

    public sealed record C3DConfidenceMetrics(IReadOnlyList<C3DConfidenceBin> Reliability, double? BrierScore,
        int InspectedParts, int HeldParts, int MissedParts, int FalseAlarmParts)
    {
        public int AutomaticParts => InspectedParts - HeldParts;
        public double? HoldFraction => Fraction(HeldParts, InspectedParts);
        public double? AutomaticCoverage => Fraction(AutomaticParts, InspectedParts);
        public double? ResidualErrorRate => Fraction(MissedParts + FalseAlarmParts, AutomaticParts);

        private static double? Fraction(int count, int total) => total == 0 ? null : (double)count / total;
    }

    public sealed record C3DConfidenceComparison(C3DConfidenceMetrics Raw, C3DConfidenceMetrics Calibrated);

    public sealed record C3DConfidenceCalibrationReport(C3DConfidenceComparison Overall, C3DConfidenceComparison NewLots,
        C3DConfidenceComparison LowRawConfidence, C3DConfidenceComparison UnseenDefects,
        IReadOnlyList<string> UnseenDefectCodes);

    /// <summary>Fits a part-level reliability table on validation and evaluates it at one fixed G03 policy.</summary>
    public sealed class C3DConfidenceCalibration
    {
        private readonly C3DOperatingPoint point;
        private readonly HashSet<string> validationLots;
        private readonly HashSet<string> validationDefectCodes;

        internal C3DConfidenceCalibration(C3DOperatingPoint point, C3DEvaluationPlan validation,
            IReadOnlyList<C3DConfidenceBin> validationBins)
        {
            this.point = point;
            ValidationFingerprint = validation.Fingerprint;
            ValidationBins = validationBins;
            validationLots = validation.Judgments.Select(judgment => judgment.Source.LotId).ToHashSet(StringComparer.Ordinal);
            validationDefectCodes = validation.Judgments.SelectMany(judgment => judgment.Cells)
                .Where(cell => cell.Disposition == C3DCellDisposition.Defect)
                .Select(cell => cell.DefectCode).ToHashSet(StringComparer.Ordinal);
        }

        public string ValidationFingerprint { get; }
        public string ModelSha256 => point.ModelSha256;
        public string TestFingerprint => point.TestFingerprint;
        public C3DOperatingPolicy Policy => point.Validation.Policy;
        public IReadOnlyList<C3DConfidenceBin> ValidationBins { get; }

        public static C3DConfidenceCalibration Fit(C3DEvaluationPlan validation, C3DEvaluationPlan test,
            C3DScoredRun validationRun, C3DOperatingPolicy policy, int binCount)
        {
            if (binCount < 2 || binCount > 1000)
                throw new ArgumentOutOfRangeException(nameof(binCount), "Calibration requires 2 to 1000 equal-width bins.");
            RequireZeroFloor(validationRun);
            var point = C3DOperatingPoint.ScanValidation(validation, test, validationRun, new[] { policy }).Select(0);
            var parts = ReadParts(validation, validationRun);
            var bins = Measure(parts, part => part.Score ?? 0, policy, binCount).Reliability;
            return new C3DConfidenceCalibration(point, validation, bins);
        }

        public C3DConfidenceCalibrationReport EvaluateTest(C3DEvaluationPlan test, C3DScoredRun testRun)
        {
            RequireZeroFloor(testRun);
            point.EvaluateTest(test, testRun);
            var parts = ReadParts(test, testRun);
            var unseen = parts.Where(part => part.DefectCodes.Any(code => !validationDefectCodes.Contains(code))).ToArray();
            var unseenCodes = unseen.SelectMany(part => part.DefectCodes).Where(code => !validationDefectCodes.Contains(code))
                .Distinct(StringComparer.Ordinal).OrderBy(code => code, StringComparer.Ordinal).ToArray();
            return new C3DConfidenceCalibrationReport(Compare(parts),
                Compare(parts.Where(part => !validationLots.Contains(part.LotId)).ToArray()),
                Compare(parts.Where(part => (part.Score ?? 0) < Policy.HoldConfidence).ToArray()),
                Compare(unseen), Array.AsReadOnly(unseenCodes));
        }

        private C3DConfidenceComparison Compare(Part[] parts) => new C3DConfidenceComparison(
            Measure(parts, part => part.Score ?? 0, Policy, ValidationBins.Count),
            Measure(parts, part => part.Score is double score
                ? ValidationBins[BinIndex(score, ValidationBins.Count)].DefectFraction ?? score
                : 0, Policy, ValidationBins.Count));

        private static C3DConfidenceMetrics Measure(Part[] parts, Func<Part, double> probability,
            C3DOperatingPolicy policy, int binCount)
        {
            var counts = new int[binCount];
            var defects = new int[binCount];
            var sums = new double[binCount];
            int held = 0, missed = 0, falseAlarms = 0;
            double squaredError = 0;
            foreach (var part in parts)
            {
                double score = probability(part);
                int bin = BinIndex(score, binCount);
                counts[bin]++;
                sums[bin] += score;
                if (part.IsDefective) defects[bin]++;
                double error = score - (part.IsDefective ? 1 : 0);
                squaredError += error * error;

                // A part without an eligible event passes automatically even at a zero cutoff.
                if (part.Score.HasValue && score >= policy.RejectConfidence)
                    falseAlarms += part.IsDefective ? 0 : 1;
                else if (part.Score.HasValue && score >= policy.HoldConfidence)
                    held++;
                else if (part.IsDefective)
                    missed++;
            }

            var bins = new C3DConfidenceBin[binCount];
            for (int i = 0; i < binCount; i++)
            {
                int count = counts[i];
                bins[i] = new C3DConfidenceBin((double)i / binCount, (double)(i + 1) / binCount, count,
                    count == 0 ? null : sums[i] / count, count == 0 ? null : (double)defects[i] / count);
            }

            return new C3DConfidenceMetrics(Array.AsReadOnly(bins),
                parts.Length == 0 ? null : squaredError / parts.Length, parts.Length, held, missed, falseAlarms);
        }

        private static Part[] ReadParts(C3DEvaluationPlan plan, C3DScoredRun run)
        {
            var captures = plan.Judgments.Select(judgment =>
            {
                Guid id = judgment.Source.TransactionId;
                bool Eligible(int row, int column) => plan.EligibleCells.Contains((id, row, column));
                var cells = judgment.Cells.Where(cell => Eligible(cell.Row, cell.Column)).ToArray();
                // The plan removes every cell from defective captures without any eligible defect cell.
                double? score = cells.Length == 0 ? null : run.Events[id]
                    .Where(item => item.Prediction.Cells.Any(cell => Eligible(cell.Row, cell.Column)))
                    .Select(item => (double?)item.Confidence).Max();
                return new { Judgment = judgment, Cells = cells, Score = score };
            });
            return captures.Where(capture => capture.Cells.Length > 0)
                .GroupBy(capture => (capture.Judgment.Source.LotId, capture.Judgment.Source.SpecimenId, capture.Judgment.Source.PartId))
                .Select(part => new Part(part.Key.LotId, part.First().Judgment.PartDisposition == "defect",
                    part.Max(capture => capture.Score), part.SelectMany(capture => capture.Cells)
                        .Where(cell => cell.Disposition == C3DCellDisposition.Defect).Select(cell => cell.DefectCode)
                        .Distinct(StringComparer.Ordinal).ToArray())).ToArray();
        }

        private static int BinIndex(double score, int binCount) => Math.Min((int)(score * binCount), binCount - 1);

        private static void RequireZeroFloor(C3DScoredRun run)
        {
            if (run?.CaptureConfidenceFloor != 0 || !run.HasCompletePredictions)
                throw new InvalidDataException("Calibration requires complete predictions at confidence floor zero.");
        }

        private sealed record Part(string LotId, bool IsDefective, double? Score, string[] DefectCodes);
    }
}
