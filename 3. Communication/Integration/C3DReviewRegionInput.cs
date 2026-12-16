using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MvcVisionSystem._3._Communication.Integration
{
    /// <summary>One verified editable-region sidecar. Linked source hashes are references supplied by the producer.</summary>
    public sealed class C3DReviewRegionInput
    {
        private const int MaximumByteLength = 256 * 1024 * 1024;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly LabelingIntegrationFileSnapshot snapshot;

        private C3DReviewRegionInput(LabelingIntegrationFileSnapshot snapshot, JsonElement root)
        {
            this.snapshot = snapshot;
            SchemaVersion = ReadText(root, "schemaVersion");
            if (SchemaVersion != "1.0")
                throw new InvalidDataException("Unsupported C3D editable-region schema.");

            ArtifactId = ReadText(root, "artifactId");
            Name = ReadText(root, "name");
            SourceConnectedRegionArtifactId = ReadText(root, "sourceConnectedRegionArtifactId");
            SourceConnectedRegionContentSha256 = ReadSha256(root, "sourceConnectedRegionContentSha256");
            SourceEntityId = ReadText(root, "sourceEntityId");
            SourceContentSha256 = ReadSha256(root, "sourceContentSha256");
            RootSourceSha256 = ReadSha256(root, "rootSourceSha256");
            MaskContentSha256 = ReadSha256(root, "maskContentSha256");
            Unit = ReadText(root, "unit");
            FrameId = ReadText(root, "frameId");
            GridWidth = ReadInt(root, "gridWidth");
            GridHeight = ReadInt(root, "gridHeight");
            CoordinateConvention = ReadText(root, "coordinateConvention");
            OriginX = ReadFiniteDouble(root, "originX");
            OriginY = ReadFiniteDouble(root, "originY");
            ColumnPitch = ReadFiniteDouble(root, "columnPitch");
            RowPitch = ReadFiniteDouble(root, "rowPitch");
            AreaUnit = ReadText(root, "areaUnit");
            RegionIndex = ReadInt(root, "regionIndex");
            ContentSha256 = ReadSha256(root, "contentSha256");

            if (CoordinateConvention != "GridXGridYCellCenterFootprint")
                throw new InvalidDataException("Unsupported C3D editable-region coordinate convention.");
            if (GridWidth <= 0 || GridHeight <= 0 || ColumnPitch <= 0 || RowPitch <= 0)
                throw new InvalidDataException("C3D editable-region grid dimensions and pitches must be positive.");

            JsonElement region = Require(root, "region", JsonValueKind.Object);
            if (RegionIndex < 0 || ReadInt(region, "index") != RegionIndex)
                throw new InvalidDataException("C3D editable-region indexes must be nonnegative and agree.");
            Seed = (ReadInt(region, "seedRow"), ReadInt(region, "seedColumn"));
            Bounds = ReadBounds(region);
            Cells = ReadCells(region);

            if (root.TryGetProperty("cells", out JsonElement computedCells))
                ValidateComputedCells(computedCells);
            if (region.TryGetProperty("cellCount", out _) && ReadInt(region, "cellCount") != Cells.Count)
                throw new InvalidDataException("C3D editable-region computed cell count disagrees with the selected cells.");

            ValidateOptionalBounding(root);
            if (ContentSha256 != ComputeContentSha256(region))
                throw new InvalidDataException("C3D editable-region content SHA-256 does not match.");
        }

        public string SchemaVersion { get; }
        public string ArtifactId { get; }
        public string Name { get; }
        public string SourceConnectedRegionArtifactId { get; }
        public string SourceConnectedRegionContentSha256 { get; }
        public string SourceEntityId { get; }
        public string SourceContentSha256 { get; }
        public string RootSourceSha256 { get; }
        public string MaskContentSha256 { get; }
        public string ContentSha256 { get; }
        public string FileSha256 => snapshot.Sha256;
        public long ByteLength => snapshot.ByteLength;
        public string Unit { get; }
        public string AreaUnit { get; }
        public string FrameId { get; }
        public int GridWidth { get; }
        public int GridHeight { get; }
        public string CoordinateConvention { get; }
        public double OriginX { get; }
        public double OriginY { get; }
        public double ColumnPitch { get; }
        public double RowPitch { get; }
        public int RegionIndex { get; }
        public (int Row, int Column) Seed { get; }
        public (int MinimumRow, int MinimumColumn, int MaximumRow, int MaximumColumn) Bounds { get; }
        public IReadOnlyList<(int Row, int Column)> Cells { get; }

        public static C3DReviewRegionInput Read(string path) => ParseSnapshot(LabelingIntegrationFileSnapshot.Read(path));

        public static C3DReviewRegionInput Parse(byte[] bytes)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            if (bytes.Length > MaximumByteLength)
                throw new InvalidDataException("A C3D editable-region sidecar exceeds the 256 MiB limit.");
            return ParseSnapshot(new LabelingIntegrationFileSnapshot(bytes));
        }

        public byte[] GetBytes() => snapshot.GetBytes();

        public bool MatchesSource(C3DHeightGridInput source) =>
            source?.MatchesIdentity(RootSourceSha256, GridWidth, GridHeight) == true;

        private static C3DReviewRegionInput ParseSnapshot(LabelingIntegrationFileSnapshot snapshot)
        {
            try
            {
                byte[] bytes = snapshot.GetBytes();
                StrictUtf8.GetCharCount(bytes);
                using JsonDocument document = JsonDocument.Parse(bytes);
                ValidateUniqueProperties(document.RootElement);
                return new C3DReviewRegionInput(snapshot, document.RootElement);
            }
            catch (Exception exception) when (exception is JsonException or DecoderFallbackException or InvalidOperationException)
            {
                throw new InvalidDataException("C3D editable-region JSON is malformed.", exception);
            }
        }

        private IReadOnlyList<(int Row, int Column)> ReadCells(JsonElement region)
        {
            JsonElement serializedCells = Require(region, "cells", JsonValueKind.Array);
            int count = serializedCells.GetArrayLength();
            if (count == 0 || count > (long)GridHeight * GridWidth)
                throw new InvalidDataException("C3D editable-region cell count is outside the grid capacity.");

            var cells = new (int Row, int Column)[count];
            var seen = new HashSet<(int Row, int Column)>();
            int minimumRow = int.MaxValue;
            int minimumColumn = int.MaxValue;
            int maximumRow = -1;
            int maximumColumn = -1;
            int i = 0;
            foreach (JsonElement cell in serializedCells.EnumerateArray())
            {
                (int row, int column) = ReadCell(cell);
                if (row < 0 || row >= GridHeight || column < 0 || column >= GridWidth)
                    throw new InvalidDataException("C3D editable-region cell is outside the grid.");
                if (!seen.Add((row, column)))
                    throw new InvalidDataException("C3D editable-region cells must be unique.");

                cells[i++] = (row, column);
                minimumRow = Math.Min(minimumRow, row);
                minimumColumn = Math.Min(minimumColumn, column);
                maximumRow = Math.Max(maximumRow, row);
                maximumColumn = Math.Max(maximumColumn, column);
            }

            if (!seen.Contains(Seed))
                throw new InvalidDataException("C3D editable-region seed is outside the selected cells.");
            if (Bounds != (minimumRow, minimumColumn, maximumRow, maximumColumn))
                throw new InvalidDataException("C3D editable-region bounds disagree with the selected cells.");
            return Array.AsReadOnly(cells);
        }

        private void ValidateComputedCells(JsonElement computedCells)
        {
            if (computedCells.ValueKind != JsonValueKind.Array || computedCells.GetArrayLength() != Cells.Count)
                throw new InvalidDataException("C3D editable-region computed cells disagree with the selected cells.");

            int i = 0;
            foreach (JsonElement cell in computedCells.EnumerateArray())
            {
                if (ReadCell(cell) != Cells[i++])
                    throw new InvalidDataException("C3D editable-region computed cells disagree with the selected cells.");
            }
        }

        private void ValidateOptionalBounding(JsonElement owner)
        {
            // These projected coordinates are outside the editable-region digest. Geometry comes from the verified cells and frame.
            if (owner.TryGetProperty("bounding", out JsonElement bounding) && ReadBounds(bounding) != Bounds)
                throw new InvalidDataException("C3D editable-region computed bounds disagree with the selected cells.");
        }

        private string ComputeContentSha256(JsonElement region)
        {
            using var sha256 = SHA256.Create();
            using var stream = new CryptoStream(Stream.Null, sha256, CryptoStreamMode.Write);
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                // Editable-region 1.0 hashes the producer's binary field order, including the order of the selected cells.
                writer.Write("OpenVisionLab.C3DEditableRegionArtifact");
                writer.Write(SchemaVersion);
                writer.Write(ArtifactId);
                writer.Write(Name);
                writer.Write(SourceConnectedRegionArtifactId);
                writer.Write(SourceConnectedRegionContentSha256);
                writer.Write(SourceEntityId);
                writer.Write(SourceContentSha256);
                writer.Write(RootSourceSha256);
                writer.Write(MaskContentSha256);
                writer.Write(Unit);
                writer.Write(FrameId);
                writer.Write(GridWidth);
                writer.Write(GridHeight);
                writer.Write(CoordinateConvention);
                writer.Write(OriginX);
                writer.Write(OriginY);
                writer.Write(ColumnPitch);
                writer.Write(RowPitch);
                writer.Write(AreaUnit);
                writer.Write(RegionIndex);
                writer.Write(Seed.Row);
                writer.Write(Seed.Column);
                writer.Write(Bounds.MinimumRow);
                writer.Write(Bounds.MinimumColumn);
                writer.Write(Bounds.MaximumRow);
                writer.Write(Bounds.MaximumColumn);
                writer.Write(Cells.Count);
                foreach ((int row, int column) in Cells)
                {
                    writer.Write(row);
                    writer.Write(column);
                }

                WriteMetrics(writer, region);
            }
            stream.FlushFinalBlock();
            return Convert.ToHexString(sha256.Hash);
        }

        private void WriteMetrics(BinaryWriter writer, JsonElement region)
        {
            bool hasMetrics = region.TryGetProperty("metrics", out JsonElement metrics) && metrics.ValueKind != JsonValueKind.Null;
            writer.Write(hasMetrics);
            if (!hasMetrics)
                return;

            int count = ReadInt(metrics, "cellCount");
            double area = ReadFiniteDouble(metrics, "area");
            if (count != Cells.Count || area < 0)
                throw new InvalidDataException("C3D editable-region metrics have an invalid cell count or area.");
            ValidateOptionalBounding(metrics);

            writer.Write(count);
            writer.Write(area);
            writer.Write(ReadFiniteDouble(metrics, "centerX"));
            writer.Write(ReadFiniteDouble(metrics, "centerY"));
            JsonValueKind orientationFlag = Property(metrics, "hasOrientation").ValueKind;
            if (orientationFlag != JsonValueKind.True && orientationFlag != JsonValueKind.False)
                throw new InvalidDataException("C3D editable-region metric hasOrientation must be a boolean.");
            writer.Write(orientationFlag == JsonValueKind.True);
            writer.Write(ReadOrientation(metrics, orientationFlag == JsonValueKind.True));
        }

        private static double ReadOrientation(JsonElement metrics, bool hasOrientation)
        {
            JsonElement value = Property(metrics, "orientationDegrees");
            if (!hasOrientation && value.ValueKind == JsonValueKind.String)
            {
                // The producer serializes named floating-point literals when an orientation is absent.
                return value.GetString() switch
                {
                    "NaN" => double.NaN,
                    "Infinity" => double.PositiveInfinity,
                    "-Infinity" => double.NegativeInfinity,
                    _ => throw new InvalidDataException("C3D editable-region metric orientation is invalid.")
                };
            }
            return ReadFiniteDouble(metrics, "orientationDegrees");
        }

        private static (int Row, int Column) ReadCell(JsonElement cell) =>
            (ReadInt(cell, "row"), ReadInt(cell, "column"));

        private static (int MinimumRow, int MinimumColumn, int MaximumRow, int MaximumColumn) ReadBounds(JsonElement owner) =>
            (ReadInt(owner, "minimumRow"), ReadInt(owner, "minimumColumn"),
             ReadInt(owner, "maximumRow"), ReadInt(owner, "maximumColumn"));

        private static JsonElement Property(JsonElement owner, string name)
        {
            if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty(name, out JsonElement value))
                throw new InvalidDataException($"C3D editable-region property '{name}' is required.");
            return value;
        }

        private static JsonElement Require(JsonElement owner, string name, JsonValueKind kind)
        {
            JsonElement value = Property(owner, name);
            if (value.ValueKind != kind)
                throw new InvalidDataException($"C3D editable-region property '{name}' must be {kind}.");
            return value;
        }

        private static string ReadText(JsonElement owner, string name)
        {
            string value = Require(owner, name, JsonValueKind.String).GetString();
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidDataException($"C3D editable-region property '{name}' must contain text.");
            return value;
        }

        private static string ReadSha256(JsonElement owner, string name)
        {
            string value = ReadText(owner, name);
            if (value.Length != 64)
                throw new InvalidDataException($"C3D editable-region property '{name}' must be a canonical SHA-256.");
            foreach (char digit in value)
            {
                if (digit is not (>= '0' and <= '9' or >= 'A' and <= 'F'))
                    throw new InvalidDataException($"C3D editable-region property '{name}' must be a canonical SHA-256.");
            }
            return value;
        }

        private static int ReadInt(JsonElement owner, string name)
        {
            if (!Require(owner, name, JsonValueKind.Number).TryGetInt32(out int value))
                throw new InvalidDataException($"C3D editable-region property '{name}' must be a 32-bit integer.");
            return value;
        }

        private static double ReadFiniteDouble(JsonElement owner, string name)
        {
            if (!Require(owner, name, JsonValueKind.Number).TryGetDouble(out double value) || !double.IsFinite(value))
                throw new InvalidDataException($"C3D editable-region property '{name}' must be finite.");
            return value;
        }

        internal static void ValidateUniqueProperties(JsonElement value, StringComparer comparer = null)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(comparer ?? StringComparer.Ordinal);
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                        throw new InvalidDataException($"JSON contains duplicate property '{property.Name}'.");
                    ValidateUniqueProperties(property.Value, comparer);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in value.EnumerateArray())
                    ValidateUniqueProperties(item, comparer);
            }
        }
    }
}
