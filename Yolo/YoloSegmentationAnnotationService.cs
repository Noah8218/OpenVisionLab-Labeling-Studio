using MvcVisionSystem;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace MvcVisionSystem.Yolo
{
    public static class YoloSegmentationAnnotationService
    {
        private const string PolygonGeometryType = "Polygon";
        private const string RasterMaskGeometryType = "RasterMask";
        private const int CanonicalSchemaVersion = 3;

        private static readonly IReadOnlyList<string> DatasetModes = YoloDatasetSplitService.AnnotationModes;

        public static void SaveSegmentationAnnotations(
            string imageName,
            Image image,
            IReadOnlyDictionary<string, List<LabelingSegmentationObject>> segmentsByClass,
            IReadOnlyList<LabelClass> classes,
            LabelingProjectData data,
            string sourceImagePath = "")
        {
            if (string.IsNullOrWhiteSpace(imageName) || image == null || data == null)
            {
                return;
            }

            YoloAnnotationService.EnsureImageIdentity(imageName, image, data, sourceImagePath);
            bool writesSegmentation = data.ProjectSettings?.DatasetPurpose == LabelingDatasetPurpose.Segmentation
                || segmentsByClass?.Values.Any(items => items?.Any(item => item != null) == true) == true;
            if (writesSegmentation)
            {
                EnsureExistingAnnotationsAreReadable(imageName, image.Size, classes, data);
            }

            AnnotationFilePersistence.ExecuteTransaction(
                () => SaveSegmentationAnnotationsCore(imageName, image, segmentsByClass, classes, data));
        }

        private static void EnsureExistingAnnotationsAreReadable(
            string imageName,
            Size imageSize,
            IReadOnlyList<LabelClass> classes,
            LabelingProjectData data)
        {
            foreach (string segmentPath in GetCandidateSegmentPaths(imageName, data).Where(File.Exists))
            {
                LoadSegmentationObjects(
                    segmentPath,
                    ResolveSiblingMaskPath(segmentPath),
                    classes,
                    imageSize);
            }
        }

        private static void SaveSegmentationAnnotationsCore(
            string imageName,
            Image image,
            IReadOnlyDictionary<string, List<LabelingSegmentationObject>> segmentsByClass,
            IReadOnlyList<LabelClass> classes,
            LabelingProjectData data)
        {
            data.NormalizeOutputPaths();
            data.EnsureYoloOutputDirectories();

            string fileStem = Path.GetFileNameWithoutExtension(imageName);
            if (string.IsNullOrWhiteSpace(fileStem))
            {
                return;
            }

            var overlappingRasterSources = new Dictionary<SegmentationPolygonRecord, RasterRecordSource>();
            IReadOnlyList<SegmentationPolygonRecord> polygons = BuildPolygonRecords(segmentsByClass, classes, image.Size, overlappingRasterSources);
            var projectedClasses = new HashSet<int>(polygons.Select(record => Math.Min(record.ClassIndex, 254) + 1));
            bool writeRasterPixelCounts = projectedClasses.Count > 1 && polygons.Count == overlappingRasterSources.Count
                && polygons.All(record => record.ClassIndex < 255)
                && overlappingRasterSources.Values.All(source => source.Segment.MaskSize == image.Size);
            var targetModes = new HashSet<string>(
                YoloDatasetSplitService.SelectModesForImage(fileStem, data.ProjectSettings?.YoloDataset),
                StringComparer.OrdinalIgnoreCase);

            foreach (string mode in DatasetModes)
            {
                string maskDirectory = Path.Combine(data.OutputRootPath, "data", mode, "masks");
                string segmentDirectory = Path.Combine(data.OutputRootPath, "data", mode, "segments");
                Directory.CreateDirectory(maskDirectory);
                Directory.CreateDirectory(segmentDirectory);

                string maskPath = Path.Combine(maskDirectory, $"{fileStem}.png");
                string segmentPath = Path.Combine(segmentDirectory, $"{fileStem}.json");
                if (!targetModes.Contains(mode) || polygons.Count == 0)
                {
                    DeleteSegmentationFiles(maskPath, segmentPath);
                    continue;
                }

                SaveMask(maskPath, image.Size, segmentsByClass, classes, overlappingRasterSources, projectedClasses, writeRasterPixelCounts);
                SaveSegmentJson(segmentPath, imageName, image.Size, polygons);
            }
        }

        public static IReadOnlyDictionary<string, List<List<Point>>> LoadSegmentationPolygonsForImage(
            string imagePath,
            IReadOnlyList<LabelClass> classes,
            LabelingProjectData data,
            Size imageSize)
        {
            foreach (string segmentPath in GetCandidateSegmentPaths(imagePath, data))
            {
                if (File.Exists(segmentPath))
                {
                    YoloAnnotationService.EnsureAnnotationImageIdentity(imagePath, segmentPath);
                    return LoadSegmentationPolygons(segmentPath, classes, imageSize);
                }
            }

            return new Dictionary<string, List<List<Point>>>();
        }

        public static IReadOnlyDictionary<string, List<LabelingSegmentationObject>> LoadSavedPolygonReferencesForImage(
            string imagePath, IReadOnlyList<LabelClass> classes, LabelingProjectData data, Size imageSize, string expectedSegmentPath = "")
        {
            foreach (string segmentPath in GetCandidateSegmentPaths(imagePath, data))
            {
                if (!File.Exists(segmentPath)) continue;
                if (!string.IsNullOrEmpty(expectedSegmentPath)
                    && !string.Equals(Path.GetFullPath(segmentPath), Path.GetFullPath(expectedSegmentPath), StringComparison.OrdinalIgnoreCase))
                    throw InvalidSegmentationSchema(segmentPath, "The saved annotation source changed while reading.");
                YoloAnnotationService.EnsureAnnotationImageIdentity(imagePath, segmentPath);
                SegmentationAnnotationFile annotation;
                try { annotation = JsonConvert.DeserializeObject<SegmentationAnnotationFile>(File.ReadAllText(segmentPath)); }
                catch (JsonException error) { throw InvalidSegmentationSchema(segmentPath, "JSON cannot be parsed.", error); }
                if (annotation?.Polygons == null) throw InvalidSegmentationSchema(segmentPath, "The polygon document is missing.");
                // A legacy rectangular record can be mask provenance. Do not turn it into GT
                // by omitting the mask decoder; ambiguous saved geometry fails closed.
                if (annotation.Polygons.Any(record =>
                    record?.Points != null && record.Points.All(point => point != null)
                    && IsLegacyRasterMaskCandidate(record, imageSize)))
                    throw InvalidSegmentationSchema(segmentPath, "Legacy polygon/mask provenance is ambiguous.");
                var polygons = new SegmentationAnnotationFile
                {
                    Version = annotation.Version, ImageName = annotation.ImageName,
                    ImageWidth = annotation.ImageWidth, ImageHeight = annotation.ImageHeight,
                    Polygons = annotation.Polygons.Where(record => record == null
                        || !string.Equals(record.GeometryType, RasterMaskGeometryType, StringComparison.OrdinalIgnoreCase)).ToList()
                };
                // Reuse canonical validation with no mask path. Explicit raster records
                // never enter this read-only projection and no mask pixels are decoded.
                return LoadSegmentationObjects(polygons, segmentPath, string.Empty, classes, imageSize);
            }
            return new Dictionary<string, List<LabelingSegmentationObject>>(StringComparer.OrdinalIgnoreCase);
        }

        public static IReadOnlyDictionary<string, List<LabelingSegmentationObject>> LoadSegmentationObjectsForImage(
            string imagePath,
            IReadOnlyList<LabelClass> classes,
            LabelingProjectData data,
            Size imageSize)
        {
            foreach (string segmentPath in GetCandidateSegmentPaths(imagePath, data))
            {
                if (File.Exists(segmentPath))
                {
                    YoloAnnotationService.EnsureAnnotationImageIdentity(imagePath, segmentPath);
                    return LoadSegmentationObjects(
                        segmentPath,
                        ResolveSiblingMaskPath(segmentPath),
                        classes,
                        imageSize);
                }
            }

            return new Dictionary<string, List<LabelingSegmentationObject>>(StringComparer.OrdinalIgnoreCase);
        }

        public static IReadOnlyDictionary<string, List<List<Point>>> LoadSegmentationPolygons(
            string segmentPath,
            IReadOnlyList<LabelClass> classes,
            Size imageSize)
        {
            return LoadSegmentationObjects(segmentPath, string.Empty, classes, imageSize)
                .ToDictionary(
                    group => group.Key,
                    group => group.Value.Select(segment => new List<Point>(segment.Points)).ToList(),
                    StringComparer.OrdinalIgnoreCase);
        }

        public static IReadOnlyDictionary<string, List<LabelingSegmentationObject>> LoadSegmentationObjects(
            string segmentPath,
            IReadOnlyList<LabelClass> classes,
            Size imageSize)
            => LoadSegmentationObjects(segmentPath, ResolveSiblingMaskPath(segmentPath), classes, imageSize);

        public static IReadOnlyDictionary<string, List<LabelingSegmentationObject>> LoadSegmentationObjects(
            string segmentPath,
            string maskPath,
            IReadOnlyList<LabelClass> classes,
            Size imageSize)
        {
            if (string.IsNullOrWhiteSpace(segmentPath) || !File.Exists(segmentPath))
            {
                return new Dictionary<string, List<LabelingSegmentationObject>>(StringComparer.OrdinalIgnoreCase);
            }

            SegmentationAnnotationFile annotation;
            try
            {
                annotation = JsonConvert.DeserializeObject<SegmentationAnnotationFile>(File.ReadAllText(segmentPath));
            }
            catch (JsonException ex)
            {
                throw InvalidSegmentationSchema(segmentPath, "JSON cannot be parsed.", ex);
            }

            return LoadEditableRasterObjects(annotation, segmentPath, maskPath, classes, imageSize);
        }

        internal static IReadOnlyDictionary<string, List<LabelingSegmentationObject>> LoadEditableRasterObjects(
            SegmentationAnnotationFile annotation,
            string segmentPath,
            string maskPath,
            IReadOnlyList<LabelClass> classes,
            Size imageSize,
            byte[] classValues = null)
            => LoadSegmentationObjects(annotation, segmentPath, maskPath, classes, imageSize, restoreOccludedRaster: true, classValues: classValues);

        // Parsed-annotation callers use the class-index projection for training and statistics.
        internal static IReadOnlyDictionary<string, List<LabelingSegmentationObject>> LoadSegmentationObjects(
            SegmentationAnnotationFile annotation,
            string segmentPath,
            string maskPath,
            IReadOnlyList<LabelClass> classes,
            Size imageSize)
            => LoadSegmentationObjects(annotation, segmentPath, maskPath, classes, imageSize, restoreOccludedRaster: false);

        private static IReadOnlyDictionary<string, List<LabelingSegmentationObject>> LoadSegmentationObjects(
            SegmentationAnnotationFile annotation,
            string segmentPath,
            string maskPath,
            IReadOnlyList<LabelClass> classes,
            Size imageSize,
            bool restoreOccludedRaster,
            byte[] classValues = null)
        {
            var result = new Dictionary<string, List<LabelingSegmentationObject>>(StringComparer.OrdinalIgnoreCase);
            if (annotation == null)
            {
                throw InvalidSegmentationSchema(segmentPath, "The document root is null.");
            }

            if (annotation.Version < 1 || annotation.Version > CanonicalSchemaVersion)
            {
                throw InvalidSegmentationSchema(
                    segmentPath,
                    $"Schema version {annotation.Version} is not supported.");
            }

            if (annotation.Polygons == null)
            {
                throw InvalidSegmentationSchema(segmentPath, "The polygons collection is missing.");
            }

            Size targetSize;
            if (imageSize.Width > 0 && imageSize.Height > 0)
            {
                targetSize = imageSize;
            }
            else if (annotation.ImageWidth > 0 && annotation.ImageHeight > 0)
            {
                targetSize = new Size(annotation.ImageWidth, annotation.ImageHeight);
            }
            else
            {
                throw InvalidSegmentationSchema(segmentPath, "Image dimensions are missing or invalid.");
            }

            ValidateRasterPixelCountCoverage(annotation, targetSize, classes, segmentPath);
            byte[] maskClassValues = classValues;
            string maskFailureReason = string.Empty;
            bool maskLoaded;
            if (classValues == null)
            {
                maskLoaded = TryLoadMaskClassValues(maskPath, targetSize, out maskClassValues, out maskFailureReason);
            }
            else
            {
                maskLoaded = classValues.Length == (long)targetSize.Width * targetSize.Height;
                if (!maskLoaded)
                {
                    maskFailureReason = "The decoded class mask does not match the image dimensions.";
                }
            }

            for (int recordIndex = 0; recordIndex < annotation.Polygons.Count; recordIndex++)
            {
                SegmentationPolygonRecord record = annotation.Polygons[recordIndex];
                if (record == null)
                {
                    throw InvalidSegmentationRecord(segmentPath, recordIndex, "The record is null.");
                }

                if (record.ClassIndex < 0 || classes?.Count > 0 && record.ClassIndex >= classes.Count)
                {
                    throw InvalidSegmentationRecord(segmentPath, recordIndex, "The class index is outside the active class catalog.");
                }

                string className = ResolveClassName(record, classes);
                if (string.IsNullOrWhiteSpace(className))
                {
                    throw InvalidSegmentationRecord(segmentPath, recordIndex, "The class name cannot be resolved.");
                }

                if (!string.IsNullOrWhiteSpace(record.GeometryType)
                    && !string.Equals(record.GeometryType, PolygonGeometryType, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(record.GeometryType, RasterMaskGeometryType, StringComparison.OrdinalIgnoreCase))
                {
                    throw InvalidSegmentationRecord(segmentPath, recordIndex, "The geometry type is not supported.");
                }

                if (record.Points == null || record.Points.Any(point => point == null))
                {
                    throw InvalidSegmentationRecord(segmentPath, recordIndex, "The points collection is missing or contains null points.");
                }

                List<Point> points = SegmentationGeometry.NormalizePolygon(
                    record.Points.Select(point => new Point(point.X, point.Y)),
                    targetSize,
                    minimumDistance: 1);
                if (points.Count < 3)
                {
                    throw InvalidSegmentationRecord(segmentPath, recordIndex, "The geometry has fewer than three valid points.");
                }

                var cutouts = new List<List<Point>>();
                foreach (List<SegmentationPointRecord> cutoutRecord in record.Cutouts ?? new List<List<SegmentationPointRecord>>())
                {
                    if (cutoutRecord == null || cutoutRecord.Any(point => point == null))
                    {
                        throw InvalidSegmentationRecord(segmentPath, recordIndex, "A cutout is null or contains null points.");
                    }

                    List<Point> cutout = SegmentationGeometry.NormalizePolygon(
                        cutoutRecord.Select(point => new Point(point.X, point.Y)),
                        targetSize,
                        minimumDistance: 1);
                    if (cutout.Count < 3)
                    {
                        throw InvalidSegmentationRecord(segmentPath, recordIndex, "A cutout has fewer than three valid points.");
                    }

                    cutouts.Add(cutout);
                }

                if (!result.ContainsKey(className))
                {
                    result.Add(className, new List<LabelingSegmentationObject>());
                }

                LabelClass classItem = ResolveClassItem(className, classes);
                bool isExplicitRaster = string.Equals(
                    record.GeometryType,
                    RasterMaskGeometryType,
                    StringComparison.OrdinalIgnoreCase);
                if (isExplicitRaster && !maskLoaded)
                {
                    throw InvalidSegmentationRecord(
                        segmentPath,
                        recordIndex,
                        "The explicit raster mask is unavailable or invalid: " + maskFailureReason);
                }

                if ((record.RasterExclusionRuns != null || record.RasterInclusionRuns != null)
                    && (!isExplicitRaster || annotation.Version != CanonicalSchemaVersion
                        || annotation.ImageWidth != targetSize.Width || annotation.ImageHeight != targetSize.Height))
                {
                    throw InvalidSegmentationRecord(segmentPath, recordIndex, "Raster runs require the canonical raster geometry and matching image dimensions.");
                }

                if (record.RasterExclusionRuns != null
                    && !ValidateRasterRuns(record, record.RasterExclusionRuns, points, targetSize, maskClassValues, insideBounds: true))
                {
                    throw InvalidSegmentationRecord(segmentPath, recordIndex, "Raster exclusion runs do not match the class mask and record bounds.");
                }

                if (record.RasterInclusionRuns != null
                    && !ValidateRasterRuns(record, record.RasterInclusionRuns, points, targetSize, maskClassValues, insideBounds: false))
                {
                    throw InvalidSegmentationRecord(segmentPath, recordIndex, "Raster inclusion runs do not match the class mask outside the record bounds.");
                }

                if (record.RasterOcclusionRuns != null
                    && !ValidateRasterOcclusionRuns(annotation, record, points, targetSize, maskClassValues, classes?.Count ?? 0))
                {
                    throw InvalidSegmentationRecord(segmentPath, recordIndex, "Raster occlusion runs do not match later classes in the class mask.");
                }

                bool rasterBuilt = TryBuildRasterMaskSegment(record, points, classItem, targetSize, maskClassValues,
                    out LabelingSegmentationObject rasterSegment, out int pixelCount, restoreOccludedRaster);
                if (record.RasterPixelCount.HasValue)
                {
                    // Training uses the class-index projection, so its decoded mask omits covered pixels.
                    int omitted = restoreOccludedRaster ? 0 : CountRasterRunPixels(record.RasterOcclusionRuns);
                    if (record.RasterPixelCount.Value != pixelCount + omitted)
                    {
                        throw InvalidSegmentationRecord(segmentPath, recordIndex, "Raster pixel count does not match its restored foreground.");
                    }
                }

                if (rasterBuilt)
                {
                    ApplyCanonicalMetadata(rasterSegment, record, recordIndex);
                    result[className].Add(rasterSegment);
                    continue;
                }

                if (!restoreOccludedRaster && record.RasterOcclusionRuns != null)
                {
                    continue;
                }

                if (record.RasterExclusionRuns != null)
                {
                    throw InvalidSegmentationRecord(segmentPath, recordIndex, "Raster exclusion runs leave no pixels for the declared object.");
                }

                if (isExplicitRaster)
                {
                    // A later class can legitimately occlude every pixel of an earlier
                    // raster component in the composited class-index PNG.  The JSON
                    // record is still useful provenance, but it cannot be reopened as
                    // an editable object because no pixels remain for its class.  Do not
                    // turn that valid overlap into a whole-file read failure; retain
                    // fail-closed behavior when the declared region is entirely empty.
                    if (HasAnyNonBackgroundPixelInsideBounds(points, targetSize, maskClassValues))
                    {
                        continue;
                    }

                    throw InvalidSegmentationRecord(
                        segmentPath,
                        recordIndex,
                        "The explicit raster mask has no matching class pixels inside its declared geometry.");
                }

                var segment = new LabelingSegmentationObject(points, classItem)
                {
                    ClassName = className
                };
                ApplyCanonicalMetadata(segment, record, recordIndex);
                foreach (List<Point> cutout in cutouts)
                {
                    segment.CutoutPolygons.Add(cutout);
                }

                result[className].Add(segment);
            }

            return result;
        }

        private static void ValidateRasterPixelCountCoverage(
            SegmentationAnnotationFile annotation,
            Size size,
            IReadOnlyList<LabelClass> classes,
            string segmentPath)
        {
            if (!annotation.Polygons.Any(record => record?.RasterPixelCount != null))
            {
                return;
            }

            long area = (long)size.Width * size.Height;
            var classIndices = new HashSet<int>();
            for (int i = 0; i < annotation.Polygons.Count; i++)
            {
                SegmentationPolygonRecord record = annotation.Polygons[i];
                if (record?.RasterPixelCount == null || record.RasterPixelCount.Value <= 0 || record.RasterPixelCount.Value > area
                    || !string.Equals(record.GeometryType, RasterMaskGeometryType, StringComparison.OrdinalIgnoreCase)
                    || record.ClassIndex < 0 || record.ClassIndex >= 255
                    || (classes?.Count > 0 && (record.ClassIndex >= classes.Count
                        || !string.Equals(record.ClassName, classes[record.ClassIndex]?.Text, StringComparison.OrdinalIgnoreCase))))
                {
                    throw InvalidSegmentationRecord(segmentPath, i, "Raster pixel counts require every record to have valid raster geometry, class, and count.");
                }

                classIndices.Add(record.ClassIndex);
            }

            if (annotation.Version != CanonicalSchemaVersion || annotation.ImageWidth != size.Width
                || annotation.ImageHeight != size.Height || classIndices.Count < 2)
            {
                throw InvalidSegmentationSchema(segmentPath, "Raster pixel counts require a canonical mask with matching dimensions and multiple classes.");
            }
        }

        private static bool HasAnyNonBackgroundPixelInsideBounds(
            IReadOnlyList<Point> points,
            Size imageSize,
            byte[] maskClassValues)
        {
            if (points == null || maskClassValues == null || maskClassValues.Length != imageSize.Width * imageSize.Height)
            {
                return false;
            }

            Rectangle bounds = Rectangle.Intersect(
                SegmentationGeometry.GetBounds(points),
                new Rectangle(Point.Empty, imageSize));
            if (bounds.IsEmpty)
            {
                return false;
            }

            for (int y = bounds.Top; y < bounds.Bottom; y++)
            {
                int rowOffset = y * imageSize.Width;
                for (int x = bounds.Left; x < bounds.Right; x++)
                {
                    if (maskClassValues[rowOffset + x] != 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static InvalidDataException InvalidSegmentationSchema(
            string segmentPath,
            string reason,
            Exception innerException = null)
            => new InvalidDataException(
                $"Invalid segmentation annotation '{segmentPath}': {reason}",
                innerException);

        private static InvalidDataException InvalidSegmentationRecord(
            string segmentPath,
            int recordIndex,
            string reason)
            => InvalidSegmentationSchema(segmentPath, $"Record {recordIndex}: {reason}");

        // Kept internal so dry-run audits use the same legacy-mask compatibility rule as reopening and training export.
        internal static bool IsLegacyRasterMaskCandidate(SegmentationPolygonRecord record, Size imageSize)
        {
            if (record == null
                || imageSize.Width <= 0
                || imageSize.Height <= 0
                || !string.IsNullOrWhiteSpace(record.GeometryType)
                || record.RasterExclusionRuns != null
                || record.RasterInclusionRuns != null
                || record.RasterOcclusionRuns != null
                || record.RasterPixelCount != null
                || (record.Cutouts != null && record.Cutouts.Count > 0)
                || record.Points == null)
            {
                return false;
            }

            List<Point> points = SegmentationGeometry.NormalizePolygon(
                record.Points.Select(point => new Point(point.X, point.Y)),
                imageSize,
                minimumDistance: 1);
            return IsAxisAlignedRectangle(points);
        }

        internal static bool TryBuildLegacyRasterMaskSegment(
            SegmentationPolygonRecord record,
            string maskPath,
            IReadOnlyList<LabelClass> classes,
            Size imageSize,
            out LabelingSegmentationObject segment)
        {
            segment = null;
            if (!IsLegacyRasterMaskCandidate(record, imageSize)
                || !TryLoadMaskClassValues(maskPath, imageSize, out byte[] maskClassValues))
            {
                return false;
            }

            string className = ResolveClassName(record, classes);
            if (string.IsNullOrWhiteSpace(className))
            {
                return false;
            }

            List<Point> points = SegmentationGeometry.NormalizePolygon(
                record.Points.Select(point => new Point(point.X, point.Y)),
                imageSize,
                minimumDistance: 1);
            bool built = TryBuildRasterMaskSegment(
                record,
                points,
                ResolveClassItem(className, classes),
                imageSize,
                maskClassValues,
                out segment,
                out _);
            if (built)
            {
                ApplyCanonicalMetadata(segment, record, 0);
            }

            return built;
        }

        public static IReadOnlyList<SegmentationPolygonRecord> BuildPolygonRecords(
            IReadOnlyDictionary<string, List<LabelingSegmentationObject>> segmentsByClass,
            IReadOnlyList<LabelClass> classes,
            Size imageSize)
            => BuildPolygonRecords(segmentsByClass, classes, imageSize, null);

        private static IReadOnlyList<SegmentationPolygonRecord> BuildPolygonRecords(
            IReadOnlyDictionary<string, List<LabelingSegmentationObject>> segmentsByClass,
            IReadOnlyList<LabelClass> classes,
            Size imageSize,
            Dictionary<SegmentationPolygonRecord, RasterRecordSource> overlappingRasterSources)
        {
            var records = new List<SegmentationPolygonRecord>();
            if (segmentsByClass == null || classes == null || imageSize.Width <= 0 || imageSize.Height <= 0)
            {
                return records;
            }

            var splitRecords = new HashSet<SegmentationPolygonRecord>();
            for (int classIndex = 0; classIndex < classes.Count; classIndex++)
            {
                string className = classes[classIndex]?.Text ?? "";
                if (string.IsNullOrWhiteSpace(className) || !segmentsByClass.TryGetValue(className, out List<LabelingSegmentationObject> segments))
                {
                    continue;
                }

                bool sharedClassValues = overlappingRasterSources != null
                    && segments.Where(item => item != null).Skip(1).Any();
                foreach (LabelingSegmentationObject segment in segments.Where(item => item != null))
                {
                    string objectId = EnsureObjectId(segment);
                    if (segment.IsRasterMask)
                    {
                        var rasterRecords = BuildRasterMaskPolygonRecords(
                            segment, classIndex, className, imageSize, objectId, sharedClassValues, overlappingRasterSources);
                        records.AddRange(rasterRecords);
                        splitRecords.UnionWith(rasterRecords.Skip(1));

                        continue;
                    }

                    List<Point> points = SegmentationGeometry.NormalizePolygon(segment.Points, imageSize);
                    if (points.Count < 3)
                    {
                        continue;
                    }

                    records.Add(new SegmentationPolygonRecord
                    {
                        ClassIndex = classIndex,
                        ClassName = className,
                        GeometryType = PolygonGeometryType,
                        ObjectId = objectId,
                        ComponentIndex = segment.ComponentIndex,
                        ZOrder = segment.ZOrder,
                        LastStructuralOperation = segment.LastStructuralOperation ?? string.Empty,
                        Points = points.Select(point => new SegmentationPointRecord { X = point.X, Y = point.Y }).ToList(),
                        Cutouts = NormalizeCutouts(segment.CutoutPolygons, imageSize)
                            .Select(cutout => cutout.Select(point => new SegmentationPointRecord { X = point.X, Y = point.Y }).ToList())
                            .ToList()
                    });
                }
            }

            AssignComponentIndices(records, splitRecords);
            return records;
        }

        private static void AssignComponentIndices(
            List<SegmentationPolygonRecord> records,
            HashSet<SegmentationPolygonRecord> splitRecords)
        {
            foreach (var group in records.GroupBy(record => record.ObjectId.Trim(), StringComparer.Ordinal))
            {
                if (group.Count() == 1)
                {
                    SegmentationPolygonRecord record = group.First();
                    record.ComponentIndex = Math.Max(0, record.ComponentIndex);
                    continue;
                }

                var reserved = new HashSet<int>();
                foreach (SegmentationPolygonRecord record in group)
                {
                    if (!splitRecords.Contains(record) && record.ComponentIndex >= 0
                        && !reserved.Add(record.ComponentIndex))
                    {
                        record.ComponentIndex = -1;
                    }
                }

                // Allocate in source component order without changing the serialized record order.
                long nextIndex = 0;
                foreach (SegmentationPolygonRecord record in group.OrderBy(item => item.ComponentIndex))
                {
                    if (record.ComponentIndex >= 0 && !splitRecords.Contains(record))
                    {
                        continue;
                    }

                    while (nextIndex <= int.MaxValue && reserved.Contains((int)nextIndex))
                    {
                        nextIndex++;
                    }

                    if (nextIndex > int.MaxValue)
                    {
                        throw new InvalidDataException("The segmentation object has no available component index.");
                    }

                    record.ComponentIndex = (int)nextIndex++;
                }
            }
        }

        private static IReadOnlyList<SegmentationPolygonRecord> BuildRasterMaskPolygonRecords(
            LabelingSegmentationObject segment,
            int classIndex,
            string className,
            Size imageSize,
            string objectId,
            bool sharedClassValues,
            Dictionary<SegmentationPolygonRecord, RasterRecordSource> rasterSources)
        {
            Rectangle bounds = segment?.Bounds ?? Rectangle.Empty;
            if (bounds.IsEmpty)
            {
                return Array.Empty<SegmentationPolygonRecord>();
            }

            List<SegmentationGeometry.SegmentationMaskRegion> regions = RasterMaskPolygonService.BuildRegions(
                segment.MaskData,
                segment.MaskSize,
                imageSize,
                bounds,
                preserveDiagonalRuns: true,
                collectOwnership: rasterSources != null,
                out RasterMaskPolygonService.RegionOwnership ownership,
                out List<Rectangle> unrepresentedSpans).ToList();
            if (regions.Count == 0)
            {
                List<Point> fallback = SegmentationGeometry.RectangleToPolygon(bounds, imageSize);
                if (fallback.Count < 3)
                {
                    if (rasterSources != null && segment.MaskSize == imageSize && Array.Exists(segment.MaskData, pixel => pixel != 0))
                    {
                        throw new InvalidDataException("The raster mask has foreground but cannot be saved as a canonical segmentation record.");
                    }

                    return Array.Empty<SegmentationPolygonRecord>();
                }

                regions.Add(new SegmentationGeometry.SegmentationMaskRegion { Points = fallback });
            }

            List<SegmentationGeometry.SegmentationMaskRegion> validRegions = regions
                .Where(region => region?.Points?.Count >= 3)
                .ToList();
            var records = new List<SegmentationPolygonRecord>(validRegions.Count);
            foreach (SegmentationGeometry.SegmentationMaskRegion region in validRegions)
            {
                var record = new SegmentationPolygonRecord
                {
                    ClassIndex = classIndex,
                    ClassName = className,
                    GeometryType = RasterMaskGeometryType,
                    ObjectId = objectId,
                    ComponentIndex = segment.ComponentIndex,
                    ZOrder = segment.ZOrder,
                    LastStructuralOperation = segment.LastStructuralOperation ?? string.Empty,
                    Points = region.Points
                        .Select(point => new SegmentationPointRecord { X = point.X, Y = point.Y })
                        .ToList(),
                    Cutouts = NormalizeCutouts(region.Cutouts, imageSize)
                        .Select(cutout => cutout.Select(point => new SegmentationPointRecord { X = point.X, Y = point.Y }).ToList())
                        .ToList()
                };
                records.Add(record);
                RasterMaskPolygonService.RegionOwnership componentOwnership = ownership?.Regions.Contains(region) == true
                    ? ownership
                    : null;
                if (rasterSources != null)
                {
                    rasterSources.Add(record, new RasterRecordSource(segment, region, componentOwnership,
                        TrackExclusions: sharedClassValues || componentOwnership != null));
                }
            }

            if (unrepresentedSpans?.Count > 0 && records.Count > 0)
            {
                AssignUnrepresentedPixels(segment, imageSize, records, validRegions, unrepresentedSpans, rasterSources);
            }

            return records;
        }

        private static void AssignUnrepresentedPixels(
            LabelingSegmentationObject segment,
            Size size,
            List<SegmentationPolygonRecord> records,
            List<SegmentationGeometry.SegmentationMaskRegion> regions,
            List<Rectangle> spans,
            Dictionary<SegmentationPolygonRecord, RasterRecordSource> sources)
        {
            Rectangle[] bounds = records.Select(record => SegmentationGeometry.GetBounds(
                SegmentationGeometry.NormalizePolygon(
                    record.Points.Select(point => new Point(point.X, point.Y)), size, minimumDistance: 1))).ToArray();
            var duplicateOffsets = new HashSet<int>[records.Count];
            List<int> outsideOffsets = null;
            foreach (Rectangle span in spans)
            {
                int rowOffset = span.Top * size.Width;
                for (int x = span.Left; x < span.Right; x++)
                {
                    int offset = rowOffset + x;
                    if (segment.MaskData[offset] == 0)
                    {
                        continue;
                    }

                    // Matching bounds are considered in existing record order.
                    int owner = -1;
                    for (int recordIndex = 0; recordIndex < bounds.Length; recordIndex++)
                    {
                        if (!bounds[recordIndex].Contains(x, span.Top))
                        {
                            continue;
                        }

                        if (owner < 0)
                        {
                            owner = recordIndex;
                        }
                        else
                        {
                            (duplicateOffsets[recordIndex] ??= new HashSet<int>()).Add(offset);
                        }
                    }

                    if (owner < 0)
                    {
                        (outsideOffsets ??= new List<int>()).Add(offset);
                    }
                }
            }

            for (int i = 0; i < records.Count; i++)
            {
                List<int> inclusionOffsets = i == 0 ? outsideOffsets : null;
                if (inclusionOffsets == null && duplicateOffsets[i] == null)
                {
                    continue;
                }

                SegmentationPolygonRecord record = records[i];
                if (!sources.TryGetValue(record, out RasterRecordSource source))
                {
                    source = new RasterRecordSource(segment, regions[i], null, TrackExclusions: false);
                }

                sources[record] = source with { OutsideOffsets = inclusionOffsets, DuplicateOffsets = duplicateOffsets[i] };
            }
        }

        private static string EnsureObjectId(LabelingSegmentationObject segment)
        {
            if (segment == null)
            {
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(segment.ObjectId))
            {
                segment.ObjectId = Guid.NewGuid().ToString("N");
            }

            return segment.ObjectId;
        }

        private static void ApplyCanonicalMetadata(
            LabelingSegmentationObject segment,
            SegmentationPolygonRecord record,
            int recordIndex)
        {
            if (segment == null)
            {
                return;
            }

            segment.ObjectId = string.IsNullOrWhiteSpace(record?.ObjectId)
                ? $"legacy-{Math.Max(0, recordIndex):D6}"
                : record.ObjectId.Trim();
            segment.ComponentIndex = (record?.ComponentIndex ?? -1) >= 0
                ? record.ComponentIndex
                : 0;
            segment.ZOrder = record?.ZOrder ?? 0;
            segment.LastStructuralOperation = record?.LastStructuralOperation ?? string.Empty;
        }

        internal static bool ValidateRasterRuns(
            SegmentationPolygonRecord record,
            List<int> runs,
            IReadOnlyList<Point> points,
            Size size,
            byte[] classValues,
            bool insideBounds)
            => ValidateRasterRuns(record, runs, points, size, classValues, insideBounds, occludingClasses: null);

        internal static bool ValidateRasterOcclusionRuns(
            SegmentationAnnotationFile annotation,
            SegmentationPolygonRecord record,
            IReadOnlyList<Point> points,
            Size size,
            byte[] classValues,
            int classCount)
        {
            if (annotation?.Version != CanonicalSchemaVersion || annotation.ImageWidth != size.Width || annotation.ImageHeight != size.Height
                || annotation.Polygons == null || points == null || points.Count < 3
                || record == null || record.ClassIndex < 0 || (classCount > 0 && record.ClassIndex >= classCount)
                || !string.Equals(record.GeometryType, RasterMaskGeometryType, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var occludingClasses = new HashSet<int>(annotation.Polygons
                .Where(candidate => candidate != null && candidate.ClassIndex > record.ClassIndex
                    && (classCount <= 0 || candidate.ClassIndex < classCount))
                .Select(candidate => Math.Min(candidate.ClassIndex, 254) + 1));
            return ValidateRasterRuns(record, record.RasterOcclusionRuns, points, size, classValues, insideBounds: null, occludingClasses: occludingClasses);
        }

        private static bool ValidateRasterRuns(
            SegmentationPolygonRecord record,
            List<int> runs,
            IReadOnlyList<Point> points,
            Size size,
            byte[] classValues,
            bool? insideBounds,
            IReadOnlySet<int> occludingClasses)
        {
            if (runs == null || runs.Count == 0 || runs.Count % 2 != 0 || size.Width <= 0 || size.Height <= 0
                || classValues == null || classValues.Length != (long)size.Width * size.Height)
            {
                return false;
            }

            Rectangle bounds = Rectangle.Intersect(SegmentationGeometry.GetBounds(points), new Rectangle(Point.Empty, size));
            int classValue = Math.Min(record.ClassIndex, 254) + 1;
            int previousEnd = 0;
            for (int i = 0; i < runs.Count; i += 2)
            {
                int offset = runs[i];
                int length = runs[i + 1];
                long end = (long)offset + length;
                if (offset < previousEnd || length <= 0 || end > classValues.Length)
                {
                    return false;
                }

                int x = offset % size.Width;
                int y = offset / size.Width;
                long right = (long)x + length;
                if (right > size.Width)
                {
                    return false;
                }

                bool rowInBounds = y >= bounds.Top && y < bounds.Bottom;
                bool isInside = rowInBounds && x >= bounds.Left && right <= bounds.Right;
                bool intersects = rowInBounds && x < bounds.Right && right > bounds.Left;
                if (insideBounds == true ? !isInside : intersects && (insideBounds == false || !isInside))
                {
                    return false;
                }

                for (int index = offset; index < end; index++)
                {
                    int value = classValues[index];
                    if (occludingClasses == null ? value != classValue : value <= classValue || !occludingClasses.Contains(value))
                    {
                        return false;
                    }
                }

                previousEnd = (int)end;
            }

            return true;
        }

        private static bool TryBuildRasterMaskSegment(
            SegmentationPolygonRecord record,
            IReadOnlyList<Point> points,
            LabelClass classItem,
            Size imageSize,
            byte[] maskClassValues,
            out LabelingSegmentationObject segment,
            out int pixelCount,
            bool restoreOccludedRaster = false)
        {
            segment = null;
            pixelCount = 0;
            bool isExplicitRaster = string.Equals(record?.GeometryType, RasterMaskGeometryType, StringComparison.OrdinalIgnoreCase);
            bool isLegacyRasterCandidate = string.IsNullOrWhiteSpace(record?.GeometryType)
                && (record?.Cutouts == null || record.Cutouts.Count == 0)
                && IsAxisAlignedRectangle(points);
            if ((!isExplicitRaster && !isLegacyRasterCandidate)
                || maskClassValues == null
                || maskClassValues.Length != imageSize.Width * imageSize.Height)
            {
                return false;
            }

            Rectangle bounds = Rectangle.Intersect(
                SegmentationGeometry.GetBounds(points),
                new Rectangle(Point.Empty, imageSize));
            if (bounds.IsEmpty)
            {
                return false;
            }

            int classValue = Math.Clamp((record?.ClassIndex ?? 0) + 1, 1, 255);
            var maskData = new byte[imageSize.Width * imageSize.Height];
            int left = imageSize.Width;
            int top = imageSize.Height;
            int right = -1;
            int bottom = -1;
            var exclusions = record?.RasterExclusionRuns;
            int run = 0;
            for (int y = bounds.Top; y < bounds.Bottom; y++)
            {
                int rowOffset = y * imageSize.Width;
                for (int x = bounds.Left; x < bounds.Right; x++)
                {
                    int index = rowOffset + x;
                    if (exclusions != null && run < exclusions.Count && index == exclusions[run])
                    {
                        x += exclusions[run + 1] - 1;
                        run += 2;
                        continue;
                    }

                    if (maskClassValues[index] != classValue)
                    {
                        continue;
                    }

                    maskData[index] = 255;
                    left = Math.Min(left, x);
                    top = Math.Min(top, y);
                    right = Math.Max(right, x);
                    bottom = Math.Max(bottom, y);
                    pixelCount++;
                }
            }

            for (int additionKind = 0; additionKind <= (restoreOccludedRaster ? 1 : 0); additionKind++)
            {
                List<int> additions = additionKind == 0 ? record?.RasterInclusionRuns : record?.RasterOcclusionRuns;
                if (additions == null)
                {
                    continue;
                }

                for (int i = 0; i < additions.Count; i += 2)
                {
                    int offset = additions[i];
                    int length = additions[i + 1];
                    Array.Fill(maskData, (byte)255, offset, length);
                    int x = offset % imageSize.Width;
                    int y = offset / imageSize.Width;
                    left = Math.Min(left, x);
                    top = Math.Min(top, y);
                    right = Math.Max(right, x + length - 1);
                    bottom = Math.Max(bottom, y);
                    pixelCount += length;
                }
            }

            if (pixelCount == 0)
            {
                return false;
            }

            Rectangle maskBounds = Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
            // Version 1 did not record geometry type. When its sibling class-index mask
            // exists, that mask is authoritative even when it is a solid rectangle;
            // otherwise adding another class can change the same label from polygon to mask.

            segment = new LabelingSegmentationObject
            {
                ClassItem = classItem,
                ClassName = classItem?.Text ?? record?.ClassName ?? string.Empty,
                MaskData = maskData,
                MaskSize = imageSize,
                MaskBounds = maskBounds
            };
            return true;
        }

        private static int CountRasterRunPixels(List<int> runs)
        {
            int count = 0;
            if (runs != null)
            {
                for (int index = 1; index < runs.Count; index += 2)
                {
                    count += runs[index];
                }
            }

            return count;
        }

        private static bool IsAxisAlignedRectangle(IReadOnlyList<Point> points)
        {
            if (points == null || points.Count != 4)
            {
                return false;
            }

            int left = points.Min(point => point.X);
            int right = points.Max(point => point.X);
            int top = points.Min(point => point.Y);
            int bottom = points.Max(point => point.Y);
            var corners = new HashSet<Point>(points);
            return left < right
                && top < bottom
                && corners.SetEquals(new[]
                {
                    new Point(left, top),
                    new Point(right, top),
                    new Point(right, bottom),
                    new Point(left, bottom)
                });
        }

        private static bool TryLoadMaskClassValues(string maskPath, Size imageSize, out byte[] classValues)
            => TryLoadMaskClassValues(maskPath, imageSize, out classValues, out _);

        private static bool TryLoadMaskClassValues(
            string maskPath,
            Size imageSize,
            out byte[] classValues,
            out string failureReason)
        {
            classValues = null;
            failureReason = string.Empty;
            if (string.IsNullOrWhiteSpace(maskPath) || !File.Exists(maskPath))
            {
                failureReason = "the sibling mask file does not exist";
                return false;
            }

            if (imageSize.Width <= 0 || imageSize.Height <= 0)
            {
                failureReason = "the target image dimensions are invalid";
                return false;
            }

            try
            {
                using var source = AppImageLoader.LoadBitmap(maskPath);
                if (source.Size != imageSize)
                {
                    failureReason = "the mask dimensions do not match the image";
                    return false;
                }

                Rectangle bounds = new Rectangle(Point.Empty, imageSize);
                using Bitmap normalized = source.Clone(bounds, PixelFormat.Format24bppRgb);
                BitmapData bitmapData = normalized.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    int stride = Math.Abs(bitmapData.Stride);
                    var pixels = new byte[stride * imageSize.Height];
                    Marshal.Copy(bitmapData.Scan0, pixels, 0, pixels.Length);
                    classValues = new byte[imageSize.Width * imageSize.Height];
                    for (int y = 0; y < imageSize.Height; y++)
                    {
                        int sourceRow = bitmapData.Stride >= 0 ? y : imageSize.Height - 1 - y;
                        int sourceOffset = sourceRow * stride;
                        int targetOffset = y * imageSize.Width;
                        for (int x = 0; x < imageSize.Width; x++)
                        {
                            int pixelOffset = sourceOffset + (x * 3);
                            byte blue = pixels[pixelOffset];
                            if (pixels[pixelOffset + 1] != blue || pixels[pixelOffset + 2] != blue)
                            {
                                classValues = null;
                                failureReason = "the mask contains non-grayscale pixels";
                                return false;
                            }

                            classValues[targetOffset + x] = blue;
                        }
                    }
                }
                finally
                {
                    normalized.UnlockBits(bitmapData);
                }

                return true;
            }
            catch (ArgumentException ex)
            {
                failureReason = ex.Message;
                return false;
            }
            catch (ExternalException ex)
            {
                failureReason = ex.Message;
                return false;
            }
            catch (IOException ex)
            {
                failureReason = ex.Message;
                return false;
            }
            catch (UnauthorizedAccessException ex)
            {
                failureReason = ex.Message;
                return false;
            }
        }

        private static string ResolveSiblingMaskPath(string segmentPath)
        {
            DirectoryInfo segmentDirectory = Directory.GetParent(segmentPath ?? string.Empty);
            if (segmentDirectory == null
                || !string.Equals(segmentDirectory.Name, "segments", StringComparison.OrdinalIgnoreCase)
                || segmentDirectory.Parent == null)
            {
                return string.Empty;
            }

            string fileStem = Path.GetFileNameWithoutExtension(segmentPath);
            return string.IsNullOrWhiteSpace(fileStem)
                ? string.Empty
                : Path.Combine(segmentDirectory.Parent.FullName, "masks", $"{fileStem}.png");
        }

        public static IEnumerable<string> GetCandidateSegmentPaths(string imagePath, LabelingProjectData data)
        {
            if (string.IsNullOrWhiteSpace(imagePath))
            {
                yield break;
            }

            string fileStem = Path.GetFileNameWithoutExtension(imagePath);
            if (string.IsNullOrWhiteSpace(fileStem))
            {
                yield break;
            }

            var emittedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (data != null)
            {
                data.NormalizeOutputPaths();
                string outputRootPath = data.OutputRootPath;
                if (!string.IsNullOrWhiteSpace(outputRootPath))
                {
                    foreach (string mode in DatasetModes)
                    {
                        string datasetSegmentPath = Path.Combine(outputRootPath, "data", mode, "segments", $"{fileStem}.json");
                        if (emittedPaths.Add(datasetSegmentPath))
                        {
                            yield return datasetSegmentPath;
                        }
                    }

                    if (IsPathUnderDirectory(imagePath, outputRootPath))
                    {
                        string outputSiblingSegmentPath = ResolveSiblingSegmentPath(imagePath, fileStem);
                        if (!string.IsNullOrWhiteSpace(outputSiblingSegmentPath) && emittedPaths.Add(outputSiblingSegmentPath))
                        {
                            yield return outputSiblingSegmentPath;
                        }

                        string outputSidecarSegmentPath = Path.Combine(Path.GetDirectoryName(imagePath) ?? string.Empty, $"{fileStem}.segments.json");
                        if (!string.IsNullOrWhiteSpace(outputSidecarSegmentPath) && emittedPaths.Add(outputSidecarSegmentPath))
                        {
                            yield return outputSidecarSegmentPath;
                        }
                    }

                    yield break;
                }
            }

            string siblingSegmentPath = ResolveSiblingSegmentPath(imagePath, fileStem);
            if (!string.IsNullOrWhiteSpace(siblingSegmentPath) && emittedPaths.Add(siblingSegmentPath))
            {
                yield return siblingSegmentPath;
            }

            string sidecarSegmentPath = Path.Combine(Path.GetDirectoryName(imagePath) ?? string.Empty, $"{fileStem}.segments.json");
            if (!string.IsNullOrWhiteSpace(sidecarSegmentPath) && emittedPaths.Add(sidecarSegmentPath))
            {
                yield return sidecarSegmentPath;
            }
        }

        private static string ResolveSiblingSegmentPath(string imagePath, string fileStem)
        {
            DirectoryInfo imageDirectory = Directory.GetParent(imagePath);
            if (imageDirectory != null && string.Equals(imageDirectory.Name, "images", StringComparison.OrdinalIgnoreCase))
            {
                string siblingSegmentDirectory = Path.Combine(imageDirectory.Parent?.FullName ?? imageDirectory.FullName, "segments");
                return Path.Combine(siblingSegmentDirectory, $"{fileStem}.json");
            }

            return string.Empty;
        }

        private static bool IsPathUnderDirectory(string path, string rootDirectory)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(rootDirectory))
            {
                return false;
            }

            try
            {
                string fullPath = Path.GetFullPath(path);
                string fullRoot = Path.GetFullPath(rootDirectory);
                if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    && !fullRoot.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                {
                    fullRoot += Path.DirectorySeparatorChar;
                }

                return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (NotSupportedException)
            {
                return false;
            }
        }

        private static void SaveMask(string maskPath, Size imageSize, IReadOnlyList<SegmentationPolygonRecord> polygons)
        {
            using (var mask = new Bitmap(imageSize.Width, imageSize.Height, PixelFormat.Format24bppRgb))
            using (Graphics graphics = Graphics.FromImage(mask))
            {
                graphics.Clear(Color.Black);
                foreach (SegmentationPolygonRecord polygon in polygons)
                {
                    if (polygon.Points == null || polygon.Points.Count < 3)
                    {
                        continue;
                    }

                    int value = Math.Clamp(polygon.ClassIndex + 1, 1, 255);
                    using (var brush = new SolidBrush(Color.FromArgb(value, value, value)))
                    {
                        graphics.FillPolygon(brush, polygon.Points.Select(point => new Point(point.X, point.Y)).ToArray());
                    }

                    foreach (List<SegmentationPointRecord> cutout in polygon.Cutouts ?? new List<List<SegmentationPointRecord>>())
                    {
                        if (cutout == null || cutout.Count < 3)
                        {
                            continue;
                        }

                        using var eraseBrush = new SolidBrush(Color.Black);
                        graphics.FillPolygon(eraseBrush, cutout.Select(point => new Point(point.X, point.Y)).ToArray());
                    }
                }

                AnnotationFilePersistence.WriteAtomically(
                    maskPath,
                    temporaryPath =>
                    {
                        using var stream = new MemoryStream();
                        mask.Save(stream, ImageFormat.Png);
                        File.WriteAllBytes(temporaryPath, stream.ToArray());
                    });
            }
        }

        private static void SaveMask(
            string maskPath,
            Size imageSize,
            IReadOnlyDictionary<string, List<LabelingSegmentationObject>> segmentsByClass,
            IReadOnlyList<LabelClass> classes,
            IReadOnlyDictionary<SegmentationPolygonRecord, RasterRecordSource> overlappingRasterSources,
            IReadOnlySet<int> projectedClasses,
            bool writeRasterPixelCounts)
        {
            using (var mask = new Bitmap(imageSize.Width, imageSize.Height, PixelFormat.Format24bppRgb))
            {
                using (Graphics graphics = Graphics.FromImage(mask))
                {
                    graphics.Clear(Color.Black);
                }

                if (segmentsByClass != null && classes != null)
                {
                    for (int classIndex = 0; classIndex < classes.Count; classIndex++)
                    {
                        string className = classes[classIndex]?.Text ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(className)
                            || !segmentsByClass.TryGetValue(className, out List<LabelingSegmentationObject> segments))
                        {
                            continue;
                        }

                        int value = Math.Clamp(classIndex + 1, 1, 255);
                        Color classColor = Color.FromArgb(value, value, value);
                        foreach (LabelingSegmentationObject segment in segments.Where(item => item != null))
                        {
                            if (segment.IsRasterMask)
                            {
                                WriteRasterMask(mask, segment, imageSize, (byte)value);
                                continue;
                            }

                            using (Graphics graphics = Graphics.FromImage(mask))
                            using (var fillBrush = new SolidBrush(classColor))
                            {
                                if (segment.Points?.Count >= 3)
                                {
                                    graphics.FillPolygon(fillBrush, segment.Points.ToArray());
                                }

                                using var eraseBrush = new SolidBrush(Color.Black);
                                foreach (List<Point> cutout in segment.CutoutPolygons ?? new List<List<Point>>())
                                {
                                    if (cutout?.Count >= 3)
                                    {
                                        graphics.FillPolygon(eraseBrush, cutout.ToArray());
                                    }
                                }
                            }
                        }
                    }
                }

                RecordRasterRuns(mask, imageSize, overlappingRasterSources, projectedClasses, writeRasterPixelCounts);
                AnnotationFilePersistence.WriteAtomically(
                    maskPath,
                    temporaryPath =>
                    {
                        using var stream = new MemoryStream();
                        mask.Save(stream, ImageFormat.Png);
                        File.WriteAllBytes(temporaryPath, stream.ToArray());
                    });
            }
        }

        private static void RecordRasterRuns(
            Bitmap mask,
            Size size,
            IReadOnlyDictionary<SegmentationPolygonRecord, RasterRecordSource> rasterSources,
            IReadOnlySet<int> projectedClasses,
            bool writeRasterPixelCounts)
        {
            int highestClass = projectedClasses.Count > 1 ? projectedClasses.Max() : 0;
            if (!writeRasterPixelCounts && !rasterSources.Any(source => source.Value.TrackExclusions || source.Value.DuplicateOffsets != null
                || source.Value.OutsideOffsets != null || Math.Min(source.Key.ClassIndex, 254) + 1 < highestClass))
            {
                return;
            }

            Rectangle imageBounds = new Rectangle(Point.Empty, size);
            byte[] row = new byte[size.Width * 3];
            BitmapData data = mask.LockBits(imageBounds, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                foreach (var source in rasterSources)
                {
                    SegmentationPolygonRecord record = source.Key;
                    LabelingSegmentationObject segment = source.Value.Segment;
                    int classValue = Math.Min(record.ClassIndex, 254) + 1;
                    bool trackOcclusion = classValue < highestClass;
                    record.RasterInclusionRuns = BuildOutsideRasterRuns(
                        source.Value.OutsideOffsets, size, data, classValue, trackOcclusion ? projectedClasses : null,
                        out List<int> outsideOcclusion);
                    record.RasterOcclusionRuns = outsideOcclusion;
                    if (!writeRasterPixelCounts && !trackOcclusion && !source.Value.TrackExclusions && source.Value.DuplicateOffsets == null)
                    {
                        continue;
                    }

                    List<Point> points = SegmentationGeometry.NormalizePolygon(
                        record.Points.Select(point => new Point(point.X, point.Y)), size, minimumDistance: 1);
                    Rectangle bounds = Rectangle.Intersect(SegmentationGeometry.GetBounds(points), imageBounds);
                    List<int> exclusions = null;
                    List<int> insideOcclusion = null;
                    int originalPixelCount = source.Value.OutsideOffsets?.Count ?? 0;
                    int visiblePixelCount = CountRasterRunPixels(record.RasterInclusionRuns);
                    for (int y = bounds.Top; y < bounds.Bottom; y++)
                    {
                        int targetRow = data.Stride >= 0 ? y : size.Height - 1 - y;
                        IntPtr address = IntPtr.Add(data.Scan0, targetRow * Math.Abs(data.Stride) + bounds.Left * 3);
                        Marshal.Copy(address, row, 0, bounds.Width * 3);
                        List<RasterMaskPolygonService.RegionSpan> ownedSpans = null;
                        source.Value.Ownership?.Rows.TryGetValue(y, out ownedSpans);
                        int firstSpan = 0;
                        for (int x = bounds.Left; x < bounds.Right; x++)
                        {
                            int projected = row[(x - bounds.Left) * 3];
                            bool hasOwnClass = projected == classValue;
                            bool hasLaterClass = trackOcclusion && projected > classValue && projectedClasses.Contains(projected);
                            if (!writeRasterPixelCounts && !hasOwnClass && !hasLaterClass)
                            {
                                continue;
                            }

                            int offset = y * size.Width + x;
                            bool isOwnPixel = x < segment.MaskSize.Width && y < segment.MaskSize.Height
                                && segment.MaskData[y * segment.MaskSize.Width + x] != 0
                                && source.Value.DuplicateOffsets?.Contains(offset) != true
                                && !BelongsToOtherRegion(ownedSpans, x, source.Value.Region, ref firstSpan);
                            if (writeRasterPixelCounts && isOwnPixel)
                            {
                                originalPixelCount++;
                            }

                            if (hasOwnClass)
                            {
                                if (isOwnPixel)
                                {
                                    visiblePixelCount++;
                                }
                                else
                                {
                                    AppendRasterRunPixel(ref exclusions, offset, size.Width);
                                }
                            }
                            else if (hasLaterClass && isOwnPixel)
                            {
                                AppendRasterRunPixel(ref insideOcclusion, offset, size.Width);
                            }
                        }
                    }

                    record.RasterOcclusionRuns = MergeSortedRasterRuns(insideOcclusion, outsideOcclusion);
                    record.RasterExclusionRuns = visiblePixelCount > 0 || record.RasterOcclusionRuns != null ? exclusions : null;
                    if (writeRasterPixelCounts)
                    {
                        if (originalPixelCount <= 0 || originalPixelCount != visiblePixelCount + CountRasterRunPixels(record.RasterOcclusionRuns))
                        {
                            throw new InvalidDataException("The class-index mask cannot reproduce the raster record's source foreground.");
                        }

                        record.RasterPixelCount = originalPixelCount;
                    }
                }
            }
            finally
            {
                mask.UnlockBits(data);
            }
        }

        private static List<int> BuildOutsideRasterRuns(
            List<int> offsets,
            Size size,
            BitmapData bitmap,
            int classValue,
            IReadOnlySet<int> occludingClasses,
            out List<int> occlusionRuns)
        {
            occlusionRuns = null;
            if (offsets == null)
            {
                return null;
            }

            List<int> inclusions = null;
            foreach (int offset in offsets)
            {
                int x = offset % size.Width;
                int y = offset / size.Width;
                int bitmapRow = bitmap.Stride >= 0 ? y : size.Height - 1 - y;
                int byteOffset = bitmapRow * Math.Abs(bitmap.Stride) + x * 3;
                int projected = Marshal.ReadByte(bitmap.Scan0, byteOffset);
                if (projected == classValue)
                {
                    AppendRasterRunPixel(ref inclusions, offset, size.Width);
                }
                else if (projected > classValue && occludingClasses?.Contains(projected) == true)
                {
                    AppendRasterRunPixel(ref occlusionRuns, offset, size.Width);
                }
            }

            return inclusions;
        }

        private static void AppendRasterRunPixel(ref List<int> runs, int offset, int width)
        {
            if (runs != null && runs[^2] + runs[^1] == offset && runs[^2] / width == offset / width)
            {
                runs[^1]++;
                return;
            }

            runs ??= new List<int>();
            runs.Add(offset);
            runs.Add(1);
        }

        private static List<int> MergeSortedRasterRuns(List<int> inside, List<int> outside)
        {
            if (inside == null || outside == null)
            {
                return inside ?? outside;
            }

            var merged = new List<int>(inside.Count + outside.Count);
            int i = 0;
            int j = 0;
            while (i < inside.Count || j < outside.Count)
            {
                if (j == outside.Count || (i < inside.Count && inside[i] < outside[j]))
                {
                    merged.Add(inside[i]);
                    merged.Add(inside[i + 1]);
                    i += 2;
                }
                else
                {
                    merged.Add(outside[j]);
                    merged.Add(outside[j + 1]);
                    j += 2;
                }
            }

            return merged;
        }

        private static bool BelongsToOtherRegion(
            List<RasterMaskPolygonService.RegionSpan> spans,
            int x,
            SegmentationGeometry.SegmentationMaskRegion target,
            ref int firstSpan)
        {
            if (spans == null)
            {
                return false;
            }

            while (firstSpan < spans.Count && spans[firstSpan].Right <= x)
            {
                firstSpan++;
            }

            bool hasOtherOwner = false;
            for (int index = firstSpan; index < spans.Count && spans[index].Left <= x; index++)
            {
                if (spans[index].Right > x)
                {
                    if (ReferenceEquals(spans[index].Region, target))
                    {
                        return false;
                    }

                    hasOtherOwner = true;
                }
            }

            return hasOtherOwner;
        }

        private readonly record struct RasterRecordSource(
            LabelingSegmentationObject Segment,
            SegmentationGeometry.SegmentationMaskRegion Region,
            RasterMaskPolygonService.RegionOwnership Ownership,
            bool TrackExclusions,
            List<int> OutsideOffsets = null,
            HashSet<int> DuplicateOffsets = null);

        private static void WriteRasterMask(
            Bitmap target,
            LabelingSegmentationObject segment,
            Size imageSize,
            byte classValue)
        {
            Rectangle bounds = Rectangle.Intersect(
                segment.Bounds,
                new Rectangle(Point.Empty, imageSize));
            bounds = Rectangle.Intersect(bounds, new Rectangle(Point.Empty, segment.MaskSize));
            if (bounds.IsEmpty)
            {
                return;
            }

            byte[] classPixels = new byte[bounds.Width * 3];
            Array.Fill(classPixels, classValue);
            Rectangle targetBounds = new Rectangle(Point.Empty, imageSize);
            BitmapData bitmapData = target.LockBits(targetBounds, ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
            try
            {
                for (int y = bounds.Top; y < bounds.Bottom; y++)
                {
                    int sourceRowOffset = y * segment.MaskSize.Width;
                    int targetRow = bitmapData.Stride >= 0 ? y : imageSize.Height - 1 - y;
                    int x = bounds.Left;
                    while (x < bounds.Right)
                    {
                        while (x < bounds.Right && segment.MaskData[sourceRowOffset + x] == 0)
                        {
                            x++;
                        }

                        int runStart = x;
                        while (x < bounds.Right && segment.MaskData[sourceRowOffset + x] != 0)
                        {
                            x++;
                        }

                        int runLength = x - runStart;
                        if (runLength > 0)
                        {
                            IntPtr targetAddress = IntPtr.Add(
                                bitmapData.Scan0,
                                (targetRow * Math.Abs(bitmapData.Stride)) + (runStart * 3));
                            Marshal.Copy(classPixels, 0, targetAddress, runLength * 3);
                        }
                    }
                }
            }
            finally
            {
                target.UnlockBits(bitmapData);
            }
        }

        private static void SaveSegmentJson(
            string segmentPath,
            string imageName,
            Size imageSize,
            IReadOnlyList<SegmentationPolygonRecord> polygons)
        {
            var annotation = new SegmentationAnnotationFile
            {
                Version = CanonicalSchemaVersion,
                ImageName = imageName,
                ImageWidth = imageSize.Width,
                ImageHeight = imageSize.Height,
                Polygons = polygons.ToList()
            };

            AnnotationFilePersistence.WriteAtomically(
                segmentPath,
                temporaryPath => File.WriteAllText(
                    temporaryPath,
                    JsonConvert.SerializeObject(annotation, Formatting.Indented)));
        }

        private static string ResolveClassName(SegmentationPolygonRecord record, IReadOnlyList<LabelClass> classes)
        {
            if (!string.IsNullOrWhiteSpace(record.ClassName))
            {
                return record.ClassName;
            }

            return record.ClassIndex >= 0 && classes != null && record.ClassIndex < classes.Count
                ? classes[record.ClassIndex]?.Text ?? string.Empty
                : string.Empty;
        }

        private static LabelClass ResolveClassItem(string className, IReadOnlyList<LabelClass> classes)
        {
            return classes?.FirstOrDefault(item => string.Equals(item?.Text, className, StringComparison.OrdinalIgnoreCase))
                ?? new LabelClass { Text = className, DrawColor = Color.LimeGreen };
        }

        private static IReadOnlyList<List<Point>> NormalizeCutouts(IEnumerable<IEnumerable<Point>> cutouts, Size imageSize)
        {
            return (cutouts ?? Enumerable.Empty<IEnumerable<Point>>())
                .Select(cutout => SegmentationGeometry.NormalizePolygon(cutout, imageSize, minimumDistance: 1, simplificationTolerance: 0.75D))
                .Where(cutout => cutout.Count >= 3)
                .ToList();
        }

        private static void DeleteSegmentationFiles(string maskPath, string segmentPath)
        {
            if (File.Exists(maskPath))
            {
                AnnotationFilePersistence.Delete(maskPath);
            }

            if (File.Exists(segmentPath))
            {
                AnnotationFilePersistence.Delete(segmentPath);
            }
        }
    }

    public sealed class SegmentationAnnotationFile
    {
        public int Version { get; set; } = 1;
        public string ImageName { get; set; } = "";
        public int ImageWidth { get; set; }
        public int ImageHeight { get; set; }
        public List<SegmentationPolygonRecord> Polygons { get; set; } = new List<SegmentationPolygonRecord>();
    }

    public sealed class SegmentationPolygonRecord
    {
        public int ClassIndex { get; set; }
        public string ClassName { get; set; } = "";
        public string GeometryType { get; set; } = "";
        public string ObjectId { get; set; } = "";
        public int ComponentIndex { get; set; } = -1;
        public int ZOrder { get; set; }
        public string LastStructuralOperation { get; set; } = "";
        // Pairs of row-major pixel offset and length excluded from this object's class mask.
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public List<int> RasterExclusionRuns { get; set; }
        // Same-class PNG pixels outside the contour bounds, stored as offset/length pairs.
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public List<int> RasterInclusionRuns { get; set; }
        // Source foreground covered by a later class in the shared PNG, stored as offset/length pairs.
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public List<int> RasterOcclusionRuns { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? RasterPixelCount { get; set; }
        public List<SegmentationPointRecord> Points { get; set; } = new List<SegmentationPointRecord>();
        public List<List<SegmentationPointRecord>> Cutouts { get; set; } = new List<List<SegmentationPointRecord>>();
    }

    public sealed class SegmentationPointRecord
    {
        public int X { get; set; }
        public int Y { get; set; }
    }
}
