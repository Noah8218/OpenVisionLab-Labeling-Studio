using OpenVisionLab.Vision3D.FeatureExtraction;
using OpenVisionLab.Vision3D.Geometry;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;

namespace MvcVisionSystem
{
    /// <summary>Read-only seed ownership of accepted residual cells in the original C3D grid.</summary>
    public sealed class C3DSeedReview
    {
        private C3DSeedReview(string sourceSha256, IReadOnlyDictionary<string, IReadOnlyList<int>> assignments,
            IReadOnlyList<int> unassignedCells)
        {
            SourceSha256 = sourceSha256;
            Assignments = assignments;
            UnassignedCells = unassignedCells;
        }

        public string SourceSha256 { get; }
        public IReadOnlyDictionary<string, IReadOnlyList<int>> Assignments { get; }
        public IReadOnlyList<int> UnassignedCells { get; }

        public static C3DSeedReview Split(C3DPlaneReview review, C3DResidualRegions regions, IReadOnlyDictionary<string, int> seeds,
            double maxStep, double maxNormalDegrees, double maxCurvature, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(review);
            ArgumentNullException.ThrowIfNull(regions);
            ArgumentNullException.ThrowIfNull(seeds);
            if (!double.IsFinite(maxStep) || maxStep < 0)
                throw new ArgumentOutOfRangeException(nameof(maxStep));
            if (!double.IsFinite(maxNormalDegrees) || maxNormalDegrees < 0 || maxNormalDegrees > 180)
                throw new ArgumentOutOfRangeException(nameof(maxNormalDegrees));
            if (!double.IsFinite(maxCurvature) || maxCurvature < 0)
                throw new ArgumentOutOfRangeException(nameof(maxCurvature));

            cancellationToken.ThrowIfCancellationRequested();
            int[] components = ValidateRegions(review, regions, cancellationToken);
            var bySeed = new SortedDictionary<string, List<int>>(StringComparer.Ordinal);
            var pending = new Queue<int>();
            string[] owners = seeds.Count == 0 ? null : new string[components.Length];
            foreach (var (id, cell) in seeds.OrderBy(seed => seed.Key, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(id))
                    throw new ArgumentException("Seed IDs must be nonblank.", nameof(seeds));
                if ((uint)cell >= (uint)components.Length || components[cell] == 0)
                    throw new ArgumentException("Each seed must be in an accepted residual region.", nameof(seeds));
                if (owners[cell] != null)
                    throw new ArgumentException("Seeds must occupy distinct cells.", nameof(seeds));

                bySeed.Add(id, new List<int>());
                owners[cell] = id;
                pending.Enqueue(cell);
            }

            if (pending.Count > 0)
            {
                HeightMapNormalSample[] normals = PrepareNormals(review, components, cancellationToken);
                Grow(review.Width, components, normals, pending, owners, maxStep, maxNormalDegrees, maxCurvature, cancellationToken);
            }

            var unassigned = new List<int>();
            for (int cell = 0; cell < components.Length; cell++)
            {
                if ((cell & 4095) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                if (components[cell] == 0)
                    continue;

                string owner = owners?[cell];
                if (owner == null)
                    unassigned.Add(cell);
                else
                    bySeed[owner].Add(cell);
            }

            var assignments = new SortedDictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
            foreach (var (id, cells) in bySeed)
                assignments.Add(id, cells.AsReadOnly());
            cancellationToken.ThrowIfCancellationRequested();
            return new C3DSeedReview(review.SourceSha256,
                new ReadOnlyDictionary<string, IReadOnlyList<int>>(assignments), unassigned.AsReadOnly());
        }

        private static int[] ValidateRegions(C3DPlaneReview review, C3DResidualRegions regions, CancellationToken cancellationToken)
        {
            if (review.Deferred || regions.Deferred || regions.SourceSha256 != review.SourceSha256 ||
                regions.Width != review.Width || regions.Height != review.Height || regions.HighThreshold != review.Threshold)
                throw new ArgumentException("Residual regions must match an active plane review.", nameof(regions));

            C3DResidualRegions expected = C3DResidualRegions.Analyze(review, regions.LowThreshold, regions.Connectivity,
                regions.MinimumCells, cancellationToken);
            if (regions.Regions.Count != expected.Regions.Count)
                throw new ArgumentException("Residual regions do not match the plane review.", nameof(regions));

            var components = new int[review.Residuals.Count];
            for (int i = 0; i < expected.Regions.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                C3DResidualRegion supplied = regions.Regions[i];
                C3DResidualRegion canonical = expected.Regions[i];
                if (supplied.Raised != canonical.Raised || supplied.Accepted != canonical.Accepted ||
                    supplied.SeedCount != canonical.SeedCount || supplied.Cells.Count != canonical.Cells.Count)
                    throw new ArgumentException("Residual regions do not match the plane review.", nameof(regions));

                for (int j = 0; j < canonical.Cells.Count; j++)
                {
                    if ((j & 4095) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    int cell = canonical.Cells[j];
                    if (supplied.Cells[j] != cell)
                        throw new ArgumentException("Residual region cells do not match the plane review.", nameof(regions));
                    if (canonical.Accepted)
                        components[cell] = i + 1;
                }
            }
            return components;
        }

        private static HeightMapNormalSample[] PrepareNormals(C3DPlaneReview review, int[] components, CancellationToken cancellationToken)
        {
            var heights = new double[components.Length];
            for (int i = 0; i < heights.Length; i++)
            {
                if ((i & 4095) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                heights[i] = review.Residuals[i] ?? double.NaN;
            }

            var map = new HeightMap3D(review.Height, review.Width, 0, 0, 1, 1, heights,
                "cell", "raw", "C3D", review.SourceSha256, cancellationToken);
            HeightMapNormalPreparationResult result = new HeightMapNormalPreparationTool().Execute(map, cancellationToken: cancellationToken);
            if (!result.Success && result.RowCount == 0)
                throw new InvalidOperationException(result.Message);

            // Missing derivatives can leave the whole grid without normals. The explicit seeds still own their cells.
            var normals = new HeightMapNormalSample[components.Length];
            foreach (HeightMapNormalSample sample in result.Samples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int cell = sample.Row * review.Width + sample.Column;
                if (components[cell] != 0)
                    normals[cell] = sample;
            }
            return normals;
        }

        private static void Grow(int width, int[] components, HeightMapNormalSample[] normals, Queue<int> pending,
            string[] owners, double maxStep, double maxNormalDegrees, double maxCurvature, CancellationToken cancellationToken)
        {
            // Distance zero marks unreachable cells. A reached cell with no owner carries a shortest-path tie.
            var distances = new int[components.Length];
            foreach (int seed in pending)
                distances[seed] = 1;

            while (pending.TryDequeue(out int cell))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int column = cell % width;
                if (column > 0)
                    Visit(cell, cell - 1);
                if (column < width - 1)
                    Visit(cell, cell + 1);
                if (cell >= width)
                    Visit(cell, cell - width);
                if (cell < components.Length - width)
                    Visit(cell, cell + width);
            }

            void Visit(int cell, int neighbor)
            {
                int distance = distances[cell] + 1;
                int priorDistance = distances[neighbor];
                if (components[neighbor] != components[cell] || (priorDistance != 0 && priorDistance < distance) ||
                    !CanCross(normals[cell], normals[neighbor], maxStep, maxNormalDegrees, maxCurvature))
                    return;

                if (priorDistance == 0)
                {
                    distances[neighbor] = distance;
                    owners[neighbor] = owners[cell];
                    pending.Enqueue(neighbor);
                }
                else if (owners[neighbor] != owners[cell])
                {
                    // All equally short predecessor paths arrive before the neighbor leaves the FIFO queue.
                    owners[neighbor] = null;
                }
            }
        }

        private static bool CanCross(HeightMapNormalSample from, HeightMapNormalSample to,
            double maxStep, double maxNormalDegrees, double maxCurvature)
        {
            if (from == null || to == null)
                return false;

            double step = to.Position.Y - from.Position.Y;
            if (Math.Abs(step) > maxStep)
                return false;

            ThreeDPoint a = from.Normal;
            ThreeDPoint b = to.Normal;
            double dot = a.X * b.X + a.Y * b.Y + a.Z * b.Z;
            double crossX = a.Y * b.Z - a.Z * b.Y;
            double crossY = a.Z * b.X - a.X * b.Z;
            double crossZ = a.X * b.Y - a.Y * b.X;
            double angle = Math.Atan2(Math.Sqrt(crossX * crossX + crossY * crossY + crossZ * crossZ), dot) * (180 / Math.PI);
            if (angle > maxNormalDegrees)
                return false;

            // One planar grid step. Normalize the edge first to keep the curvature calculation finite.
            double length = double.Hypot(1, step);
            double x = (to.Position.X - from.Position.X) / length;
            double y = step / length;
            double z = (to.Position.Z - from.Position.Z) / length;
            double curvature = Math.Abs((b.X - a.X) * x + (b.Y - a.Y) * y + (b.Z - a.Z) * z) / length;
            return curvature <= maxCurvature;
        }
    }
}
