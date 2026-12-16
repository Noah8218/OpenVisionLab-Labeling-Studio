using System;
using System.Collections.Generic;
using System.Threading;

namespace MvcVisionSystem
{
    /// <summary>Read-only candidate and reusable raw-height reference for one source grid.</summary>
    public sealed class C3DMaskAnalysis
    {
        private const int MedianWindow = 5;
        private const double MinimumPlaneSupport = 0.60;
        private readonly C3DHeightGridInput source;
        private readonly C3DPlaneReview review;

        private C3DMaskAnalysis(C3DHeightGridInput source, C3DPlaneReview review, IReadOnlyList<int> cells,
            CancellationToken cancellationToken)
        {
            this.source = source;
            this.review = review;
            Cells = cells;
            Measurement = Measure(cells, cancellationToken);
        }

        public string SourceSha256 => source.SourceSha256;
        public bool Deferred => review.Deferred;
        public IReadOnlyList<int> Cells { get; }
        public C3DDefectMeasurement Measurement { get; }

        /// <summary>A supplied seed restricts the result to its own accepted component. No seed selects the largest.</summary>
        public static C3DMaskAnalysis Analyze(C3DHeightGridInput source, int? seed, bool localMedian, bool raised,
            double threshold, int minimumCells, int connectivity, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (seed is int index && (uint)index >= (uint)source.SampleCount)
                throw new ArgumentOutOfRangeException(nameof(seed));
            if (!double.IsFinite(threshold) || threshold <= 0)
                throw new ArgumentOutOfRangeException(nameof(threshold));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumCells);
            if (connectivity is not (4 or 8))
                throw new ArgumentOutOfRangeException(nameof(connectivity));

            cancellationToken.ThrowIfCancellationRequested();
            var review = localMedian
                ? LocalReview(source, threshold, cancellationToken)
                : C3DDatumPlane.Evaluate(source, threshold, MinimumPlaneSupport, threshold, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var cells = SelectComponent(review, seed, raised, minimumCells, connectivity, cancellationToken);
            return new C3DMaskAnalysis(source, review, cells, cancellationToken);
        }

        /// <summary>Measure the current mask against the same reference. No mask or no reference yields no measurement.</summary>
        public C3DDefectMeasurement Measure(IReadOnlyList<int> cells, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(cells);
            cancellationToken.ThrowIfCancellationRequested();
            if (Deferred || cells.Count == 0)
                return null;

            var measurement = C3DDefectMeasurement.Measure(source, review, cells, 1, 1, 1, "raw");
            cancellationToken.ThrowIfCancellationRequested();
            return measurement;
        }

        private static C3DPlaneReview LocalReview(C3DHeightGridInput source, double threshold, CancellationToken token)
        {
            if (source.ValidSampleCount < 3)
                return C3DPlaneReview.Create(source, null, threshold);

            var surface = C3DSurfaceReview.CompareLocal(source, MedianWindow, token);
            return C3DPlaneReview.Create(source, (row, column) =>
            {
                token.ThrowIfCancellationRequested();
                double? residual = surface.GetResidual(row, column);
                return residual.HasValue ? source.GetSample(row, column) - residual.Value : double.NaN;
            }, threshold);
        }

        private static IReadOnlyList<int> SelectComponent(C3DPlaneReview review, int? seed, bool raised,
            int minimumCells, int connectivity, CancellationToken token)
        {
            int count = raised ? review.RaisedCells.Count : review.DepressedCells.Count;
            if (review.Deferred || count < minimumCells)
                return Array.Empty<int>();
            if (seed is int index && !(raised ? review.Residuals[index] >= review.Threshold : review.Residuals[index] <= -review.Threshold))
                return Array.Empty<int>();

            // A single seed targets one 4/8-connected component. Multi-seed normal-constrained splitting is separate.
            var regions = C3DResidualRegions.Analyze(review, review.Threshold, connectivity, minimumCells, token);
            IReadOnlyList<int> largest = Array.Empty<int>();
            foreach (var region in regions.Regions)
            {
                token.ThrowIfCancellationRequested();
                if (!region.Accepted || region.Raised != raised)
                    continue;
                if (seed is int target)
                {
                    for (int i = 0; i < region.Cells.Count; i++)
                    {
                        if ((i & 4095) == 0)
                            token.ThrowIfCancellationRequested();
                        if (region.Cells[i] == target)
                            return region.Cells;
                    }
                }
                else if (region.Cells.Count > largest.Count)
                {
                    // B04 orders components by first row-major cell, so equal areas keep the earliest one.
                    largest = region.Cells;
                }
            }
            return largest;
        }
    }
}
