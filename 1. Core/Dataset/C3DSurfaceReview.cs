using OpenVisionLab.Vision3D.FeatureExtraction;
using OpenVisionLab.Vision3D.Geometry;
using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace MvcVisionSystem
{
    /// <summary>Caller-confirmed equal pitch and raw scale. Add offsets to a source cell to locate its master cell.</summary>
    public sealed record C3DMasterRegistration(string SourceSha256, string MasterSha256, int RowOffset, int ColumnOffset);

    /// <summary>Signed raw-height differences on the source grid. A local median may absorb broad defects.</summary>
    public sealed class C3DSurfaceReview
    {
        private readonly HeightMap3D baseline;
        private readonly HeightMap3D residuals;

        private C3DSurfaceReview(C3DHeightGridInput source, double[] raw, double[] reference,
            C3DMasterRegistration registration, int? windowSize, CancellationToken cancellationToken)
        {
            Source = source;
            Registration = registration;
            WindowSize = windowSize;
            var current = Map(raw, source.SourceSha256);
            baseline = Map(reference, registration?.MasterSha256 ?? source.SourceSha256);
            var result = new HeightMapBackgroundSubtractionTool().Execute(current, baseline,
                new HeightMapBackgroundSubtractionOptions(), cancellationToken);
            if (!result.Success)
                throw new InvalidDataException(result.Message);
            residuals = result.Output;
            PairedValidSampleCount = result.PairedValidSampleCount;

            HeightMap3D Map(double[] samples, string identity) => new HeightMap3D(source.Height, source.Width,
                0, 0, 1, 1, samples, "cell", "raw", source.SourceSha256, identity, cancellationToken);
        }

        public C3DHeightGridInput Source { get; }
        public C3DMasterRegistration Registration { get; }
        public int? WindowSize { get; }
        public int PairedValidSampleCount { get; }

        public static C3DSurfaceReview CompareMaster(C3DHeightGridInput source, C3DHeightGridInput master,
            C3DMasterRegistration registration, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(master);
            ArgumentNullException.ThrowIfNull(registration);
            if (!string.Equals(source.SourceSha256, registration.SourceSha256, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(master.SourceSha256, registration.MasterSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Surface registration must match both C3D inputs.");

            int dr = registration.RowOffset, dc = registration.ColumnOffset;
            if (dr <= -source.Height || dr >= master.Height || dc <= -source.Width || dc >= master.Width)
                throw new InvalidDataException("The registered grids do not overlap.");

            var raw = ReadGrid(source, source, 0, 0, cancellationToken);
            var reference = ReadGrid(source, master, dr, dc, cancellationToken);
            return new C3DSurfaceReview(source, raw, reference, registration, null, cancellationToken);
        }

        public static C3DSurfaceReview CompareLocal(C3DHeightGridInput source, int windowSize,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (windowSize is not (3 or 5 or 7))
                throw new ArgumentOutOfRangeException(nameof(windowSize));
            var raw = ReadGrid(source, source, 0, 0, cancellationToken);
            var result = new DeterministicMedianFilterTool().Execute(source.Height, source.Width, raw,
                new DeterministicMedianFilterOptions { KernelSize = windowSize }, cancellationToken);
            if (!result.Success)
                throw new InvalidDataException(result.Message);
            var reference = result.Values as double[] ?? result.Values.ToArray();
            return new C3DSurfaceReview(source, raw, reference, null, windowSize, cancellationToken);
        }

        public double? GetResidual(int row, int column) => Sample(residuals, row, column);

        public (double? Raw, double? Baseline, double? Residual)[] GetRowProfile(int row)
        {
            Source.GetIndex(row, 0);
            var profile = new (double?, double?, double?)[Source.Width];
            for (int column = 0; column < profile.Length; column++)
            {
                double? raw = Source.IsSampleValid(row, column) ? Source.GetSample(row, column) : null;
                profile[column] = (raw, Sample(baseline, row, column), GetResidual(row, column));
            }
            return profile;
        }

        private static double? Sample(HeightMap3D map, int row, int column)
        {
            double value = map.GetHeight(row, column);
            return double.IsNaN(value) ? null : value;
        }

        private static double[] ReadGrid(C3DHeightGridInput source, C3DHeightGridInput input,
            int rowOffset, int columnOffset, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var samples = new double[source.SampleCount];
            for (int index = 0; index < samples.Length; index++)
            {
                if ((index & 4095) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                int row = index / source.Width + rowOffset, column = index % source.Width + columnOffset;
                samples[index] = row >= 0 && row < input.Height && column >= 0 && column < input.Width
                    && input.IsSampleValid(row, column) ? input.GetSample(row, column) : double.NaN;
            }
            return samples;
        }
    }
}
