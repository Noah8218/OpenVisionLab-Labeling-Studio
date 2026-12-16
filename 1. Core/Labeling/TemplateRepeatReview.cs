using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using MatchMode = OpenCvSharp.TemplateMatchModes;

namespace MvcVisionSystem._1._Core
{
    public sealed record TemplateRepeatTarget(string Id, Rectangle SearchBounds, bool AlreadyEdited = false);

    public sealed record TemplateRepeatObservation(Rectangle Bounds, double Confidence, int RotationDegrees, double ExposureScale);

    public sealed record TemplateRepeatMatch(IReadOnlyList<TemplateRepeatObservation> Observations);

    public enum TemplateRepeatDecision
    {
        Incomplete,
        Proposed,
        Missing,
        Ambiguous,
        Protected
    }

    public sealed record TemplateRepeatTargetReview(
        TemplateRepeatTarget Target, TemplateRepeatDecision Decision, IReadOnlyList<TemplateRepeatMatch> Matches);

    public sealed record TemplateRepeatReviewPlan(
        string ClassName, bool IsComplete, IReadOnlyList<string> SearchIssues, IReadOnlyList<TemplateRepeatTargetReview> Targets);

    public static class TemplateRepeatReview
    {
        private static readonly double[] ExposureScales = { 1D, 0.75D, 0.5D };
        private static readonly double[] OriginalExposure = { 1D };

        public static TemplateRepeatReviewPlan Plan(
            Bitmap source,
            Bitmap template,
            string className,
            IReadOnlyList<TemplateRepeatTarget> targets,
            TemplateMatchingAutoLabelOptions options = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(className);
            className = className.Trim();
            ArgumentNullException.ThrowIfNull(targets);
            var targetIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (TemplateRepeatTarget target in targets)
            {
                if (target == null || string.IsNullOrWhiteSpace(target.Id) || !targetIds.Add(target.Id))
                    throw new ArgumentException("Expected targets must have unique, nonempty IDs.", nameof(targets));

                Rectangle bounds = target.SearchBounds;
                if (bounds.X < 0 || bounds.Y < 0 || bounds.Width <= 0 || bounds.Height <= 0
                    || (source != null && (bounds.X > source.Width - bounds.Width || bounds.Y > source.Height - bounds.Height)))
                    throw new ArgumentException("Expected target bounds must be within the image.", nameof(targets));
            }

            options ??= new TemplateMatchingAutoLabelOptions { MatchMode = MatchMode.SqDiffNormed };
            var observations = new List<TemplateRepeatObservation>();
            var issues = new List<string>();
            Search(source, template, className, options, observations, issues);
            bool isComplete = issues.Count == 0;

            var groups = new List<List<TemplateRepeatObservation>>();
            foreach (TemplateRepeatObservation observation in observations
                .OrderByDescending(item => item.Confidence).ThenBy(item => item.RotationDegrees)
                .ThenByDescending(item => item.ExposureScale)
                .ThenBy(item => item.Bounds.Y).ThenBy(item => item.Bounds.X)
                .ThenBy(item => item.Bounds.Width).ThenBy(item => item.Bounds.Height))
            {
                // The first observation is the best-scored representative of each group.
                List<TemplateRepeatObservation> group = groups.FirstOrDefault(items =>
                    items.All(item => item.RotationDegrees != observation.RotationDegrees || item.ExposureScale != observation.ExposureScale)
                    && IsDuplicate(items[0].Bounds, observation.Bounds));
                if (group == null)
                    groups.Add(new List<TemplateRepeatObservation> { observation });
                else
                    group.Add(observation);
            }

            var orderedTargets = targets.OrderBy(target => target.Id, StringComparer.Ordinal).ToArray();
            var targetMatches = orderedTargets.Select(_ => new List<TemplateRepeatMatch>()).ToArray();
            var contested = new bool[orderedTargets.Length];
            foreach (List<TemplateRepeatObservation> group in groups)
            {
                var match = new TemplateRepeatMatch(group.AsReadOnly());
                int[] containing = Enumerable.Range(0, orderedTargets.Length)
                    .Where(index => group.Any(item => orderedTargets[index].SearchBounds.Contains(item.Bounds))).ToArray();
                bool overlapsEdited = orderedTargets.Any(target => target.AlreadyEdited
                    && group.Any(item => target.SearchBounds.IntersectsWith(item.Bounds)));
                foreach (int index in containing)
                {
                    targetMatches[index].Add(match);
                    contested[index] |= containing.Length > 1 || overlapsEdited
                        || group.Any(item => !orderedTargets[index].SearchBounds.Contains(item.Bounds));
                }
            }

            var reviews = new List<TemplateRepeatTargetReview>(orderedTargets.Length);
            for (int index = 0; index < orderedTargets.Length; index++)
            {
                TemplateRepeatTarget target = orderedTargets[index];
                List<TemplateRepeatMatch> matches = targetMatches[index];
                TemplateRepeatDecision decision;
                if (target.AlreadyEdited)
                    decision = TemplateRepeatDecision.Protected;
                else if (contested[index] || matches.Count > 1)
                    decision = TemplateRepeatDecision.Ambiguous;
                else if (!isComplete)
                    decision = TemplateRepeatDecision.Incomplete;
                else
                    decision = matches.Count == 1 ? TemplateRepeatDecision.Proposed : TemplateRepeatDecision.Missing;

                reviews.Add(new TemplateRepeatTargetReview(target, decision, matches.AsReadOnly()));
            }

            return new TemplateRepeatReviewPlan(className, isComplete, issues.AsReadOnly(), reviews.AsReadOnly());
        }

