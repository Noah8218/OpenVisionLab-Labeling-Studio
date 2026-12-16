using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MvcVisionSystem.Yolo;

namespace MvcVisionSystem
{
    internal enum PointCloudFormat { Ply, Pcd }

    internal enum PointCloudScalar { Int8, UInt8, Int16, UInt16, Int32, UInt32, Float32, Float64 }

    internal sealed record PointCloudProperty(string Name, PointCloudScalar Scalar);

    /// <summary>Bounded, read-only input for scalar ASCII point clouds in source row order.</summary>
    internal sealed class PointCloudInput
    {
        private const int MaximumPointCount = 1_000_000;
        private const int MaximumPropertyCount = 64;
        private const int MaximumHeaderLength = 64 * 1024;
        private const int ReadBlockSize = 64 * 1024;
        internal const int MaximumByteLength = 64 * 1024 * 1024;
        private static readonly char[] Separators = { ' ', '\t' };

        private readonly byte[] bytes;
        private readonly (int Offset, int Length)[] rows;
        private readonly int headerLength;
        private readonly int idColumn;
        private readonly Dictionary<uint, int> rowsById;
        private readonly double[] viewpoint;
        private readonly (double X, double Y, double Z)[] positions;
        private readonly uint[] pointIds;

        private PointCloudInput(byte[] bytes, CancellationToken cancellationToken = default)
        {
            this.bytes = bytes;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int start = 0; start < bytes.Length; start += ReadBlockSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var block = bytes.AsSpan(start, Math.Min(ReadBlockSize, bytes.Length - start));
                foreach (byte value in block)
                    if (value is not (9 or 10 or 13 or >= 32 and <= 126))
                        throw new InvalidDataException("Point cloud input must use ASCII text.");
                hash.AppendData(block);
            }

