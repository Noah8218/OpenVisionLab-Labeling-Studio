using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;

namespace MvcVisionSystem
{
    internal enum PointCloudLabelChange { Added, Removed, Reclassified }

    internal readonly record struct PointCloudAddImpact(int AddedCount, int UnchangedCount, int ReclassifiedCount);

    internal sealed class PointCloudLabelDiff
    {
        private readonly Lazy<IReadOnlyDictionary<uint, PointCloudLabelChange>> changes;

        internal PointCloudLabelDiff(IReadOnlyDictionary<uint, string> baseline, IReadOnlyDictionary<uint, string> labels)
            : this(baseline.ToImmutableDictionary(), labels.ToImmutableDictionary(), null)
        {
        }

        internal PointCloudLabelDiff(IReadOnlyDictionary<uint, string> baseline, IReadOnlyDictionary<uint, string> labels,
            (int Added, int Removed, int Reclassified)? counts, CancellationToken token = default)
        {
            var totals = counts.GetValueOrDefault();
            if (!counts.HasValue && (baseline.Count == 0 || labels.Count == 0))
                totals = (labels.Count, baseline.Count, 0);
            else if (!counts.HasValue)
            {
                foreach (var change in EnumerateChanges(baseline, labels, token))
                    AdjustCounts(ref totals, change.Value, 1);
            }

            (AddedCount, RemovedCount, ReclassifiedCount) = totals;
            changes = new Lazy<IReadOnlyDictionary<uint, PointCloudLabelChange>>(() =>
            {
                var result = new Dictionary<uint, PointCloudLabelChange>(AddedCount + RemovedCount + ReclassifiedCount);
                foreach (var (id, change) in EnumerateChanges(baseline, labels))
                    result.Add(id, change);
                return new ReadOnlyDictionary<uint, PointCloudLabelChange>(result);
            });
        }

        private static IEnumerable<KeyValuePair<uint, PointCloudLabelChange>> EnumerateChanges(
            IReadOnlyDictionary<uint, string> baseline, IReadOnlyDictionary<uint, string> labels,
            CancellationToken token = default)
        {
            foreach (var (id, defect) in labels)
            {
                token.ThrowIfCancellationRequested();
                if (!baseline.TryGetValue(id, out string previous))
                    yield return new KeyValuePair<uint, PointCloudLabelChange>(id, PointCloudLabelChange.Added);
                else if (previous != defect)
                    yield return new KeyValuePair<uint, PointCloudLabelChange>(id, PointCloudLabelChange.Reclassified);
            }
            foreach (uint id in baseline.Keys)
            {
                token.ThrowIfCancellationRequested();
                if (!labels.ContainsKey(id))
                    yield return new KeyValuePair<uint, PointCloudLabelChange>(id, PointCloudLabelChange.Removed);
            }
        }

        internal int AddedCount { get; }
        internal int RemovedCount { get; }
        internal int ReclassifiedCount { get; }
        internal IReadOnlyDictionary<uint, PointCloudLabelChange> Changes => changes.Value;

        internal static void AdjustCounts(ref (int Added, int Removed, int Reclassified) counts,
            PointCloudLabelChange? change, int delta)
        {
            switch (change)
            {
                case PointCloudLabelChange.Added: counts.Added += delta; break;
                case PointCloudLabelChange.Removed: counts.Removed += delta; break;
                case PointCloudLabelChange.Reclassified: counts.Reclassified += delta; break;
            }
        }
    }

    /// <summary>Each history step holds one assignment batch. Unchanged point IDs share storage.</summary>
    internal sealed class PointCloudLabelHistory
    {
        internal const int MaximumTrackedChanges = 8192;

        // Use source rows, never sparse point IDs, as addresses. Copy only the root,
        // the touched groups of page references and the pages that actually change.
        private sealed class PagedLabels : IReadOnlyDictionary<uint, string>
        {
            private const int PageSize = 64;
            private readonly PointCloudInput source;
            private const int PagesPerGroup = 128;
            private const int RowsPerGroup = PageSize * PagesPerGroup;
            private readonly string[][][] groups;

