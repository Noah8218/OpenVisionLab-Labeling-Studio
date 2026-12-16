using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace MvcVisionSystem._1._Core
{
    internal enum AssemblyCoverage { Unknown, Inspectable, Occluded }

    internal enum AssemblyHold
    {
        None, Identity, Alignment, Layout, Coverage, Occluded, IncompleteSearch, Protected,
        AmbiguousPart, LowConfidence, AmbiguousDistance
    }

    [Flags]
    internal enum AssemblyFault { None = 0, Count = 1, Missing = 2, Extra = 4, Order = 8, Class = 16, Rotation = 32, Distance = 64 }

    internal sealed record AssemblyFrame(YoloDatasetIndustrialIdentity Capture, Size ImageSize, string ImageSha256,
        string AlignmentSha256, string LabelBookSha256);

    // The caller supplies the aligned search rectangles in assembly order. An empty slot must be explicit.
    internal sealed record AssemblySlot(TemplateRepeatTarget Target, string ExpectedClass,
        int? RequiredRotationDegrees = null, bool MustBeEmpty = false);

    internal sealed record AssemblySpacing(string From, string To, double MinimumPixels, double MaximumPixels);

    internal sealed record AssemblyLayout(IReadOnlyList<AssemblySlot> Slots, IReadOnlyList<string> SearchClasses,
        IReadOnlyList<AssemblySpacing> Spacings, double MinimumConfidence);

    internal sealed record AssemblySearch(AssemblyFrame Frame, TemplateRepeatReviewPlan Plan);
    internal sealed record AssemblyPart(AssemblySlot Slot, string ObservedClass, TemplateRepeatObservation Representative);
    internal sealed record AssemblyCount(string ClassName, int Expected, int Observed);
    internal sealed record AssemblyDistance(AssemblySpacing Rule, double SmallestPixels, double LargestPixels, bool InRange);
    internal sealed record AssemblyTruth(AssemblyFrame Frame, bool LogicalDefect, bool AppearanceDefect);

    internal sealed record AssemblyConfusion(int TruePositive, int FalsePositive, int FalseNegative, int TrueNegative,
        int HeldPositive, int HeldNegative);

    /// <summary>
    /// Offline review of declared image-space slots only. Every searched class must report every slot.
    /// Appearance is an independent observation and never fills in missing logical evidence.
    /// </summary>
    internal sealed record LogicalAssemblyReview(AssemblyFrame Frame, AnomalyImageReviewState Appearance,
        AssemblyHold Hold, string HoldSlot, AssemblyFault Faults, IReadOnlyList<AssemblyPart> Parts,
        IReadOnlyList<AssemblyCount> Counts, IReadOnlyList<AssemblyDistance> Distances)
    {
        internal AnomalyImageReviewState Logical => Hold != AssemblyHold.None ? AnomalyImageReviewState.Unreviewed
            : Faults == AssemblyFault.None ? AnomalyImageReviewState.Normal : AnomalyImageReviewState.Abnormal;

        internal static LogicalAssemblyReview Assess(
            AssemblyFrame frame, bool alignmentConfirmed, AssemblyLayout layout,
            IReadOnlyDictionary<string, AssemblyCoverage> coverage, IReadOnlyList<AssemblySearch> searches,
            AnomalyImageReviewState appearance)
        {
            ArgumentNullException.ThrowIfNull(frame);
            if (!Enum.IsDefined(appearance)) throw new ArgumentOutOfRangeException(nameof(appearance));
            LogicalAssemblyReview Review(AssemblyHold reason, string slot = null) =>
                new(frame, appearance, reason, slot, AssemblyFault.None, [], [], []);

            if (!Identified(frame)) return Review(AssemblyHold.Identity);
            if (!alignmentConfirmed || !Digest(frame.AlignmentSha256)) return Review(AssemblyHold.Alignment);
            if (layout?.Slots is not { Count: > 0 } || layout.SearchClasses is not { Count: > 0 } || layout.Spacings == null
                || !double.IsFinite(layout.MinimumConfidence) || layout.MinimumConfidence < 0 || layout.MinimumConfidence > 1)
                return Review(AssemblyHold.Layout);

            var classes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in layout.SearchClasses)
                if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || !classes.Add(name))
                    return Review(AssemblyHold.Layout);
            var slots = new Dictionary<string, AssemblySlot>(StringComparer.Ordinal);
            foreach (var slot in layout.Slots)
            {
                if (slot?.Target == null || string.IsNullOrWhiteSpace(slot.Target.Id) || !slots.TryAdd(slot.Target.Id, slot)
                    || !InFrame(slot.Target.SearchBounds, frame.ImageSize)
                    || (slot.MustBeEmpty ? slot.ExpectedClass != null || slot.RequiredRotationDegrees != null
                        : !layout.SearchClasses.Contains(slot.ExpectedClass, StringComparer.Ordinal))
                    || slot.RequiredRotationDegrees is not (null or 0 or 90 or 180 or 270))
                    return Review(AssemblyHold.Layout);
                if (slot.Target.AlreadyEdited) return Review(AssemblyHold.Protected, slot.Target.Id);
            }

            if (coverage == null || coverage.Count != slots.Count || coverage.Keys.Any(key => !slots.ContainsKey(key)))
                return Review(AssemblyHold.Coverage);
            foreach (string id in slots.Keys)
            {
                if (coverage[id] == AssemblyCoverage.Occluded) return Review(AssemblyHold.Occluded, id);
                if (coverage[id] != AssemblyCoverage.Inspectable) return Review(AssemblyHold.Coverage, id);
            }
            if (searches == null || searches.Count != classes.Count)
                return Review(AssemblyHold.IncompleteSearch);

            var candidates = new Dictionary<string, (string ClassName, IReadOnlyList<TemplateRepeatObservation> Hits)>(StringComparer.Ordinal);
            var remaining = new HashSet<string>(layout.SearchClasses, StringComparer.Ordinal);
            foreach (var search in searches)
            {
                if (search?.Frame != frame) return Review(AssemblyHold.Identity);
                var plan = search.Plan;
                if (plan == null || !plan.IsComplete || plan.SearchIssues is not { Count: 0 } || plan.Targets?.Count != slots.Count
                    || !remaining.Remove(plan.ClassName))
                    return Review(AssemblyHold.IncompleteSearch);

                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in plan.Targets)
                {
                    string id = row?.Target?.Id;
                    if (id == null || !slots.TryGetValue(id, out var slot) || row.Target != slot.Target || !seen.Add(id)
                        || row.Matches == null || row.Decision == TemplateRepeatDecision.Incomplete)
                        return Review(AssemblyHold.IncompleteSearch, id);
                    if (row.Decision == TemplateRepeatDecision.Protected) return Review(AssemblyHold.Protected, id);
                    if (row.Decision == TemplateRepeatDecision.Missing && row.Matches.Count == 0) continue;
                    if (row.Decision != TemplateRepeatDecision.Proposed || row.Matches.Count != 1
                        || row.Matches[0]?.Observations is not { Count: > 0 } hits || !candidates.TryAdd(id, (plan.ClassName, hits)))
                        return Review(AssemblyHold.AmbiguousPart, id);

                    // D05 merges repeats from distinct exposure/rotation passes. A second part is not another pass.
                    var passes = new HashSet<(int, double)>();
                    foreach (var hit in hits)
                    {
                        if (hit == null || !InFrame(hit.Bounds, frame.ImageSize) || !slot.Target.SearchBounds.Contains(hit.Bounds)
                            || !double.IsFinite(hit.ExposureScale) || hit.ExposureScale <= 0
                            || hit.RotationDegrees is not (0 or 90 or 180 or 270)
                            || !passes.Add((hit.RotationDegrees, hit.ExposureScale))
                            || !hits[0].Bounds.IntersectsWith(hit.Bounds)
                            || slots.Values.Any(other => other != slot && other.Target.SearchBounds.Contains(hit.Bounds))
                            || (slot.RequiredRotationDegrees.HasValue && hit.RotationDegrees != hits[0].RotationDegrees))
                            return Review(AssemblyHold.AmbiguousPart, id);
                        if (!double.IsFinite(hit.Confidence) || hit.Confidence < layout.MinimumConfidence || hit.Confidence > 1)
                            return Review(AssemblyHold.LowConfidence, id);
                    }
                }
            }

            var parts = new List<AssemblyPart>();
            var faults = AssemblyFault.None;
            bool mismatched = false;
            foreach (var slot in layout.Slots)
            {
                candidates.TryGetValue(slot.Target.Id, out var candidate);
                var representative = candidate.Hits?[0];
                parts.Add(new AssemblyPart(slot, candidate.ClassName, representative));
                if (slot.MustBeEmpty)
                {
                    if (representative != null) faults |= AssemblyFault.Extra;
                    continue;
                }
                if (representative == null) faults |= AssemblyFault.Missing;
                else if (candidate.ClassName != slot.ExpectedClass) mismatched = true;
                else if (slot.RequiredRotationDegrees is int angle && angle != representative.RotationDegrees)
                    faults |= AssemblyFault.Rotation;
            }

            var counts = layout.SearchClasses.Select(name => new AssemblyCount(name,
                parts.Count(part => part.Slot.ExpectedClass == name), parts.Count(part => part.ObservedClass == name))).ToArray();
            if (counts.Any(c => c.Expected != c.Observed)) faults |= AssemblyFault.Count;
            if (mismatched)
                faults |= faults.HasFlag(AssemblyFault.Count) ? AssemblyFault.Class : AssemblyFault.Order;

            var distances = new List<AssemblyDistance>();
            var pairs = new HashSet<(string, string)>();
            foreach (var rule in layout.Spacings)
            {
                if (rule?.From == null || rule.To == null || rule.From == rule.To
                    || pairs.Contains((rule.To, rule.From)) || !pairs.Add((rule.From, rule.To))
                    || !slots.TryGetValue(rule.From, out var from) || !slots.TryGetValue(rule.To, out var to)
                    || from.MustBeEmpty || to.MustBeEmpty || !double.IsFinite(rule.MinimumPixels)
                    || !double.IsFinite(rule.MaximumPixels) || rule.MinimumPixels < 0 || rule.MaximumPixels < rule.MinimumPixels)
                    return Review(AssemblyHold.Layout);
                if (!candidates.TryGetValue(rule.From, out var a) || !candidates.TryGetValue(rule.To, out var b))
                    continue; // Absence already recorded. There is no observed spacing for a missing component.
                double low = double.PositiveInfinity, high = 0;
                foreach (var first in a.Hits)
                foreach (var second in b.Hits)
                {
                    var x = first.Bounds;
                    var y = second.Bounds;
                    double length = double.Hypot(x.X - y.X + (x.Width - y.Width) / 2d, x.Y - y.Y + (x.Height - y.Height) / 2d);
                    low = Math.Min(low, length);
                    high = Math.Max(high, length);
                }
                bool inside = low >= rule.MinimumPixels && high <= rule.MaximumPixels;
                if (!inside && low <= rule.MaximumPixels && high >= rule.MinimumPixels)
                    return Review(AssemblyHold.AmbiguousDistance, rule.From);
                if (!inside) faults |= AssemblyFault.Distance;
                distances.Add(new AssemblyDistance(rule, low, high, inside));
            }

            return new LogicalAssemblyReview(frame, appearance, AssemblyHold.None, null, faults,
                parts.AsReadOnly(), Array.AsReadOnly(counts), distances.AsReadOnly());
        }

        internal static (AssemblyConfusion Logical, AssemblyConfusion Appearance) Score(
            IEnumerable<(AssemblyTruth Truth, LogicalAssemblyReview Review)> trials)
        {
            ArgumentNullException.ThrowIfNull(trials);
            var seen = new HashSet<YoloDatasetIndustrialIdentity>();
            var logic = new int[6];
            var appearance = new int[6];
            string book = null;
            foreach (var (truth, review) in trials)
            {
                if (truth?.Frame == null || review?.Frame != truth.Frame || !Identified(truth.Frame)
                    || !seen.Add(truth.Frame.Capture) || (book != null && truth.Frame.LabelBookSha256 != book))
                    throw new ArgumentException("Use one matching review per capture and a single pinned label book.", nameof(trials));
                book = truth.Frame.LabelBookSha256;
                Count(logic, truth.LogicalDefect, review.Logical);
                Count(appearance, truth.AppearanceDefect, review.Appearance);
            }
            if (book == null) throw new ArgumentException("No paired assembly observations.", nameof(trials));
            static AssemblyConfusion Matrix(int[] c) => new(c[0], c[1], c[2], c[3], c[4], c[5]);
            return (Matrix(logic), Matrix(appearance));
        }

        private static void Count(int[] matrix, bool defect, AnomalyImageReviewState prediction)
        {
            int offset = prediction switch
            {
                AnomalyImageReviewState.Abnormal => 0,
                AnomalyImageReviewState.Normal => 2,
                AnomalyImageReviewState.Unreviewed => 4,
                _ => throw new ArgumentOutOfRangeException(nameof(prediction))
            };
            matrix[offset + (defect ? 0 : 1)]++;
        }

        private static bool InFrame(Rectangle bounds, Size size) => bounds.X >= 0 && bounds.Y >= 0
            && bounds.Width > 0 && bounds.Height > 0 && bounds.X <= size.Width - bounds.Width && bounds.Y <= size.Height - bounds.Height;

        private static bool Digest(string hash) => hash?.Length == 64 && hash.All(Uri.IsHexDigit);

        private static bool Identified(AssemblyFrame frame) =>
            frame.Capture != null && !string.IsNullOrWhiteSpace(frame.Capture.LotId)
            && !string.IsNullOrWhiteSpace(frame.Capture.SpecimenId) && !string.IsNullOrWhiteSpace(frame.Capture.PartId)
            && !string.IsNullOrWhiteSpace(frame.Capture.CaptureId) && frame.ImageSize.Width > 0 && frame.ImageSize.Height > 0
            && Digest(frame.ImageSha256) && Digest(frame.LabelBookSha256);
    }
}