        private static void Search(Bitmap source, Bitmap template, string className, TemplateMatchingAutoLabelOptions options,
            List<TemplateRepeatObservation> observations, List<string> issues)
        {
            if (source == null || template == null || template.Width <= 1 || template.Height <= 1)
            {
                issues.Add("A source image and a nonempty template are required.");
                return;
            }

            var matchingService = new TemplateMatchingAutoLabelService();
            int candidateLimit = options.CandidateLimit;
            double[] exposures = options.MatchMode == MatchMode.SqDiffNormed && !options.UseCanny ? ExposureScales : OriginalExposure;
            bool attempted = false;
            for (int quarterTurns = 0; quarterTurns < 4; quarterTurns++)
            {
                bool swapsDimensions = quarterTurns % 2 != 0;
                int width = swapsDimensions ? template.Height : template.Width;
                int height = swapsDimensions ? template.Width : template.Height;
                if (width > source.Width || height > source.Height)
                    continue;

                attempted = true;
                int degrees = quarterTurns * 90;
                using var rotated = (Bitmap)template.Clone();
                rotated.RotateFlip((RotateFlipType)quarterTurns);
                foreach (double exposure in exposures)
                {
                    using Bitmap exposed = exposure == 1D ? null : ApplyExposure(rotated, exposure);
                    TemplateMatchingAutoLabelResult result = matchingService.MatchImageWithTemplate(source, exposed ?? rotated, className, options);
                    if (!result.Succeeded)
                    {
                        issues.Add(FormattableString.Invariant($"{degrees}°, exposure {exposure}: {result.Message}"));
                        continue;
                    }

                    if (result.CandidateLimitReached || result.Candidates.Count >= candidateLimit)
                        issues.Add(FormattableString.Invariant($"{degrees}°, exposure {exposure}: candidate limit ({candidateLimit}) reached."));

                    observations.AddRange(result.Candidates.Select(candidate =>
                        new TemplateRepeatObservation(candidate.ToRectangle(), candidate.Confidence, degrees, exposure)));
                }
            }

            if (!attempted)
                issues.Add("The template does not fit the image at any supported orientation.");
        }

        private static Bitmap ApplyExposure(Bitmap template, double exposure)
        {
            var exposed = new Bitmap(template.Width, template.Height);
            try
            {
                using var graphics = Graphics.FromImage(exposed);
                using var attributes = new ImageAttributes();
                float scale = (float)exposure;
                attributes.SetColorMatrix(new ColorMatrix { Matrix00 = scale, Matrix11 = scale, Matrix22 = scale });
                graphics.DrawImage(template, new Rectangle(Point.Empty, template.Size), 0, 0, template.Width, template.Height,
                    GraphicsUnit.Pixel, attributes);
                return exposed;
            }
            catch
            {
                exposed.Dispose();
                throw;
            }
        }

        private static bool IsDuplicate(Rectangle first, Rectangle second)
        {
            Rectangle overlap = Rectangle.Intersect(first, second);
            double sharedArea = (double)overlap.Width * overlap.Height;
            double unionArea = (double)first.Width * first.Height + (double)second.Width * second.Height - sharedArea;
            return sharedArea / unionArea >= 0.9D;
        }
    }
}