            internal PagedLabels(PointCloudInput source, PagedLabels previous)
            {
                this.source = source;
                groups = previous == null ? new string[(source.PointCount + RowsPerGroup - 1) / RowsPerGroup][][]
                    : (string[][][])previous.groups.Clone();
                Count = previous?.Count ?? 0;
            }

            internal PagedLabels Fork() => new(source, this);

            public int Count { get; private set; }
            public IEnumerable<uint> Keys => this.Select(pair => pair.Key);
            public IEnumerable<string> Values => this.Select(pair => pair.Value);
            public string this[uint id] => TryGetValue(id, out var value) ? value : throw new KeyNotFoundException();
            public bool ContainsKey(uint id) => TryGetValue(id, out _);

            public bool TryGetValue(uint id, out string value)
            {
                value = null;
                if (!source.TryGetRowById(id, out int row)) return false;
                value = groups[row / RowsPerGroup]?[row / PageSize % PagesPerGroup]?[row % PageSize];
                return value != null;
            }

            internal bool Edit(PagedLabels previous, uint id, string defect, bool remove)
            {
                int row = source.GetRowById(id);
                int group = row / RowsPerGroup, block = row / PageSize % PagesPerGroup, offset = row % PageSize;
                var pages = groups[group];
                var page = pages?[block];
                string old = page?[offset];
                if (remove ? old != defect : old == defect) return false;
                var original = previous?.groups[group];
                if (pages == null) pages = groups[group] = new string[PagesPerGroup][];
                else if (ReferenceEquals(pages, original)) pages = groups[group] = (string[][])pages.Clone();
                if (page == null) page = pages[block] = new string[PageSize];
                else if (ReferenceEquals(page, original?[block])) page = pages[block] = (string[])page.Clone();
                page[offset] = remove ? null : defect;
                if (remove) Count--;
                else if (old == null) Count++;
                return true;
            }

