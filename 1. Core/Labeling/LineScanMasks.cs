using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Text.Json;
using MvcVisionSystem.Yolo;

namespace MvcVisionSystem._1._Core
{
    /// <summary>Independent object masks stored as horizontal runs in source-image coordinates.</summary>
    public sealed class LineScanMasks
    {
        private const int SchemaVersion = 1;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private readonly LineScanImage image;
        private readonly string datasetVersionId;
        private readonly object sync = new object();
        private readonly SortedDictionary<string, ObjectMask> objects = new SortedDictionary<string, ObjectMask>(StringComparer.Ordinal);

        public LineScanMasks(LineScanImage image, string datasetVersionId)
        {
            ArgumentNullException.ThrowIfNull(image);
            ValidateId(datasetVersionId, nameof(datasetVersionId));
            this.image = image;
            this.datasetVersionId = datasetVersionId;
        }

        public int ObjectCount
        {
            get
            {
                lock (sync)
                    return objects.Count;
            }
        }

        public int GetClassIndex(string id)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            lock (sync)
                return objects[id].ClassIndex;
        }

        /// <summary>Replaces an object's pixels within a tile. Erasing its last pixel removes the object.</summary>
        public void ReplaceTile(string id, int classIndex, int column, int row, byte[] mask)
        {
            ValidateId(id, nameof(id));
            ArgumentOutOfRangeException.ThrowIfNegative(classIndex);
            ArgumentNullException.ThrowIfNull(mask);
            Rectangle bounds = image.GetBounds(column, row);
            if (mask.Length != checked(bounds.Width * bounds.Height)
                || mask.AsSpan().IndexOfAnyExcept((byte)0, (byte)255) >= 0)
            {
                throw new ArgumentException("The mask must contain one binary byte (0 or 255) per tile pixel.", nameof(mask));
            }

            lock (sync)
            {
                if (objects.TryGetValue(id, out ObjectMask existing) && existing.ClassIndex != classIndex)
                    throw new ArgumentException("The object already has a different class index.", nameof(classIndex));

                ObjectMask target = existing ?? new ObjectMask(classIndex);
                for (int localY = 0; localY < bounds.Height; localY++)
                {
                    int y = bounds.Top + localY;
                    target.Rows.TryGetValue(y, out List<Run> oldRuns);
                    ReadOnlySpan<byte> maskRow = mask.AsSpan(localY * bounds.Width, bounds.Width);
                    if (oldRuns == null && maskRow.IndexOf((byte)255) < 0)
                        continue;

                    List<Run> updated = ReplaceRow(oldRuns, bounds.Left, bounds.Right, maskRow);
                    if (updated.Count == 0)
                        target.Rows.Remove(y);
                    else
                        target.Rows[y] = updated;
                }

                if (target.Rows.Count == 0)
                    objects.Remove(id);
                else
                    objects[id] = target;
            }
        }

        /// <summary>Returns packed bytes for this tile. An unknown object has an empty mask.</summary>
        public byte[] ReadTile(string id, int column, int row)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            Rectangle bounds = image.GetBounds(column, row);
            byte[] mask = new byte[checked(bounds.Width * bounds.Height)];

            lock (sync)
            {
                if (!objects.TryGetValue(id, out ObjectMask source))
                    return mask;

                for (int y = bounds.Top; y < bounds.Bottom; y++)
                {
                    if (!source.Rows.TryGetValue(y, out List<Run> runs))
                        continue;

                    int offset = (y - bounds.Top) * bounds.Width;
                    foreach (Run run in runs)
                    {
                        if (run.Start >= bounds.Right)
                            break;

                        int start = Math.Max(run.Start, bounds.Left);
                        int end = Math.Min(run.End, bounds.Right);
                        if (start < end)
                            mask.AsSpan(offset + (start - bounds.Left), end - start).Fill(255);
                    }
                }
            }

