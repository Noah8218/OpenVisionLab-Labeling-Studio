using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace MvcVisionSystem
{
    internal readonly record struct PointCloudDisplayPoint(int OriginalRow, int X, int Y, double Depth, bool Selected, bool Labeled);

    /// <summary>Row order for a single source and immutable label snapshot, independent of camera pose.</summary>
    internal sealed class PointCloudLabelRows
    {
        private const int PageSize = 1024;
        private readonly BitArray labeled;
        private readonly string[][] names;
        private readonly int[] representatives;
        private readonly int[] spatialKeys;
        // Each entry is sorted by voxel and then stable ID. Unchanged classes share both
        // arrays across edits; only the first ID in a voxel is a motion candidate.
        private sealed record ClassRows(ulong[] Entries, int[] Winners);
        private readonly Dictionary<string, ClassRows> groups;

        private sealed class ClassBuffer
        {
            internal int Count;
            internal ulong[] Entries;
        }

        internal PointCloudLabelRows(PointCloudInput source, IReadOnlyDictionary<uint, string> labels,
            int[] representatives, CancellationToken token, int[] spatialKeys = null)
        {
            token.ThrowIfCancellationRequested();
            Source = source;
            Labels = labels;
            this.representatives = representatives;
            this.spatialKeys = spatialKeys;
            if (spatialKeys != null && labels.Count >= PointCloudSelection.MotionThreshold)
                names = new string[(source.PointCount + PageSize - 1) / PageSize][];
            else
                labeled = new BitArray(source.PointCount);

            OrderedRows = new int[labels.Count];
            var buckets = names == null ? null : new Dictionary<string, ClassBuffer>(StringComparer.Ordinal);
            int index = 0;
            foreach (var pair in labels)
            {
                token.ThrowIfCancellationRequested();
                int row = source.GetRowById(pair.Key);
                if (names != null)
                {
                    var page = names[row / PageSize] ??= new string[PageSize];
                    page[row % PageSize] = pair.Value;
                    if (!buckets.TryGetValue(pair.Value, out var bucket))
                        buckets.Add(pair.Value, bucket = new ClassBuffer());
                    bucket.Count++;
                }
                else labeled[row] = true;
                OrderedRows[index++] = row;
            }
            Array.Sort(OrderedRows);
            if (buckets != null)
            {
                // Counted above while filling the pages. Reuse the sorted rows instead of
                // enumerating the label tree again or growing a list per class.
                foreach (var bucket in buckets.Values)
                {
                    token.ThrowIfCancellationRequested();
                    bucket.Entries = new ulong[bucket.Count];
                    bucket.Count = 0;
                }
                var singleClass = buckets.Count == 1 ? buckets.Values.First() : null;
                foreach (int row in OrderedRows)
                {
                    token.ThrowIfCancellationRequested();
                    var bucket = singleClass ?? buckets[LabelAt(row)];
                    bucket.Entries[bucket.Count++] = SpatialEntry(row, source.GetPointId(row).Value);
                }
                groups = new Dictionary<string, ClassRows>(buckets.Count, StringComparer.Ordinal);
                foreach (var (name, bucket) in buckets)
                {
                    token.ThrowIfCancellationRequested();
                    Array.Sort(bucket.Entries);
                    groups.Add(name, IndexClass(bucket.Entries, token));
                }
            }
            MotionRows = BuildMotionRows(token);
        }

        // The previous snapshot can still be read by a cancelled frame. Share only immutable pages.
        private PointCloudLabelRows(PointCloudLabelRows previous, IReadOnlyDictionary<uint, string> labels,
            uint[] changedIds, CancellationToken token)
        {
            Source = previous.Source;
            Labels = labels;
            representatives = previous.representatives;
            spatialKeys = previous.spatialKeys;
            names = (string[][])previous.names.Clone();
            var membership = new List<int>();
            var edits = new Dictionary<string, (List<ulong> Entries, int Delta)>(StringComparer.Ordinal);
            void Record(string name, ulong entry, int delta)
            {
                if (name == null) return;
                if (!edits.TryGetValue(name, out var edit)) edit = (new List<ulong>(), 0);
                edit.Entries.Add(entry);
                edits[name] = (edit.Entries, edit.Delta + delta);
            }
            foreach (uint id in changedIds)
            {
                token.ThrowIfCancellationRequested();
                int row = Source.GetRowById(id);
                int block = row / PageSize;
                var page = names[block];
                if (ReferenceEquals(page, previous.names[block]))
                    page = names[block] = page == null ? new string[PageSize] : (string[])page.Clone();
                labels.TryGetValue(id, out string name);
                string old = page[row % PageSize];
                if (old == name) continue;
                if ((old == null) != (name == null)) membership.Add(row);
                ulong entry = SpatialEntry(row, id);
                Record(old, entry, -1);
                Record(name, entry, 1);
                page[row % PageSize] = name;
            }

            OrderedRows = membership.Count == 0 ? previous.OrderedRows :
                MergeRows(previous.OrderedRows, membership, labels.Count, token);
            groups = new Dictionary<string, ClassRows>(previous.groups, StringComparer.Ordinal);
            foreach (var (name, edit) in edits)
            {
                var oldRows = groups.GetValueOrDefault(name)?.Entries ?? Array.Empty<ulong>();
                int count = oldRows.Length + edit.Delta;
                if (count == 0) groups.Remove(name);
                else groups[name] = IndexClass(MergeRows(oldRows, edit.Entries, count, token), token);
            }
            MotionRows = BuildMotionRows(token);
        }

        internal PointCloudLabelRows WithChanges(IReadOnlyDictionary<uint, string> labels, uint[] ids, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (names == null || labels.Count < PointCloudSelection.MotionThreshold || ids == null)
                return new PointCloudLabelRows(Source, labels, representatives, token, spatialKeys);
            return new PointCloudLabelRows(this, labels, ids, token);
        }

        // Every item toggles membership exactly once. Copy the unchanged sorted runs in bulk.
        private static T[] MergeRows<T>(T[] original, List<T> membership, int count, CancellationToken token) where T : IComparable<T>
        {
            membership.Sort();
            var merged = new T[count];
            int start = 0, target = 0;
            foreach (T row in membership)
            {
                token.ThrowIfCancellationRequested();
                int hit = Array.BinarySearch(original, start, original.Length - start, row);
                int boundary = hit < 0 ? ~hit : hit;
                int length = boundary - start;
                Array.Copy(original, start, merged, target, length);
                target += length;
                start = boundary;
                if (hit < 0) merged[target++] = row;
                else start++;
            }
            Array.Copy(original, start, merged, target, original.Length - start);
            return merged;
        }

        private ulong SpatialEntry(int row, uint id) => ((ulong)spatialKeys[row] << 32) | id;

        private ClassRows IndexClass(ulong[] entries, CancellationToken token)
        {
            var winners = new List<int>();
            ulong previous = ulong.MaxValue;
            foreach (ulong entry in entries)
            {
                token.ThrowIfCancellationRequested();
                ulong voxel = entry >> 32;
                if (voxel == previous) continue;
                winners.Add(Source.GetRowById(unchecked((uint)entry)));
                previous = voxel;
            }
            return new ClassRows(entries, winners.ToArray());
        }

        private int[] BuildMotionRows(CancellationToken token)
        {
            ICollection<int> preview = OrderedRows;
            if (names != null)
            {
                int budget = PointCloudSelection.MaximumMotionRepresentatives;
                int remaining = groups.Count;
                var sample = new List<int>(budget);
                // Allocate rare classes first. A large flat region must not crowd them out.
                foreach (var group in groups.OrderBy(p => p.Value.Entries.Length).ThenBy(p => p.Key, StringComparer.Ordinal))
                {
                    int limit = budget / remaining--;
                    token.ThrowIfCancellationRequested();
                    if (group.Value.Entries.Length <= limit)
                    {
                        foreach (ulong entry in group.Value.Entries)
                            sample.Add(Source.GetRowById(unchecked((uint)entry)));
                    }
                    else PointCloudSelection.AppendWinners(group.Value.Winners, limit, sample, token);
                    budget = PointCloudSelection.MaximumMotionRepresentatives - sample.Count;
                }
                preview = sample;
            }
            var union = new int[representatives.Length + preview.Count];
            representatives.CopyTo(union, 0);
            preview.CopyTo(union, representatives.Length);
            Array.Sort(union);
            int count = 0;
            foreach (int row in union)
            {
                token.ThrowIfCancellationRequested();
                if (count == 0 || union[count - 1] != row)
                    union[count++] = row;
            }
            if (count != union.Length) Array.Resize(ref union, count);
            return union;
        }

        internal PointCloudInput Source { get; }
        internal IReadOnlyDictionary<uint, string> Labels { get; }
        internal int[] OrderedRows { get; }
        internal int[] MotionRows { get; }
        internal bool Contains(int row) => names != null ? LabelAt(row) != null : labeled[row];
        internal string LabelAt(int row) => names != null ? names[row / PageSize]?[row % PageSize]
            : Labels.TryGetValue(Source.GetPointId(row).Value, out string name) ? name : null;
    }


    /// <summary>Single-owner selection session over the immutable original row order.</summary>
    internal sealed class PointCloudSelection
    {
        private const int MotionCellsPerAxis = 128;
        internal const int MotionThreshold = 200_000;
        internal const int MaximumMotionRepresentatives = 65_536;

        private readonly PointCloudInput original;
        private BitArray selectedRows;
        private int[] smallPick = Array.Empty<int>();
        private int[] representativeRows;
        private (int[] Representatives, int[] SpatialKeys, int[] Rows, int[] Selected)? motionRows;
        private (int Row, bool WasSelected)? lastEdit;
        private bool evaluatingArea;
        private PointCloudViewFrame currentFrame;

        internal PointCloudSelection(PointCloudInput original)
        {
            ArgumentNullException.ThrowIfNull(original);
            this.original = original;
            selectedRows = new BitArray(original.PointCount);
        }

        internal int DisplayPointCount => representativeRows?.Length ?? original.PointCount;
        internal long Revision { get; private set; }

        internal bool TrySetFrame(PointCloudViewFrame frame)
        {
            if (evaluatingArea || frame == null || !ReferenceEquals(frame.Source, original))
                return false;
            if (!ReferenceEquals(currentFrame, frame))
            {
                currentFrame = frame;
                Revision++;
            }
            return true;
        }

        // Capture Revision before starting a pick. A delayed preview must not undo an intervening edit.
        internal bool TryApply(PointCloudPick preview, long expectedRevision, Func<int, bool> include = null)
        {
            if (evaluatingArea || !original.HasStablePointIds || preview == null || expectedRevision != Revision
                || !ReferenceEquals(preview.Frame, currentFrame))
                return false;
            var next = new BitArray(original.PointCount);
            var picked = preview.Rows.Count <= 8192 ? new List<int>(preview.Rows.Count) : null;
            evaluatingArea = true;
            try
            {
                foreach (int row in preview.Rows)
                {
                    next[row] = include == null || include(row);
                    if (next[row]) picked?.Add(row);
                }
            }
            finally { evaluatingArea = false; }
            selectedRows = next;
            lastEdit = null;
            RecordSelectionChange();
            smallPick = picked?.ToArray();
            return true;
        }

        internal int GetOriginalRow(int displayRow)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(displayRow);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(displayRow, DisplayPointCount);
            return representativeRows is null ? displayRow : representativeRows[displayRow];
        }

        internal IEnumerable<PointCloudDisplayPoint> GetDisplayPoints(CancellationToken cancellationToken = default,
            IReadOnlyDictionary<uint, string> labels = null, PointCloudLabelRows labelRows = null,
            (int Left, int Top, int Right, int Bottom)? bounds = null)
        {
            if (labelRows != null && (!ReferenceEquals(original, labelRows.Source) || !ReferenceEquals(labels, labelRows.Labels)))
                throw new ArgumentException("Display rows must match the source and label snapshot.", nameof(labelRows));
            var frame = currentFrame ?? throw new InvalidOperationException("A point cloud frame is required.");
            var representatives = representativeRows;
            long revision = Revision;
            cancellationToken.ThrowIfCancellationRequested();

            // Draw selected originals last, even when a voxel representative or a nearer point hides them.
            for (int layer = 0; layer < 3; layer++)
            {
                bool labeled = layer == 1;
                if (labeled && labels is not { Count: > 0 }) continue;
                bool highlight = layer == 2;
                if (highlight && motionRows == null && !selectedRows.HasAnySet()) continue;
                var rows = layer == 0 ? representatives : labeled ? labelRows?.OrderedRows : smallPick ?? motionRows?.Selected;
                int count = rows?.Length ?? original.PointCount;
                for (int index = 0; index < count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Revision != revision || representatives != representativeRows)
                        throw new InvalidOperationException("The point cloud display changed during enumeration.");
                    int row = rows == null ? index : rows[index];
                    if (selectedRows[row] != highlight || (layer == 0 && !frame.IsFront(row)))
                        continue;
                    if (bounds is { } area && !frame.MayIntersect(row, area.Left, area.Top, area.Right, area.Bottom))
                        continue;
                    if (!highlight && labels is { Count: > 0 }
                        && (labelRows?.Contains(row) ?? (original.GetPointId(row) is uint id && labels.ContainsKey(id))) != labeled)
                        continue;
                    if (frame.TryGetDisplayPixel(row, out int x, out int y, out double depth))
                        yield return new PointCloudDisplayPoint(row, x, y, depth, highlight, labeled);
                }
            }
        }

        internal bool TrySetRepresentativeDisplay(PointCloudInput source, ReadOnlySpan<int> rows)
        {
            if (!ReferenceEquals(source, original) || rows.Length > original.PointCount)
                return false;

            int[] candidate = rows.ToArray();
            var seen = new BitArray(original.PointCount);
            foreach (int row in candidate)
            {
                if (row < 0 || row >= original.PointCount || seen[row])
                    return false;
                seen[row] = true;
            }

            representativeRows = candidate;
            return true;
        }

        internal void SetFullDisplay() => representativeRows = null;

        // Origin-anchored voxels. Use the lowest point ID, independent of file order.
        internal void SetVoxelDisplay(double size, CancellationToken cancellationToken = default)
        {
            if (!double.IsFinite(size) || size <= 0)
                throw new ArgumentOutOfRangeException(nameof(size));

            var representatives = new Dictionary<(long, long, long), (uint Id, int Row)>();
            long Cell(double coordinate) => checked((long)Math.Floor(coordinate / size));
            for (int row = 0; row < original.PointCount; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (x, y, z) = original.GetPosition(row);
                var key = (Cell(x), Cell(y), Cell(z));
                uint id = original.GetPointId(row) ?? (uint)row;
                if (!representatives.TryGetValue(key, out var existing) || id < existing.Id)
                    representatives[key] = (id, row);
            }

            var rows = new int[representatives.Count];
            var ids = new uint[rows.Length];
            int index = 0;
            foreach (var item in representatives.Values)
            {
                rows[index] = item.Row;
                ids[index++] = item.Id;
            }
            Array.Sort(ids, rows);
            cancellationToken.ThrowIfCancellationRequested();
            representativeRows = rows;
        }

        internal static int[] BuildMotionRows(PointCloudInput source, CloudVector minimum, CloudVector span,
            CancellationToken token, int[] spatialKeys = null)
        {
            token.ThrowIfCancellationRequested();
            // Interleave the axis bits so a contiguous range of keys covers a spatial neighborhood.
            Span<int> axisKeys = stackalloc int[MotionCellsPerAxis];
            for (int cell = 0; cell < MotionCellsPerAxis; cell++)
            {
                int key = 0;
                for (int bit = 0; (1 << bit) < MotionCellsPerAxis; bit++)
                    key |= ((cell >> bit) & 1) << (3 * bit);
                axisKeys[cell] = key;
            }

            var cells = new int[MotionCellsPerAxis * MotionCellsPerAxis * MotionCellsPerAxis];
            int occupied = 0;
            double longestSpan = Math.Max(span.X, Math.Max(span.Y, span.Z));
            // Labels and selected areas use three subdivisions per geometry cell to keep
            // broad surfaces legible. Only the key is stored, not a second dense voxel grid.
            const int subdivisions = 3;
            int FineCell(double coordinate, double min, double length)
            {
                if (length == 0) return 0;
                // Separate the two faces of a sheet thinner than one geometry cell.
                if (length < longestSpan / MotionCellsPerAxis)
                    return (coordinate - min) / length < 0.5 ? 0 : subdivisions;
                return (int)Math.Clamp((coordinate - min) / longestSpan * MotionCellsPerAxis * subdivisions,
                    0, MotionCellsPerAxis * subdivisions - 1);
            }
            for (int row = 0; row < source.PointCount; row++)
            {
                token.ThrowIfCancellationRequested();
                var (x, y, z) = source.GetPosition(row);
                int cx = FineCell(x, minimum.X, span.X), cy = FineCell(y, minimum.Y, span.Y), cz = FineCell(z, minimum.Z, span.Z);
                int key = axisKeys[cx / subdivisions] | (axisKeys[cy / subdivisions] << 1) | (axisKeys[cz / subdivisions] << 2);
                if (spatialKeys != null)
                    spatialKeys[row] = ((key * subdivisions + cz % subdivisions) * subdivisions + cy % subdivisions)
                        * subdivisions + cx % subdivisions;
                int storedRow = cells[key];
                if (storedRow == 0)
                {
                    cells[key] = row + 1;
                    occupied++;
                }
                else if (source.GetPointId(row) is uint id && id < source.GetPointId(storedRow - 1).Value)
                {
                    cells[key] = row + 1;
                }
            }

            var rows = new int[Math.Min(occupied, MaximumMotionRepresentatives)];
            int rank = 0, index = 0;
            for (int key = 0; index < rows.Length && key < cells.Length; key++)
            {
                token.ThrowIfCancellationRequested();
                if (cells[key] == 0) continue;
                // Draw one representative from the middle of each equal interval of occupied cells.
                long targetRank = (2L * index + 1) * occupied / (2 * rows.Length);
                if (rank++ == targetRank)
                    rows[index++] = cells[key] - 1;
            }
            token.ThrowIfCancellationRequested();
            return rows;
        }

        // Each subset uses its own voxel winners, so a different label in the same voxel
        // cannot displace this class. Stable IDs break ties independently of file order.
        internal static void AppendSpatialRows(PointCloudInput source, List<int> rows, int[] keys,
            int limit, List<int> result, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (limit <= 0) return;
            if (rows.Count <= limit)
            {
                result.AddRange(rows);
                return;
            }
            var winners = new Dictionary<int, int>();
            foreach (int row in rows)
            {
                token.ThrowIfCancellationRequested();
                int key = keys[row];
                if (!winners.TryGetValue(key, out int previous) || source.GetPointId(row).Value < source.GetPointId(previous).Value)
                    winners[key] = row;
            }
            int[] cells = winners.Keys.ToArray();
            Array.Sort(cells);
            for (int i = 0; i < cells.Length; i++) cells[i] = winners[cells[i]];
            AppendWinners(cells, limit, result, token);
        }

        internal static void AppendWinners(int[] rows, int limit, List<int> result, CancellationToken token)
        {
            int count = Math.Min(rows.Length, limit);
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                int rank = (int)((2L * i + 1) * rows.Length / (2 * count));
                result.Add(rows[rank]);
            }
        }

        internal int[] IncludeSelectedRows(int[] representatives, CancellationToken token, int[] spatialKeys = null)
        {
            token.ThrowIfCancellationRequested();
            if (motionRows is { } cached && ReferenceEquals(cached.Representatives, representatives)
                && ReferenceEquals(cached.SpatialKeys, spatialKeys))
                return cached.Rows;

            var seen = new BitArray(original.PointCount);
            var rows = new List<int>(representatives.Length);
            foreach (int row in representatives)
            {
                token.ThrowIfCancellationRequested();
                if (seen[row]) continue;
                seen[row] = true;
                rows.Add(row);
            }
            var selected = new List<int>();
            if (selectedRows.HasAnySet())
            {
                for (int row = 0; row < original.PointCount; row++)
                {
                    token.ThrowIfCancellationRequested();
                    if (!selectedRows[row]) continue;
                    selected.Add(row);
                }
            }
            var preview = selected;
            if (spatialKeys != null && selected.Count >= MotionThreshold)
            {
                preview = new List<int>(MaximumMotionRepresentatives);
                AppendSpatialRows(original, selected, spatialKeys, MaximumMotionRepresentatives, preview, token);
            }
            foreach (int row in preview)
                if (!seen[row]) rows.Add(row);
            token.ThrowIfCancellationRequested();
            int[] merged = rows.ToArray();
            // Reuse the original row order for the precise highlight pass after motion.
            motionRows = (representatives, spatialKeys, merged, selected.ToArray());
            return merged;
        }

        internal bool TryCopySelection(PointCloudSelection previous)
        {
            if (evaluatingArea || previous == null || !ReferenceEquals(previous.original, original))
                return false;

            selectedRows = new BitArray(previous.selectedRows);
            lastEdit = null;
            // The merged row array represents identical selection bits and is reused until an edit.
            motionRows = previous.motionRows;
            smallPick = previous.smallPick;
            Revision++;
            return true;
        }

        internal bool IsSelected(int originalRow) => selectedRows[originalRow];

        internal IEnumerable<int> SelectedRows(CancellationToken token = default)
        {
            var known = smallPick ?? motionRows?.Selected;
            if (known != null) return known;
            return Scan();

            IEnumerable<int> Scan()
            {
                for (int row = 0; row < original.PointCount; row++)
                {
                    token.ThrowIfCancellationRequested();
                    if (selectedRows[row]) yield return row;
                }
            }
        }

        internal bool TrySelectArea(Func<int, bool> containsOriginalRow)
        {
            if (!original.HasStablePointIds || evaluatingArea || containsOriginalRow is null)
                return false;

            var candidate = new BitArray(original.PointCount);
            evaluatingArea = true;
            try
            {
                for (int row = 0; row < original.PointCount; row++)
                    candidate[row] = containsOriginalRow(row);
            }
            finally
            {
                evaluatingArea = false;
            }

            selectedRows = candidate;
            lastEdit = null;
            RecordSelectionChange();
            return true;
        }

        internal bool TryEditPoint(int originalRow, uint pointId, bool selected)
        {
            if (!original.HasStablePointIds || evaluatingArea || originalRow < 0 || originalRow >= original.PointCount
                || original.GetPointId(originalRow) != pointId || selectedRows[originalRow] == selected)
                return false;

            lastEdit = (originalRow, selectedRows[originalRow]);
            selectedRows[originalRow] = selected;
            RecordSelectionChange();
            return true;
        }

        internal bool TryUndoPointEdit()
        {
            if (evaluatingArea || lastEdit is not { } edit)
                return false;

            selectedRows[edit.Row] = edit.WasSelected;
            lastEdit = null;
            RecordSelectionChange();
            return true;
        }

        private void RecordSelectionChange()
        {
            smallPick = null;
            motionRows = null;
            Revision++;
        }
    }
}
