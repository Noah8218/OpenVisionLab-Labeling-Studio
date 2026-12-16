using MvcVisionSystem._1._Core;
using OpenVisionLab.ImageCanvas.Canvas;
using OpenVisionLab.ImageCanvas.CanvasShapes;
using System;
using System.Collections.Generic;
using System.Drawing;

namespace MvcVisionSystem
{
    public class ObjectReviewPresentationService
    {
        public WpfObjectReviewListPresentation BuildListPresentation(
            IReadOnlyList<Rectangle> manualRois,
            IReadOnlyList<string> manualClassNames,
            IReadOnlyList<CanvasRoiShapeKind> manualShapeKinds,
            IReadOnlyList<string> manualOverlayIds,
            IReadOnlyList<LabelingSegmentationObject> manualSegments,
            IReadOnlyList<YoloWorkerSmokeCandidate> confirmedCandidates,
            WpfObjectReviewItemRef preferredSelection,
            WpfObjectReviewItemRef previousSelection,
            Func<YoloWorkerSmokeCandidate, Rectangle> getCandidateBounds,
            Func<YoloWorkerSmokeCandidate, string> buildCandidateDetail)
        {
            int manualRoiCount = manualRois?.Count ?? 0;
            int manualSegmentCount = manualSegments?.Count ?? 0;
            int confirmedCount = confirmedCandidates?.Count ?? 0;
            int objectCount = manualRoiCount + manualSegmentCount + confirmedCount;
            string summary = ObjectReviewPresenter.BuildSummary(objectCount);
            var rows = new List<WpfObjectReviewListItem>();

            if (objectCount == 0)
            {
                rows.Add(WpfObjectReviewListItem.Empty(ObjectReviewPresenter.EmptyText));
                return new WpfObjectReviewListPresentation(rows, summary, preferredSelection ?? previousSelection);
            }

            // Row construction lives here so shell delete/drag code does not duplicate side-panel display rules.
            for (int i = 0; i < manualRoiCount; i++)
            {
                rows.Add(BuildManualRoiItem(manualRois, manualClassNames, manualShapeKinds, manualOverlayIds, i));
            }

            for (int i = 0; i < manualSegmentCount; i++)
            {
                LabelingSegmentationObject segment = manualSegments[i];
                if (segment == null)
                {
                    continue;
                }

                string className = FirstNonEmpty(segment.ClassName, segment.ClassItem?.Text, "Defect");
                string shapeName = segment.IsRasterMask ? "\uB9C8\uC2A4\uD06C" : "\uD3F4\uB9AC\uACE4";
                WpfObjectReviewItemRef payload = WpfObjectReviewItemRef.ManualSegment(i);
                rows.Add(ObjectReviewPresenter.BuildManualItem(
                    manualRoiCount + i + 1,
                    className,
                    segment.Bounds,
                    shapeName,
                    payload.Source.ToString(),
                    payload.Index,
                    payload,
                    isManualPolygon: !segment.IsRasterMask));
            }

            for (int i = 0; i < confirmedCount; i++)
            {
                YoloWorkerSmokeCandidate candidate = confirmedCandidates[i];
                WpfObjectReviewItemRef payload = WpfObjectReviewItemRef.ConfirmedAi(i);
                int displayIndex = candidate?.Index > 0 ? candidate.Index : i + 1;
                Rectangle bounds = getCandidateBounds == null ? Rectangle.Empty : getCandidateBounds(candidate);
                rows.Add(ObjectReviewPresenter.BuildConfirmedItem(
                    candidate,
                    displayIndex,
                    bounds,
                    buildCandidateDetail == null ? string.Empty : buildCandidateDetail(candidate) ?? string.Empty,
                    payload.Source.ToString(),
                    payload.Index,
                    payload));
            }

            return new WpfObjectReviewListPresentation(rows, summary, preferredSelection ?? previousSelection);
        }

