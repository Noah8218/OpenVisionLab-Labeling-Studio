using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Part = (string LotId, string SpecimenId, string PartId);

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed record C3DCaptureCondition(Guid TransactionId, string Equipment, string TimeBand);

    /// <summary>External observation for the first row-major cell of one truth component in this plan.</summary>
    public sealed record C3DDepthBand(string EvaluationFingerprint, Guid TransactionId, int Row, int Column, string DefectCode,
        string Band, string Unit, string CalibrationSha256, string EvidenceSha256);

    /// <summary>Leave-one-part-out sensitivity removes all observations of a physical part together. This is not a confidence interval.</summary>
    public sealed record C3DConditionRate(int Failures, int Denominator, int ContributingParts, string UnavailableReason,
        double? LeaveOnePartOutMin, double? LeaveOnePartOutMax)
    {
        public double? Rate => Denominator == 0 ? null : Failures / (double)Denominator;
        public string SensitivityUnavailableReason => UnavailableReason ?? (ContributingParts < 2 ? "InsufficientParts" : null);
    }

    public sealed record C3DContextSlice(string Axis, string Value, bool Mixed, int SelectedCaptures, int ExcludedCaptures,
        int FalsePositiveEvents, int ExcludedPredictions, C3DConditionRate EventMiss, C3DConditionRate PartMiss, C3DConditionRate PartFalseAlarm);

    public sealed record C3DEventSlice(string Axis, string Value, string Unit, C3DConditionRate EventMiss);

    /// <summary>Each axis partitions its own unit independently. Null values are unknown unless marked Mixed.</summary>
    public sealed record C3DConditionReport(C3DInspectionScore Overall, IReadOnlyList<C3DContextSlice> ContextSlices,
        IReadOnlyList<C3DEventSlice> EventSlices)
    {
        public static C3DConditionReport Evaluate(C3DEvaluationPlan plan, IReadOnlyDictionary<Guid, C3DDefectPrediction[]> predictions,
            IReadOnlyList<C3DCaptureCondition> conditions = null, IReadOnlyList<C3DDepthBand> depths = null)
        {
            ArgumentNullException.ThrowIfNull(plan);
            var transactions = plan.Judgments.Select(j => j.Source.TransactionId).ToHashSet();
            var metadata = new Dictionary<Guid, C3DCaptureCondition>();
            foreach (var item in conditions ?? Array.Empty<C3DCaptureCondition>())
            {
                if (item == null || !transactions.Contains(item.TransactionId) || !metadata.TryAdd(item.TransactionId, item))
                    throw new InvalidDataException("Each condition must refer to a different selected transaction.");
            }

            var bands = new Dictionary<(Guid, int, int, string), C3DDepthBand>();
            foreach (var item in depths ?? Array.Empty<C3DDepthBand>())
            {
                if (item == null || item.EvaluationFingerprint != plan.Fingerprint
                    || !plan.MatchesCalibration(item.TransactionId, item.CalibrationSha256)
                    || string.IsNullOrWhiteSpace(item.Band) || string.IsNullOrWhiteSpace(item.Unit)
                    || item.EvidenceSha256?.Length != 64 || !item.EvidenceSha256.All(Uri.IsHexDigit)
                    || !bands.TryAdd((item.TransactionId, item.Row, item.Column, item.DefectCode), item))
                    throw new InvalidDataException("Depth requires a unique event, matching evaluation and calibration, band, unit and evidence SHA-256.");
            }

            var contexts = new Dictionary<(string Axis, string Value, bool Mixed), Context>();
            var eventGroups = new Dictionary<(string Axis, string Value, string Unit), Counts>();
            var captures = new List<C3DScoredCapture>();
            var overall = C3DInspectionScore.Evaluate(plan, predictions, captures.Add);
            foreach (var group in captures.GroupBy(c => (c.Truth.Source.LotId, c.Truth.Source.SpecimenId, c.Truth.Source.PartId)))
            {
                Part part = group.Key;
                var included = group.Where(c => c.Included).ToArray();
                foreach (var capture in group)
                {
                    Guid id = capture.Truth.Source.TransactionId;
                    foreach (var ev in capture.Events)
                    {
                        bands.Remove((id, ev.Row, ev.Column, ev.Code), out var depth);
                        AddEvent("Type", ev.Code, null, part, ev);
                        AddEvent("Area", ev.AreaCells.ToString(CultureInfo.InvariantCulture), "cells", part, ev);
                        AddEvent("Depth", depth?.Band, depth?.Unit, part, ev);
                    }
                }

                AddContext("Lot", _ => part.LotId);
                AddContext("Equipment", id => metadata.GetValueOrDefault(id)?.Equipment);
                AddContext("TimeBand", id => metadata.GetValueOrDefault(id)?.TimeBand);

                void AddContext(string axis, Func<Guid, string> select)
                {
                    Context Get(string value, bool mixed = false)
                    {
                        var key = (axis, value, mixed);
                        if (!contexts.TryGetValue(key, out var bucket))
                            contexts.Add(key, bucket = new Context());
                        return bucket;
                    }

                    var values = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var capture in group)
                    {
                        string value = select(capture.Truth.Source.TransactionId);
                        if (string.IsNullOrWhiteSpace(value)) value = null;
                        var bucket = Get(value);
                        bucket.Selected++;
                        bucket.ExcludedPredictions += capture.ExcludedPredictions;
                        if (!capture.Included)
                        {
                            bucket.Excluded++;
                            continue;
                        }
                        values.Add(value);
                        bucket.FalsePositiveEvents += capture.Predictions - capture.Events.Count(ev => ev.Matched);
                        foreach (var ev in capture.Events)
                            bucket.Events.Add(part, !ev.Matched);
                    }

                    // Captures keep their own conditions. A part contributes once, with missing taking precedence over mixed.
                    if (included.Length == 0) return;
                    var target = values.Contains(null) ? Get(null) : values.Count == 1 ? Get(values.Single()) : Get(null, true);
                    bool reported = included.Any(c => c.Predictions > 0);
                    if (included[0].Truth.PartDisposition == "defect")
                        target.PositiveParts.Add(part, !reported);
                    else
                        target.NormalParts.Add(part, reported);
                }
            }
            if (bands.Count != 0)
                throw new InvalidDataException("A depth band does not match the first eligible cell and exact code of a truth event.");

            var contextRows = contexts.OrderBy(pair => pair.Key.Axis, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Mixed).ThenBy(pair => pair.Key.Value, StringComparer.Ordinal)
                .Select(pair => pair.Value.ToSlice(pair.Key.Axis, pair.Key.Value, pair.Key.Mixed)).ToArray();
            var eventRows = eventGroups.OrderBy(pair => pair.Key.Axis, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Unit, StringComparer.Ordinal).ThenBy(pair => pair.Key.Value, StringComparer.Ordinal)
                .Select(pair => new C3DEventSlice(pair.Key.Axis, pair.Key.Value, pair.Key.Unit, pair.Value.Rate("NoPositiveEvents"))).ToArray();
            return new C3DConditionReport(overall, Array.AsReadOnly(contextRows), Array.AsReadOnly(eventRows));

            void AddEvent(string axis, string value, string unit, Part part, C3DMatchedTruthComponent ev)
            {
                var key = (axis, value, unit);
                if (!eventGroups.TryGetValue(key, out var counts))
                    eventGroups.Add(key, counts = new Counts());
                counts.Add(part, !ev.Matched);
            }
        }

        private sealed class Context
        {
            internal int Selected, Excluded, FalsePositiveEvents, ExcludedPredictions;
            internal readonly Counts Events = new(), PositiveParts = new(), NormalParts = new();

            internal C3DContextSlice ToSlice(string axis, string value, bool mixed) =>
                new(axis, value, mixed, Selected, Excluded, FalsePositiveEvents, ExcludedPredictions,
                    Events.Rate("NoPositiveEvents"), PositiveParts.Rate("NoPositiveParts"), NormalParts.Rate("NoNormalParts"));
        }

        private sealed class Counts
        {
            private readonly Dictionary<Part, (int Failures, int Total)> byPart = new();

            internal void Add(Part part, bool failed)
            {
                var previous = byPart.GetValueOrDefault(part);
                byPart[part] = (previous.Failures + (failed ? 1 : 0), previous.Total + 1);
            }

            internal C3DConditionRate Rate(string noDenominator)
            {
                int failures = byPart.Values.Sum(item => item.Failures);
                int total = byPart.Values.Sum(item => item.Total);
                if (byPart.Count < 2)
                    return new C3DConditionRate(failures, total, byPart.Count, total == 0 ? noDenominator : null, null, null);
                double Without((int Failures, int Total) item) => (failures - item.Failures) / (double)(total - item.Total);
                return new C3DConditionRate(failures, total, byPart.Count, null, byPart.Values.Min(Without), byPart.Values.Max(Without));
            }
        }
    }
}