            Format = bytes.AsSpan().StartsWith("ply"u8) ? PointCloudFormat.Ply : PointCloudFormat.Pcd;
            ReadOnlySpan<byte> remaining = bytes;
            (int count, PointCloudProperty[] properties, double[] pose) = Format == PointCloudFormat.Ply
                ? ReadPlyHeader(ref remaining)
                : ReadPcdHeader(ref remaining);
            headerLength = bytes.Length - remaining.Length;
            viewpoint = pose;
            Properties = Array.AsReadOnly(properties);
            (int X, int Y, int Z) coordinates = (FindProperty("x"), FindProperty("y"), FindProperty("z"));
            if (coordinates.X < 0 || coordinates.Y < 0 || coordinates.Z < 0
                || properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
                throw new InvalidDataException("Point clouds require unique property names and scalar x, y and z.");

            idColumn = FindProperty("point_id");
            if (idColumn >= 0 && properties[idColumn].Scalar is PointCloudScalar.Float32 or PointCloudScalar.Float64)
                throw new InvalidDataException("The point_id property must have an integer type.");

            if (remaining.Length < (long)count * properties.Length * 2 - 1)
                throw new InvalidDataException("Point cloud data is shorter than its declared point count and schema.");

            cancellationToken.ThrowIfCancellationRequested();
            rows = new (int Offset, int Length)[count];
            // Retain values already parsed during validation. The source bytes remain authoritative for remapping.
            positions = new (double, double, double)[count];
            pointIds = idColumn >= 0 ? new uint[count] : null;
            rowsById = new Dictionary<uint, int>(pointIds?.Length ?? 0);
            for (int row = 0; row < count; row++)
            {
                if ((row & 1023) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                int offset = bytes.Length - remaining.Length;
                ReadOnlySpan<byte> tokens = TakeLine(ref remaining);
                rows[row] = (offset, tokens.Length);
                for (int column = 0; column < properties.Length; column++)
                {
                    ReadOnlySpan<byte> token = TakeToken(ref tokens);
                    double value = ParseScalar(token, properties[column].Scalar);
                    if (column == coordinates.X) positions[row].X = value;
                    else if (column == coordinates.Y) positions[row].Y = value;
                    else if (column == coordinates.Z) positions[row].Z = value;
                    else if (column == idColumn)
                    {
                        if (value < 0 || !rowsById.TryAdd((uint)value, row))
                            throw new InvalidDataException("Each point_id must be nonnegative and unique.");
                        pointIds[row] = (uint)value;
                    }
                }
                if (!TakeToken(ref tokens).IsEmpty)
                    throw new InvalidDataException("Point cloud row has more values than its schema declares.");
            }

            for (int i = 0; i < remaining.Length; i++)
            {
                if ((i & (ReadBlockSize - 1)) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                if (remaining[i] is not (9 or 10 or 13 or 32))
                    throw new InvalidDataException("Point cloud has more rows than declared.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            SourceSha256 = Convert.ToHexString(hash.GetHashAndReset());
        }

        internal PointCloudFormat Format { get; }
        internal IReadOnlyList<PointCloudProperty> Properties { get; }
        internal int PointCount => rows.Length;
        internal string SourceSha256 { get; }
        internal ReadOnlySpan<byte> SourceBytes => bytes;
        internal ReadOnlySpan<byte> HeaderBytes => bytes.AsSpan(0, headerLength);
        internal bool HasStablePointIds => idColumn >= 0;

        internal static PointCloudInput Read(string path) => ReadCancellable(path, CancellationToken.None);

        internal static PointCloudInput ReadCancellable(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length;
            ValidateLength(length);
            var content = new byte[(int)length];
            try
            {
                for (int offset = 0; offset < content.Length; offset += ReadBlockSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stream.ReadExactly(content.AsSpan(offset, Math.Min(ReadBlockSize, content.Length - offset)));
                }
            }
            catch (EndOfStreamException exception)
            {
                throw new InvalidDataException("Point cloud input was truncated while being read.", exception);
            }
            if (stream.ReadByte() != -1)
                throw new InvalidDataException("Point cloud input gained bytes while being read.");
            return new PointCloudInput(content, cancellationToken);
        }

        internal static PointCloudInput Parse(ReadOnlySpan<byte> source)
        {
            ValidateLength(source.Length);
            return new PointCloudInput(source.ToArray());
        }

        internal (double X, double Y, double Z) GetPosition(int row)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(row);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, PointCount);
            return positions[row];
        }

        internal string GetAttributeToken(int row, int column) => Encoding.ASCII.GetString(GetToken(row, column));

        internal uint? GetPointId(int row)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(row);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, PointCount);
            return pointIds?[row];
        }

        internal bool ContainsPointId(uint id) => rowsById.ContainsKey(id);

        internal int GetRowById(uint id) => rowsById[id];

        internal bool TryGetRowById(uint id, out int row) => rowsById.TryGetValue(id, out row);

        internal string ComputeRowOrderIndependentSha256()
        {
            if (!HasStablePointIds)
                throw new InvalidDataException("Point labels require stable point IDs.");

            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            digest.AppendData(HeaderBytes);
            // NUL cannot occur in the validated ASCII input. Preserve each token, including its spelling.
            foreach (uint id in rowsById.Keys.Order())
            {
                ReadOnlySpan<byte> tokens = GetRow(rowsById[id]);
                for (int column = 0; column < Properties.Count; column++)
                {
                    digest.AppendData("\0"u8);
                    digest.AppendData(TakeToken(ref tokens));
                }
            }
            return Convert.ToHexString(digest.GetHashAndReset());
        }

