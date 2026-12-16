using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MvcVisionSystem._1._Core
{
    // Group keys are the canonical A10 keys. A row without a payload may still connect source groups.
    public sealed record LabelReviewSamplingSource(string RowIdentity, string ContentIdentity, string Split,
        IReadOnlyList<string> GroupKeys, Func<LabelReviewSamplingPayload> Load);
    public sealed record LabelReviewSamplingPayload(LabelReviewImage Image, string EmbeddingSpace, IReadOnlyList<double> Embedding);
    public sealed record LabelReviewSamplingExclusion(string RowIdentity, string Reason, string RepresentativeRowIdentity = null,
        bool HasTrainingImageWarning = false, bool HasUnknownTrainingWarning = false);
    public sealed record LabelReviewNeighbor(string RowIdentity, double CosineDistance);
    public sealed record LabelReviewRankedImage(string RowIdentity, string ContentIdentity, string EvidenceIdentity,
        double Uncertainty, LabelReviewNeighbor NearestNeighbor);
    public enum LabelReviewSamplingMethod { Random, Uncertainty, Diversity }
    public enum LabelReviewPrefixStop { Complete, BudgetExceeded, MissingReview, StaleReview, InvalidReview }
    public sealed record LabelReviewObservation(string EvidenceIdentity, TimeSpan Duration, IReadOnlyList<string> DefectIdentities);
    public sealed record LabelReviewValidationMisses(string CohortIdentity, string CheckpointIdentity, int MissedDefects);
    public sealed record LabelReviewValidationPair(LabelReviewValidationMisses Before, LabelReviewValidationMisses After);
    public sealed record LabelReviewBudgetResult(TimeSpan Budget, TimeSpan ReviewTime, IReadOnlyList<string> ReviewedRowIdentities,
        int DiscoveredDefects, LabelReviewPrefixStop Stop, string NextRowIdentity, int? MissReduction)
    {
        public double? DefectsPerReviewHour => ReviewTime > TimeSpan.Zero ? DiscoveredDefects / ReviewTime.TotalHours : null;
    }
    public sealed record LabelReviewSamplingCurve(LabelReviewSamplingMethod Method, IReadOnlyList<LabelReviewBudgetResult> Points);

    public sealed class LabelReviewSamplingPlan
    {
        internal LabelReviewSamplingPlan(LabelReviewRankedImage[] random, LabelReviewRankedImage[] uncertainty,
            LabelReviewRankedImage[] diversity, LabelReviewSamplingExclusion[] excluded)
        {
            Random = Array.AsReadOnly(random);
            Uncertainty = Array.AsReadOnly(uncertainty);
            Diversity = Array.AsReadOnly(diversity);
            Excluded = Array.AsReadOnly(excluded);
        }

        public IReadOnlyList<LabelReviewRankedImage> Random { get; }
        public IReadOnlyList<LabelReviewRankedImage> Uncertainty { get; }
        public IReadOnlyList<LabelReviewRankedImage> Diversity { get; }
        public IReadOnlyList<LabelReviewSamplingExclusion> Excluded { get; }
    }

    public static class LabelReviewSampling
    {
        public static LabelReviewSamplingPlan Prepare(IReadOnlyList<LabelReviewSamplingSource> sources,
            LabelSuspicionModelIdentity inspectionModel, IReadOnlyDictionary<LabelSuspicionModelIdentity, string> expectedSettings,
            string embeddingSpace, int embeddingDimension, int seed, double diversityWeight)
        {
            ArgumentNullException.ThrowIfNull(sources);
            ArgumentNullException.ThrowIfNull(expectedSettings);
            ArgumentException.ThrowIfNullOrWhiteSpace(embeddingSpace);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(embeddingDimension);
            if (!double.IsFinite(diversityWeight) || diversityWeight < 0 || diversityWeight > 1)
                throw new ArgumentOutOfRangeException(nameof(diversityWeight));
            var settings = new Dictionary<LabelSuspicionModelIdentity, string>(expectedSettings);
            var models = LabelSuspicionReviewService.ValidateReviewModels(inspectionModel, settings);
            if (sources.Any(source => source == null || string.IsNullOrWhiteSpace(source.RowIdentity) || string.IsNullOrWhiteSpace(source.ContentIdentity))
                || sources.Select(source => source.RowIdentity).Distinct(StringComparer.Ordinal).Count() != sources.Count)
                throw new ArgumentException("Every source needs a unique row identity and a declared content identity.", nameof(sources));

            var nodes = sources.ToDictionary(source => new YoloDatasetSplitImage
            {
                ImageName = source.RowIdentity,
                SourceSha256 = source.ContentIdentity,
                GroupKeys = (source.GroupKeys ?? Array.Empty<string>()).Where(key => !string.IsNullOrWhiteSpace(key))
                    .Prepend("content:" + source.ContentIdentity.ToLowerInvariant()).ToArray()
            }, source => source);
            var splits = nodes.ToDictionary(row => row.Key, row => YoloDatasetSplitService.NormalizeAssignmentSplit(row.Value.Split));
            var heldOut = YoloDatasetSplitService.BuildConnectedGroups(nodes.Keys, null)
                .Where(group => group.Any(node => splits[node] is YoloDatasetSplitService.ValidMode or YoloDatasetSplitService.TestMode))
                .SelectMany(group => group).ToHashSet();
            var excluded = new List<LabelReviewSamplingExclusion>();
            var admitted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (node, split) in splits)
            {
                if (split.Length == 0) excluded.Add(new(node.ImageName, "SplitUnavailable"));
                else if (split != YoloDatasetSplitService.TrainMode) excluded.Add(new(node.ImageName, "SplitNotTraining"));
                else if (heldOut.Contains(node)) excluded.Add(new(node.ImageName, "HeldOutGroup"));
                else admitted.Add(node.ImageName);
            }

            // Lot and capture keys enforce partition isolation but do not collapse otherwise distinct originals.
            var originalNodes = nodes.Keys.Select(node => new YoloDatasetSplitImage
            {
                ImageName = node.ImageName,
                SourceSha256 = node.SourceSha256,
                GroupKeys = node.GroupKeys.Where(key => key.StartsWith("content:", StringComparison.Ordinal)
                    || key.StartsWith("original:", StringComparison.Ordinal)).ToArray()
            }).ToArray();
            var representatives = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in YoloDatasetSplitService.BuildConnectedGroups(originalNodes, null))
            {
                var contents = group.Where(node => admitted.Contains(node.ImageName)).OrderBy(node => node.ImageName, StringComparer.Ordinal)
                    .GroupBy(node => node.SourceSha256, StringComparer.OrdinalIgnoreCase).ToArray();
                if (contents.Length == 0) continue;
                string representative = contents[0].First().ImageName;
                representatives.Add(representative);
                foreach (var content in contents)
                {
                    string first = content.First().ImageName;
                    if (first != representative) excluded.Add(new(first, "DuplicateOriginal", representative));
                    foreach (var duplicate in content.Skip(1))
                        excluded.Add(new(duplicate.ImageName, "DuplicateContent", representative));
                }
            }

            var policy = new LabelSuspicionReviewService();
            var eligible = new List<(LabelReviewRankedImage Row, double[] Vector)>();
            foreach (var source in nodes.Values.Where(source => representatives.Contains(source.RowIdentity))
                .OrderBy(source => source.RowIdentity, StringComparer.Ordinal))
            {
                var payload = source.Load?.Invoke();
                var image = payload?.Image;
                if (image == null || string.IsNullOrWhiteSpace(image.FileName)
                    || !string.Equals(image.ImageIdentity, source.ContentIdentity, StringComparison.OrdinalIgnoreCase))
                {
                    excluded.Add(new(source.RowIdentity, "PayloadIdentityMismatch"));
                    continue;
                }
                var score = policy.ScoreReviewImage(image, inspectionModel, settings, models, out var exclusion);
                if (score == null)
                {
                    excluded.Add(new(source.RowIdentity, exclusion.Reason, HasTrainingImageWarning: exclusion.HasTrainingImageWarning,
                        HasUnknownTrainingWarning: exclusion.HasUnknownTrainingWarning));
                    continue;
                }
                var vector = payload.EmbeddingSpace == embeddingSpace ? NormalizeEmbedding(payload.Embedding, embeddingDimension) : null;
                if (vector == null)
                {
                    excluded.Add(new(source.RowIdentity, "InvalidEmbedding"));
                    continue;
                }
                eligible.Add((new(source.RowIdentity, source.ContentIdentity, score.Evidence, score.Uncertainty, null), vector));
            }

            double[][] vectors = eligible.Select(row => row.Vector).ToArray();
            var neighbors = new LabelReviewNeighbor[eligible.Count];
            for (int left = 0; left < eligible.Count; left++)
                for (int right = left + 1; right < eligible.Count; right++)
                {
                    double distance = CosineDistance(vectors[left], vectors[right]);
                    if (neighbors[left] == null || distance < neighbors[left].CosineDistance)
                        neighbors[left] = new(eligible[right].Row.RowIdentity, distance);
                    if (neighbors[right] == null || distance < neighbors[right].CosineDistance)
                        neighbors[right] = new(eligible[left].Row.RowIdentity, distance);
                }

            var rows = eligible.Select((item, i) => item.Row with { NearestNeighbor = neighbors[i] }).ToArray();
            var random = rows.ToArray();
            new Random(seed).Shuffle(random);
            var uncertainty = rows.OrderByDescending(row => row.Uncertainty).ToArray();
            var diversity = SelectDiverse(rows, vectors, diversityWeight);
            return new(random, uncertainty, diversity, excluded.OrderBy(item => item.RowIdentity, StringComparer.Ordinal).ToArray());
        }

        public static IReadOnlyList<LabelReviewSamplingCurve> Evaluate(LabelReviewSamplingPlan plan, IReadOnlyList<TimeSpan> budgets,
            IReadOnlyDictionary<string, LabelReviewObservation> reviews,
            IReadOnlyDictionary<(LabelReviewSamplingMethod Method, TimeSpan Budget), LabelReviewValidationPair> validation = null)
        {
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(budgets);
            ArgumentNullException.ThrowIfNull(reviews);
            if (budgets.Count == 0 || budgets.Any(budget => budget <= TimeSpan.Zero))
                throw new ArgumentException("Specify at least one positive review budget.", nameof(budgets));
            var checkpoints = budgets.Distinct().OrderBy(budget => budget).ToArray();
            var missReductions = new Dictionary<(LabelReviewSamplingMethod Method, TimeSpan Budget), int>();
            if (validation != null)
            {
                LabelReviewValidationMisses baseline = null;
                var checkpointByBudget = new Dictionary<TimeSpan, string>();
                foreach (var (key, pair) in validation)
                {
                    if (!Enum.IsDefined(key.Method) || !checkpoints.Contains(key.Budget) || pair?.Before == null || pair.After == null
                        || string.IsNullOrWhiteSpace(pair.Before.CohortIdentity) || string.IsNullOrWhiteSpace(pair.Before.CheckpointIdentity)
                        || pair.Before.CohortIdentity != pair.After.CohortIdentity || pair.Before.CheckpointIdentity != pair.After.CheckpointIdentity
                        || pair.Before.MissedDefects < 0 || pair.After.MissedDefects < 0)
                        throw new ArgumentException("Each pair must use the same validation cohort and checkpoint for a requested method and budget.", nameof(validation));
                    if (baseline != null && (baseline.CohortIdentity != pair.Before.CohortIdentity || baseline.MissedDefects != pair.Before.MissedDefects))
                        throw new ArgumentException("All validation pairs must use the same cohort and baseline miss count.", nameof(validation));
                    if (checkpointByBudget.TryGetValue(key.Budget, out string checkpoint) && checkpoint != pair.Before.CheckpointIdentity)
                        throw new ArgumentException("All methods at a budget must use the same validation checkpoint.", nameof(validation));
                    baseline ??= pair.Before;
                    checkpointByBudget.TryAdd(key.Budget, pair.Before.CheckpointIdentity);
                    missReductions.Add(key, pair.Before.MissedDefects - pair.After.MissedDefects);
                }
            }
            var outcomes = new Dictionary<string, LabelReviewObservation>(reviews, StringComparer.Ordinal);
            LabelReviewSamplingCurve Measure(LabelReviewSamplingMethod method, IReadOnlyList<LabelReviewRankedImage> order)
            {
                var discovered = new HashSet<string>(StringComparer.Ordinal);
                var reviewed = new List<string>();
                var points = new List<LabelReviewBudgetResult>();
                TimeSpan elapsed = TimeSpan.Zero;
                foreach (TimeSpan budget in checkpoints)
                {
                    LabelReviewPrefixStop stop = LabelReviewPrefixStop.Complete;
                    while (reviewed.Count < order.Count)
                    {
                        var row = order[reviewed.Count];
                        outcomes.TryGetValue(row.RowIdentity, out var review);
                        stop = GetReviewStop(row, review, budget - elapsed);
                        if (stop != LabelReviewPrefixStop.Complete) break;
                        elapsed += review.Duration;
                        reviewed.Add(row.RowIdentity);
                        discovered.UnionWith(review.DefectIdentities);
                    }
                    bool measuredPrefix = elapsed > TimeSpan.Zero
                        && (stop is LabelReviewPrefixStop.Complete or LabelReviewPrefixStop.BudgetExceeded);
                    points.Add(new(budget, elapsed, Array.AsReadOnly(reviewed.ToArray()), discovered.Count, stop,
                        reviewed.Count < order.Count ? order[reviewed.Count].RowIdentity : null,
                        measuredPrefix && missReductions.TryGetValue((method, budget), out int delta) ? delta : null));
                }
                return new(method, points.AsReadOnly());
            }
            return Array.AsReadOnly(new[]
            {
                Measure(LabelReviewSamplingMethod.Random, plan.Random),
                Measure(LabelReviewSamplingMethod.Uncertainty, plan.Uncertainty),
                Measure(LabelReviewSamplingMethod.Diversity, plan.Diversity)
            });
        }

        private static double[] NormalizeEmbedding(IReadOnlyList<double> embedding, int dimension)
        {
            if (embedding?.Count != dimension) return null;
            var vector = embedding.ToArray();
            if (vector.Any(value => !double.IsFinite(value))) return null;
            double scale = vector.Max(value => Math.Abs(value));
            if (scale == 0) return null;
            double squaredLength = 0;
            for (int i = 0; i < vector.Length; i++)
            {
                vector[i] /= scale;
                squaredLength += vector[i] * vector[i];
            }
            double length = Math.Sqrt(squaredLength);
            for (int i = 0; i < vector.Length; i++) vector[i] /= length;
            return vector;
        }

        private static double CosineDistance(double[] left, double[] right)
        {
            double dot = 0;
            for (int i = 0; i < left.Length; i++) dot += left[i] * right[i];
            return 1 - Math.Clamp(dot, -1, 1);
        }

        // ponytail: full greedy ranking scans the remaining candidates; it keeps one distance per image.
        private static LabelReviewRankedImage[] SelectDiverse(LabelReviewRankedImage[] rows, double[][] vectors, double weight)
        {
            var ranked = new LabelReviewRankedImage[rows.Length];
            var selected = new bool[rows.Length];
            var nearest = new double[rows.Length];
            for (int position = 0; position < ranked.Length; position++)
            {
                int best = -1;
                double bestScore = double.NegativeInfinity;
                for (int i = 0; i < rows.Length; i++)
                {
                    if (selected[i]) continue;
                    double score = position == 0 ? rows[i].Uncertainty : (1 - weight) * rows[i].Uncertainty + weight * nearest[i] / 2;
                    if (score <= bestScore) continue;
                    best = i;
                    bestScore = score;
                }
                selected[best] = true;
                ranked[position] = rows[best];
                for (int i = 0; i < rows.Length; i++)
                {
                    if (selected[i]) continue;
                    double distance = CosineDistance(vectors[i], vectors[best]);
                    nearest[i] = position == 0 ? distance : Math.Min(nearest[i], distance);
                }
            }
            return ranked;
        }

        private static LabelReviewPrefixStop GetReviewStop(LabelReviewRankedImage row, LabelReviewObservation review, TimeSpan remaining)
        {
            if (review == null) return LabelReviewPrefixStop.MissingReview;
            if (review.EvidenceIdentity != row.EvidenceIdentity) return LabelReviewPrefixStop.StaleReview;
            if (review.Duration <= TimeSpan.Zero || review.DefectIdentities == null || review.DefectIdentities.Any(string.IsNullOrWhiteSpace))
                return LabelReviewPrefixStop.InvalidReview;
            return review.Duration > remaining ? LabelReviewPrefixStop.BudgetExceeded : LabelReviewPrefixStop.Complete;
        }
    }
}
