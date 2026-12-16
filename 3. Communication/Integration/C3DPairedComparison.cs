using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Part = (string LotId, string SpecimenId, string PartId);

namespace MvcVisionSystem._3._Communication.Integration
{
    /// <summary>The caller identifies a complete, fixed binary run, including its threshold and model.</summary>
    public sealed record C3DPairedRun(string RunSha256, string EvaluationFingerprint, bool HasCompletePredictions,
        IReadOnlyDictionary<Guid, C3DDefectPrediction[]> Predictions);

    /// <summary>Predeclared absolute increase in error rate and evidence requirements for one endpoint.</summary>
    public sealed record C3DPairedCriterion(double Margin, int MinimumLots, int MinimumParts, int MinimumDiscordantParts);

    public sealed record C3DPairedPolicy(bool IndependentLotsConfirmed, int Seed, int Resamples, double ConfidenceLevel,
        C3DPairedCriterion PartMiss, C3DPairedCriterion PartFalseAlarm);

    public sealed record C3DPairedTable(int BothCorrect, int BaselineOnlyFailed, int CandidateOnlyFailed, int BothFailed)
    {
        public int Parts => BothCorrect + BaselineOnlyFailed + CandidateOnlyFailed + BothFailed;
        public int DiscordantParts => BaselineOnlyFailed + CandidateOnlyFailed;
        public int ExcessFailures => CandidateOnlyFailed - BaselineOnlyFailed;
        public double? Difference => Parts == 0 ? null : (double)ExcessFailures / Parts;
    }

    /// <summary>Candidate minus baseline. A false result means the evidence did not establish noninferiority.</summary>
    public sealed record C3DPairedMetric(C3DPairedTable Table, int ContributingLots, int CompletedResamples,
        double? Lower, double? Upper, bool? NoninferioritySupported, string UnavailableReason);

