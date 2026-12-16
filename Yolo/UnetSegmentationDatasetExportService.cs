using MvcVisionSystem;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MvcVisionSystem.Yolo
{
    /// <summary>
    /// Creates an app-owned U-Net semantic-segmentation export from the recipe's saved split images and masks.
    /// The recipe data tree is read-only; output is kept below artifacts/unet-dataset.
    /// </summary>
    public static class UnetSegmentationDatasetExportService
    {
        // Class indices are limited to 1..254. Reserve 255 for already counted conflicts.
        private const byte OverlappingClasses = byte.MaxValue;

        private static readonly string[] DatasetModes =
        {
            YoloDatasetSplitService.TrainMode,
            YoloDatasetSplitService.ValidMode,
            YoloDatasetSplitService.TestMode
        };

        private static readonly HashSet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".bmp", ".jpg", ".jpeg", ".png", ".tif", ".tiff"
        };

        public static UnetSegmentationDatasetExportResult Export(LabelingProjectData data)
        {
            var result = new UnetSegmentationDatasetExportResult();
            ExportPlan plan = BuildPlan(data, result);
            if (plan == null || result.Errors.Count > 0)
            {
                return result;
            }

            result.SourceDataTreeSha256Before = ComputeDirectorySha256(plan.SourceDataRootPath);
            result.ClassContractSha256 = HashingService.ComputeUtf8TextSha256(JsonConvert.SerializeObject(plan.Classes));
            result.DatasetFingerprint = HashingService.ComputeUtf8TextSha256(result.SourceDataTreeSha256Before + "\n" + result.ClassContractSha256)
                .ToLowerInvariant();
            result.OutputRootPath = Path.Combine(
                plan.RecipeRootPath,
                "artifacts",
                "unet-dataset",
                result.DatasetFingerprint);

            if (TryReuseExistingArtifact(result))
            {
                result.SourceDataTreeSha256After = ComputeDirectorySha256(plan.SourceDataRootPath);
                return result;
            }

            string artifactParentPath = Path.GetDirectoryName(result.OutputRootPath) ?? string.Empty;
            string temporaryPath = Path.Combine(artifactParentPath, "." + result.DatasetFingerprint + ".tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temporaryPath);
                SegmentationCanonicalArtifactWriter.Write(
                    temporaryPath,
                    plan.RecipeRootPath,
                    plan.Classes,
                    plan.Entries,
                    result);
                Directory.Move(temporaryPath, result.OutputRootPath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is ExternalException)
            {
                result.Errors.Add("U-Net segmentation export failed: " + ex.Message);
            }
            finally
            {
                if (Directory.Exists(temporaryPath))
                {
                    Directory.Delete(temporaryPath, recursive: true);
                }
            }

            result.SourceDataTreeSha256After = ComputeDirectorySha256(plan.SourceDataRootPath);
            if (!string.Equals(result.SourceDataTreeSha256Before, result.SourceDataTreeSha256After, StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add("Recipe data changed while the U-Net export was being created; the artifact is not usable.");
            }

            return result;
        }

        public static string ComputeSourceDataTreeSha256(LabelingProjectData data)
        {
            string recipeRootPath = data?.OutputRootPath ?? string.Empty;
            string sourceDataRootPath = Path.Combine(recipeRootPath, "data");
            return Directory.Exists(sourceDataRootPath) ? ComputeDirectorySha256(sourceDataRootPath) : string.Empty;
        }

        private static ExportPlan BuildPlan(LabelingProjectData data, UnetSegmentationDatasetExportResult result)
        {
            if (data == null)
            {
                result.Errors.Add("U-Net export needs a recipe dataset configuration.");
                return null;
            }

            if (data.ProjectSettings?.DatasetPurpose != LabelingDatasetPurpose.Segmentation)
            {
                result.Errors.Add("U-Net export is available only for Segmentation recipes. Bounding-box-only recipes need segmentation masks.");
                return null;
            }

            string recipeRootPath = data.OutputRootPath ?? string.Empty;
            string sourceDataRootPath = Path.Combine(recipeRootPath, "data");
            if (string.IsNullOrWhiteSpace(recipeRootPath) || !Directory.Exists(sourceDataRootPath))
            {
                result.Errors.Add("U-Net export needs the recipe data directory: " + sourceDataRootPath);
                return null;
            }

            List<UnetClassContractItem> classes = BuildClassContract(data.ClassNamedList, result.Errors);
            if (result.Errors.Count > 0)
            {
                return null;
            }

            var plan = new ExportPlan(recipeRootPath, sourceDataRootPath, classes);
            var contentSplitByHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string split in DatasetModes)
            {
                var splitSummary = new UnetSegmentationDatasetExportSplitSummary(split);
                result.Splits.Add(splitSummary);
                string imageDirectory = Path.Combine(sourceDataRootPath, split, "images");
                if (!Directory.Exists(imageDirectory))
                {
                    result.Errors.Add($"U-Net export needs a {split} image split: {imageDirectory}");
                    continue;
                }

                List<string> imagePaths = Directory.EnumerateFiles(imageDirectory, "*", SearchOption.AllDirectories)
                    .Where(path => ImageExtensions.Contains(Path.GetExtension(path)))
                    .OrderBy(path => Path.GetRelativePath(imageDirectory, path), StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (imagePaths.Count == 0)
                {
                    result.Errors.Add($"U-Net export needs at least one image in the {split} split.");
                    continue;
                }

                var relativeStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string imagePath in imagePaths)
                {
                    string relativeImagePath = Path.GetRelativePath(imageDirectory, imagePath);
                    string relativeStem = Path.ChangeExtension(relativeImagePath, null) ?? string.Empty;
                    if (!relativeStems.Add(relativeStem))
                    {
                        result.Errors.Add($"U-Net export found duplicate image stems in {split}: {relativeStem}");
                        continue;
                    }

                    if (!TryBuildEntry(
                        sourceDataRootPath,
                        split,
                        imagePath,
                        relativeImagePath,
                        classes,
                        out SegmentationCanonicalArtifactItem entry,
                        out string error))
                    {
                        result.Errors.Add(error);
                        continue;
                    }

                    if (contentSplitByHash.TryGetValue(entry.ImageSha256, out string existingSplit))
                    {
                        result.Errors.Add($"U-Net export rejects duplicate image content across splits: {existingSplit} and {split} share {relativeImagePath}.");
                        continue;
                    }

                    contentSplitByHash.Add(entry.ImageSha256, split);
                    plan.Entries.Add(entry);
                    splitSummary.ImageCount++;
                    if (entry.HasForeground)
                    {
                        splitSummary.PositiveMaskImageCount++;
                        result.PositiveMaskImageCount++;
                    }
                    else
                    {
                        splitSummary.BackgroundMaskImageCount++;
                    }
                    result.ImageCount++;
                }
            }

            foreach (UnetSegmentationDatasetExportSplitSummary split in result.Splits)
            {
                if (split.ImageCount == 0)
                {
                    continue;
                }

                if (split.PositiveMaskImageCount == 0)
                {
                    result.Errors.Add($"U-Net export needs at least one positive mask in the {split} split.");
                }
            }

            return result.Errors.Count == 0 ? plan : null;
        }

        private static List<UnetClassContractItem> BuildClassContract(IReadOnlyList<LabelClass> sourceClasses, List<string> errors)
        {
            var classes = new List<UnetClassContractItem>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (LabelClass sourceClass in sourceClasses ?? Array.Empty<LabelClass>())
            {
                string name = sourceClass?.Text?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add("U-Net export needs a non-empty class name for every segmentation class.");
                    continue;
                }
                if (!names.Add(name))
                {
                    errors.Add("U-Net export needs unique segmentation class names: " + name);
                    continue;
                }

                classes.Add(new UnetClassContractItem { Index = classes.Count + 1, Name = name });
            }

            if (classes.Count == 0)
            {
                errors.Add("U-Net export needs at least one segmentation class.");
            }
            else if (classes.Count > 254)
            {
                errors.Add("U-Net export supports at most 254 foreground classes because mask value 0 is reserved for background.");
            }

            return classes;
        }

        private static bool TryBuildEntry(
            string sourceDataRootPath,
            string split,
            string imagePath,
            string relativeImagePath,
            IReadOnlyList<UnetClassContractItem> classes,
            out SegmentationCanonicalArtifactItem entry,
            out string error)
        {
            entry = null;
            error = string.Empty;
            Size imageSize;
            try
            {
                using var image = AppImageLoader.LoadBitmap(imagePath);
                imageSize = image.Size;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is ExternalException || ex is IOException)
            {
                error = "U-Net export could not read source image " + imagePath + ": " + ex.Message;
                return false;
            }

            string relativeStem = Path.ChangeExtension(relativeImagePath, null) ?? string.Empty;
            string splitRootPath = Path.Combine(sourceDataRootPath, split);
            string maskPath = ResolveAnnotationPath(splitRootPath, "masks", relativeStem, ".png");
            string segmentPath = ResolveAnnotationPath(splitRootPath, "segments", relativeStem, ".json");
            string labelPath = ResolveAnnotationPath(splitRootPath, "labels", relativeStem, ".txt");
            byte[] maskValues = null;

            if (File.Exists(maskPath)
                && !TryReadMaskValues(maskPath, imageSize, classes.Count, out maskValues, out error))
            {
                error = "U-Net export cannot use mask " + maskPath + ": " + error;
                return false;
            }

            byte[] segmentValues = null;
            if (File.Exists(segmentPath))
            {
                if (!TryBuildMaskFromSegmentJson(segmentPath, imageSize, classes, maskValues, out segmentValues, out error))
                {
                    error = "U-Net export cannot use segment annotation " + segmentPath + ": " + error;
                    return false;
                }

                if (maskValues == null)
                {
                    maskValues = segmentValues;
                }
            }

            if (maskValues == null)
            {
                if (!File.Exists(labelPath) || !IsEmptyTextFile(labelPath))
                {
                    error = "U-Net export needs a segmentation mask/polygon or an explicit empty background label for " + imagePath;
                    return false;
                }

                maskValues = new byte[imageSize.Width * imageSize.Height];
            }

            bool hasForeground = maskValues.Any(value => value != 0);
            entry = new SegmentationCanonicalArtifactItem
            {
                Split = split,
                SourceImagePath = imagePath,
                SourceRelativeImagePath = Path.Combine(split, "images", relativeImagePath).Replace('\\', '/'),
                RelativeImagePath = relativeImagePath,
                RelativeMaskPath = Path.ChangeExtension(relativeImagePath, ".png") ?? string.Empty,
                ImageSha256 = HashingService.ComputeFileSha256(imagePath),
                ImageWidth = imageSize.Width,
                ImageHeight = imageSize.Height,
                MaskValues = maskValues,
                HasForeground = hasForeground
            };
            return true;
        }

        private static string ResolveAnnotationPath(string splitRootPath, string annotationDirectory, string relativeStem, string extension)
        {
            string nestedPath = Path.Combine(splitRootPath, annotationDirectory, relativeStem + extension);
            if (File.Exists(nestedPath))
            {
                return nestedPath;
            }

            return Path.Combine(splitRootPath, annotationDirectory, Path.GetFileName(relativeStem) + extension);
        }

        private static bool TryReadMaskValues(string maskPath, Size imageSize, int classCount, out byte[] values, out string error)
        {
            values = null;
            error = string.Empty;
            try
            {
                using var source = AppImageLoader.LoadBitmap(maskPath);
                if (source.Size != imageSize)
                {
                    error = $"mask size {source.Width}x{source.Height} does not match image size {imageSize.Width}x{imageSize.Height}";
                    return false;
                }

                values = ReadBitmapValues(source, requireGrayscale: true, out error);
                if (values == null)
                {
                    return false;
                }

                int invalidValue = values.FirstOrDefault(value => value > classCount);
                if (invalidValue > 0)
                {
                    error = $"mask class value {invalidValue} is outside background 0 and configured classes 1..{classCount}";
                    return false;
                }

                return true;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is ExternalException || ex is IOException)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool TryBuildMaskFromSegmentJson(
            string segmentPath,
            Size imageSize,
            IReadOnlyList<UnetClassContractItem> classes,
            byte[] classMask,
            out byte[] values,
            out string error)
        {
            values = new byte[imageSize.Width * imageSize.Height];
            error = string.Empty;
            SegmentationAnnotationFile annotation;
            try
            {
                annotation = JsonConvert.DeserializeObject<SegmentationAnnotationFile>(File.ReadAllText(segmentPath));
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is UnauthorizedAccessException)
            {
                error = "segment JSON is invalid: " + ex.Message;
                return false;
            }

            if (annotation == null || annotation.Polygons == null || annotation.Polygons.Count == 0)
            {
                error = "segment JSON has no polygons";
                return false;
            }
            if ((annotation.ImageWidth > 0 && annotation.ImageWidth != imageSize.Width)
                || (annotation.ImageHeight > 0 && annotation.ImageHeight != imageSize.Height))
            {
                error = "segment JSON image dimensions do not match the source image";
                return false;
            }

            if (annotation.Polygons.Any(record => record?.RasterPixelCount != null))
            {
                return TryBuildMaskFromEditableRaster(annotation, segmentPath, imageSize, classes, classMask, values, out error);
            }

            int overlapPixelCount = 0;
            foreach (SegmentationPolygonRecord record in annotation.Polygons)
            {
                if (!TryResolveClassValue(record, classes, out byte classValue, out error))
                {
                    return false;
                }
                if (record.Points == null || record.Points.Count < 3 || record.Points.Any(point => point == null))
                {
                    error = "segment polygon has fewer than three valid points";
                    return false;
                }

                bool canonicalRaster = annotation.Version == 3
                    && string.Equals(record.GeometryType, "RasterMask", StringComparison.OrdinalIgnoreCase);
                byte[] polygonValues = RasterizePolygonRecord(record, imageSize, canonicalRaster);
                if (record.RasterExclusionRuns != null || record.RasterInclusionRuns != null || record.RasterOcclusionRuns != null)
                {
                    if (!canonicalRaster || annotation.ImageWidth != imageSize.Width || annotation.ImageHeight != imageSize.Height)
                    {
                        error = "raster pixel runs require a canonical raster with matching image dimensions";
                        return false;
                    }

                    List<Point> points = SegmentationGeometry.NormalizePolygon(
                        record.Points.Select(point => new Point(point.X, point.Y)), imageSize, minimumDistance: 1);
                    if (points.Count < 3
                        || !ApplyValidatedRasterRuns(record, record.RasterExclusionRuns, points, imageSize, classMask, polygonValues, insideBounds: true)
                        || !ApplyValidatedRasterRuns(record, record.RasterInclusionRuns, points, imageSize, classMask, polygonValues, insideBounds: false))
                    {
                        error = "raster pixel runs do not match the class mask and record bounds";
                        return false;
                    }

                    if (record.RasterOcclusionRuns != null)
                    {
                        if (!YoloSegmentationAnnotationService.ValidateRasterOcclusionRuns(annotation, record, points, imageSize, classMask, classes.Count))
                        {
                            error = "raster pixel runs do not identify a valid occlusion in the class mask";
                            return false;
                        }

                        // The final class-index PNG covers an earlier object's exact pixels.
                        // Record those conflicts even when the saved contours omit the cells.
                        List<int> runs = record.RasterOcclusionRuns;
                        for (int run = 0; run < runs.Count; run += 2)
                        {
                            int end = runs[run] + runs[run + 1];
                            for (int index = runs[run]; index < end; index++)
                            {
                                if (values[index] != OverlappingClasses)
                                {
                                    overlapPixelCount++;
                                    values[index] = OverlappingClasses;
                                }
                            }
                        }
                    }
                }

                if (record.RasterOcclusionRuns == null && !polygonValues.Any(value => value != 0))
                {
                    error = "segment polygon has no pixels inside the source image";
                    return false;
                }

                overlapPixelCount += MergeClassPixels(polygonValues, classValue, values);
            }

            if (overlapPixelCount > 0)
            {
                error = $"different classes overlap in {overlapPixelCount} mask pixels";
                return false;
            }

            return true;
        }

        private static bool TryBuildMaskFromEditableRaster(
            SegmentationAnnotationFile annotation,
            string segmentPath,
            Size imageSize,
            IReadOnlyList<UnetClassContractItem> classes,
            byte[] classMask,
            byte[] values,
            out string error)
        {
            if (classMask == null)
            {
                error = "raster pixel records require a class mask PNG";
                return false;
            }

            foreach (SegmentationPolygonRecord record in annotation.Polygons)
            {
                if (!TryResolveClassValue(record, classes, out _, out error))
                {
                    return false;
                }
            }

            var labels = classes.Select(item => new LabelClass { Text = item.Name }).ToArray();
            IReadOnlyDictionary<string, List<LabelingSegmentationObject>> objects;
            try
            {
                objects = YoloSegmentationAnnotationService.LoadEditableRasterObjects(
                    annotation, segmentPath, string.Empty, labels, imageSize, classMask);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                error = "raster pixel records are invalid: " + ex.Message;
                return false;
            }

            int overlapPixelCount = 0;
            foreach (UnetClassContractItem item in classes)
            {
                if (!objects.TryGetValue(item.Name, out List<LabelingSegmentationObject> classObjects))
                {
                    continue;
                }

                foreach (LabelingSegmentationObject itemMask in classObjects)
                {
                    overlapPixelCount += MergeClassPixels(itemMask.MaskData, (byte)item.Index, values);
                }
            }

            if (overlapPixelCount > 0)
            {
                error = $"different classes overlap in {overlapPixelCount} mask pixels";
                return false;
            }
            if (!values.AsSpan().SequenceEqual(classMask))
            {
                error = "raster pixel records do not cover the class mask PNG exactly";
                return false;
            }

            error = string.Empty;
            return true;
        }

        private static int MergeClassPixels(byte[] foreground, byte classValue, byte[] values)
        {
            int newlyOverlapping = 0;
            for (int index = 0; index < values.Length; index++)
            {
                if (foreground[index] == 0 || values[index] == OverlappingClasses)
                {
                    continue;
                }
                if (values[index] != 0 && values[index] != classValue)
                {
                    newlyOverlapping++;
                    values[index] = OverlappingClasses;
                }
                else
                {
                    values[index] = classValue;
                }
            }

            return newlyOverlapping;
        }

        private static bool TryResolveClassValue(
            SegmentationPolygonRecord record,
            IReadOnlyList<UnetClassContractItem> classes,
            out byte classValue,
            out string error)
        {
            classValue = 0;
            error = string.Empty;
            int classIndex = record?.ClassIndex ?? -1;
            if (classIndex < 0 || classIndex >= classes.Count)
            {
                error = "segment polygon has an invalid class index";
                return false;
            }

            string expectedName = classes[classIndex].Name;
            if (!string.IsNullOrWhiteSpace(record.ClassName)
                && !string.Equals(record.ClassName.Trim(), expectedName, StringComparison.OrdinalIgnoreCase))
            {
                error = $"segment polygon class name '{record.ClassName}' does not match configured class '{expectedName}'";
                return false;
            }

            classValue = (byte)(classIndex + 1);
            return true;
        }

        private static bool ApplyValidatedRasterRuns(
            SegmentationPolygonRecord record,
            List<int> runs,
            IReadOnlyList<Point> points,
            Size imageSize,
            byte[] classMask,
            byte[] polygonValues,
            bool insideBounds)
        {
            if (runs == null)
            {
                return true;
            }
            if (!YoloSegmentationAnnotationService.ValidateRasterRuns(record, runs, points, imageSize, classMask, insideBounds))
            {
                return false;
            }

            byte value = insideBounds ? (byte)0 : byte.MaxValue;
            for (int i = 0; i < runs.Count; i += 2)
            {
                Array.Fill(polygonValues, value, runs[i], runs[i + 1]);
            }

            return true;
        }

        private static byte[] RasterizePolygonRecord(SegmentationPolygonRecord record, Size imageSize, bool canonicalRaster)
        {
            using var bitmap = new Bitmap(imageSize.Width, imageSize.Height, PixelFormat.Format24bppRgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            using (var fillBrush = new SolidBrush(Color.White))
            using (var eraseBrush = new SolidBrush(Color.Black))
            {
                graphics.Clear(Color.Black);
                graphics.FillPolygon(fillBrush, GetFillPolygon(record.Points, canonicalRaster));
                foreach (List<SegmentationPointRecord> cutout in record.Cutouts ?? new List<List<SegmentationPointRecord>>())
                {
                    if (cutout?.Count >= 3 && cutout.All(point => point != null))
                    {
                        graphics.FillPolygon(eraseBrush, GetFillPolygon(cutout, canonicalRaster));
                    }
                }
            }

            return ReadBitmapValues(bitmap, requireGrayscale: false, out _);
        }

        private static Point[] GetFillPolygon(List<SegmentationPointRecord> points, bool canonicalRaster)
        {
            if (!canonicalRaster)
            {
                return points.Select(point => new Point(point.X, point.Y)).ToArray();
            }

            // RasterMask stores the rightmost and bottommost pixel indices. FillPolygon uses
            // the grid edges of those cells, including for the boundary of a cutout.
            int lastColumn = points.Max(point => point.X);
            int lastRow = points.Max(point => point.Y);
            return points.Select(point => new Point(
                point.X == lastColumn && lastColumn < int.MaxValue ? lastColumn + 1 : point.X,
                point.Y == lastRow && lastRow < int.MaxValue ? lastRow + 1 : point.Y)).ToArray();
        }

        private static byte[] ReadBitmapValues(Bitmap source, bool requireGrayscale, out string error)
        {
            error = string.Empty;
            Rectangle bounds = new Rectangle(Point.Empty, source.Size);
            using Bitmap normalized = source.Clone(bounds, PixelFormat.Format24bppRgb);
            BitmapData bitmapData = normalized.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                int stride = Math.Abs(bitmapData.Stride);
                var pixels = new byte[stride * normalized.Height];
                Marshal.Copy(bitmapData.Scan0, pixels, 0, pixels.Length);
                var values = new byte[normalized.Width * normalized.Height];
                for (int y = 0; y < normalized.Height; y++)
                {
                    int sourceRow = bitmapData.Stride >= 0 ? y : normalized.Height - 1 - y;
                    int sourceOffset = sourceRow * stride;
                    int targetOffset = y * normalized.Width;
                    for (int x = 0; x < normalized.Width; x++)
                    {
                        int pixelOffset = sourceOffset + (x * 3);
                        byte blue = pixels[pixelOffset];
                        byte green = pixels[pixelOffset + 1];
                        byte red = pixels[pixelOffset + 2];
                        if (requireGrayscale && (blue != green || blue != red))
                        {
                            error = "mask pixels must use identical red, green, and blue class-index values";
                            return null;
                        }
                        values[targetOffset + x] = blue;
                    }
                }

                return values;
            }
            finally
            {
                normalized.UnlockBits(bitmapData);
            }
        }

        private static bool IsEmptyTextFile(string path)
        {
            try
            {
                return File.ReadAllLines(path).All(line => string.IsNullOrWhiteSpace(line));
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static bool TryReuseExistingArtifact(UnetSegmentationDatasetExportResult result)
        {
            if (!Directory.Exists(result.OutputRootPath))
            {
                return false;
            }

            string manifestPath = Path.Combine(result.OutputRootPath, "dataset-manifest.json");
            try
            {
                UnetSegmentationDatasetExportManifest manifest = JsonConvert.DeserializeObject<UnetSegmentationDatasetExportManifest>(File.ReadAllText(manifestPath));
                if (manifest != null
                    && manifest.Version == SegmentationCanonicalArtifactWriter.ManifestVersion
                    && string.Equals(manifest.DatasetFingerprint, result.DatasetFingerprint, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(manifest.SourceDataTreeSha256, result.SourceDataTreeSha256Before, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(manifest.ClassContractSha256, result.ClassContractSha256, StringComparison.OrdinalIgnoreCase))
                {
                    result.ReusedExistingArtifact = true;
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                result.Errors.Add("Existing U-Net artifact cannot be reused: " + ex.Message);
                return false;
            }

            result.Errors.Add("Existing U-Net artifact has a different provenance manifest and will not be overwritten: " + result.OutputRootPath);
            return false;
        }

        private static string ComputeDirectorySha256(string rootPath)
        {
            using SHA256 hash = SHA256.Create();
            foreach (string path in Directory.EnumerateFiles(rootPath, "*", SearchOption.AllDirectories)
                .OrderBy(path => Path.GetRelativePath(rootPath, path), StringComparer.OrdinalIgnoreCase))
            {
                string relativePath = Path.GetRelativePath(rootPath, path).Replace('\\', '/');
                byte[] line = Encoding.UTF8.GetBytes(relativePath + "\0" + HashingService.ComputeFileSha256(path) + "\n");
                hash.TransformBlock(line, 0, line.Length, null, 0);
            }
            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Convert.ToHexString(hash.Hash);
        }

        private sealed class ExportPlan
        {
            public ExportPlan(string recipeRootPath, string sourceDataRootPath, List<UnetClassContractItem> classes)
            {
                RecipeRootPath = recipeRootPath;
                SourceDataRootPath = sourceDataRootPath;
                Classes = classes;
            }

            public string RecipeRootPath { get; }

            public string SourceDataRootPath { get; }

            public List<UnetClassContractItem> Classes { get; }

            public List<SegmentationCanonicalArtifactItem> Entries { get; } =
                new List<SegmentationCanonicalArtifactItem>();
        }
    }

}