            return mask;
        }

        public void Save(string path)
        {
            AnnotationFilePersistence.WriteAtomically(path, temporaryPath =>
            {
                using var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new Utf8JsonWriter(stream);
                lock (sync)
                    WriteDocument(writer);
            }, overwriteExisting: false);
        }

        public static LineScanMasks Load(string path, LineScanImage image, string datasetVersionId)
        {
            var masks = new LineScanMasks(image, datasetVersionId);
            using var stream = File.OpenRead(path);
            try
            {
                using JsonDocument document = JsonDocument.Parse(stream);
                masks.ReadDocument(document.RootElement);
            }
            catch (Exception exception) when (exception is JsonException
                or InvalidOperationException and not ObjectDisposedException)
            {
                throw new InvalidDataException("The line-scan mask document is not valid JSON.", exception);
            }

            return masks;
        }

        private static List<Run> ReplaceRow(List<Run> oldRuns, int left, int right, ReadOnlySpan<byte> maskRow)
        {
            var updated = new List<Run>();
            if (oldRuns != null)
            {
                foreach (Run run in oldRuns)
                {
                    if (run.Start >= left)
                        break;

                    updated.Add(new Run(run.Start, Math.Min(run.End, left)));
                }
            }

            int start = maskRow.IndexOf((byte)255);
            while (start >= 0)
            {
                int length = maskRow[start..].IndexOf((byte)0);
                if (length < 0)
                    length = maskRow.Length - start;

                int end = start + length;
                AppendRun(updated, left + start, left + end);
                int next = maskRow[end..].IndexOf((byte)255);
                start = next < 0 ? -1 : end + next;
            }

            if (oldRuns != null)
            {
                foreach (Run run in oldRuns)
                {
                    if (run.End > right)
                        AppendRun(updated, Math.Max(run.Start, right), run.End);
                }
            }

            return updated;
        }

        private static void AppendRun(List<Run> runs, int start, int end)
        {
            // Touching runs can come from either side of a tile boundary.
            if (runs.Count != 0 && runs[^1].End == start)
                runs[^1] = new Run(runs[^1].Start, end);
            else
                runs.Add(new Run(start, end));
        }

        private void WriteDocument(Utf8JsonWriter writer)
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", SchemaVersion);
            writer.WriteNumber("width", image.Width);
            writer.WriteNumber("height", image.Height);
            writer.WriteString("sourceSha256", image.SourceSha256);
            writer.WriteString("datasetVersionId", datasetVersionId);
            writer.WriteStartArray("objects");
            foreach ((string id, ObjectMask mask) in objects)
            {
                writer.WriteStartObject();
                writer.WriteString("id", id);
                writer.WriteNumber("classIndex", mask.ClassIndex);
                writer.WriteStartArray("runs");
                foreach ((int y, List<Run> runs) in mask.Rows)
                {
                    foreach (Run run in runs)
                    {
                        writer.WriteStartArray();
                        writer.WriteNumberValue(y);
                        writer.WriteNumberValue(run.Start);
                        writer.WriteNumberValue(run.End);
                        writer.WriteEndArray();
                        if (writer.BytesPending >= 64 * 1024)
                            writer.Flush();
                    }
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        private void ReadDocument(JsonElement document)
        {
            RequireProperties(document, "version", "width", "height", "sourceSha256", "datasetVersionId", "objects");
            if (ReadInt(document.GetProperty("version")) != SchemaVersion)
                throw new InvalidDataException("The line-scan mask schema version is unsupported.");

            if (ReadInt(document.GetProperty("width")) != image.Width || ReadInt(document.GetProperty("height")) != image.Height
                || ReadString(document.GetProperty("sourceSha256")) != image.SourceSha256
                || ReadString(document.GetProperty("datasetVersionId")) != datasetVersionId)
            {
                throw new InvalidDataException("The line-scan mask document belongs to a different source image or dataset version.");
            }

            JsonElement entries = document.GetProperty("objects");
            if (entries.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The line-scan mask object list must be an array.");

            string previousId = null;
            foreach (JsonElement entry in entries.EnumerateArray())
            {
                RequireProperties(entry, "id", "classIndex", "runs");
                string id = ReadString(entry.GetProperty("id"));
                int classIndex = ReadInt(entry.GetProperty("classIndex"));
                if (string.CompareOrdinal(id, previousId) <= 0 || classIndex < 0)
                    throw new InvalidDataException("Line-scan objects must have unique, sorted IDs and nonnegative class indices.");

                var mask = new ObjectMask(classIndex);
                ReadRuns(entry.GetProperty("runs"), mask);
                objects.Add(id, mask);
                previousId = id;
            }
        }

        private void ReadRuns(JsonElement entries, ObjectMask mask)
        {
            if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() == 0)
                throw new InvalidDataException("Each line-scan mask object must contain at least one run.");

            int previousY = -1;
            int previousEnd = -1;
            List<Run> row = null;
            foreach (JsonElement entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() != 3)
                    throw new InvalidDataException("Each line-scan mask run must contain a row, start, and exclusive end.");

                int y = ReadInt(entry[0]);
                int start = ReadInt(entry[1]);
                int end = ReadInt(entry[2]);
                if (y < 0 || y >= image.Height || start < 0 || end > image.Width || start >= end
                    || y < previousY || (y == previousY && start <= previousEnd))
                {
                    throw new InvalidDataException("Line-scan mask runs must be in bounds, sorted, disjoint, and merged when adjacent.");
                }

                if (y != previousY)
                {
                    row = new List<Run>();
                    mask.Rows.Add(y, row);
                }

                row.Add(new Run(start, end));
                previousY = y;
                previousEnd = end;
            }
        }

        private static void RequireProperties(JsonElement value, params string[] names)
        {
            if (value.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("A line-scan mask record must be a JSON object.");

            var missing = new HashSet<string>(names, StringComparer.Ordinal);
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!missing.Remove(property.Name))
                    throw new InvalidDataException("A line-scan mask record contains an unexpected or duplicate property.");
            }

            if (missing.Count != 0)
                throw new InvalidDataException("A line-scan mask record is missing a required property.");
        }

        private static int ReadInt(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number))
                throw new InvalidDataException("A line-scan mask integer value is invalid.");

            return number;
        }

        private static string ReadString(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("A line-scan mask identifier must be a string.");

            string id = value.GetString();
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidDataException("A line-scan mask identifier is empty.");

            return id;
        }

        private static void ValidateId(string id, string parameterName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id, parameterName);
            StrictUtf8.GetByteCount(id);
        }

        private sealed class ObjectMask
        {
            public ObjectMask(int classIndex) => ClassIndex = classIndex;

            public int ClassIndex { get; }
            public SortedDictionary<int, List<Run>> Rows { get; } = new SortedDictionary<int, List<Run>>();
        }

        private readonly record struct Run(int Start, int End);
    }
}
