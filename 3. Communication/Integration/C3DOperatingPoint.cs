using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed record C3DScoredEvent(double Confidence, C3DDefectPrediction Prediction);

    /// <summary>The caller declares model identity and complete event coverage from the capture floor upwards.</summary>
    public sealed record C3DScoredRun(string ModelSha256, string EvaluationFingerprint, double CaptureConfidenceFloor,
        bool HasCompletePredictions, IReadOnlyDictionary<Guid, C3DScoredEvent[]> Events);

    /// <summary>Confidence is independent of event IoU. All three costs use the same caller-defined unit per part.</summary>
    public sealed record C3DOperatingPolicy(double HoldConfidence, double RejectConfidence,
        double? MaximumPartFalseAlarmRate, double? MaximumFalseEventsPerPart,
        decimal MissCost, decimal FalseAlarmCost, decimal ReinspectionCost);

    public sealed record C3DOperatingReport(C3DOperatingPolicy Policy, C3DInspectionScore AtReject,
        int MissedParts, int HeldDefectiveParts, int HeldNormalParts)
    {
        public int DefectiveParts => AtReject.TruePositiveParts + AtReject.FalseNegativeParts;
        public int NormalParts => AtReject.TrueNegativeParts + AtReject.FalsePositiveParts;
        public int InspectedParts => DefectiveParts + NormalParts;
        public int FalseAlarmParts => AtReject.FalsePositiveParts;
        public int ReinspectionParts => HeldDefectiveParts + HeldNormalParts;
        public double? AutomaticMissRate => DefectiveParts == 0 ? null : (double)MissedParts / DefectiveParts;
        public double? FalseEventsPerPart => InspectedParts == 0 ? null : (double)AtReject.FalsePositiveEvents / InspectedParts;
        public decimal TotalCost => MissedParts * Policy.MissCost + FalseAlarmParts * Policy.FalseAlarmCost
            + ReinspectionParts * Policy.ReinspectionCost;

        public bool? WithinBudget
        {
            get
            {
                if (Policy.MaximumPartFalseAlarmRate == null && Policy.MaximumFalseEventsPerPart == null)
                    return null;
                if (Policy.MaximumPartFalseAlarmRate.HasValue && !AtReject.PartFalseAlarmRate.HasValue
                    || Policy.MaximumFalseEventsPerPart.HasValue && !FalseEventsPerPart.HasValue)
                    return null;
                return !(AtReject.PartFalseAlarmRate > Policy.MaximumPartFalseAlarmRate
                    || FalseEventsPerPart > Policy.MaximumFalseEventsPerPart);
            }
        }
    }

    /// <summary>One explicit choice from a validation curve. Test scoring accepts no policy overrides.</summary>
    public sealed class C3DOperatingPoint
    {
        public string ModelSha256 { get; }
        public string TestFingerprint { get; }
        public C3DOperatingReport Validation { get; }

        private C3DOperatingPoint(string modelSha256, string testFingerprint, C3DOperatingReport validation)
        {
            ModelSha256 = modelSha256;
            TestFingerprint = testFingerprint;
            Validation = validation;
        }

        public sealed class ValidationCurve
        {
            private readonly string modelSha256;
            private readonly string testFingerprint;
            private int selected;

            public IReadOnlyList<C3DOperatingReport> Rows { get; }

            internal ValidationCurve(string modelSha256, string testFingerprint, C3DOperatingReport[] rows)
            {
                this.modelSha256 = modelSha256;
                this.testFingerprint = testFingerprint;
                Rows = Array.AsReadOnly(rows);
            }

            public C3DOperatingPoint Select(int index)
            {
                var row = Rows[index];
                if (row.WithinBudget != true || row.DefectiveParts == 0)
                    throw new InvalidOperationException("Selection requires positive validation cases and a verified false alarm budget.");
                if (Interlocked.Exchange(ref selected, 1) != 0)
                    throw new InvalidOperationException("This validation curve already has a fixed operating point.");
                return new C3DOperatingPoint(modelSha256, testFingerprint, row);
            }
        }

        public static ValidationCurve ScanValidation(C3DEvaluationPlan validation, C3DEvaluationPlan test,
            C3DScoredRun run, IReadOnlyList<C3DOperatingPolicy> policies)
        {
            ArgumentNullException.ThrowIfNull(validation);
            ArgumentNullException.ThrowIfNull(test);
            if (validation.Split != "valid" || test.Split != "test" || !validation.CanEvaluate || !test.CanEvaluate
                || validation.DatasetVersionId != test.DatasetVersionId || validation.TruthVersionId != test.TruthVersionId
                || validation.ClassContractSha256 != test.ClassContractSha256 || validation.EvaluatorCodeSha256 != test.EvaluatorCodeSha256
                || validation.EventIouThreshold == null || validation.EventIouThreshold != test.EventIouThreshold)
                throw new InvalidDataException("Expected eligible validation and test splits of the same dataset, truth and scoring contract.");
            if (policies == null || policies.Count == 0)
                throw new InvalidDataException("At least one explicit confidence policy is required.");

            var rows = Score(validation, run, policies);
            return new ValidationCurve(run.ModelSha256, test.Fingerprint, rows);
        }

        public C3DOperatingReport EvaluateTest(C3DEvaluationPlan test, C3DScoredRun run)
        {
            if (test?.Split != "test" || !test.CanEvaluate || test.Fingerprint != TestFingerprint
                || !string.Equals(ModelSha256, run?.ModelSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The test plan or model differs from the frozen operating point.");
            return Score(test, run, new[] { Validation.Policy })[0];
        }

        private static C3DOperatingReport[] Score(C3DEvaluationPlan plan, C3DScoredRun run, IReadOnlyList<C3DOperatingPolicy> policies)
        {
            if (run?.ModelSha256?.Length != 64 || !run.ModelSha256.All(Uri.IsHexDigit)
                || run.EvaluationFingerprint != plan.Fingerprint || !run.HasCompletePredictions || run.Events == null
                || !IsConfidence(run.CaptureConfidenceFloor))
                throw new InvalidDataException("Scoring requires complete raw predictions for the specified model and split.");
            foreach (var events in run.Events.Values)
            {
                if (events == null || events.Any(item => item?.Prediction == null || !IsConfidence(item.Confidence)
                    || item.Confidence < run.CaptureConfidenceFloor))
                    throw new InvalidDataException("Invalid raw event or confidence below the declared capture floor.");
            }

            // Validate even low-scoring masks. Reuse identical cutoffs when only costs or the hold band change.
            var scores = new Dictionary<double, C3DInspectionScore>();
            At(run.CaptureConfidenceFloor);
            var rows = new C3DOperatingReport[policies.Count];
            for (int i = 0; i < policies.Count; i++)
            {
                var policy = policies[i];
                if (policy == null || !IsConfidence(policy.HoldConfidence) || !IsConfidence(policy.RejectConfidence)
                    || policy.HoldConfidence < run.CaptureConfidenceFloor || policy.HoldConfidence > policy.RejectConfidence
                    || policy.MaximumPartFalseAlarmRate is double rate && !IsConfidence(rate)
                    || policy.MaximumFalseEventsPerPart is double limit && (!double.IsFinite(limit) || limit < 0)
                    || policy.MissCost < 0 || policy.FalseAlarmCost < 0 || policy.ReinspectionCost < 0)
                    throw new InvalidDataException("Invalid confidence limits, insufficient capture coverage, false alarm budget or part costs.");

                var hold = At(policy.HoldConfidence);
                var reject = At(policy.RejectConfidence);
                // The same physical part is held exactly once when its best eligible score is in [hold, reject).
                rows[i] = new C3DOperatingReport(policy, reject, hold.FalseNegativeParts,
                    reject.FalseNegativeParts - hold.FalseNegativeParts, hold.FalsePositiveParts - reject.FalsePositiveParts);
            }
            return rows;

            C3DInspectionScore At(double threshold)
            {
                if (!scores.TryGetValue(threshold, out var score))
                {
                    var predictions = run.Events.ToDictionary(pair => pair.Key, pair => pair.Value
                        .Where(item => item.Confidence >= threshold).Select(item => item.Prediction).ToArray());
                    scores[threshold] = score = C3DInspectionScore.Evaluate(plan, predictions);
                }
                return score;
            }
        }

        private static bool IsConfidence(double value) => double.IsFinite(value) && value >= 0 && value <= 1;
    }
}
