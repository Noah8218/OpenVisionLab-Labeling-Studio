using MvcVisionSystem._1._Core;
using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed record C3DMaskExportClass(int ClassIndex, string Code, string Name, string Kind, bool IsArchived)
    {
        public int CocoCategoryId => ClassIndex + 1;
    }

    public sealed record C3DMaskExportInstance(
        string Id, C3DMaskExportClass Class, IReadOnlyList<int> Cells, IReadOnlyList<string> ParentIds,
        int ComponentCount, int SingleCellComponentCount, int HoleCount, int HoleCellCount);

    public sealed record C3DMaskExportOverlap(int Any, int BetweenParts, int BetweenDefects, int BetweenPartsAndDefects);

    public sealed record C3DMaskExportMetadata(
        string LayerSha256, IReadOnlyDictionary<string, string> GroupByInstance, IReadOnlyList<OrientedBoxAnnotation> Boxes);

    public sealed record C3DMaskExportFormatAdvice(
        string FormatName, bool Has2DPolygonPath, string FormatDetail, DatasetInterchangeLossManifest LossManifest);

    public sealed record C3DMaskExportPreview(
        C3DReviewSourceIdentity Source, string ReviewSha256, string LabelBookSha256, string LayerSha256,
        IReadOnlyList<C3DMaskExportClass> Classes, IReadOnlyList<C3DMaskExportInstance> Instances,
        C3DMaskExportOverlap Overlap, C3DGridReviewCounts? GridReviewCounts, IReadOnlyList<C3DMaskExportFormatAdvice> Formats);

    /// <summary>Compare saved C3D instance semantics with the current 2D writers without staging any projection.</summary>
    public static class C3DMaskExportPreflight
    {
        public static C3DMaskExportPreview Preview(
            LabelingIntegrationReviewInbox inbox, Guid transactionId, string layerSha256, C3DGridReview gridReview = null)
            => Preview(inbox, transactionId, layerSha256, gridReview, null);

        public static C3DMaskExportPreview Preview(
            LabelingIntegrationReviewInbox inbox, Guid transactionId, string layerSha256, C3DGridReview gridReview,
            C3DMaskExportMetadata metadata)
        {
            ArgumentNullException.ThrowIfNull(inbox);
            C3DMaskLayers layers = C3DMaskLayers.Load(inbox, transactionId, layerSha256);
            IndustrialLabelBookRevision book = C3DReviewRevisionStore.LoadBook(layers.Source.Recipe);
            if (book == null || book.RevisionSha256 != layers.LabelBookSha256)
                throw new InvalidDataException("The pinned label book differs from the saved C3D mask layers.");
            if (gridReview != null && (gridReview.SourceSha256 != layers.Source.SourceSha256
                || gridReview.GridWidth != layers.Source.Width || gridReview.GridHeight != layers.Source.Height
                || gridReview.LabelBookRevisionSha256 != layers.LabelBookSha256))
                throw new InvalidDataException("The cell review must match the saved C3D grid and pinned label book.");

            C3DMaskExportClass[] classes = book.Classes.OrderBy(item => item.ClassIndex)
                .Select(item => new C3DMaskExportClass(item.ClassIndex, item.Code, item.Name, item.Kind, item.IsArchived)).ToArray();
            var byCode = classes.ToDictionary(item => item.Code, StringComparer.Ordinal);
            C3DMaskExportInstance Describe(string id, string code, IReadOnlyList<int> cells, IReadOnlyList<string> parents)
            {
                var (components, singleCells, holes, holeCells) = MeasureTopology(cells, layers.Source.Width);
                return new C3DMaskExportInstance(id, byCode[code], cells, parents, components, singleCells, holes, holeCells);
            }

            C3DMaskExportInstance[] instances = layers.Parts.Select(part => Describe(part.Id, part.ClassCode, part.Cells, Array.Empty<string>()))
                .Concat(layers.Defects.Select(defect => Describe(defect.Id, defect.ClassCode, defect.Cells, defect.ParentIds)))
                .ToArray();
            C3DMaskExportOverlap overlap = CountOverlap(layers);
            if (metadata != null)
                ValidateMetadata(metadata, layerSha256, instances, layers.Source);
            return new C3DMaskExportPreview(layers.Source, layers.ReviewSha256, layers.LabelBookSha256, layerSha256,
                Array.AsReadOnly(classes), Array.AsReadOnly(instances), overlap,
                gridReview?.Counts, DescribeFormats(instances, overlap, gridReview?.Counts,
                    metadata?.GroupByInstance.Count ?? 0, metadata?.Boxes.Count ?? 0));
        }

        private static void ValidateMetadata(C3DMaskExportMetadata metadata, string layerSha256,
            IReadOnlyList<C3DMaskExportInstance> instances, C3DReviewSourceIdentity source)
        {
            if (metadata.LayerSha256 != layerSha256 || metadata.GroupByInstance == null || metadata.Boxes == null)
                throw new InvalidDataException("Export metadata must identify the saved mask layer and provide both collections.");

            var byId = instances.ToDictionary(item => item.Id, StringComparer.Ordinal);
            if (metadata.GroupByInstance.Any(pair => !byId.ContainsKey(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
                || metadata.GroupByInstance.Values.GroupBy(id => id, StringComparer.Ordinal).Any(group => group.Count() < 2))
                throw new InvalidDataException("Each group needs at least two members from the saved mask layer.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var box in metadata.Boxes)
            {
                if (box == null || !seen.Add(box.Id) || !byId.TryGetValue(box.Id, out var instance)
                    || instance.Class.ClassIndex != box.ClassIndex
                    || box.GetCorners().Any(p => p.X < 0 || p.X > source.Width || p.Y < 0 || p.Y > source.Height))
                    throw new InvalidDataException("An oriented box must match a unique instance, class and source grid.");
            }
        }

        private static C3DMaskExportOverlap CountOverlap(C3DMaskLayers layers)
        {
            var partCells = new HashSet<int>();
            var defectCells = new HashSet<int>();
            var partOverlap = new HashSet<int>();
            var defectOverlap = new HashSet<int>();
            foreach (C3DPartMask part in layers.Parts)
                foreach (int cell in part.Cells)
                    if (!partCells.Add(cell))
                        partOverlap.Add(cell);
            foreach (C3DDefectMask defect in layers.Defects)
                foreach (int cell in defect.Cells)
                    if (!defectCells.Add(cell))
                        defectOverlap.Add(cell);

            partCells.IntersectWith(defectCells);
            int any = partCells.Union(partOverlap).Union(defectOverlap).Count();
            return new C3DMaskExportOverlap(any, partOverlap.Count, defectOverlap.Count, partCells.Count);
        }

        private static (int Components, int SingleCells, int Holes, int HoleCells) MeasureTopology(
            IReadOnlyList<int> cells, int gridWidth)
        {
            if (cells.Count == 1)
                return (1, 1, 0, 0);

            // D01 cells are sorted. Crop on the source grid and preserve the original adjacency.
            int firstRow = cells[0] / gridWidth;
            int lastRow = cells[cells.Count - 1] / gridWidth;
            int firstColumn = cells.Min(cell => cell % gridWidth);
            int lastColumn = cells.Max(cell => cell % gridWidth);
            int width = lastColumn - firstColumn + 1;
            int height = lastRow - firstRow + 1;
            const byte Background = 0, Foreground = 1, Visited = 2;
            var grid = new byte[width * height];
            foreach (int cell in cells)
                grid[(cell / gridWidth - firstRow) * width + cell % gridWidth - firstColumn] = Foreground;

            var pending = new Queue<int>();
            int Flood(int start, byte value)
            {
                if (grid[start] != value)
                    return 0;

                void QueueCell(int index)
                {
                    if (grid[index] == value)
                    {
                        grid[index] = Visited;
                        pending.Enqueue(index);
                    }
                }

                int count = 0;
                QueueCell(start);
                while (pending.TryDequeue(out int index))
                {
                    count++;
                    int column = index % width;
                    int row = index / width;
                    for (int y = Math.Max(0, row - 1); y <= Math.Min(height - 1, row + 1); y++)
                    {
                        for (int x = Math.Max(0, column - 1); x <= Math.Min(width - 1, column + 1); x++)
                        {
                            // Foreground uses edge adjacency. Background may escape through a diagonal opening.
                            if (value == Background || x == column || y == row)
                                QueueCell(y * width + x);
                        }
                    }
                }
                return count;
            }

            int components = 0, singleCells = 0;
            foreach (int cell in cells)
            {
                int size = Flood((cell / gridWidth - firstRow) * width + cell % gridWidth - firstColumn, Foreground);
                if (size > 0)
                    components++;
                if (size == 1)
                    singleCells++;
            }

            if (width < 3 || height < 3 || cells.Count < 8)
                return (components, singleCells, 0, 0);
            for (int x = 0; x < width; x++)
            {
                Flood(x, Background);
                Flood((height - 1) * width + x, Background);
            }
            for (int y = 1; y < height - 1; y++)
            {
                Flood(y * width, Background);
                Flood(y * width + width - 1, Background);
            }

            int holes = 0, holeCells = 0;
            for (int index = 0; index < grid.Length; index++)
            {
                int size = Flood(index, Background);
                if (size > 0)
                    holes++;
                holeCells += size;
            }
            return (components, singleCells, holes, holeCells);
        }

        private static IReadOnlyList<C3DMaskExportFormatAdvice> DescribeFormats(
            IReadOnlyList<C3DMaskExportInstance> instances, C3DMaskExportOverlap overlap, C3DGridReviewCounts? reviewCounts,
            int groupedInstances, int orientedBoxes)
        {
            int withHoles = instances.Count(item => item.HoleCount > 0);
            int withComponents = instances.Count(item => item.ComponentCount > 1);
            int singleCells = instances.Sum(item => item.SingleCellComponentCount);
            var profile = new SegmentationInterchangeProfile().Require(SegmentationSemantic.ClassIdentity, SegmentationSemantic.RasterPixels);
            if (withHoles > 0)
                profile.Require(SegmentationSemantic.Holes);
            if (withComponents > 0)
                profile.Require(SegmentationSemantic.MultipleComponents, SegmentationSemantic.InstanceGrouping);

            static void Add(DatasetInterchangeLossManifest manifest, string semantic, SegmentationPreservationLevel level, int count, string detail)
            {
                if (count > 0)
                {
                    manifest.Entries.Add(new DatasetInterchangeLossManifestEntry
                    {
                        Semantic = semantic, Level = level.ToString(), AffectedCount = count, Detail = detail
                    });
                }
            }

            C3DMaskExportFormatAdvice Describe(string name, string key, string detail, SegmentationInterchangeTarget? target)
            {
                var manifest = new DatasetInterchangeLossManifest { FormatKey = key };
                void Lost(string semantic, int count, string explanation) =>
                    Add(manifest, semantic, SegmentationPreservationLevel.Lost, count, explanation);

                bool hasPolygons = target.HasValue;
                if (target is SegmentationInterchangeTarget polygonTarget)
                {
                    foreach (SegmentationInterchangeCapability capability in SegmentationInterchangeContractService.Audit(polygonTarget, profile).Capabilities)
                    {
                        int count = capability.Semantic switch
                        {
                            SegmentationSemantic.Holes => withHoles,
                            SegmentationSemantic.MultipleComponents or SegmentationSemantic.InstanceGrouping => withComponents,
                            _ => instances.Count
                        };
                        Add(manifest, capability.Semantic.ToString(), capability.Level, count, capability.Explanation);
                    }
                }
                else
                {
                    Lost("MaskGeometry", instances.Count, "The current Pascal VOC path writes detection boxes only.");
                    Lost(nameof(SegmentationSemantic.Holes), withHoles, "The detection path does not represent holes in masks.");
                    Lost(nameof(SegmentationSemantic.MultipleComponents), withComponents, "The detection path does not represent disconnected mask components.");
                    Lost(nameof(SegmentationSemantic.InstanceGrouping), withComponents, "The detection path does not record which mask components belong to one instance.");
                }

                Lost("OriginalGrid", 1, "The 2D writer does not record source height samples, validity, frame, origin, pitch, units, or source fingerprints.");
                Lost("OriginalInstanceIds", instances.Count, "The original C3D instance IDs are absent from the 2D output.");
                Lost("LabelBookCodesAndKinds", instances.Count, "Category values do not record Label Book codes, part/defect kinds, or the pinned revision.");
                Lost("ParentLinks", instances.Sum(item => item.ParentIds.Count), "The 2D writer does not record the selected part IDs of each defect.");
                if (hasPolygons)
                {
                    Add(manifest, "OverlappingCells", SegmentationPreservationLevel.Conditional, overlap.Any,
                        "Polygons may overlap, but their intersection need not reproduce the original shared cells.");
                    Add(manifest, "SingleCellComponents", SegmentationPreservationLevel.Conditional, singleCells,
                        "A one-cell component may disappear during raster-to-polygon conversion.");
                }
                else
                {
                    Lost("OverlappingCells", overlap.Any, "The detection path does not record shared mask cells.");
                    Lost("SingleCellComponents", singleCells, "The detection path does not represent one-cell mask components.");
                }
                Lost("ObjectMetadataGroups", groupedInstances, "The writer does not retain group membership across objects.");
                Lost("OrientedBoxGeometry", orientedBoxes, "The writer does not preserve oriented box annotations.");
                Lost("IgnoredCells", reviewCounts?.Ignored ?? 0, "The 2D writer does not encode explicit ignored-cell decisions.");
                Lost("DeferredCells", reviewCounts?.Deferred ?? 0, "The 2D writer does not encode explicit deferred-cell decisions.");
                return new C3DMaskExportFormatAdvice(name, hasPolygons, detail, manifest);
            }

            return Array.AsReadOnly(new[]
            {
                Describe("YOLO segmentation", string.Empty, "Training-label path only. Normalized polygon rows use zero-based class indices and external class order.",
                    SegmentationInterchangeTarget.YoloSegmentation),
                Describe("COCO", "coco-segmentation-json", "Pixel-coordinate polygons with category_id = class index + 1 and generated annotation IDs. No mask RLE.",
                    SegmentationInterchangeTarget.CocoPolygonSegmentation),
                Describe("CVAT", "cvat-segmentation-archive", "XML polygons with label names, occluded=0 and z_order=0. No mask RLE.",
                    SegmentationInterchangeTarget.CvatPolygon),
                Describe("Label Studio", "label-studio-segmentation-json", "Percent-coordinate polygonlabels with label names, generated result IDs, and image_rotation=0.",
                    SegmentationInterchangeTarget.LabelStudioPolygon),
                Describe("Pascal VOC", "pascal-voc-detection", "The detection path is unsupported for C3D masks. Preview does not substitute a bounding box.",
                    target: null)
            });
        }
    }
}
