using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace MvcVisionSystem
{
    internal enum C3DGageOrigin { Unverified, Synthetic, Field }
    internal enum C3DGageStatus { EvidenceRequired, LimitsExceeded, WithinApprovedLimits }

    internal sealed record C3DGageReference(string PartId, double Value, string Unit, string CertificateSha256);
    internal sealed record C3DGageCondition(string DeviceId, DateOnly Day, C3DToleranceRule Rule);

    internal sealed record C3DGagePlan(
        IReadOnlyList<C3DGageReference> References, IReadOnlyList<string> Operators, int Repeats,
        IReadOnlyList<C3DGageCondition> Conditions, double SigmaMultiplier, double MaximumAbsolutePartBias,
        double MaximumPercentTolerance)
    {
        internal string ComputeSha256() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
    }

    internal sealed record C3DGageReading(
        string DeviceId, string PartId, string OperatorId, int Repeat, string RemountId, C3DGageOrigin Origin,
        C3DDefectMeasurement Measurement, C3DToleranceEvidence Evidence);

    internal sealed record C3DGageObservation(C3DGageReading Reading, double Value, double Reference, double Error);
    internal sealed record C3DGageMeanSquares(double Parts, double Operators, double Interaction, double Residual);

    /// <summary>Keep the signed estimates visible. Only nonnegative variance components enter the totals.</summary>
    internal sealed record C3DGageComponents(
        double Repeatability, double OperatorEstimate, double InteractionEstimate, double PartEstimate)
    {
        internal double Operator => Math.Max(0, OperatorEstimate);
        internal double Interaction => Math.Max(0, InteractionEstimate);
        internal double PartToPart => Math.Max(0, PartEstimate);
        internal double Reproducibility => Operator + Interaction;
        internal double GageVariance => Repeatability + Reproducibility;
        internal double TotalVariance => GageVariance + PartToPart;
        internal double GageStandardDeviation => Math.Sqrt(GageVariance);
    }

    internal sealed record C3DGageResult(
        C3DGageCondition Condition, IReadOnlyList<C3DGageObservation> Observations,
        IReadOnlyDictionary<string, double> PartBias, double MeanBias, double ErrorVariance,
        C3DGageMeanSquares MeanSquares, C3DGageComponents Components, double PercentTolerance,
        bool BiasWithinLimit, bool VariationWithinLimit);

    /// <summary>Offline full crossed model. Each device and local capture day is a separate experiment.</summary>
    internal sealed record C3DGageStudy(C3DGagePlan Plan, string PlanSha256, string ObservationsSha256,
        IReadOnlyList<C3DGageResult> Results, C3DGageStatus Status)
    {
        internal static C3DGageStudy Evaluate(C3DGagePlan plan, IReadOnlyList<C3DGageReading> readings,
            string approvedPlanSha256, string verifiedObservationsSha256 = null)
        {
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(readings);
            if (plan.References is not { Count: >= 2 } || plan.Operators is not { Count: >= 2 }
                || plan.Conditions is not { Count: > 0 } || plan.Repeats < 2
                || !(plan.SigmaMultiplier > 0) || !double.IsFinite(plan.SigmaMultiplier)
                || plan.MaximumAbsolutePartBias < 0 || !double.IsFinite(plan.MaximumAbsolutePartBias)
                || plan.MaximumPercentTolerance < 0 || !double.IsFinite(plan.MaximumPercentTolerance))
                throw new InvalidDataException("Gage studies require a crossed design and finite acceptance criteria.");

            plan = plan with
            {
                References = Array.AsReadOnly(plan.References.ToArray()),
                Operators = Array.AsReadOnly(plan.Operators.ToArray()),
                Conditions = Array.AsReadOnly(plan.Conditions.ToArray())
            };
            var parts = new Dictionary<string, C3DGageReference>(StringComparer.Ordinal);
            var operators = new HashSet<string>(StringComparer.Ordinal);
            var conditions = new Dictionary<(string Device, DateOnly Day), C3DGageCondition>();
            var characteristic = plan.Conditions[0]?.Rule;
            foreach (var condition in plan.Conditions)
            {
                if (condition?.Rule == null || string.IsNullOrWhiteSpace(condition.DeviceId) || condition.Day == default
                    || condition.Rule.Metric != characteristic.Metric || condition.Rule.Unit != characteristic.Unit
                    || condition.Rule.DefectCode != characteristic.DefectCode
                    || !conditions.TryAdd((condition.DeviceId, condition.Day), condition))
                    throw new InvalidDataException("Each device/day must identify a unique study of the same characteristic.");
            }
            foreach (var part in plan.References)
            {
                if (part == null || string.IsNullOrWhiteSpace(part.PartId) || !parts.TryAdd(part.PartId, part)
                    || part.Unit != characteristic.Unit || !double.IsFinite(part.Value)
                    || part.CertificateSha256?.Length != 64 || !part.CertificateSha256.All(Uri.IsHexDigit)
                    || !part.CertificateSha256.Any(c => c != '0'))
                    throw new InvalidDataException("A part reference, unit or certificate is invalid.");
            }
            foreach (string id in plan.Operators)
                if (string.IsNullOrWhiteSpace(id) || !operators.Add(id))
                    throw new InvalidDataException("Operator identifiers must be present and unique.");

            long perCondition = checked((long)parts.Count * operators.Count * plan.Repeats);
            if (perCondition > int.MaxValue || readings.Count != perCondition * conditions.Count)
                throw new InvalidDataException("The reading count does not match the registered design.");

            var mounts = new HashSet<string>(StringComparer.Ordinal);
            var trials = new HashSet<(C3DGageCondition Condition, string Part, string Operator, int Repeat)>();
            var groups = plan.Conditions.ToDictionary(condition => condition, _ => new List<C3DGageObservation>());
            foreach (var reading in readings)
            {
                if (reading?.Evidence == null || reading.PartId == null || !parts.TryGetValue(reading.PartId, out var part)
                    || !operators.Contains(reading.OperatorId) || reading.Repeat < 1 || reading.Repeat > plan.Repeats
                    || string.IsNullOrWhiteSpace(reading.RemountId) || !mounts.Add(reading.RemountId)
                    || !conditions.TryGetValue((reading.DeviceId, DateOnly.FromDateTime(reading.Evidence.CapturedAt.Date)), out var condition)
                    || !trials.Add((condition, reading.PartId, reading.OperatorId, reading.Repeat)))
                    throw new InvalidDataException("A measurement is missing, duplicated or outside the registered study.");

                // Include out-of-tolerance readings. Filtering on pass/fail would bias the study.
                var review = C3DToleranceReview.Evaluate(reading.Measurement, condition.Rule, reading.Evidence);
                if (review.Value is not double value)
                    throw new InvalidDataException($"Unverified measurement {reading.RemountId}: {review.Reason}.");
                groups[condition].Add(new C3DGageObservation(reading, value, part.Value, Finite(value - part.Value)));
            }

            var results = plan.Conditions.Select(c => Analyze(plan, c, groups[c])).ToArray();
            string digest = plan.ComputeSha256();
            string observationsDigest = HashObservations(results);
            bool verified = string.Equals(approvedPlanSha256, digest, StringComparison.OrdinalIgnoreCase)
                && string.Equals(verifiedObservationsSha256, observationsDigest, StringComparison.OrdinalIgnoreCase)
                && results.All(group => group.Observations.All(row => row.Reading.Origin == C3DGageOrigin.Field));
            var status = !verified ? C3DGageStatus.EvidenceRequired
                : results.All(r => r.BiasWithinLimit && r.VariationWithinLimit)
                    ? C3DGageStatus.WithinApprovedLimits : C3DGageStatus.LimitsExceeded;
            return new C3DGageStudy(plan, digest, observationsDigest, Array.AsReadOnly(results), status);
        }

        private static string HashObservations(C3DGageResult[] results)
        {
            using var hash = SHA256.Create();
            using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
            JsonSerializer.Serialize(stream, results.SelectMany(group => group.Observations));
            stream.FlushFinalBlock();
            return Convert.ToHexString(hash.Hash);
        }

        private static C3DGageResult Analyze(C3DGagePlan plan, C3DGageCondition condition, List<C3DGageObservation> observations)
        {
            int parts = plan.References.Count, operators = plan.Operators.Count, repeats = plan.Repeats;
            var rows = observations.OrderBy(r => r.Reading.PartId, StringComparer.Ordinal)
                .ThenBy(r => r.Reading.OperatorId, StringComparer.Ordinal).ThenBy(r => r.Reading.Repeat).ToArray();

            // Shift the origin before computing effects so a large fixture offset does not dominate small deviations.
            double offset = rows[0].Value;
            double Center(C3DGageObservation row) => row.Value - offset;
            var byPart = rows.GroupBy(r => r.Reading.PartId).ToArray();
            var byOperator = rows.GroupBy(r => r.Reading.OperatorId);
            var byCell = rows.GroupBy(r => (Part: r.Reading.PartId, Operator: r.Reading.OperatorId));
            double grand = rows.Average(Center);
            var partMeans = byPart.ToDictionary(g => g.Key, g => g.Average(Center));
            var operatorMeans = byOperator.ToDictionary(g => g.Key, g => g.Average(Center));
            double residual = 0, interaction = 0;
            foreach (var cell in byCell)
            {
                double mean = cell.Average(Center);
                residual += cell.Sum(row => Square(Center(row) - mean));
                interaction += Square(mean - partMeans[cell.Key.Part] - operatorMeans[cell.Key.Operator] + grand);
            }

            // Balanced two-factor ANOVA with interaction retained; no automatic pooling or significance test.
            var ms = new C3DGageMeanSquares(
                Finite(partMeans.Values.Sum(m => Square(m - grand)) * operators * repeats / (parts - 1)),
                Finite(operatorMeans.Values.Sum(m => Square(m - grand)) * parts * repeats / (operators - 1)),
                Finite(interaction * repeats / ((parts - 1) * (operators - 1))),
                Finite(residual / (parts * operators * (repeats - 1))));
            var components = new C3DGageComponents(ms.Residual, (ms.Operators - ms.Interaction) / (parts * repeats),
                (ms.Interaction - ms.Residual) / repeats, (ms.Parts - ms.Interaction) / (operators * repeats));
            Finite(components.TotalVariance);

            var bias = byPart.ToDictionary(g => g.Key, g => Finite(g.Average(r => r.Error)));
            double meanBias = Finite(rows.Average(r => r.Error));
            double errorVariance = Finite(rows.Sum(r => Square(r.Error - meanBias)) / (rows.Length - 1));
            double width = Finite(condition.Rule.Upper - condition.Rule.Lower);
            double percent = Finite(100 * plan.SigmaMultiplier * components.GageStandardDeviation / width);
            var partBias = new System.Collections.ObjectModel.ReadOnlyDictionary<string, double>(bias);
            return new C3DGageResult(condition, Array.AsReadOnly(rows), partBias,
                meanBias, errorVariance, ms, components, percent,
                bias.Values.All(b => Math.Abs(b) <= plan.MaximumAbsolutePartBias), percent <= plan.MaximumPercentTolerance);
        }

        private static double Square(double value)
        {
            double square = Finite(value * value);
            if (value != 0 && square == 0) throw new InvalidDataException("Gage variance underflow.");
            return square;
        }

        private static double Finite(double value) =>
            double.IsFinite(value) ? value : throw new InvalidDataException("Gage statistics must be finite.");
    }
}
