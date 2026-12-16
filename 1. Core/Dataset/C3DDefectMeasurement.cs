using System;
using System.Collections.Generic;
using System.IO;

namespace MvcVisionSystem
{
    public readonly record struct C3DDefectProfileSample(int Row, int Column, bool Selected, float? RawHeight, double? RawResidual);

    /// <summary>Volumes and extrema are magnitudes by sign. Net volume is raised minus depressed.</summary>
    public sealed record C3DDefectMetrics(double ProjectedArea, double RaisedVolume, double DepressedVolume,
        double NetVolume, double MaximumHeight, double MaximumDepth, double Length);

    /// <summary>Measurement and exact source evidence for one explicitly selected C3D defect.</summary>
    public sealed class C3DDefectMeasurement
    {
        private C3DDefectMeasurement(C3DHeightGridInput source, double columnPitch, double rowPitch, double zScale,
            string unit, C3DDefectProfileSample[] samples, int validCellCount, C3DDefectMetrics metrics)
        {
            SourceSha256 = source.SourceSha256;
            Width = source.Width;
            Height = source.Height;
            ColumnPitch = columnPitch;
            RowPitch = rowPitch;
            ZScale = zScale;
            PlanarUnit = unit == "raw" ? "px" : unit;
            HeightUnit = unit;
            SelectedSamples = Array.AsReadOnly(samples);
            ValidCellCount = validCellCount;
            Metrics = metrics;
        }

        public string SourceSha256 { get; }
        public int Width { get; }
        public int Height { get; }
        public double ColumnPitch { get; }
        public double RowPitch { get; }
        public double ZScale { get; }
        public string PlanarUnit { get; }
        public string HeightUnit { get; }
        public string AreaUnit => PlanarUnit + "^2";
        public string VolumeUnit => HeightUnit == "raw" ? "px^2*raw" : HeightUnit + "^3";
        public IReadOnlyList<C3DDefectProfileSample> SelectedSamples { get; }
        public int ValidCellCount { get; }
        public int MissingCellCount => SelectedSamples.Count - ValidCellCount;
        public bool Incomplete => MissingCellCount != 0;

        /// <summary>Metrics use the valid selected cells and are null when none have a valid residual.</summary>
        public C3DDefectMetrics Metrics { get; }

        /// <summary>
        /// Measures unique zero-based row-major cell indices in the source grid.
        /// Length is the larger valid-cell bounding extent along the two source axes, including one cell pitch.
        /// It describes the overall footprint, including gaps between disconnected parts of one defect.
        /// Use unit "raw" with all three scales set to one for pixel and raw-height measurements.
        /// </summary>
        public static C3DDefectMeasurement Measure(C3DHeightGridInput source, C3DPlaneReview review, IReadOnlyList<int> cells,
            double columnPitch, double rowPitch, double zScale, string unit)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(review);
            ArgumentNullException.ThrowIfNull(cells);
            if (!source.MatchesIdentity(review.SourceSha256, review.Width, review.Height))
                throw new InvalidDataException("The C3D plane review dimensions and source SHA-256 must match the source grid.");
            if (cells.Count == 0 || cells.Count > source.SampleCount)
                throw new ArgumentException("Select at least one defect cell within the source grid capacity.", nameof(cells));

            ValidateScale(columnPitch, nameof(columnPitch));
            ValidateScale(rowPitch, nameof(rowPitch));
            ValidateScale(zScale, nameof(zScale));
            unit = unit switch
            {
                "\u00b5m" or "\u03bcm" => "um",
                "m" or "cm" or "mm" or "um" or "nm" or "in" or "raw" => unit,
                _ => throw new ArgumentException("Use a recognized length unit or explicit raw/px measurement.", nameof(unit))
            };
            if (unit == "raw" && (columnPitch != 1 || rowPitch != 1 || zScale != 1))
                throw new ArgumentException("Raw/px measurement requires unit pixel pitches and unit raw-height scale.", nameof(unit));
            double cellArea = columnPitch * rowPitch;
            if (!double.IsFinite(cellArea) || cellArea == 0)
                throw new ArgumentException("The projected cell area is outside the representable range.", nameof(columnPitch));