    /// <summary>Paired binary part errors on one test plan. Each endpoint has its own contributing lots and interval.</summary>
    public sealed record C3DPairedComparison(string BaselineRunSha256, string CandidateRunSha256, C3DPairedPolicy Policy,
        C3DInspectionScore Baseline, C3DInspectionScore Candidate, int ExcludedParts, C3DPairedMetric PartMiss, C3DPairedMetric PartFalseAlarm)
    {
        private const int MaxResamples = 1_000_000;
        private const int MaxLotDrawsPerMetric = 20_000_000;

        public static C3DPairedComparison Evaluate(C3DEvaluationPlan plan, C3DPairedRun baseline, C3DPairedRun candidate, C3DPairedPolicy policy)
        {
            if (plan?.Split != "test" || !plan.CanEvaluate || plan.EventIouThreshold == null)
                throw new InvalidDataException("Paired scoring requires an eligible test plan with fixed event IoU.");
            ValidateRun(baseline);
            ValidateRun(candidate);
            if (string.Equals(baseline.RunSha256, candidate.RunSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Paired scoring requires distinct runs.");
            if (policy == null || policy.Resamples is < 2 or > MaxResamples || !(policy.ConfidenceLevel > 0 && policy.ConfidenceLevel < 1)
                || policy.Resamples * (1 - policy.ConfidenceLevel) / 2 < 1 || !Valid(policy.PartMiss) || !Valid(policy.PartFalseAlarm))
                throw new InvalidDataException("Invalid paired policy, margin, minimum counts or resampling resolution.");

            var parts = new Dictionary<Part, (bool Defective, bool BaselineReported, bool CandidateReported)>();
            var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool sharedSource = false;
            var left = C3DInspectionScore.Evaluate(plan, baseline.Predictions, capture => Observe(capture, true));
            var right = C3DInspectionScore.Evaluate(plan, candidate.Predictions, capture => Observe(capture, false));
            int selected = plan.Judgments.Select(j => (j.Source.LotId, j.Source.SpecimenId, j.Source.PartId)).Distinct().Count();
            return new C3DPairedComparison(baseline.RunSha256, candidate.RunSha256, policy, left, right,
                selected - parts.Count, Compare(true, policy.PartMiss), Compare(false, policy.PartFalseAlarm));

            void ValidateRun(C3DPairedRun run)
            {
                if (run?.RunSha256?.Length != 64 || !run.RunSha256.All(Uri.IsHexDigit) || run.EvaluationFingerprint != plan.Fingerprint
                    || !run.HasCompletePredictions || run.Predictions == null)
                    throw new InvalidDataException("A complete paired run must identify its SHA-256 and the exact evaluation plan.");
            }

            void Observe(C3DScoredCapture capture, bool isBaseline)
            {
                if (!capture.Included) return;
                var source = capture.Truth.Source;
                if (isBaseline)
                {
                    string grid = plan.GridKey(source.TransactionId);
                    if (!sources.TryAdd(grid, source.LotId) && sources[grid] != source.LotId)
                        sharedSource = true;
                }
                Part part = (source.LotId, source.SpecimenId, source.PartId);
                var outcome = parts.GetValueOrDefault(part);
                outcome.Defective = capture.Truth.PartDisposition == "defect";
                if (isBaseline) outcome.BaselineReported |= capture.Predictions > 0;
                else outcome.CandidateReported |= capture.Predictions > 0;
                parts[part] = outcome;
            }

            C3DPairedMetric Compare(bool defective, C3DPairedCriterion criterion)
            {
                int bothCorrect = 0, baselineOnly = 0, candidateOnly = 0, bothFailed = 0;
                var lots = new List<(int Excess, int Parts)>();
                var groups = parts.Where(p => p.Value.Defective == defective).GroupBy(p => p.Key.LotId);
                foreach (var lot in groups.OrderBy(group => group.Key, StringComparer.Ordinal))
                {
                    int excess = 0;
                    foreach (var (_, outcome) in lot)
                    {
                        bool baselineFailed = outcome.BaselineReported != defective;
                        bool candidateFailed = outcome.CandidateReported != defective;
                        if (baselineFailed && candidateFailed) bothFailed++;
                        else if (baselineFailed) { baselineOnly++; excess--; }
                        else if (candidateFailed) { candidateOnly++; excess++; }
                        else bothCorrect++;
                    }
                    lots.Add((excess, lot.Count()));
                }
                var table = new C3DPairedTable(bothCorrect, baselineOnly, candidateOnly, bothFailed);
                C3DPairedMetric Withhold(string reason, int completed = 0) => new(table, lots.Count, completed, null, null, null, reason);
                if (table.Parts == 0) return Withhold(defective ? "NoPositiveParts" : "NoNormalParts");
                if (!policy.IndependentLotsConfirmed || sharedSource) return Withhold("UnconfirmedLotIndependence");
                if (lots.Count < criterion.MinimumLots) return Withhold("InsufficientLots");
                if (table.Parts < criterion.MinimumParts) return Withhold("InsufficientParts");
                if (table.DiscordantParts < criterion.MinimumDiscordantParts) return Withhold("InsufficientDiscordance");
                if ((long)lots.Count * policy.Resamples > MaxLotDrawsPerMetric) return Withhold("LotDrawLimit");

                // Resample paired lots together. A repeated lot contributes all of its parts again.
                var random = new Random(policy.Seed);
                var differences = new double[policy.Resamples];
                for (int r = 0; r < differences.Length; r++)
                {
                    long excess = 0, count = 0;
                    for (int i = 0; i < lots.Count; i++)
                    {
                        var lot = lots[random.Next(lots.Count)];
                        excess += lot.Excess;
                        count += lot.Parts;
                    }
                    differences[r] = (double)excess / count;
                }
                Array.Sort(differences);
                // Two-sided percentile bounds rounded outwards to observed values.
                int tail = (int)Math.Floor((differences.Length - 1) * (1 - policy.ConfidenceLevel) / 2);
                double lower = differences[tail], upper = differences[differences.Length - 1 - tail];
                if (lower == upper) return Withhold("DegenerateInterval", differences.Length);
                return new C3DPairedMetric(table, lots.Count, differences.Length, lower, upper, upper < criterion.Margin, null);
            }
        }

        private static bool Valid(C3DPairedCriterion criterion) =>
            criterion != null && criterion.Margin is > 0 and < 1 && criterion.MinimumLots >= 2
            && criterion.MinimumParts > 0 && criterion.MinimumDiscordantParts > 0;
    }
}
