using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MvcVisionSystem
{
    /// <summary>Signed height residuals and candidate cells in the original C3D grid.</summary>
    public sealed class C3DPlaneReview
    {
        private const int FileVersion = 1;
        private const string RawUnit = "raw";
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        private readonly PlaneReviewFile data;

        private C3DPlaneReview(PlaneReviewFile data)
        {
            this.data = data;
            Residuals = Array.AsReadOnly(data.Residuals);
            RaisedCells = Array.AsReadOnly(data.RaisedCells);
            DepressedCells = Array.AsReadOnly(data.DepressedCells);
        }

        public int Width => data.Width;
        public int Height => data.Height;
        public string SourceSha256 => data.SourceSha256;
        public double Threshold => data.Threshold;
        public bool Deferred => data.Deferred;
        public IReadOnlyList<double?> Residuals { get; }
        public IReadOnlyList<int> RaisedCells { get; }
        public IReadOnlyList<int> DepressedCells { get; }

        /// <summary>Evaluate the supplied reference at each sensor-valid (row, column). A null reference defers review.</summary>
        public static C3DPlaneReview Create(C3DHeightGridInput source, Func<int, int, double> referenceAt, double threshold)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (!IsValidThreshold(threshold))
                throw new ArgumentOutOfRangeException(nameof(threshold), "The residual threshold must be positive and finite.");

            var residuals = new double?[source.SampleCount];
            bool deferred = referenceAt == null || source.ValidSampleCount < 3;
            for (int index = 0; !deferred && index < residuals.Length; index++)
            {
                if (!source.IsValidAtIndex(index))
                    continue;

                int row = index / source.Width;
                int column = index % source.Width;
                double residual = source.GetSample(row, column) - referenceAt(row, column);
                if (!double.IsFinite(residual))
                {
                    Array.Clear(residuals, 0, index);
                    deferred = true;
                    break;
                }
                residuals[index] = residual;
            }

            (int[] raised, int[] depressed) = Classify(residuals, threshold);
            return new C3DPlaneReview(new PlaneReviewFile(
                FileVersion, RawUnit, source.Width, source.Height, source.SourceSha256,
                residuals, threshold, deferred, raised, depressed));
        }

        public void Save(string path)
        {
            PlaneReviewFile signed = data with { ContentSha256 = ComputeChecksum(data) };
            AnnotationFilePersistence.WriteAtomically(path, temporaryPath =>
            {
                using var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                JsonSerializer.Serialize(stream, signed, JsonOptions);
            }, overwriteExisting: false);
        }

        public static C3DPlaneReview Load(string path, C3DHeightGridInput source)
        {
            ArgumentNullException.ThrowIfNull(source);
            PlaneReviewFile stored;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                // Allow room for one finite double and one candidate index per source cell.
                if (stream.Length > 4096 + 40L * source.SampleCount)
                    throw new InvalidDataException("The C3D plane review exceeds its source grid size limit.");
                try
                {
                    stored = JsonSerializer.Deserialize<PlaneReviewFile>(stream, JsonOptions);
                }
                catch (JsonException exception)
                {
                    throw new InvalidDataException("The C3D plane review JSON is invalid.", exception);
                }
            }

            if (stored == null || stored.Version != FileVersion || stored.Unit != RawUnit)
                throw new InvalidDataException("The C3D plane review version or unit is unsupported.");
            if (!source.MatchesIdentity(stored.SourceSha256, stored.Width, stored.Height))
                throw new InvalidDataException("The C3D plane review dimensions and source SHA-256 must match the source grid.");
            if (!IsValidThreshold(stored.Threshold) || stored.Residuals?.Length != source.SampleCount
                || stored.RaisedCells == null || stored.DepressedCells == null || (!stored.Deferred && source.ValidSampleCount < 3))
                throw new InvalidDataException("The C3D plane review threshold or residual map is invalid.");

            for (int index = 0; index < stored.Residuals.Length; index++)
            {
                double? residual = stored.Residuals[index];
                bool expected = !stored.Deferred && source.IsValidAtIndex(index);
                if (residual.HasValue != expected || (residual.HasValue && !double.IsFinite(residual.Value)))
                    throw new InvalidDataException("The C3D plane review residuals do not match sensor validity or deferral.");
            }

            (int[] raised, int[] depressed) = Classify(stored.Residuals, stored.Threshold);
            if (!raised.SequenceEqual(stored.RaisedCells) || !depressed.SequenceEqual(stored.DepressedCells))
                throw new InvalidDataException("The C3D plane review candidates do not match the signed residuals and threshold.");
            if (!string.Equals(stored.ContentSha256, ComputeChecksum(stored), StringComparison.Ordinal))
                throw new InvalidDataException("The C3D plane review content checksum does not match.");

            return new C3DPlaneReview(stored);
        }

        private static bool IsValidThreshold(double threshold) => double.IsFinite(threshold) && threshold > 0;

        private static (int[] Raised, int[] Depressed) Classify(double?[] residuals, double threshold)
        {
            var raised = new List<int>();
            var depressed = new List<int>();
            for (int index = 0; index < residuals.Length; index++)
            {
                if (residuals[index] >= threshold)
                    raised.Add(index);
                else if (residuals[index] <= -threshold)
                    depressed.Add(index);
            }
            return (raised.ToArray(), depressed.ToArray());
        }

        private static string ComputeChecksum(PlaneReviewFile content)
        {
            using SHA256 hash = SHA256.Create();
            using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
            JsonSerializer.Serialize(stream, content with { ContentSha256 = null }, JsonOptions);
            stream.FlushFinalBlock();
            return Convert.ToHexString(hash.Hash);
        }

        private sealed record PlaneReviewFile(
            [property: JsonRequired] int Version,
            [property: JsonRequired] string Unit,
            [property: JsonRequired] int Width,
            [property: JsonRequired] int Height,
            [property: JsonRequired] string SourceSha256,
            [property: JsonRequired] double?[] Residuals,
            [property: JsonRequired] double Threshold,
            [property: JsonRequired] bool Deferred,
            [property: JsonRequired] int[] RaisedCells,
            [property: JsonRequired] int[] DepressedCells)
        {
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string ContentSha256 { get; init; }
        }
    }
}
