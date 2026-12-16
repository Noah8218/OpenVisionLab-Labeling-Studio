using System;
using System.Collections.Generic;
using System.Linq;

namespace MvcVisionSystem._3._Communication.Integration
{
    /// <summary>Shape agreement on the original grid, with physical results when both axis pitches are available.</summary>
    public sealed record C3DShapeMetrics(
        double? IoU, double? BoundaryF1, double? HausdorffCells, double? HausdorffMm,
        int AreaErrorCells, double? AreaErrorMm2, int TruthComponents, int PredictedComponents, int Merges, int Splits)
    {
        internal static C3DShapeMetrics Compare(
            IReadOnlyCollection<(int Row, int Column)> truth, IReadOnlyCollection<(int Row, int Column)> predicted,
            double toleranceCells, double? columnPitchMm = null, double? rowPitchMm = null)
        {
            ArgumentNullException.ThrowIfNull(truth);
            ArgumentNullException.ThrowIfNull(predicted);
            if (!double.IsFinite(toleranceCells) || toleranceCells < 0)
                throw new ArgumentOutOfRangeException(nameof(toleranceCells));
            if (columnPitchMm.HasValue != rowPitchMm.HasValue)
                throw new ArgumentException("Physical shape comparison requires both axis pitches.");
            if (columnPitchMm is double columnPitch && (!double.IsFinite(columnPitch) || columnPitch <= 0))
                throw new ArgumentOutOfRangeException(nameof(columnPitchMm));
            if (rowPitchMm is double rowPitch && (!double.IsFinite(rowPitch) || rowPitch <= 0))
                throw new ArgumentOutOfRangeException(nameof(rowPitchMm));
            double? cellArea = columnPitchMm * rowPitchMm;
            if (cellArea is double physicalArea && (!double.IsFinite(physicalArea) || physicalArea <= 0))
                throw new ArgumentException("The projected cell area is outside the representable range.", nameof(columnPitchMm));

            var truthMask = ValidateMask(truth, nameof(truth));
            var predictedMask = ValidateMask(predicted, nameof(predicted));
            var truthLabels = LabelMask(truthMask, out var truthAreas);
            var predictedLabels = LabelMask(predictedMask, out var predictedAreas);
            var touchingComponents = new HashSet<(int Truth, int Predicted)>();
            var predictionsPerTruth = new int[truthAreas.Count];
            var truthsPerPrediction = new int[predictedAreas.Count];
            int intersection = 0, merges = 0, splits = 0;
            foreach (var (cell, truthId) in truthLabels)
            {
                if (!predictedLabels.TryGetValue(cell, out int predictedId))
                    continue;
                intersection++;
                if (touchingComponents.Add((truthId, predictedId)))
                {
                    if (++truthsPerPrediction[predictedId] == 2) merges++;
                    if (++predictionsPerTruth[truthId] == 2) splits++;
                }
            }

            int areaError = predictedMask.Count - truthMask.Count;
            double? areaErrorMm2 = areaError * cellArea;
            if (areaErrorMm2 is double areaMm2 && !double.IsFinite(areaMm2))
                throw new ArgumentException("The physical area error is outside the representable range.", nameof(columnPitchMm));

            double union = (double)truthMask.Count + predictedMask.Count - intersection;
            double? iou = union == 0 ? null : intersection / union;
            if (truthMask.Count == 0 || predictedMask.Count == 0)
                return new C3DShapeMetrics(iou, iou, null, null, areaError, areaErrorMm2,
                    truthAreas.Count, predictedAreas.Count, merges, splits);

            var truthBoundary = GetBoundary(truthMask);
            var predictedBoundary = GetBoundary(predictedMask);
            var truthIndex = new BoundaryIndex(truthBoundary);
            var predictedIndex = new BoundaryIndex(predictedBoundary);
            var truthToPredicted = predictedIndex.Measure(truthBoundary, toleranceCells, 1, 1);
            var predictedToTruth = truthIndex.Measure(predictedBoundary, toleranceCells, 1, 1);
            double recall = truthToPredicted.Matched / (double)truthBoundary.Length;
            double precision = predictedToTruth.Matched / (double)predictedBoundary.Length;
            double f1 = recall + precision == 0 ? 0 : 2 * precision * recall / (precision + recall);
            double hausdorffCells = Math.Max(truthToPredicted.Maximum, predictedToTruth.Maximum);
            double? hausdorffMm = null;
            if (columnPitchMm is double columnMm && rowPitchMm is double rowMm)
            {
                hausdorffMm = Math.Max(predictedIndex.Measure(truthBoundary, 0, columnMm, rowMm).Maximum,
                    truthIndex.Measure(predictedBoundary, 0, columnMm, rowMm).Maximum);
                if (!double.IsFinite(hausdorffMm.Value))
                    throw new ArgumentException("The physical boundary distance is outside the representable range.", nameof(columnPitchMm));
            }

            return new C3DShapeMetrics(iou, f1, hausdorffCells, hausdorffMm, areaError,
                areaErrorMm2, truthAreas.Count, predictedAreas.Count, merges, splits);
        }

        private static HashSet<(int Row, int Column)> ValidateMask(
            IReadOnlyCollection<(int Row, int Column)> cells, string parameter)
        {
            var mask = new HashSet<(int Row, int Column)>();
            foreach (var cell in cells)
            {
                if (cell.Row < 0 || cell.Column < 0 || !mask.Add(cell))
                    throw new ArgumentException("Mask cells must be distinct and have nonnegative grid coordinates.", parameter);
            }
            return mask;
        }

        private static Dictionary<(int Row, int Column, string Code), int> LabelMask(
            HashSet<(int Row, int Column)> mask, out List<int> areas) =>
            C3DInspectionScore.LabelDefects(mask.Select(cell =>
                new C3DCellReview(cell.Row, cell.Column, C3DCellDisposition.Defect, string.Empty)).ToArray(), out areas);

        private static (int Row, int Column)[] GetBoundary(HashSet<(int Row, int Column)> mask) =>
            mask.Where(cell => cell.Row == int.MaxValue || cell.Column == int.MaxValue
                || !mask.Contains((cell.Row - 1, cell.Column)) || !mask.Contains((cell.Row + 1, cell.Column))
                || !mask.Contains((cell.Row, cell.Column - 1)) || !mask.Contains((cell.Row, cell.Column + 1))).ToArray();

        // A balanced k-d tree stores only boundary cells. Rectangle distance prunes exact searches in either unit.
        private sealed class BoundaryIndex
        {
            private static readonly IComparer<(int Row, int Column)> ByRow =
                Comparer<(int Row, int Column)>.Create((a, b) => a.Row.CompareTo(b.Row));
            private static readonly IComparer<(int Row, int Column)> ByColumn =
                Comparer<(int Row, int Column)>.Create((a, b) => a.Column.CompareTo(b.Column));

            private readonly (int Row, int Column)[] points;
            private readonly Bounds[] subtreeBounds;

            public BoundaryIndex((int Row, int Column)[] points)
            {
                this.points = points;
                subtreeBounds = new Bounds[points.Length];
                Build(0, points.Length, true);
            }

            public (int Matched, double Maximum) Measure(
                (int Row, int Column)[] source, double tolerance, double columnPitch, double rowPitch)
            {
                int matched = 0;
                double maximum = 0;
                foreach (var point in source)
                {
                    double nearest = Nearest(point, columnPitch, rowPitch);
                    if (nearest <= tolerance) matched++;
                    maximum = Math.Max(maximum, nearest);
                }
                return (matched, maximum);
            }

            private Bounds Build(int start, int end, bool byRow)
            {
                Array.Sort(points, start, end - start, byRow ? ByRow : ByColumn);
                int middle = start + (end - start) / 2;
                var (row, column) = points[middle];
                var bounds = new Bounds(row, row, column, column);
                if (start < middle)
                    bounds = bounds.Union(Build(start, middle, !byRow));
                if (middle + 1 < end)
                    bounds = bounds.Union(Build(middle + 1, end, !byRow));
                subtreeBounds[middle] = bounds;
                return bounds;
            }

            private double Nearest((int Row, int Column) point, double columnPitch, double rowPitch)
            {
                double best = double.PositiveInfinity;
                Search(0, points.Length);
                return best;

                void Search(int start, int end)
                {
                    int middle = start + (end - start) / 2;
                    var (row, column) = points[middle];
                    best = Math.Min(best, double.Hypot((point.Row - (double)row) * rowPitch,
                        (point.Column - (double)column) * columnPitch));
                    if (best == 0)
                        return;

                    double left = MinimumDistance(start, middle);
                    double right = MinimumDistance(middle + 1, end);
                    if (left <= right)
                    {
                        if (left < best) Search(start, middle);
                        if (right < best) Search(middle + 1, end);
                    }
                    else
                    {
                        if (right < best) Search(middle + 1, end);
                        if (left < best) Search(start, middle);
                    }
                }

                double MinimumDistance(int start, int end) => start >= end ? double.PositiveInfinity
                    : subtreeBounds[start + (end - start) / 2].DistanceTo(point, columnPitch, rowPitch);
            }

            private readonly record struct Bounds(int MinRow, int MaxRow, int MinColumn, int MaxColumn)
            {
                public Bounds Union(Bounds other) => new Bounds(Math.Min(MinRow, other.MinRow), Math.Max(MaxRow, other.MaxRow),
                    Math.Min(MinColumn, other.MinColumn), Math.Max(MaxColumn, other.MaxColumn));

                public double DistanceTo((int Row, int Column) point, double columnPitch, double rowPitch) =>
                    double.Hypot((point.Row - (double)Math.Clamp(point.Row, MinRow, MaxRow)) * rowPitch,
                        (point.Column - (double)Math.Clamp(point.Column, MinColumn, MaxColumn)) * columnPitch);
            }
        }
    }
}
