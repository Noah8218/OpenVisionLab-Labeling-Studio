using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed record C3DMaskEditPreview(C3DMaskLayers Before, C3DMaskLayers After,
        string RemovedFromId, IReadOnlyList<int> Removed, string AddedToId, IReadOnlyList<int> Added);

    /// <summary>Edits one saved layer set in memory. Only an explicit Current.Save writes a new D01 version.</summary>
    public sealed class C3DMaskEditSession
    {
        private const int UndoLimit = 16;
        private readonly C3DHeightGridInput grid;
        private readonly List<C3DMaskLayers> history = new();
        private int position;
        private C3DMaskEditPreview pending;

        public C3DMaskEditSession(LabelingIntegrationReviewInbox inbox, Guid transactionId, string layerSha256)
        {
            var layers = C3DMaskLayers.Load(inbox, transactionId, layerSha256);
            var candidate = inbox.ReadC3D(transactionId);
            if (C3DReviewSourceIdentity.From(candidate, layers.Source.Recipe) != layers.Source)
                throw new InvalidDataException("The C3D grid differs from the saved mask source.");
            grid = candidate.Source;
            history.Add(layers);
        }

        public C3DMaskLayers Current => history[position];

        public C3DMaskEditPreview PreviewSplit(string id, string newId, IReadOnlyList<int> cells)
        {
            var selected = Select(cells);
            if (string.IsNullOrWhiteSpace(newId) || newId != newId.Trim()
                || Current.Parts.Any(p => p.Id == newId) || Current.Defects.Any(d => d.Id == newId))
                throw new InvalidDataException("Splitting requires a new unique mask ID.");

            var original = Find(id);
            if (selected.Count >= original.Cells.Count || !selected.IsSubsetOf(original.Cells))
                throw new InvalidDataException("Select a nonempty proper subset of the source mask.");
            if (original.Parents == null && Current.Defects.Any(d => d.ParentIds.Contains(id) && selected.Overlaps(d.Cells)))
                throw new InvalidDataException("Reselect the affected defect parents before splitting this part.");

            var moved = Array.AsReadOnly(selected.Order().ToArray());
            var remaining = Array.AsReadOnly(original.Cells.Where(cell => !selected.Contains(cell)).ToArray());
            var after = Replace(id, remaining, splitId: newId, splitCells: moved);
            if (original.Parents != null)
            {
                foreach (string target in new[] { id, newId })
                {
                    var choices = after.GetParentChoices(target).Select(choice => choice.PartId);
                    if (original.Parents.Except(choices).Any())
                        throw new InvalidDataException("Reselect parents that overlap both resulting defect masks.");
                }
            }
            return pending = new C3DMaskEditPreview(Current, after, id, moved, newId, moved);
        }

        public C3DMaskEditPreview PreviewMerge(string keepId, string absorbId, IReadOnlyList<int> cells)
        {
            var selected = Select(cells);
            var keep = Find(keepId);
            var absorb = Find(absorbId);
            if (keepId == absorbId || !selected.SetEquals(absorb.Cells))
                throw new InvalidDataException("Select the entire second mask and a distinct surviving ID.");
            if (keep.ClassCode != absorb.ClassCode || (keep.Parents == null) != (absorb.Parents == null)
                || (keep.Parents != null && !keep.Parents.SequenceEqual(absorb.Parents)))
                throw new InvalidDataException("Select masks in the same layer with matching classes and parents.");
            if (absorb.Parents == null && Current.Defects.Any(d => d.ParentIds.Contains(absorbId)))
                throw new InvalidDataException("Reselect defect parents before removing the referenced part.");

            selected.ExceptWith(keep.Cells);
            var added = Array.AsReadOnly(selected.Order().ToArray());
            var merged = Array.AsReadOnly(keep.Cells.Concat(added).Order().ToArray());
            return pending = new C3DMaskEditPreview(Current, Replace(keepId, merged, absorbId), absorbId, absorb.Cells, keepId, added);
        }

        public C3DMaskEditPreview PreviewRepair(string id, IReadOnlyList<int> cells, int maximumCells)
        {
            var selected = Select(cells);
            var mask = Find(id);
            if (selected.Count > maximumCells)
                throw new InvalidDataException("The selected hole exceeds the requested cell limit.");
            bool occupied = mask.Parents == null
                ? Current.Parts.Any(p => selected.Overlaps(p.Cells))
                : Current.Defects.Any(d => selected.Overlaps(d.Cells));
            if (occupied)
                throw new InvalidDataException("A repair must not include occupied cells in this layer.");

            CheckHoleBoundary(grid.Width, grid.Height, selected, mask.Cells);
            var added = Array.AsReadOnly(selected.Order().ToArray());
            var repaired = Array.AsReadOnly(mask.Cells.Concat(added).Order().ToArray());
            return pending = new C3DMaskEditPreview(Current, Replace(id, repaired), null, Array.Empty<int>(), id, added);
        }

        public void Confirm(C3DMaskEditPreview preview)
        {
            if (pending == null || !ReferenceEquals(pending, preview))
                throw new InvalidOperationException("Confirm the current preview of this mask session.");
            history.RemoveRange(position + 1, history.Count - position - 1);
            history.Add(preview.After);
            if (history.Count > UndoLimit + 1)
                history.RemoveAt(0);
            position = history.Count - 1;
            pending = null;
        }

        public bool Undo() => Replay(position - 1);
        public bool Redo() => Replay(position + 1);

        private bool Replay(int target)
        {
            pending = null;
            if ((uint)target >= history.Count)
                return false;
            position = target;
            return true;
        }

        private HashSet<int> Select(IReadOnlyList<int> cells)
        {
            pending = null;
            if (cells == null || cells.Count == 0 || cells.Count > grid.SampleCount)
                throw new InvalidDataException("Select cells from this C3D grid.");
            var selected = new HashSet<int>();
            foreach (int cell in cells)
            {
                if ((uint)cell >= grid.SampleCount || !grid.IsValidAtIndex(cell) || !selected.Add(cell))
                    throw new InvalidDataException("The selection contains an invalid or duplicate cell.");
            }
            return selected;
        }

        private (string ClassCode, IReadOnlyList<int> Cells, IReadOnlyList<string> Parents) Find(string id)
        {
            var part = Current.Parts.FirstOrDefault(p => p.Id == id);
            if (part != null)
                return (part.ClassCode, part.Cells, null);
            var defect = Current.Defects.FirstOrDefault(d => d.Id == id)
                ?? throw new InvalidDataException("Select an existing mask ID.");
            return (defect.ClassCode, defect.Cells, defect.ParentIds);
        }

        private C3DMaskLayers Replace(string id, IReadOnlyList<int> cells, string absorbId = null,
            string splitId = null, IReadOnlyList<int> splitCells = null)
        {
            var part = Current.Parts.FirstOrDefault(p => p.Id == id);
            if (part != null)
            {
                var parts = Current.Parts.Where(p => p.Id != id && p.Id != absorbId).ToList();
                parts.Add(part with { Cells = cells });
                if (splitId != null)
                    parts.Add(part with { Id = splitId, Cells = splitCells });
                return Current with { Parts = Array.AsReadOnly(parts.OrderBy(p => p.Id, StringComparer.Ordinal).ToArray()) };
            }

            var defect = Current.Defects.Single(d => d.Id == id);
            var defects = Current.Defects.Where(d => d.Id != id && d.Id != absorbId).ToList();
            defects.Add(defect with { Cells = cells });
            if (splitId != null)
                defects.Add(defect with { Id = splitId, Cells = splitCells });
            return Current with { Defects = Array.AsReadOnly(defects.OrderBy(d => d.Id, StringComparer.Ordinal).ToArray()) };
        }

        internal static void CheckHoleBoundary(int width, int height, IReadOnlySet<int> selected, IReadOnlyList<int> mask)
        {
            if (width < 3 || height < 3 || selected.Count == 0)
                throw new InvalidDataException("Select a nonempty hole inside the grid.");

            // Inspect only the supplied cells and their rim. Never grow a selection or bridge a diagonal opening.
            var occupied = mask.ToHashSet();
            var rim = new HashSet<int>();
            foreach (int cell in selected)
            {
                int column = cell % width;
                if (cell < width || cell >= (height - 1) * width || column == 0 || column == width - 1)
                    throw new InvalidDataException("The selected hole touches the grid edge.");
                for (int row = cell - width; row <= cell + width; row += width)
                {
                    for (int neighbor = row - 1; neighbor <= row + 1; neighbor++)
                    {
                        if (selected.Contains(neighbor))
                            continue;
                        if (!occupied.Contains(neighbor))
                            throw new InvalidDataException("Select one complete hole enclosed by this mask.");
                        rim.Add(neighbor);
                    }
                }
            }

            // A separate inner rim would join an island to the surrounding mask.
            if (!IsSinglePiece(new HashSet<int>(selected)) || !IsSinglePiece(rim))
                throw new InvalidDataException("A repair requires one hole without an interior island.");

            bool IsSinglePiece(HashSet<int> remaining)
            {
                var queue = new Queue<int>();
                queue.Enqueue(remaining.First());
                remaining.Remove(queue.Peek());
                while (queue.TryDequeue(out int cell))
                {
                    Visit(cell - width);
                    Visit(cell + width);
                    if (cell % width > 0)
                        Visit(cell - 1);
                    if (cell % width < width - 1)
                        Visit(cell + 1);
                }
                return remaining.Count == 0;

                void Visit(int cell)
                {
                    if (remaining.Remove(cell))
                        queue.Enqueue(cell);
                }
            }
        }
    }
}