        public WpfObjectReviewListItem BuildManualRoiItem(
            IReadOnlyList<Rectangle> manualRois,
            IReadOnlyList<string> manualClassNames,
            IReadOnlyList<CanvasRoiShapeKind> manualShapeKinds,
            IReadOnlyList<string> manualOverlayIds,
            int index)
        {
            if (manualRois == null || index < 0 || index >= manualRois.Count)
            {
                return null;
            }

            WpfObjectReviewItemRef payload = WpfObjectReviewItemRef.Manual(
                index,
                ObjectReviewSelectionService.GetManualRoiOverlayId(manualOverlayIds, index));
            CanvasRoiShapeKind shape = GetManualRoiShapeKind(manualShapeKinds, index);
            bool canCheckDuplicateBox = shape == CanvasRoiShapeKind.Rectangle
                && manualClassNames != null && index < manualClassNames.Count
                && !string.IsNullOrWhiteSpace(manualClassNames[index]);
            return ObjectReviewPresenter.BuildManualItem(
                index + 1,
                GetManualRoiClassName(manualClassNames, index),
                manualRois[index],
                FormatManualRoiShapeName(shape),
                payload.Source.ToString(),
                payload.Index,
                payload,
                canCheckDuplicateBox: canCheckDuplicateBox);
        }

        public WpfObjectReviewListItem BuildManualSegmentItem(
            int manualRoiCount,
            IReadOnlyList<LabelingSegmentationObject> manualSegments,
            int index)
        {
            if (manualSegments == null || index < 0 || index >= manualSegments.Count || manualSegments[index] == null)
            {
                return null;
            }

            LabelingSegmentationObject segment = manualSegments[index];
            string className = FirstNonEmpty(segment.ClassName, segment.ClassItem?.Text, "Defect");
            string shapeName = segment.IsRasterMask ? "\uB9C8\uC2A4\uD06C" : "\uD3F4\uB9AC\uACE4";
            WpfObjectReviewItemRef payload = WpfObjectReviewItemRef.ManualSegment(index);
            return ObjectReviewPresenter.BuildManualItem(
                manualRoiCount + index + 1,
                className,
                segment.Bounds,
                shapeName,
                payload.Source.ToString(),
                payload.Index,
                payload,
                isManualPolygon: !segment.IsRasterMask);
        }
        public WpfObjectReviewDeleteRefreshPlan BuildDeleteRefreshPlan(
            WpfObjectReviewSource deletedSource,
            int remainingObjectCount,
            int fullRefreshDeleteLimit,
            int deletedObjectRowIndex,
            int currentObjectRowCount)
        {
            bool useIncremental = ObjectReviewSelectionService.ShouldUseIncrementalDelete(
                deletedSource,
                remainingObjectCount,
                fullRefreshDeleteLimit,
                deletedObjectRowIndex,
                currentObjectRowCount);
            int selectedRowIndex = useIncremental
                ? ObjectReviewSelectionService.GetSelectionIndexAfterDelete(deletedObjectRowIndex, remainingObjectCount)
                : -1;

            // Manual ROI delete must publish one collection Remove, not a full Reset of every review row.
            return new WpfObjectReviewDeleteRefreshPlan(
                useIncremental,
                ObjectReviewPresenter.BuildSummary(remainingObjectCount),
                selectedRowIndex);
        }

        public static string GetManualRoiClassName(IReadOnlyList<string> manualClassNames, int index)
        {
            return manualClassNames != null
                && index >= 0
                && index < manualClassNames.Count
                && !string.IsNullOrWhiteSpace(manualClassNames[index])
                ? manualClassNames[index]
                : "Defect";
        }

        public static CanvasRoiShapeKind GetManualRoiShapeKind(IReadOnlyList<CanvasRoiShapeKind> manualShapeKinds, int index)
        {
            return manualShapeKinds != null && index >= 0 && index < manualShapeKinds.Count
                ? manualShapeKinds[index]
                : CanvasRoiShapeKind.Rectangle;
        }

        public static string FormatManualRoiShapeName(CanvasRoiShapeKind shapeKind)
            => shapeKind == CanvasRoiShapeKind.Ellipse ? "\uD0C0\uC6D0" : "\uBC15\uC2A4";

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (string value in values ?? Array.Empty<string>())
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }

            return string.Empty;
        }
    }

    [Obsolete("Use ObjectReviewPresentationService.", false)]
    public sealed class WpfObjectReviewPresentationService : ObjectReviewPresentationService
    {
    }

    internal sealed class ObjectReviewDuplicateBoxIndex
    {
        private readonly Dictionary<(string ClassName, Rectangle Bounds), BoxGroup> groups = new();

        internal void Reset(IReadOnlyList<WpfObjectReviewListItem> rows)
        {
            foreach (BoxGroup group in groups.Values)
                group.ClearCount();

            groups.Clear();
            foreach (WpfObjectReviewListItem row in rows)
                Add(row);
            foreach (BoxGroup group in groups.Values)
                group.PublishCount();
        }

        internal void Replace(WpfObjectReviewListItem before, WpfObjectReviewListItem after)
        {
            if (ReferenceEquals(before, after))
                return;

            BoxGroup previousGroup = null;
            if (before?.DuplicateBoxKey is { } key && groups.TryGetValue(key, out previousGroup))
            {
                previousGroup.Remove(before);
                if (previousGroup.IsEmpty)
                    groups.Remove(key);
            }

            BoxGroup currentGroup = Add(after);
            previousGroup?.PublishCount();
            if (!ReferenceEquals(previousGroup, currentGroup))
                currentGroup?.PublishCount();
        }

        private BoxGroup Add(WpfObjectReviewListItem row)
        {
            if (row?.DuplicateBoxKey is not { } key)
                return null;

            if (!groups.TryGetValue(key, out BoxGroup group))
            {
                group = new BoxGroup();
                groups.Add(key, group);
            }

            group.Add(row);
            return group;
        }

        private sealed class BoxGroup
        {
            private WpfObjectReviewListItem singleRow;
            private Dictionary<WpfObjectReviewListItem, int> rows;

            internal bool IsEmpty => singleRow == null && (rows == null || rows.Count == 0);

            internal void Add(WpfObjectReviewListItem row)
            {
                if (IsEmpty)
                {
                    singleRow = row;
                    return;
                }

                if (rows == null)
                {
                    rows = new Dictionary<WpfObjectReviewListItem, int> { [singleRow] = 1 };
                    singleRow = null;
                }

                rows.TryGetValue(row, out int count);
                rows[row] = count + 1;
            }

            internal void Remove(WpfObjectReviewListItem row)
            {
                if (ReferenceEquals(singleRow, row))
                {
                    singleRow = null;
                    row.SetDuplicateBoxCount(0);
                }
                else if (rows != null && rows.TryGetValue(row, out int count))
                {
                    if (count > 1)
                    {
                        rows[row] = count - 1;
                        return;
                    }

                    rows.Remove(row);
                    row.SetDuplicateBoxCount(0);
                }
            }

            internal void ClearCount()
            {
                singleRow?.SetDuplicateBoxCount(0);
                if (rows == null) return;
                foreach (WpfObjectReviewListItem row in rows.Keys)
                    row.SetDuplicateBoxCount(0);
            }

            internal void PublishCount()
            {
                if (rows == null)
                    return;

                var identities = new HashSet<object>(ReferenceEqualityComparer.Instance);
                foreach (WpfObjectReviewListItem row in rows.Keys)
                    identities.Add(row.DuplicateBoxIdentity);

                int count = identities.Count >= 2 ? identities.Count : 0;
                foreach (WpfObjectReviewListItem row in rows.Keys)
                    row.SetDuplicateBoxCount(count);
            }
        }
    }


    public sealed class WpfObjectReviewListPresentation
    {
        public WpfObjectReviewListPresentation(
            IReadOnlyList<WpfObjectReviewListItem> rows,
            string summary,
            WpfObjectReviewItemRef selectedItem)
        {
            Rows = rows ?? Array.Empty<WpfObjectReviewListItem>();
            Summary = summary ?? string.Empty;
            SelectedItem = selectedItem;
        }

        public IReadOnlyList<WpfObjectReviewListItem> Rows { get; }

        public string Summary { get; }

        public WpfObjectReviewItemRef SelectedItem { get; }
    }

    public sealed class WpfObjectReviewDeleteRefreshPlan
    {
        public WpfObjectReviewDeleteRefreshPlan(bool useIncremental, string summary, int selectedRowIndex)
        {
            UseIncremental = useIncremental;
            Summary = summary ?? string.Empty;
            SelectedRowIndex = selectedRowIndex;
        }

        public bool UseIncremental { get; }

        public string Summary { get; }

        public int SelectedRowIndex { get; }
    }
}