            public IEnumerator<KeyValuePair<uint, string>> GetEnumerator()
            {
                for (int group = 0; group < groups.Length; group++)
                {
                    var pages = groups[group];
                    if (pages == null) continue;
                    for (int block = 0; block < pages.Length; block++)
                    {
                        var page = pages[block];
                        if (page == null) continue;
                        int first = group * RowsPerGroup + block * PageSize;
                        for (int i = 0; i < page.Length; i++)
                            if (page[i] is string name)
                                yield return new(source.GetPointId(first + i).Value, name);
                    }
                }
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private readonly PointCloudInput source;
        private ImmutableStack<(IReadOnlyDictionary<uint, string> Labels, uint[] Ids)> undo =
            ImmutableStack<(IReadOnlyDictionary<uint, string>, uint[])>.Empty;
        private ImmutableStack<(IReadOnlyDictionary<uint, string> Labels, uint[] Ids)> redo =
            ImmutableStack<(IReadOnlyDictionary<uint, string>, uint[])>.Empty;
        private IReadOnlyDictionary<uint, string> savedLabels;
        private ImmutableDictionary<string, int> classCounts;
        private PointCloudLabelDiff savedDiff;

        internal PointCloudLabelHistory(PointCloudLabelSnapshot snapshot, PointCloudInput source = null,
            CancellationToken token = default)
        {
            this.source = source;
            Snapshot = snapshot;
            PreviousLabels = Labels = savedLabels = Freeze(snapshot.Labels, token);
            classCounts = CountClasses(Labels, token);
            Diff = savedDiff = new PointCloudLabelDiff(Freeze(snapshot.PreviousLabels, token), Labels, null, token);
        }

        private IReadOnlyDictionary<uint, string> Freeze(IReadOnlyDictionary<uint, string> labels, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (source == null || labels.Count <= MaximumTrackedChanges) return labels.ToImmutableDictionary();
            return CreatePages(labels, token);
        }

        private PagedLabels CreatePages(IEnumerable<KeyValuePair<uint, string>> labels, CancellationToken token)
        {
            var pages = new PagedLabels(source, null);
            foreach (var pair in labels)
            {
                token.ThrowIfCancellationRequested();
                pages.Edit(null, pair.Key, pair.Value, false);
            }
            return pages;
        }

        // Removed labels are visible in the comparison only. Keep the saved and edited pages intact.
        internal static IReadOnlyDictionary<uint, string> DisplayedLabels(IReadOnlyDictionary<uint, string> labels,
            IReadOnlyDictionary<uint, PointCloudLabelChange> changes, IReadOnlyDictionary<uint, string> baseline,
            CancellationToken token)
        {
            if (changes == null) return labels;
            var previous = labels as PagedLabels;
            PagedLabels pages = null;
            ImmutableDictionary<uint, string>.Builder builder = null;
            foreach (var pair in changes)
            {
                token.ThrowIfCancellationRequested();
                if (pair.Value != PointCloudLabelChange.Removed) continue;
                if (previous != null)
                    (pages ??= previous.Fork()).Edit(previous, pair.Key, baseline[pair.Key], false);
                else
                    (builder ??= labels.ToImmutableDictionary().ToBuilder()).Add(pair.Key, baseline[pair.Key]);
            }
            return pages != null ? pages : builder?.ToImmutable() ?? labels;
        }

        internal PointCloudLabelSnapshot Snapshot { get; private set; }
        internal PointCloudLabelDiff Diff { get; private set; }
        internal IReadOnlyDictionary<uint, string> Labels { get; private set; }
        internal IReadOnlyDictionary<uint, string> PreviousLabels { get; private set; }
        internal IReadOnlyDictionary<string, int> ClassCounts => classCounts;
        // Published transition IDs are shared by history forks and treated as immutable.
        internal uint[] ChangedIds { get; private set; } = Array.Empty<uint>();
        internal bool CanUndo => !undo.IsEmpty;
        internal bool CanRedo => !redo.IsEmpty;
        internal bool IsDirty { get; private set; }

        // Both stacks and their entries can be shared. Only the references on each owner change.
        internal PointCloudLabelHistory Fork() => (PointCloudLabelHistory)MemberwiseClone();

        internal bool IsLargeReplay(bool forward)
        {
            var history = forward ? redo : undo;
            if (history.IsEmpty) return false;
            var ids = history.Peek().Ids;
            return ids == null || ids.Length >= MaximumTrackedChanges;
        }

        // Count against the current selection, including unsaved edits, not the last revision.
        internal static PointCloudAddImpact PreviewAdd(IReadOnlyDictionary<string, int> selectedLabels,
            int selectedCount, string defect)
        {
            ArgumentNullException.ThrowIfNull(selectedLabels);
            ArgumentOutOfRangeException.ThrowIfNegative(selectedCount);
            ArgumentException.ThrowIfNullOrWhiteSpace(defect);
            int unlabeled = selectedCount, unchanged = 0;
            foreach (var (name, count) in selectedLabels)
            {
                if (count < 0 || count > unlabeled)
                    throw new ArgumentException("Label counts must fit the selection.", nameof(selectedLabels));
                unlabeled -= count;
                if (name == defect) unchanged = count;
            }
            return new PointCloudAddImpact(unlabeled, unchanged, selectedCount - unlabeled - unchanged);
        }

        internal bool Apply(IEnumerable<uint> ids, string defect, bool remove, CancellationToken token = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(defect);
            token.ThrowIfCancellationRequested();
            var previous = Labels as PagedLabels;
            var pages = previous?.Fork();
            var next = (Labels as ImmutableDictionary<uint, string>)?.ToBuilder();
            List<uint> changed = new();
            foreach (uint id in ids)
            {
                token.ThrowIfCancellationRequested();
                if (pages != null)
                {
                    if (!pages.Edit(previous, id, defect, remove)) continue;
                }
                else if (remove)
                {
                    if (!next.TryGetValue(id, out var current) || current != defect) continue;
                    next.Remove(id);
                }
                else
                {
                    // Once the batch requires a rebuild the builder alone handles duplicate writes.
                    if (changed != null && next.TryGetValue(id, out var current) && current == defect) continue;
                    next[id] = defect;
                }

                // The builder already reflects this batch, so repeated IDs never enter the list.
                if (changed?.Count == MaximumTrackedChanges)
                {
                    changed = null;
                    if (pages == null && source != null && !remove)
                    {
                        pages = CreatePages(next, token);
                        next = null;
                    }
                }
                else
                    changed?.Add(id);
            }
            token.ThrowIfCancellationRequested();
            if (changed is { Count: 0 }) return false;
            var changedIds = changed?.ToArray();
            var nextUndo = undo.Push((Labels, changedIds));
            // Assigning one class to an empty cloud needs no second walk of the immutable tree.
            SetLabels(pages != null ? pages : next.ToImmutable(), changedIds, token, Labels.Count == 0 ? defect : null);
            undo = nextUndo;
            redo = redo.Clear();
            return true;
        }

        internal void Replay(bool forward, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var from = forward ? redo : undo;
            if (from.IsEmpty) return;
            var previous = from.Peek();
            var current = (Labels, previous.Ids);
            var nextUndo = forward ? undo.Push(current) : undo.Pop();
            var nextRedo = forward ? redo.Pop() : redo.Push(current);
            SetLabels(previous.Labels, previous.Ids, token);
            undo = nextUndo;
            redo = nextRedo;
        }

        private void SetLabels(IReadOnlyDictionary<uint, string> labels, uint[] ids, CancellationToken token, string initialClass = null)
        {
            var (draft, nextClassCounts) = ids == null
                ? (new PointCloudLabelDiff(savedLabels, labels, null, token),
                    initialClass == null ? CountClasses(labels, token) : classCounts.Add(initialClass, labels.Count))
                : UpdateCounts(labels, ids, token);
            token.ThrowIfCancellationRequested();
            classCounts = nextClassCounts;
            PreviousLabels = Labels;
            Labels = labels;
            ChangedIds = ids;
            IsDirty = draft.AddedCount != 0 || draft.RemovedCount != 0 || draft.ReclassifiedCount != 0;
            Diff = IsDirty ? draft : savedDiff;
        }

        private (PointCloudLabelDiff Diff, ImmutableDictionary<string, int> Classes) UpdateCounts(
            IReadOnlyDictionary<uint, string> labels, uint[] ids, CancellationToken token)
        {
            var draft = IsDirty ? (Diff.AddedCount, Diff.RemovedCount, Diff.ReclassifiedCount) : default;
            var classes = classCounts.ToBuilder();
            foreach (uint id in ids)
            {
                token.ThrowIfCancellationRequested();
                Labels.TryGetValue(id, out string previous);
                labels.TryGetValue(id, out string current);
                savedLabels.TryGetValue(id, out string saved);
                AdjustClassCount(classes, previous, -1);
                AdjustClassCount(classes, current, 1);
                PointCloudLabelDiff.AdjustCounts(ref draft, GetChange(saved, previous), -1);
                PointCloudLabelDiff.AdjustCounts(ref draft, GetChange(saved, current), 1);
            }
            return (new PointCloudLabelDiff(savedLabels, labels, draft), classes.ToImmutable());
        }

        private static PointCloudLabelChange? GetChange(string saved, string current)
        {
            if (saved == current) return null;
            if (saved == null) return PointCloudLabelChange.Added;
            if (current == null) return PointCloudLabelChange.Removed;
            return PointCloudLabelChange.Reclassified;
        }

        private static ImmutableDictionary<string, int> CountClasses(IReadOnlyDictionary<uint, string> labels,
            CancellationToken token = default)
        {
            var classes = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string defect in labels.Values)
            {
                token.ThrowIfCancellationRequested();
                classes[defect] = classes.GetValueOrDefault(defect) + 1;
            }
            return classes.ToImmutableDictionary(StringComparer.Ordinal);
        }

        private static void AdjustClassCount(ImmutableDictionary<string, int>.Builder classes, string defect, int delta)
        {
            if (defect == null) return;
            classes.TryGetValue(defect, out int count);
            count += delta;
            if (count == 0) classes.Remove(defect);
            else classes[defect] = count;
        }

        internal void MarkSaved(PointCloudLabelSnapshot snapshot)
        {
            Snapshot = snapshot;
            // Save commits this immutable instance and blocks edits until it returns.
            savedLabels = Labels;
            // The committed draft already describes the transition from its parent.
            savedDiff = Diff;
            IsDirty = false;
        }
    }
}
