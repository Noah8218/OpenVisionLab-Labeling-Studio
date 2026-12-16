using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace MvcVisionSystem
{
    internal readonly record struct PointCloudClick(uint PointId, bool Positive);

    /// <summary>Foreground flags align to the stream's full point ID vector, including background.</summary>
    internal sealed record PointCloudResponse(PointCloudClick Click, IReadOnlyList<bool> Foreground, double LatencyMs);

    internal enum PointCloudRunEnd { Completed, Failed, Cancelled }
    internal enum PointCloudReplayOutcome { Reached, BudgetMiss, Failed, Cancelled, Censored }

    /// <summary>Method is a caller-supplied method/version key. GPU statistics are declared by that run.</summary>
    internal sealed record PointCloudPredictionStream(
        string Method, string SourceSha256, string TargetSha256, bool UsesColor,
        IReadOnlyList<uint> PointIds, IReadOnlyList<PointCloudResponse> Responses, PointCloudRunEnd End,
        long? PeakGpuBytes, string OperatorSessionId = null);

    /// <summary>Null FixedPrompts identifies free correction, which requires distinct operator sessions.</summary>
    internal sealed record PointCloudReplayTrial(
        PointCloudInput Source, string ObjectId, IReadOnlyList<uint> TargetIds,
        IReadOnlyList<PointCloudClick> FixedPrompts, IReadOnlyList<PointCloudPredictionStream> Streams)
    {
        internal string ComputeTargetSha256() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { Source.SourceSha256, ObjectId, PointIds = TargetIds.Order() })));
    }

    internal sealed record PointCloudClickScore(PointCloudClick Click, int Intersection, int Union, double LatencyMs)
    {
        public double IoU => (double)Intersection / Union;
    }

    internal sealed record PointCloudReplayScore(
        string Method, string SourceSha256, string ObjectId, string TargetSha256, bool HasColor, bool UsesColor,
        string OperatorSessionId, IReadOnlyList<PointCloudClickScore> Curve, int? FirstHit,
        PointCloudReplayOutcome Outcome, long? DeclaredPeakGpuBytes);

    internal sealed record PointCloudReplaySummary(
        string Method, bool FixedReplay, bool HasColor, bool UsesColor, int Runs, int Reached,
        int BudgetMisses, int Failures, int Cancelled, int Censored, double? MedianClicksOnSuccess,
        int Responses, double? P95LatencyMs, int GpuReports, long? DeclaredPeakGpuBytes)
    {
        public int Observed => Reached + BudgetMisses + Failures;
        public double? ObservedFailureRate => Observed == 0 ? null : (double)(BudgetMisses + Failures) / Observed;
        public double FailureRateLowerBound => (double)(BudgetMisses + Failures) / Runs;
        public double FailureRateUpperBound => (double)(Runs - Reached) / Runs;
    }

    /// <summary>Scores supplied masks only. A malformed stream holds the whole comparison, including earlier cases.</summary>
    internal sealed record PointCloudReplay(
        double? TargetIoU, int ClickBudget, IReadOnlyList<PointCloudReplayScore> Scores,
        IReadOnlyList<PointCloudReplaySummary> Summaries, string HoldReason, int MissingIds, int InvalidIds)
    {
        public bool CanCompare => HoldReason == null;

        internal static PointCloudReplay Compare(IReadOnlyList<PointCloudReplayTrial> trials,
            IReadOnlyList<string> methods, int clickBudget, double targetIoU, CancellationToken cancellationToken = default)
        {
            PointCloudReplay Hold(string reason, int missing = 0, int invalid = 0) =>
                new(double.IsFinite(targetIoU) ? targetIoU : null, clickBudget, Array.Empty<PointCloudReplayScore>(), Array.Empty<PointCloudReplaySummary>(),
                    reason, missing, invalid);

            cancellationToken.ThrowIfCancellationRequested();
            if (trials == null || trials.Count == 0 || methods == null || methods.Count < 2
                || methods.Any(string.IsNullOrWhiteSpace) || methods.Distinct(StringComparer.Ordinal).Count() != methods.Count)
                return Hold("A nonempty trial plan and distinct method keys are required.");
            if (!double.IsFinite(targetIoU) || targetIoU <= 0 || targetIoU > 1 || clickBudget <= 0)
                return Hold("Invalid point IoU threshold or click budget.");

            var scores = new List<PointCloudReplayScore>();
            var sessions = new HashSet<string>(StringComparer.Ordinal);
            var fixedTargets = new HashSet<(string Source, string Object)>();
            var truthByObject = new Dictionary<(string Source, string Object), string>();
            foreach (var trial in trials)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = trial?.Source;
                if (source?.HasStablePointIds != true || string.IsNullOrWhiteSpace(trial.ObjectId)
                    || trial.TargetIds == null || trial.TargetIds.Count == 0 || trial.TargetIds.Count > source.PointCount)
                    return Hold("A labeled original point set and object ID are required.");
                var target = new HashSet<uint>();
                foreach (uint id in trial.TargetIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!source.ContainsPointId(id) || !target.Add(id))
                        return Hold("Unknown or duplicate target point ID.");
                }

                string digest = trial.ComputeTargetSha256();
                var key = (source.SourceSha256, trial.ObjectId);
                if (!truthByObject.TryAdd(key, digest) && truthByObject[key] != digest)
                    return Hold("Conflicting labels for the same object in a single source.");
                bool hasColor = HasColorChannels(source);
                var script = trial.FixedPrompts;
                if (script != null && (!fixedTargets.Add(key) || script.Count != clickBudget
                    || script.Any(click => !source.ContainsPointId(click.PointId) || click.Positive != target.Contains(click.PointId))))
                    return Hold("Fixed replay requires a unique target and a complete signed prompt script.");
                if (trial.Streams?.Count != methods.Count)
                    return Hold("Missing method stream.");

                var pending = new HashSet<string>(methods, StringComparer.Ordinal);
                foreach (var stream in trial.Streams)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (stream == null || !pending.Remove(stream.Method)
                        || !string.Equals(source.SourceSha256, stream.SourceSha256, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(digest, stream.TargetSha256, StringComparison.OrdinalIgnoreCase))
                        return Hold("Method, raw source hash or labeled target mismatch.");
                    if (script != null ? stream.OperatorSessionId != null
                        : string.IsNullOrWhiteSpace(stream.OperatorSessionId) || !sessions.Add(stream.OperatorSessionId))
                        return Hold("Fixed prompts and independent operator sessions cannot be interchanged.");
                    if (!Enum.IsDefined(stream.End) || stream.PeakGpuBytes < 0 || stream.UsesColor && !hasColor
                        || stream.Responses == null || stream.Responses.Count > clickBudget
                        || stream.End == PointCloudRunEnd.Completed && stream.Responses.Count == 0)
                        return Hold("Invalid run status, color input, GPU evidence or response count.");

                    // Even a mask with no foreground must identify the original background points.
                    // A failed or cancelled run before the first response may have no output map at all.
                    var ids = stream.PointIds;
                    var seen = new HashSet<uint>();
                    int invalid = 0;
                    if (ids != null)
                    {
                        foreach (uint id in ids)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!source.ContainsPointId(id) || !seen.Add(id)) invalid++;
                        }
                    }
                    if (invalid != 0 || seen.Count != source.PointCount && (seen.Count != 0 || stream.Responses.Count != 0))
                        return Hold("Output point IDs do not cover the original point set exactly once.", source.PointCount - seen.Count, invalid);

                    var curve = new List<PointCloudClickScore>();
                    int? firstHit = null;
                    foreach (var response in stream.Responses)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (response == null || !source.ContainsPointId(response.Click.PointId)
                            || script != null && response.Click != script[curve.Count]
                            || !double.IsFinite(response.LatencyMs) || response.LatencyMs < 0)
                            return Hold("Invalid prompt prefix or response latency.");
                        int length = response.Foreground?.Count ?? 0;
                        if (length != source.PointCount)
                            return Hold("Incomplete or oversized mask.", Math.Max(0, source.PointCount - length), Math.Max(0, length - source.PointCount));
                        int intersection = 0, union = target.Count;
                        for (int i = 0; i < length; i++)
                        {
                            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                            if (!response.Foreground[i]) continue;
                            if (target.Contains(ids[i])) intersection++;
                            else union++;
                        }
                        var step = new PointCloudClickScore(response.Click, intersection, union, response.LatencyMs);
                        curve.Add(step);
                        if (!firstHit.HasValue && step.IoU >= targetIoU) firstHit = curve.Count;
                    }

                    var outcome = stream.End switch
                    {
                        PointCloudRunEnd.Failed => PointCloudReplayOutcome.Failed,
                        PointCloudRunEnd.Cancelled => PointCloudReplayOutcome.Cancelled,
                        _ when firstHit.HasValue => PointCloudReplayOutcome.Reached,
                        _ when curve.Count == clickBudget => PointCloudReplayOutcome.BudgetMiss,
                        _ => PointCloudReplayOutcome.Censored
                    };
                    scores.Add(new PointCloudReplayScore(stream.Method, source.SourceSha256, trial.ObjectId, digest,
                        hasColor, stream.UsesColor, stream.OperatorSessionId, curve.AsReadOnly(), firstHit, outcome, stream.PeakGpuBytes));
                }
            }

            var summaries = scores.GroupBy(s => (s.Method, Fixed: s.OperatorSessionId == null, s.HasColor, s.UsesColor))
                .Select(group => Summarize(group.ToArray())).ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            return new PointCloudReplay(targetIoU, clickBudget, scores.AsReadOnly(), Array.AsReadOnly(summaries), null, 0, 0);
        }

        private static bool HasColorChannels(PointCloudInput source)
        {
            var names = source.Properties.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return names.IsSupersetOf(new[] { "red", "green", "blue" }) || names.IsSupersetOf(new[] { "r", "g", "b" })
                || source.Properties.Any(p => (p.Name is "rgb" or "rgba")
                    && (p.Scalar is PointCloudScalar.UInt32 or PointCloudScalar.Float32));
        }

        private static PointCloudReplaySummary Summarize(PointCloudReplayScore[] scores)
        {
            int Count(PointCloudReplayOutcome outcome) => scores.Count(s => s.Outcome == outcome);
            var first = scores[0];
            var hits = scores.Where(s => s.Outcome == PointCloudReplayOutcome.Reached).Select(s => s.FirstHit.Value).Order().ToArray();
            var latencies = scores.SelectMany(s => s.Curve).Select(step => step.LatencyMs).Order().ToArray();
            int n = hits.Length;
            return new PointCloudReplaySummary(first.Method, first.OperatorSessionId == null, first.HasColor, first.UsesColor,
                scores.Length, n, Count(PointCloudReplayOutcome.BudgetMiss), Count(PointCloudReplayOutcome.Failed),
                Count(PointCloudReplayOutcome.Cancelled), Count(PointCloudReplayOutcome.Censored),
                n == 0 ? null : (hits[(n - 1) / 2] + (double)hits[n / 2]) / 2,
                latencies.Length, latencies.Length == 0 ? null : latencies[(int)((95L * latencies.Length - 1) / 100)],
                scores.Count(s => s.DeclaredPeakGpuBytes.HasValue), scores.Max(s => s.DeclaredPeakGpuBytes));
        }
    }
}