        /// <summary>
        /// Builds a complete row map only for the SHA-pinned labeled capture with the same schema,
        /// viewpoint, point IDs and attribute tokens. Unchanged values with a different spelling
        /// require manual confirmation.
        /// </summary>
        internal bool TryBuildReinputMap(PointCloudInput reinput, string labeledSourceSha256,
            YoloDatasetIndustrialIdentity labeledCapture, YoloDatasetIndustrialIdentity reinputCapture,
            out IReadOnlyList<int> originalToReinputRows)
        {
            originalToReinputRows = Array.Empty<int>();
            if (reinput is null || !HasStablePointIds || !reinput.HasStablePointIds
                || !string.Equals(SourceSha256, labeledSourceSha256, StringComparison.OrdinalIgnoreCase)
                || labeledCapture is null || labeledCapture != reinputCapture
                || string.IsNullOrWhiteSpace(labeledCapture.LotId) || string.IsNullOrWhiteSpace(labeledCapture.SpecimenId)
                || string.IsNullOrWhiteSpace(labeledCapture.PartId) || string.IsNullOrWhiteSpace(labeledCapture.CaptureId)
                || Format != reinput.Format || PointCount != reinput.PointCount
                || !Properties.SequenceEqual(reinput.Properties) || !viewpoint.SequenceEqual(reinput.viewpoint))
                return false;

            var map = new int[PointCount];
            foreach ((uint id, int originalRow) in rowsById)
            {
                if (!reinput.rowsById.TryGetValue(id, out int newRow) || !SameAttributes(originalRow, reinput, newRow))
                    return false;
                map[originalRow] = newRow;
            }

            originalToReinputRows = Array.AsReadOnly(map);
            return true;
        }

        private int FindProperty(string name)
        {
            for (int index = 0; index < Properties.Count; index++)
                if (Properties[index].Name == name)
                    return index;
            return -1;
        }

        private ReadOnlySpan<byte> GetToken(int row, int column)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(column);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(column, Properties.Count);
            ReadOnlySpan<byte> tokens = GetRow(row);
            for (int index = 0; index < column; index++)
                TakeToken(ref tokens);
            return TakeToken(ref tokens);
        }

