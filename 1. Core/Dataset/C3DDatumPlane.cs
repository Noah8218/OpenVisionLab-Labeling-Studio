using OpenVisionLab.Vision3D.FeatureExtraction;
using System;
using System.Collections.Generic;
using System.Threading;

namespace MvcVisionSystem
{
    /// <summary>Maps the C3D pixel grid to the SDK's Y = f(X,Z) height convention.</summary>
    public static class C3DDatumPlane
    {
        // Bound the SDK consensus search, then require support across the entire valid grid.
        private const int MaximumFitSamples = 4096;

        public static C3DPlaneReview Evaluate(C3DHeightGridInput source, double fitTolerance, double minimumInlierRatio,
            double threshold, CancellationToken cancellationToken = default) =>
            EvaluateWithReason(source, fitTolerance, minimumInlierRatio, threshold, out _, cancellationToken);

        internal static C3DPlaneReview EvaluateWithReason(C3DHeightGridInput source, double fitTolerance, double minimumInlierRatio,
            double threshold, out string hold, CancellationToken cancellationToken = default)
        {
            hold = null;
            ArgumentNullException.ThrowIfNull(source);
            if (!double.IsFinite(fitTolerance) || fitTolerance <= 0)
                throw new ArgumentOutOfRangeException(nameof(fitTolerance));
            if (!double.IsFinite(minimumInlierRatio) || minimumInlierRatio <= 0.5 || minimumInlierRatio > 1)
                throw new ArgumentOutOfRangeException(nameof(minimumInlierRatio));
            if (!double.IsFinite(threshold) || threshold <= 0)
                throw new ArgumentOutOfRangeException(nameof(threshold));

            cancellationToken.ThrowIfCancellationRequested();
            C3DPlaneReview Defer() => C3DPlaneReview.Create(source, null, threshold);
            int count = Math.Min(source.ValidSampleCount, MaximumFitSamples);
            if (count < 3)
            {
                hold = "InsufficientSamples";
                return Defer();
            }

            var samples = new List<HeightFieldPlaneFitSample>(count);
            int validIndex = 0;
            for (int i = 0; i < source.SampleCount; i++)
            {
                if ((i & 4095) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                if (!source.IsValidAtIndex(i))
                    continue;
                long rank = (long)samples.Count * (source.ValidSampleCount - 1) / (count - 1);
                if (validIndex++ != rank)
                    continue;
                int row = i / source.Width, column = i % source.Width;
                double height = source.GetSample(row, column);
                samples.Add(new HeightFieldPlaneFitSample(new ThreeDPoint(column, height, row), height));
            }

            var options = new DatumPlaneFitOptions
            {
                MaximumAbsoluteHeightResidual = fitTolerance,
                MinimumInlierRatio = minimumInlierRatio
            };
            var fit = new DeterministicDatumPlaneFitTool().Execute(samples, options, cancellationToken);
            if (!fit.Success)
            {
                hold = fit.FailureReason.ToString();
                return Defer();
            }

            var review = C3DPlaneReview.Create(source, (row, column) => fit.Plane.EvaluateY(column, row), threshold);
            if (review.Deferred) hold = "InvalidReference";
            if (review.Deferred || source.ValidSampleCount == count)
                return review;

            int support = 0;
            for (int index = 0; index < review.Residuals.Count; index++)
            {
                if ((index & 4095) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                if (review.Residuals[index] is double residual && Math.Abs(residual) <= fitTolerance)
                    support++;
            }
            if (support / (double)source.ValidSampleCount >= minimumInlierRatio) return review;
            hold = "InsufficientFullGridSupport";
            return Defer();
        }
    }
}
