using OpenVisionLab.Vision3D.FeatureExtraction;
using System;
using System.Collections.Generic;
using System.Threading;

namespace MvcVisionSystem
{
    public sealed record C3DResidualRegion(bool Raised, IReadOnlyList<int> Cells, int SeedCount, bool Accepted);

    public sealed class C3DResidualRegions
    {
        private C3DResidualRegions(C3DPlaneReview review, double lowThreshold, int connectivity, int minimumCells,
            List<C3DResidualRegion> regions)
        {
            SourceSha256 = review.SourceSha256;
            Width = review.Width;
            Height = review.Height;
            Deferred = review.Deferred;
            HighThreshold = review.Threshold;
            LowThreshold = lowThreshold;
            Connectivity = connectivity;
            MinimumCells = minimumCells;
            Regions = regions.AsReadOnly();
        }

        public string SourceSha256 { get; }
        public int Width { get; }
        public int Height { get; }
        public bool Deferred { get; }
        public double HighThreshold { get; }
        public double LowThreshold { get; }
        public int Connectivity { get; }
        public int MinimumCells { get; }
        public IReadOnlyList<C3DResidualRegion> Regions { get; }

        /// <summary>Keep weak and undersized components for review, without joining opposite residual signs.</summary>
        public static C3DResidualRegions Analyze(C3DPlaneReview review, double lowThreshold, int connectivity, int minimumCells,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(review);
            if (!double.IsFinite(lowThreshold) || lowThreshold <= 0 || lowThreshold > review.Threshold)
                throw new ArgumentOutOfRangeException(nameof(lowThreshold));
            if (connectivity is not (4 or 8))
                throw new ArgumentOutOfRangeException(nameof(connectivity));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumCells);
            cancellationToken.ThrowIfCancellationRequested();

            var regions = new List<C3DResidualRegion>();
            if (!review.Deferred)
            {
                var tool = new ConnectedRegionTool();
                var options = new ConnectedRegionOptions { Connectivity = (ConnectedRegionConnectivity)connectivity };
                var pixels = new bool[review.Residuals.Count];
                var mask = new HeightGridMask(review.Height, review.Width, pixels);
                foreach (bool raised in new[] { true, false })
                {
                    for (int i = 0; i < pixels.Length; i++)
                    {
                        if ((i & 4095) == 0)
                            cancellationToken.ThrowIfCancellationRequested();
                        double? value = review.Residuals[i];
                        pixels[i] = raised ? value >= lowThreshold : value <= -lowThreshold;
                    }

                    var result = tool.Execute(mask, options, cancellationToken);
                    if (!result.Success)
                        throw new InvalidOperationException(result.Message);

                    foreach (var region in result.Regions)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int seeds = 0;
                        var indices = new int[region.Cells.Count];
                        for (int i = 0; i < indices.Length; i++)
                        {
                            var cell = region.Cells[i];
                            int index = cell.Row * review.Width + cell.Column;
                            indices[i] = index;
                            if (Math.Abs(review.Residuals[index].Value) >= review.Threshold)
                                seeds++;
                        }
                        regions.Add(new C3DResidualRegion(raised, Array.AsReadOnly(indices), seeds,
                            seeds > 0 && indices.Length >= minimumCells));
                    }
                }
                regions.Sort((left, right) => left.Cells[0].CompareTo(right.Cells[0]));
            }
            return new C3DResidualRegions(review, lowThreshold, connectivity, minimumCells, regions);
        }
    }
}