            var seen = new HashSet<int>();
            var samples = new C3DDefectProfileSample[cells.Count];
            int validCount = 0, minimumRow = source.Height, minimumColumn = source.Width, maximumRow = -1, maximumColumn = -1;
            double raisedVolume = 0, depressedVolume = 0, maximumHeight = 0, maximumDepth = 0;
            for (int i = 0; i < samples.Length; i++)
            {
                int index = cells[i];
                if (index < 0 || index >= source.SampleCount || !seen.Add(index))
                    throw new ArgumentException("Selected defect cells must be unique and within the source grid.", nameof(cells));

                int row = index / source.Width;
                int column = index % source.Width;
                float? rawHeight = source.IsValidAtIndex(index) ? source.GetSample(row, column) : null;
                double? residual = review.Residuals[index];
                samples[i] = new C3DDefectProfileSample(row, column, true, rawHeight, residual);
                if (!residual.HasValue)
                    continue;

                double height = residual.Value * zScale;
                double volume = height * cellArea;
                if ((!double.IsFinite(height) || !double.IsFinite(volume)) || (residual.Value != 0 && volume == 0))
                    throw new OverflowException("A scaled C3D height or cell volume is outside the representable range.");

                validCount++;
                minimumRow = Math.Min(minimumRow, row);
                maximumRow = Math.Max(maximumRow, row);
                minimumColumn = Math.Min(minimumColumn, column);
                maximumColumn = Math.Max(maximumColumn, column);
                if (height > 0)
                {
                    raisedVolume += volume;
                    maximumHeight = Math.Max(maximumHeight, height);
                }
                else if (height < 0)
                {
                    depressedVolume -= volume;
                    maximumDepth = Math.Max(maximumDepth, -height);
                }
            }

            C3DDefectMetrics metrics = null;
            if (validCount > 0)
            {
                double area = validCount * cellArea;
                double length = Math.Max((maximumColumn - minimumColumn + 1) * columnPitch, (maximumRow - minimumRow + 1) * rowPitch);
                if (!double.IsFinite(area) || !double.IsFinite(length) || !double.IsFinite(raisedVolume) || !double.IsFinite(depressedVolume))
                    throw new OverflowException("A C3D defect measurement is outside the representable range.");

                metrics = new C3DDefectMetrics(area, raisedVolume, depressedVolume, raisedVolume - depressedVolume,
                    maximumHeight, maximumDepth, length);
            }

            return new C3DDefectMeasurement(source, columnPitch, rowPitch, zScale, unit, samples, validCount, metrics);
        }

        /// <summary>Reads one source row from its first to last selected column, preserving gaps between parts.</summary>
        public IReadOnlyList<C3DDefectProfileSample> ReadRowProfile(int row)
        {
            if (row < 0 || row >= Height)
                throw new ArgumentOutOfRangeException(nameof(row));

            var selected = new Dictionary<int, C3DDefectProfileSample>();
            int first = Width, last = -1;
            foreach (C3DDefectProfileSample sample in SelectedSamples)
            {
                if (sample.Row != row)
                    continue;
                first = Math.Min(first, sample.Column);
                last = Math.Max(last, sample.Column);
                selected.Add(sample.Column, sample);
            }

            if (last < first)
                return Array.Empty<C3DDefectProfileSample>();

            var profile = new C3DDefectProfileSample[last - first + 1];
            for (int column = first; column <= last; column++)
            {
                profile[column - first] = selected.TryGetValue(column, out var sample)
                    ? sample : new C3DDefectProfileSample(row, column, false, null, null);
            }
            return Array.AsReadOnly(profile);
        }

        private static void ValidateScale(double scale, string parameterName)
        {
            if (!double.IsFinite(scale) || scale <= 0)
                throw new ArgumentOutOfRangeException(parameterName, "A C3D measurement scale must be finite and positive.");
        }
    }
}
