using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MvcVisionSystem._3._Communication.Integration
{
    /// <summary>One-to-one visible correspondence for a pair accepted by C3DAcquisitionPairing.
    /// Both IDs are zero-based row-major indices. Integer RGB coordinates denote pixel centers.</summary>
    public sealed class C3DRgbProjection
    {
        // Match the C3D sample limit and bound the temporary depth and owner arrays to 192 MiB.
        private const int MaximumPixelCount = 16_777_216;
        private readonly int[] cellsByPixel;
        private readonly int[] pixelsByCell;

        private C3DRgbProjection(C3DAcquisitionPair pair, C3DHeightGridInput grid, C3DCameraCalibration calibration)
        {
            Pair = pair;
            Grid = grid;
            Calibration = calibration;
            cellsByPixel = new int[checked(RgbWidth * RgbHeight)];
            pixelsByCell = new int[grid.SampleCount];
            Array.Fill(cellsByPixel, -1);
            Array.Fill(pixelsByCell, -1);
            var depths = new double[cellsByPixel.Length];
            for (int cell = 0; cell < grid.SampleCount; cell++)
            {
                if (!grid.IsValidAtIndex(cell)) continue;
                var (x, y, depth) = ProjectCell(cell);
                if (!double.IsFinite(depth) || depth <= 0 || !(x >= -0.5 && x < RgbWidth - 0.5 && y >= -0.5 && y < RgbHeight - 0.5))
                    continue;

                int pixel = (int)(y + 0.5) * RgbWidth + (int)(x + 0.5);
                // Keep the minimum even for a tie. Only a strictly nearer point can resolve that tie.
                if (depths[pixel] == 0 || depth < depths[pixel])
                {
                    depths[pixel] = depth;
                    cellsByPixel[pixel] = cell;
                }
                else if (depth == depths[pixel])
                {
                    cellsByPixel[pixel] = -1;
                }
            }

            for (int pixel = 0; pixel < cellsByPixel.Length; pixel++)
            {
                int cell = cellsByPixel[pixel];
                if (cell < 0) continue;
                pixelsByCell[cell] = pixel;
                VisibleCellCount++;
            }
        }

        public C3DAcquisitionPair Pair { get; }
        public C3DHeightGridInput Grid { get; }
        public C3DCameraCalibration Calibration { get; }
        public int RgbWidth => Calibration.RgbWidth;
        public int RgbHeight => Calibration.RgbHeight;
        public int VisibleCellCount { get; }
        public double? ValidMatchCoverage => Grid.ValidSampleCount == 0 ? null : (double)VisibleCellCount / Grid.ValidSampleCount;

        /// <summary>Supply the digest and decoded dimensions of the RGB source independently of the accepted pair.
        /// Pairing owns trigger uniqueness, acquisition limits and verification of both inbox transactions.</summary>
        public static C3DRgbProjection Create(C3DAcquisitionPair pair, C3DHeightGridInput grid,
            C3DCameraCalibration calibration, string rgbSha256, int rgbWidth, int rgbHeight)
        {
            ArgumentNullException.ThrowIfNull(pair);
            ArgumentNullException.ThrowIfNull(grid);
            ArgumentNullException.ThrowIfNull(calibration);
            var rgb = pair.Rgb;
            var height = pair.Height;
            if (pair.Identity == null || rgb?.Kind != C3DAcquisitionKind.Rgb || height?.Kind != C3DAcquisitionKind.Height
                || rgb.TransactionId == Guid.Empty || height.TransactionId == Guid.Empty || rgb.TransactionId == height.TransactionId
                || string.IsNullOrWhiteSpace(rgb.TriggerId) || rgb.TriggerId != height.TriggerId
                || rgb.StageFrameId != calibration.FrameId || height.StageFrameId != calibration.FrameId)
                throw new InvalidDataException("Expected a paired RGB and height capture in the calibrated frame.");
            if (rgbSha256?.Length != 64 || !rgbSha256.All(Uri.IsHexDigit)
                || !string.Equals(rgbSha256, rgb.SourceSha256, StringComparison.OrdinalIgnoreCase)
                || rgbWidth != calibration.RgbWidth || rgbHeight != calibration.RgbHeight
                || !grid.MatchesIdentity(height.SourceSha256, calibration.GridWidth, calibration.GridHeight))
                throw new InvalidDataException("The paired source hashes and calibrated dimensions must match.");
            if ((long)rgbWidth * rgbHeight > MaximumPixelCount)
                throw new InvalidDataException("The RGB image exceeds the projection buffer limit.");
            return new C3DRgbProjection(pair, grid, calibration);
        }

        public bool TryGetVisiblePixel(int cellId, out int pixelId)
        {
            pixelId = (uint)cellId < pixelsByCell.Length ? pixelsByCell[cellId] : -1;
            return pixelId >= 0;
        }

        public bool TryGetVisibleCell(int pixelId, out int cellId)
        {
            cellId = (uint)pixelId < cellsByPixel.Length ? cellsByPixel[pixelId] : -1;
            return cellId >= 0;
        }

        public IReadOnlyList<int> Project(IEnumerable<int> cellIds) => MapMask(cellIds, pixelsByCell);

        public IReadOnlyList<int> BackProject(IEnumerable<int> rgbPixelIds) => MapMask(rgbPixelIds, cellsByPixel);

        /// <summary>Compare unrounded projections with independently observed coordinates on visible cells.</summary>
        public (int Count, double RmsPixels, double MaxPixels) MeasureReprojection(
            IReadOnlyDictionary<int, (double X, double Y)> observedPixelsByCell)
        {
            ArgumentNullException.ThrowIfNull(observedPixelsByCell);
            if (observedPixelsByCell.Count == 0)
                throw new InvalidDataException("Reprojection requires at least one independent observation.");
            double sumSquares = 0, maximum = 0;
            foreach (var (cell, observed) in observedPixelsByCell)
            {
                if (!TryGetVisiblePixel(cell, out _) || !(observed.X >= 0 && observed.X < RgbWidth
                    && observed.Y >= 0 && observed.Y < RgbHeight))
                    throw new InvalidDataException("Reprojection requires visible cells and finite in-frame observations.");
                var (x, y, _) = ProjectCell(cell);
                double error = double.Hypot(x - observed.X, y - observed.Y);
                sumSquares += error * error;
                maximum = Math.Max(maximum, error);
            }
            return (observedPixelsByCell.Count, Math.Sqrt(sumSquares / observedPixelsByCell.Count), maximum);
        }

        private (double X, double Y, double Depth) ProjectCell(int cell)
        {
            int row = cell / Grid.Width, column = cell % Grid.Width;
            return Calibration.Project(row, column, Grid.GetSample(row, column));
        }

        private static IReadOnlyList<int> MapMask(IEnumerable<int> ids, int[] map)
        {
            ArgumentNullException.ThrowIfNull(ids);
            var result = new SortedSet<int>();
            foreach (int id in ids)
            {
                if ((uint)id >= map.Length) throw new InvalidDataException("Mask index is outside its source image.");
                if (map[id] >= 0) result.Add(map[id]);
            }
            return result.ToArray();
        }
    }
}