        private ReadOnlySpan<byte> GetRow(int row)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(row);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, PointCount);
            (int offset, int length) = rows[row];
            return bytes.AsSpan(offset, length);
        }

        private bool SameAttributes(int row, PointCloudInput other, int otherRow)
        {
            ReadOnlySpan<byte> originalTokens = GetRow(row);
            ReadOnlySpan<byte> reinputTokens = other.GetRow(otherRow);
            for (int column = 0; column < Properties.Count; column++)
            {
                ReadOnlySpan<byte> original = TakeToken(ref originalTokens);
                ReadOnlySpan<byte> reinput = TakeToken(ref reinputTokens);
                if (column != idColumn && !original.SequenceEqual(reinput))
                    return false;
            }
            return true;
        }

        private static (int, PointCloudProperty[], double[]) ReadPlyHeader(ref ReadOnlySpan<byte> remaining)
        {
            int headerLimit = remaining.Length - MaximumHeaderLength;
            if (!TakeLine(ref remaining).SequenceEqual("ply"u8))
                throw new InvalidDataException("Expected a PLY signature.");

            string[] format = ReadHeaderFields(ref remaining, headerLimit, false);
            if (format is not ["format", "ascii", "1.0"])
                throw new InvalidDataException("Only PLY format ascii 1.0 is supported.");

            string[] element = ReadHeaderFields(ref remaining, headerLimit, false);
            if (element is not ["element", "vertex", _])
                throw new InvalidDataException("PLY requires exactly one vertex element.");
            int count = ParsePointCount(element[2]);
            var properties = new List<PointCloudProperty>();
            while (true)
            {
                string[] fields = ReadHeaderFields(ref remaining, headerLimit, false);
                if (fields is ["end_header"])
                    return (count, properties.ToArray(), Array.Empty<double>());
                if (fields is not ["property", _, _] || properties.Count >= MaximumPropertyCount)
                    throw new InvalidDataException("PLY supports only a bounded scalar vertex schema.");
                PointCloudScalar scalar = fields[1] switch
                {
                    "char" or "int8" => PointCloudScalar.Int8,
                    "uchar" or "uint8" => PointCloudScalar.UInt8,
                    "short" or "int16" => PointCloudScalar.Int16,
                    "ushort" or "uint16" => PointCloudScalar.UInt16,
                    "int" or "int32" => PointCloudScalar.Int32,
                    "uint" or "uint32" => PointCloudScalar.UInt32,
                    "float" or "float32" => PointCloudScalar.Float32,
                    "double" or "float64" => PointCloudScalar.Float64,
                    _ => throw new InvalidDataException("Unknown PLY scalar type.")
                };
                properties.Add(new PointCloudProperty(fields[2], scalar));
            }
        }

        private static (int, PointCloudProperty[], double[]) ReadPcdHeader(ref ReadOnlySpan<byte> remaining)
        {
            int headerLimit = remaining.Length - MaximumHeaderLength;
            string[] version = ReadHeaderFields(ref remaining, headerLimit, true);
            if (version is not ["VERSION", ".7" or "0.7"])
                throw new InvalidDataException("Only PCD version 0.7 is supported.");

            string[] fields = ReadHeaderFields(ref remaining, headerLimit, true);
            if (fields[0] != "FIELDS" || fields.Length < 4 || fields.Length > MaximumPropertyCount + 1)
                throw new InvalidDataException("PCD requires a bounded FIELDS declaration.");

            string[] sizes = ReadHeaderFields(ref remaining, headerLimit, true);
            string[] types = ReadHeaderFields(ref remaining, headerLimit, true);
            if (sizes[0] != "SIZE" || types[0] != "TYPE" || sizes.Length != fields.Length || types.Length != fields.Length)
                throw new InvalidDataException("PCD field names, sizes and types must match.");

            string[] width = ReadHeaderFields(ref remaining, headerLimit, true);
            if (width[0] == "COUNT")
            {
                if (width.Length != fields.Length || width.Skip(1).Any(value => value != "1"))
                    throw new InvalidDataException("PCD supports only scalar COUNT 1 fields.");
                width = ReadHeaderFields(ref remaining, headerLimit, true);
            }
            string[] height = ReadHeaderFields(ref remaining, headerLimit, true);
            if (width is not ["WIDTH", _] || height is not ["HEIGHT", "1"])
                throw new InvalidDataException("Only unorganized PCD with HEIGHT 1 is supported.");

            var pose = new double[] { 0, 0, 0, 1, 0, 0, 0 };
            string[] points = ReadHeaderFields(ref remaining, headerLimit, true);
            if (points[0] == "VIEWPOINT")
            {
                if (points.Length != 8)
                    throw new InvalidDataException("PCD VIEWPOINT requires seven finite scalars.");
                for (int index = 0; index < pose.Length; index++)
                    pose[index] = ParseScalar(Encoding.ASCII.GetBytes(points[index + 1]), PointCloudScalar.Float64);
                points = ReadHeaderFields(ref remaining, headerLimit, true);
            }
            if (points is not ["POINTS", _])
                throw new InvalidDataException("PCD requires a POINTS declaration.");
            int count = ParsePointCount(points[1]);
            if (count != ParsePointCount(width[1]))
                throw new InvalidDataException("Unorganized PCD requires equal WIDTH and POINTS.");

            if (ReadHeaderFields(ref remaining, headerLimit, true) is not ["DATA", "ascii"])
                throw new InvalidDataException("Only PCD DATA ascii is supported.");

            var properties = new PointCloudProperty[fields.Length - 1];
            for (int column = 1; column < fields.Length; column++)
            {
                PointCloudScalar scalar = (types[column], sizes[column]) switch
                {
                    ("I", "1") => PointCloudScalar.Int8,
                    ("U", "1") => PointCloudScalar.UInt8,
                    ("I", "2") => PointCloudScalar.Int16,
                    ("U", "2") => PointCloudScalar.UInt16,
                    ("I", "4") => PointCloudScalar.Int32,
                    ("U", "4") => PointCloudScalar.UInt32,
                    ("F", "4") => PointCloudScalar.Float32,
                    ("F", "8") => PointCloudScalar.Float64,
                    _ => throw new InvalidDataException("Unknown PCD scalar type or size.")
                };
                properties[column - 1] = new PointCloudProperty(fields[column], scalar);
            }
            return (count, properties, pose);
        }

        private static string[] ReadHeaderFields(ref ReadOnlySpan<byte> remaining, int headerLimit, bool isPcd)
        {
            while (!remaining.IsEmpty && remaining.Length > headerLimit)
            {
                ReadOnlySpan<byte> line = TakeLine(ref remaining);
                if (remaining.Length < headerLimit)
                    break;
                string[] fields = Encoding.ASCII.GetString(line).Split(Separators, MaximumPropertyCount + 2,
                    StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 0 || (isPcd ? fields[0].StartsWith('#') : fields[0] == "comment"))
                    continue;
                return fields;
            }
            throw new InvalidDataException("Point cloud header is truncated or exceeds its size limit.");
        }

        private static ReadOnlySpan<byte> TakeLine(scoped ref ReadOnlySpan<byte> remaining)
        {
            int end = remaining.IndexOfAny((byte)'\r', (byte)'\n');
            if (end < 0)
                end = remaining.Length;

            ReadOnlySpan<byte> line = remaining[..end];
            int next = end;
            if (next < remaining.Length && remaining[next] == '\r')
                next++;
            if (next < remaining.Length && remaining[next] == '\n')
                next++;
            remaining = remaining[next..];
            return line;
        }

        private static ReadOnlySpan<byte> TakeToken(scoped ref ReadOnlySpan<byte> remaining)
        {
            int start = 0;
            while (start < remaining.Length && remaining[start] is 9 or 32)
                start++;
            remaining = remaining[start..];
            int end = remaining.IndexOfAny((byte)' ', (byte)'\t');
            if (end < 0)
                end = remaining.Length;
            ReadOnlySpan<byte> token = remaining[..end];
            remaining = remaining[end..];
            return token;
        }

        private static double ParseScalar(ReadOnlySpan<byte> token, PointCloudScalar scalar)
        {
            if (scalar == PointCloudScalar.Float32)
            {
                if (Utf8Parser.TryParse(token, out float value, out int length) && length == token.Length && float.IsFinite(value))
                    return value;
            }
            else if (scalar == PointCloudScalar.Float64)
            {
                if (Utf8Parser.TryParse(token, out double value, out int length) && length == token.Length && double.IsFinite(value))
                    return value;
            }
            else if (Utf8Parser.TryParse(token, out long value, out int length) && length == token.Length)
            {
                (long Minimum, long Maximum) range = scalar switch
                {
                    PointCloudScalar.Int8 => (sbyte.MinValue, sbyte.MaxValue),
                    PointCloudScalar.UInt8 => (byte.MinValue, byte.MaxValue),
                    PointCloudScalar.Int16 => (short.MinValue, short.MaxValue),
                    PointCloudScalar.UInt16 => (ushort.MinValue, ushort.MaxValue),
                    PointCloudScalar.Int32 => (int.MinValue, int.MaxValue),
                    PointCloudScalar.UInt32 => (uint.MinValue, uint.MaxValue),
                    _ => throw new InvalidDataException("Unknown point cloud scalar type.")
                };
                if (value >= range.Minimum && value <= range.Maximum)
                    return value;
            }
            throw new InvalidDataException("Point cloud scalar is missing, invalid, nonfinite or outside its declared range.");
        }

        private static int ParsePointCount(string token)
        {
            if (!int.TryParse(token, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int count)
                || count < 1 || count > MaximumPointCount)
                throw new InvalidDataException("Point count is outside the supported range.");
            return count;
        }

        private static void ValidateLength(long length)
        {
            if (length <= 0 || length > MaximumByteLength)
                throw new InvalidDataException("Point cloud byte length is outside the supported range.");
        }
    }
}
