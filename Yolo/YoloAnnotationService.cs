using MvcVisionSystem.DrawObject;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace MvcVisionSystem.Yolo
{
    public static class YoloAnnotationService
    {
        private static readonly IReadOnlyList<string> DatasetModes = YoloDatasetSplitService.AnnotationModes;

        private static readonly string[] ImageExtensions = { ".bmp", ".jpg", ".jpeg", ".png", ".tif", ".tiff" };

        public static void SaveAnnotations(
            string imageName,
            Image image,
            IReadOnlyDictionary<string, List<AnnotationRectangleObject>> roiByClass,
            IReadOnlyList<LabelClass> classes,
            LabelingProjectData data,
            string sourceImagePath = "")
        {
            if (string.IsNullOrWhiteSpace(imageName) || image == null || data == null)
            {
                return;
            }

            EnsureImageIdentity(imageName, image, data, sourceImagePath);

            AnnotationFilePersistence.ExecuteTransaction(
                () => SaveAnnotationsCore(imageName, image, roiByClass, classes, data, sourceImagePath));
        }

        private static void SaveAnnotationsCore(
            string imageName,
            Image image,
            IReadOnlyDictionary<string, List<AnnotationRectangleObject>> roiByClass,
            IReadOnlyList<LabelClass> classes,
            LabelingProjectData data,
            string sourceImagePath)
        {
            data.NormalizeOutputPaths();
            data.EnsureYoloOutputDirectories();

            string fileStem = Path.GetFileNameWithoutExtension(imageName);
            if (string.IsNullOrWhiteSpace(fileStem))
            {
                return;
            }

            List<string> lines = BuildAnnotationLines(roiByClass, classes, image.Size);
            string imageExtension = ResolveSourceImageExtension(fileStem, data, sourceImagePath);
            var targetModes = new HashSet<string>(
                YoloDatasetSplitService.SelectModesForImage(fileStem, data.ProjectSettings?.YoloDataset),
                StringComparer.OrdinalIgnoreCase);

            foreach (string mode in DatasetModes)
            {
                string imageDirectory = Path.Combine(data.OutputRootPath, "data", mode, "images");
                string labelDirectory = Path.Combine(data.OutputRootPath, "data", mode, "labels");
                Directory.CreateDirectory(imageDirectory);
                Directory.CreateDirectory(labelDirectory);

                string imagePath = Path.Combine(imageDirectory, $"{fileStem}{imageExtension}");
                string labelPath = Path.Combine(labelDirectory, $"{fileStem}.txt");
                if (!targetModes.Contains(mode))
                {
                    DeleteDatasetFiles(imageDirectory, fileStem, labelPath);
                    continue;
                }

                DeleteSiblingImageCopies(imageDirectory, fileStem, imageExtension);
                SaveImageCopy(image, imagePath);
                AnnotationFilePersistence.WriteAtomically(
                    labelPath,
                    temporaryPath => File.WriteAllLines(temporaryPath, lines));
            }

            data.SaveYoloDataYaml();
        }

        public static void DeleteAnnotations(string imageName, LabelingProjectData data)
        {
            if (string.IsNullOrWhiteSpace(imageName) || data == null)
            {
                return;
            }

            AnnotationFilePersistence.ExecuteTransaction(() =>
            {
                data.NormalizeOutputPaths();
                string fileStem = Path.GetFileNameWithoutExtension(imageName);
                foreach (string mode in DatasetModes)
                {
                    string imageDirectory = Path.Combine(data.OutputRootPath, "data", mode, "images");
                    string labelPath = Path.Combine(data.OutputRootPath, "data", mode, "labels", $"{fileStem}.txt");
                    DeleteDatasetFiles(imageDirectory, fileStem, labelPath);
                }
            });
        }

        public static List<string> BuildAnnotationLines(
            IReadOnlyDictionary<string, List<AnnotationRectangleObject>> roiByClass,
            IReadOnlyList<LabelClass> classes,
            Size imageSize)
        {
            var lines = new List<string>();
            if (roiByClass == null || classes == null || imageSize.Width <= 0 || imageSize.Height <= 0)
            {
                return lines;
            }

            for (int classIndex = 0; classIndex < classes.Count; classIndex++)
            {
                string className = classes[classIndex]?.Text ?? "";
                if (string.IsNullOrWhiteSpace(className) || !roiByClass.TryGetValue(className, out List<AnnotationRectangleObject> rois))
                {
                    continue;
                }

                foreach (AnnotationRectangleObject roiObject in rois.Where(item => item != null))
                {
                    string line = TryCreateYoloLine(classIndex, roiObject.Roi, imageSize);
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        lines.Add(line);
                    }
                }
            }

            return lines;
        }

        public static IReadOnlyDictionary<string, List<Rectangle>> LoadAnnotationRectanglesForImage(
            string imagePath,
            IReadOnlyList<LabelClass> classes,
            LabelingProjectData data,
            Size imageSize)
        {
            foreach (string labelPath in GetCandidateLabelPaths(imagePath, data))
            {
                if (File.Exists(labelPath))
                {
                    EnsureAnnotationImageIdentity(imagePath, labelPath);
                    return LoadAnnotationRectangles(labelPath, classes, imageSize);
                }
            }

            return new Dictionary<string, List<Rectangle>>();
        }

        public static YoloAnnotationLoadResult LoadAnnotationRectanglesForImageWithDiagnostics(
            string imagePath,
            IReadOnlyList<LabelClass> classes,
            LabelingProjectData data,
            Size imageSize)
        {
            foreach (string labelPath in GetCandidateLabelPaths(imagePath, data))
            {
                if (File.Exists(labelPath))
                {
                    EnsureAnnotationImageIdentity(imagePath, labelPath);
                    return LoadAnnotationRectanglesWithDiagnostics(labelPath, classes, imageSize);
                }
            }

            return YoloAnnotationLoadResult.Missing;
        }

        public static IReadOnlyDictionary<string, List<Rectangle>> LoadAnnotationRectangles(
            string labelPath,
            IReadOnlyList<LabelClass> classes,
            Size imageSize)
        {
            var result = new Dictionary<string, List<Rectangle>>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(labelPath) || !File.Exists(labelPath) || classes == null)
            {
                return result;
            }

            foreach (string line in File.ReadLines(labelPath))
            {
                if (!TryParseYoloLine(line, imageSize, out int classIndex, out Rectangle rectangle))
                {
                    continue;
                }

                if (classIndex < 0 || classIndex >= classes.Count)
                {
                    continue;
                }

                string className = classes[classIndex]?.Text ?? "";
                if (string.IsNullOrWhiteSpace(className))
                {
                    continue;
                }

                if (!result.TryGetValue(className, out List<Rectangle> rectangles))
                {
                    rectangles = new List<Rectangle>();
                    result.Add(className, rectangles);
                }

                rectangles.Add(rectangle);
            }

            return result;
        }

        public static YoloAnnotationLoadResult LoadAnnotationRectanglesWithDiagnostics(
            string labelPath,
            IReadOnlyList<LabelClass> classes,
            Size imageSize)
        {
            var result = new Dictionary<string, List<Rectangle>>(StringComparer.OrdinalIgnoreCase);
            var errors = new List<YoloAnnotationLoadError>();
            if (string.IsNullOrWhiteSpace(labelPath) || !File.Exists(labelPath))
            {
                return new YoloAnnotationLoadResult(labelPath, result, errors);
            }

            if (classes == null)
            {
                errors.Add(new YoloAnnotationLoadError(0, "클래스 목록이 없습니다.", string.Empty));
                return new YoloAnnotationLoadResult(labelPath, result, errors);
            }

            if (imageSize.Width <= 0 || imageSize.Height <= 0)
            {
                errors.Add(new YoloAnnotationLoadError(0, "이미지 크기가 올바르지 않습니다.", string.Empty));
                return new YoloAnnotationLoadResult(labelPath, result, errors);
            }

            try
            {
                int lineNumber = 0;
                foreach (string line in File.ReadLines(labelPath))
                {
                    lineNumber++;
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    if (!TryParseYoloLine(
                        line,
                        imageSize,
                        out int classIndex,
                        out Rectangle rectangle,
                        out string parseError))
                    {
                        errors.Add(new YoloAnnotationLoadError(lineNumber, parseError, line));
                        continue;
                    }

                    if (classIndex < 0 || classIndex >= classes.Count)
                    {
                        errors.Add(new YoloAnnotationLoadError(
                            lineNumber,
                            $"등록되지 않은 class_id입니다: {classIndex}",
                            line));
                        continue;
                    }

                    string className = classes[classIndex]?.Text ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(className))
                    {
                        errors.Add(new YoloAnnotationLoadError(
                            lineNumber,
                            $"class_id {classIndex}에 연결된 클래스 이름이 없습니다.",
                            line));
                        continue;
                    }

                    if (!result.TryGetValue(className, out List<Rectangle> rectangles))
                    {
                        rectangles = new List<Rectangle>();
                        result.Add(className, rectangles);
                    }

                    rectangles.Add(rectangle);
                }
            }
            catch (IOException exception)
            {
                errors.Add(new YoloAnnotationLoadError(0, $"라벨 파일을 읽을 수 없습니다: {exception.Message}", string.Empty));
            }
            catch (UnauthorizedAccessException exception)
            {
                errors.Add(new YoloAnnotationLoadError(0, $"라벨 파일을 읽을 수 없습니다: {exception.Message}", string.Empty));
            }

            if (errors.Count > 0)
            {
                result.Clear();
            }

            return new YoloAnnotationLoadResult(labelPath, result, errors);
        }

        public static string TryCreateYoloLine(int classIndex, Rectangle roi, Size imageSize)
        {
            Rectangle clipped = Rectangle.Intersect(roi, new Rectangle(Point.Empty, imageSize));
            if (clipped.Width <= 0 || clipped.Height <= 0)
            {
                return "";
            }

            double centerX = (clipped.Left + clipped.Width / 2.0) / imageSize.Width;
            double centerY = (clipped.Top + clipped.Height / 2.0) / imageSize.Height;
            double width = clipped.Width / (double)imageSize.Width;
            double height = clipped.Height / (double)imageSize.Height;

            return string.Join(" ", new[]
            {
                classIndex.ToString(CultureInfo.InvariantCulture),
                FormatRatio(centerX),
                FormatRatio(centerY),
                FormatRatio(width),
                FormatRatio(height)
            });
        }

        public static bool TryParseYoloLine(string line, Size imageSize, out int classIndex, out Rectangle rectangle)
            => TryParseYoloLine(line, imageSize, out classIndex, out rectangle, out _);

        public static bool TryParseYoloLine(
            string line,
            Size imageSize,
            out int classIndex,
            out Rectangle rectangle,
            out string error)
        {
            classIndex = -1;
            rectangle = Rectangle.Empty;
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(line) || imageSize.Width <= 0 || imageSize.Height <= 0)
            {
                error = string.IsNullOrWhiteSpace(line)
                    ? "행이 비어 있습니다."
                    : "이미지 크기가 올바르지 않습니다.";
                return false;
            }

            string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 5 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out classIndex))
            {
                error = parts.Length != 5
                    ? "YOLO 행은 class_id와 4개 좌표 값이 필요합니다."
                    : "class_id가 정수가 아닙니다.";
                return false;
            }

            if (!TryParseRatio(parts[1], out double centerX) ||
                !TryParseRatio(parts[2], out double centerY) ||
                !TryParseRatio(parts[3], out double width) ||
                !TryParseRatio(parts[4], out double height) ||
                width <= 0 ||
                height <= 0)
            {
                error = "좌표 값이 유효하지 않거나 너비·높이가 0 이하입니다.";
                return false;
            }

            int left = (int)Math.Round((centerX - width / 2D) * imageSize.Width);
            int top = (int)Math.Round((centerY - height / 2D) * imageSize.Height);
            int right = (int)Math.Round((centerX + width / 2D) * imageSize.Width);
            int bottom = (int)Math.Round((centerY + height / 2D) * imageSize.Height);

            rectangle = Rectangle.Intersect(
                Rectangle.FromLTRB(left, top, right, bottom),
                new Rectangle(Point.Empty, imageSize));

            if (rectangle.IsEmpty)
            {
                error = "라벨 영역이 이미지와 교차하지 않습니다.";
                return false;
            }

            return true;
        }

        private static string FormatRatio(double value)
        {
            return Math.Clamp(value, 0, 1).ToString("0.######", CultureInfo.InvariantCulture);
        }

        private static bool TryParseRatio(string value, out double ratio)
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out ratio))
            {
                return false;
            }

            return !double.IsNaN(ratio)
                && !double.IsInfinity(ratio)
                && ratio >= 0
                && ratio <= 1;
        }

        public static IEnumerable<string> GetCandidateLabelPaths(string imagePath, LabelingProjectData data)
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
                        string datasetLabelPath = Path.Combine(outputRootPath, "data", mode, "labels", $"{fileStem}.txt");
                        if (emittedPaths.Add(datasetLabelPath))
                        {
                            yield return datasetLabelPath;
                        }
                    }

                    if (IsPathUnderDirectory(imagePath, outputRootPath))
                    {
                        string outputSiblingLabelPath = ResolveSiblingLabelPath(imagePath, fileStem);
                        if (!string.IsNullOrWhiteSpace(outputSiblingLabelPath) && emittedPaths.Add(outputSiblingLabelPath))
                        {
                            yield return outputSiblingLabelPath;
                        }

                        string outputSidecarLabelPath = Path.ChangeExtension(imagePath, ".txt");
                        if (!string.IsNullOrWhiteSpace(outputSidecarLabelPath) && emittedPaths.Add(outputSidecarLabelPath))
                        {
                            yield return outputSidecarLabelPath;
                        }
                    }

                    yield break;
                }
            }

            string siblingLabelPath = ResolveSiblingLabelPath(imagePath, fileStem);
            if (!string.IsNullOrWhiteSpace(siblingLabelPath) && emittedPaths.Add(siblingLabelPath))
            {
                yield return siblingLabelPath;
            }

            string sidecarLabelPath = Path.ChangeExtension(imagePath, ".txt");
            if (!string.IsNullOrWhiteSpace(sidecarLabelPath) && emittedPaths.Add(sidecarLabelPath))
            {
                yield return sidecarLabelPath;
            }
        }

        private static string ResolveSiblingLabelPath(string imagePath, string fileStem)
        {
            DirectoryInfo imageDirectory = Directory.GetParent(imagePath);
            if (imageDirectory != null && string.Equals(imageDirectory.Name, "images", StringComparison.OrdinalIgnoreCase))
            {
                string siblingLabelDirectory = Path.Combine(imageDirectory.Parent?.FullName ?? imageDirectory.FullName, "labels");
                return Path.Combine(siblingLabelDirectory, $"{fileStem}.txt");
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

        public static IReadOnlyList<string> GetTargetLabelPaths(string imageName, LabelingProjectData data)
        {
            if (string.IsNullOrWhiteSpace(imageName) || data == null)
            {
                return Array.Empty<string>();
            }

            data.NormalizeOutputPaths();
            string fileStem = Path.GetFileNameWithoutExtension(imageName);
            if (string.IsNullOrWhiteSpace(fileStem))
            {
                return Array.Empty<string>();
            }

            return YoloDatasetSplitService
                .SelectModesForImage(fileStem, data.ProjectSettings?.YoloDataset)
                .Select(mode => Path.Combine(data.OutputRootPath, "data", mode, "labels", $"{fileStem}.txt"))
                .ToList();
        }

        internal static void EnsureImageIdentity(
            string imageName,
            Image image,
            LabelingProjectData data,
            string sourceImagePath = "")
        {
            if (string.IsNullOrWhiteSpace(imageName) || image == null || data == null)
            {
                return;
            }

            data.NormalizeOutputPaths();
            string fileStem = Path.GetFileNameWithoutExtension(imageName);
            if (string.IsNullOrWhiteSpace(fileStem) || string.IsNullOrWhiteSpace(data.OutputRootPath))
            {
                return;
            }

            string resolvedSourcePath = sourceImagePath ?? string.Empty;
            List<string> storedImagePaths = DatasetModes
                .SelectMany(mode => EnumerateImageFilesForStem(
                    Path.Combine(data.OutputRootPath, "data", mode, "images"),
                    fileStem))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            EnsureStoredImagesMatch(fileStem, image, resolvedSourcePath, storedImagePaths);
        }

        internal static void EnsureAnnotationImageIdentity(string sourceImagePath, string annotationPath)
        {
            if (string.IsNullOrWhiteSpace(sourceImagePath) || string.IsNullOrWhiteSpace(annotationPath))
            {
                return;
            }

            string fileStem = Path.GetFileNameWithoutExtension(annotationPath);
            DirectoryInfo annotationDirectory = Directory.GetParent(annotationPath);
            if (string.IsNullOrWhiteSpace(fileStem)
                || annotationDirectory?.Parent == null
                || (!string.Equals(annotationDirectory.Name, "labels", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(annotationDirectory.Name, "segments", StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            string imageDirectory = Path.Combine(annotationDirectory.Parent.FullName, "images");
            List<string> storedImagePaths = EnumerateImageFilesForStem(imageDirectory, fileStem).ToList();
            if (storedImagePaths.Count == 0)
            {
                // Keep legacy label-only datasets readable; app-managed saves always include an image copy.
                return;
            }

            if (storedImagePaths.All(path => PathsEqual(path, sourceImagePath)))
            {
                return;
            }

            using Image sourceImage = Image.FromFile(sourceImagePath);
            EnsureStoredImagesMatch(fileStem, sourceImage, sourceImagePath, storedImagePaths);
        }

        private static void EnsureStoredImagesMatch(
            string fileStem,
            Image sourceImage,
            string sourceImagePath,
            IReadOnlyList<string> storedImagePaths)
        {
            if (storedImagePaths == null || storedImagePaths.Count == 0)
            {
                return;
            }

            // Opening the dataset's own canonical image is an unambiguous identity match.
            // Any stale same-stem extension siblings are removed by the normal save path.
            if (storedImagePaths.Any(path => PathsEqual(path, sourceImagePath)))
            {
                return;
            }

            // A stored copy made by a plain file copy (dataset import, copied folder) keeps the source's
            // exact bytes. Re-encoding a lossy JPEG never reproduces them, so compare the raw file first.
            byte[] sourceFileBytes = ReadSourceFileBytes(sourceImagePath);
            var encodedByExtension = new Dictionary<string, IReadOnlyList<byte[]>>(StringComparer.OrdinalIgnoreCase);
            foreach (string storedImagePath in storedImagePaths)
            {
                if (sourceFileBytes != null && FileMatchesBytes(storedImagePath, sourceFileBytes))
                {
                    continue;
                }

                string extension = NormalizeImageExtension(Path.GetExtension(storedImagePath));
                if (!encodedByExtension.TryGetValue(extension, out IReadOnlyList<byte[]> encodedSources))
                {
                    encodedSources = EncodeImageCandidates(sourceImage, storedImagePath);
                    encodedByExtension[extension] = encodedSources;
                }

                if (encodedSources.Any(encodedSource => FileMatchesBytes(storedImagePath, encodedSource))
                    || (extension == ".png" && NormalizeImageExtension(Path.GetExtension(sourceImagePath)) == ".png"
                        && sourceFileBytes != null && MatchesTemplatePngEncoding(storedImagePath, sourceFileBytes, encodedSources[0])))
                {
                    continue;
                }

                string sourceDescription = string.IsNullOrWhiteSpace(sourceImagePath)
                    ? "the current image"
                    : Path.GetFullPath(sourceImagePath);
                throw new YoloImageIdentityCollisionException(
                    $"Image name collision for '{fileStem}': stored dataset image '{storedImagePath}' "
                    + $"does not match '{sourceDescription}'. Rename one source image before saving; existing annotations were not changed.");
            }
        }

        private static bool MatchesTemplatePngEncoding(string storedImagePath, byte[] sourceFileBytes, byte[] workspaceEncoding)
        {
            try
            {
                // Template matching loads its bitmap directly. Reproduce that saved encoding from the source snapshot.
                using var templateStream = new MemoryStream(sourceFileBytes, writable: false);
                using var templateImage = new Bitmap(templateStream);
                if (templateImage.RawFormat.Guid != ImageFormat.Png.Guid
                    || !FileMatchesBytes(storedImagePath, EncodeImage(templateImage, storedImagePath)))
                {
                    return false;
                }

                // The very same snapshot must also reproduce the active WPF workspace bitmap.
                using var workspaceStream = new MemoryStream(sourceFileBytes, writable: false);
                using Image decoded = Image.FromStream(workspaceStream);
                using var loaded = new Bitmap(decoded);
                using Bitmap workspace = loaded.Clone(new Rectangle(Point.Empty, loaded.Size), PixelFormat.Format24bppRgb);
                return EncodeImage(workspace, storedImagePath).AsSpan().SequenceEqual(workspaceEncoding);
            }
            catch (Exception ex) when (ex is ArgumentException or ExternalException)
            {
                return false;
            }
        }

        private static IReadOnlyList<byte[]> EncodeImageCandidates(Image sourceImage, string imagePath)
        {
            byte[] originalFormat = EncodeImage(sourceImage, imagePath);
            using var bitmap = new Bitmap(sourceImage);
            using Bitmap wpfWorkspaceFormat = bitmap.Clone(
                new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                PixelFormat.Format24bppRgb);
            byte[] normalizedFormat = EncodeImage(wpfWorkspaceFormat, imagePath);
            return originalFormat.SequenceEqual(normalizedFormat)
                ? new[] { originalFormat }
                : new[] { originalFormat, normalizedFormat };
        }

        private static byte[] EncodeImage(Image image, string imagePath)
        {
            using Bitmap bitmap = CreateBitmapCopy(image);
            using var stream = new MemoryStream();
            bitmap.Save(stream, ResolveImageFormat(imagePath));
            return stream.ToArray();
        }

        private static byte[] ReadSourceFileBytes(string sourceImagePath)
        {
            if (string.IsNullOrWhiteSpace(sourceImagePath) || !File.Exists(sourceImagePath))
            {
                return null;
            }

            try
            {
                return File.ReadAllBytes(sourceImagePath);
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static bool FileMatchesBytes(string path, byte[] expectedBytes)
        {
            if (new FileInfo(path).Length != expectedBytes.Length)
            {
                return false;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] actualBytes = new byte[expectedBytes.Length];
            int offset = 0;
            while (offset < expectedBytes.Length)
            {
                int read = stream.Read(actualBytes, offset, actualBytes.Length - offset);
                if (read == 0)
                {
                    return false;
                }

                offset += read;
            }

            return actualBytes.AsSpan().SequenceEqual(expectedBytes);
        }

        private static bool PathsEqual(string firstPath, string secondPath)
        {
            if (string.IsNullOrWhiteSpace(firstPath) || string.IsNullOrWhiteSpace(secondPath))
            {
                return false;
            }

            try
            {
                return string.Equals(
                    Path.GetFullPath(firstPath),
                    Path.GetFullPath(secondPath),
                    StringComparison.OrdinalIgnoreCase);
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

        private static string ResolveSourceImageExtension(string fileStem, LabelingProjectData data, string sourceImagePath)
        {
            string sourcePath = sourceImagePath ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(sourcePath)
                && string.Equals(Path.GetFileNameWithoutExtension(sourcePath), fileStem, StringComparison.OrdinalIgnoreCase)
                && IsSupportedImageExtension(Path.GetExtension(sourcePath)))
            {
                return NormalizeImageExtension(Path.GetExtension(sourcePath));
            }

            return ".jpeg";
        }

        private static bool IsSupportedImageExtension(string extension)
            => ImageExtensions.Contains(NormalizeImageExtension(extension), StringComparer.OrdinalIgnoreCase);

        private static string NormalizeImageExtension(string extension)
        {
            if (string.IsNullOrWhiteSpace(extension))
            {
                return string.Empty;
            }

            string normalized = extension.Trim();
            if (!normalized.StartsWith(".", StringComparison.Ordinal))
            {
                normalized = "." + normalized;
            }

            return normalized.ToLowerInvariant();
        }

        private static void DeleteSiblingImageCopies(string imageDirectory, string fileStem, string keepExtension)
        {
            string normalizedKeepExtension = NormalizeImageExtension(keepExtension);
            foreach (string imagePath in EnumerateImageFilesForStem(imageDirectory, fileStem))
            {
                if (!string.Equals(Path.GetExtension(imagePath), normalizedKeepExtension, StringComparison.OrdinalIgnoreCase))
                {
                    AnnotationFilePersistence.Delete(imagePath);
                }
            }
        }

        internal static IEnumerable<string> EnumerateImageFilesForStem(string imageDirectory, string fileStem)
        {
            if (string.IsNullOrWhiteSpace(imageDirectory) || string.IsNullOrWhiteSpace(fileStem) || !Directory.Exists(imageDirectory))
            {
                yield break;
            }

            foreach (string extension in ImageExtensions)
            {
                string path = Path.Combine(imageDirectory, $"{fileStem}{extension}");
                if (File.Exists(path))
                {
                    yield return path;
                }
            }
        }

        private static void SaveImageCopy(Image image, string imagePath)
        {
            if (File.Exists(imagePath) && new FileInfo(imagePath).Length > 0)
            {
                return;
            }

            using Bitmap bitmap = CreateBitmapCopy(image);
            AnnotationFilePersistence.WriteAtomically(
                imagePath,
                temporaryPath =>
                {
                    using var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    bitmap.Save(stream, ResolveImageFormat(imagePath));
                });
        }

        private static Bitmap CreateBitmapCopy(Image image)
        {
            var bitmap = new Bitmap(image);
            if (image.HorizontalResolution > 0F && image.VerticalResolution > 0F)
            {
                bitmap.SetResolution(image.HorizontalResolution, image.VerticalResolution);
            }

            return bitmap;
        }

        private static ImageFormat ResolveImageFormat(string imagePath)
        {
            string extension = NormalizeImageExtension(Path.GetExtension(imagePath));
            if (string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase))
            {
                return ImageFormat.Png;
            }

            if (string.Equals(extension, ".bmp", StringComparison.OrdinalIgnoreCase))
            {
                return ImageFormat.Bmp;
            }

            if (string.Equals(extension, ".tif", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".tiff", StringComparison.OrdinalIgnoreCase))
            {
                return ImageFormat.Tiff;
            }

            return ImageFormat.Jpeg;
        }

        private static void DeleteDatasetFiles(string imageDirectory, string fileStem, string labelPath)
        {
            if (File.Exists(labelPath))
            {
                AnnotationFilePersistence.Delete(labelPath);
            }

            // YOLO labels are stem-based, so the same image stem must belong to
            // only one split and one image extension. Stale copies here create
            // duplicate train/valid samples and confusing app reopen behavior.
            foreach (string imagePath in EnumerateImageFilesForStem(imageDirectory, fileStem))
            {
                AnnotationFilePersistence.Delete(imagePath);
            }
        }
    }

    public sealed class YoloAnnotationLoadResult
    {
        public static YoloAnnotationLoadResult Missing
            => new YoloAnnotationLoadResult(
                string.Empty,
                new Dictionary<string, List<Rectangle>>(),
                Array.Empty<YoloAnnotationLoadError>());

        public YoloAnnotationLoadResult(
            string labelPath,
            IReadOnlyDictionary<string, List<Rectangle>> annotations,
            IReadOnlyList<YoloAnnotationLoadError> errors)
        {
            LabelPath = labelPath ?? string.Empty;
            Annotations = annotations ?? new Dictionary<string, List<Rectangle>>();
            Errors = errors ?? Array.Empty<YoloAnnotationLoadError>();
        }

        public string LabelPath { get; }

        public IReadOnlyDictionary<string, List<Rectangle>> Annotations { get; }

        public IReadOnlyList<YoloAnnotationLoadError> Errors { get; }

        public bool HasSourceFile => !string.IsNullOrWhiteSpace(LabelPath);

        public bool HasErrors => Errors.Count > 0;

        public string ErrorSummary => string.Join(
            " / ",
            Errors.Take(3).Select(error => error.ToString()));
    }

    public sealed class YoloAnnotationLoadError
    {
        public YoloAnnotationLoadError(int lineNumber, string reason, string rawLine)
        {
            LineNumber = Math.Max(0, lineNumber);
            Reason = string.IsNullOrWhiteSpace(reason) ? "알 수 없는 라벨 형식 오류입니다." : reason;
            RawLine = rawLine ?? string.Empty;
        }

        public int LineNumber { get; }

        public string Reason { get; }

        public string RawLine { get; }

        public override string ToString()
            => LineNumber > 0
                ? $"행 {LineNumber}: {Reason}"
                : Reason;
    }

    internal sealed class YoloImageIdentityCollisionException : InvalidOperationException
    {
        public YoloImageIdentityCollisionException(string message)
            : base(message)
        {
        }
    }
}
