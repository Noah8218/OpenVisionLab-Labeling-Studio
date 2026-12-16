using MvcVisionSystem;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;

namespace MvcVisionSystem.Yolo
{
    public static class LabelStudioSegmentationImportService
    {
        public static LabelStudioSegmentationImportResult ImportTasks(
            LabelingProjectData data,
            string taskJsonPath,
            string imageRoot,
            string targetSplit = YoloDatasetSplitService.TrainMode)
        {
            if (data == null)
            {
                throw new ArgumentNullException(nameof(data));
            }

            if (string.IsNullOrWhiteSpace(taskJsonPath))
            {
                throw new ArgumentException("Label Studio segmentation task JSON path is required.", nameof(taskJsonPath));
            }

            if (!File.Exists(taskJsonPath))
            {
                throw new FileNotFoundException("Label Studio segmentation task JSON was not found.", taskJsonPath);
            }

            string split = YoloDatasetSplitService.NormalizeStandardSplit(targetSplit);
            if (string.IsNullOrWhiteSpace(split))
            {
                throw new ArgumentException("Target split must be train, valid, or test.", nameof(targetSplit));
            }

            JArray taskDocument = JsonConvert.DeserializeObject<JArray>(File.ReadAllText(taskJsonPath)) ?? new JArray();
            ValidatePolygonRotations(taskDocument);
            List<LabelStudioSegmentationTask> tasks = taskDocument.ToObject<List<LabelStudioSegmentationTask>>();

            data.NormalizeOutputPaths();
            data.EnsureYoloOutputDirectories();

            var result = new LabelStudioSegmentationImportResult
            {
                TaskJsonPath = taskJsonPath,
                ImageRoot = YoloDatasetImportPathService.ResolveImageRoot(taskJsonPath, imageRoot),
                TargetSplit = split
            };

            string imageDirectory = Path.Combine(data.OutputRootPath, "data", split, "images");
            Directory.CreateDirectory(imageDirectory);

            foreach (LabelStudioSegmentationTask task in tasks)
            {
                if (!TryImportTask(data, task, imageDirectory, result))
                {
                    result.SkippedTaskCount++;
                }
            }

            result.CategoryCount = data.ClassNamedList?.Count(item => !string.IsNullOrWhiteSpace(item?.Text)) ?? 0;
            data.SaveYoloDataYaml();
            return result;
        }

        private static void ValidatePolygonRotations(JArray taskDocument)
        {
            foreach (JObject task in taskDocument.OfType<JObject>())
            {
                JArray annotations = task.GetValue("annotations", StringComparison.OrdinalIgnoreCase) as JArray;
                IEnumerable<JObject> results = (annotations?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                    .SelectMany(annotation => (annotation.GetValue("result", StringComparison.OrdinalIgnoreCase) as JArray)
                        ?.OfType<JObject>() ?? Enumerable.Empty<JObject>());
                foreach (JObject result in results)
                {
                    JToken type = result.GetValue("type", StringComparison.OrdinalIgnoreCase);
                    if (type?.Type != JTokenType.String || !string.Equals((string)type, "polygonlabels", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    JObject value = result.GetValue("value", StringComparison.OrdinalIgnoreCase) as JObject;
                    RequireZeroRotation(result.GetValue("image_rotation", StringComparison.OrdinalIgnoreCase), "image_rotation", task);
                    RequireZeroRotation(value?.GetValue("rotation", StringComparison.OrdinalIgnoreCase), "value.rotation", task);
                }
            }
        }

        private static void RequireZeroRotation(JToken rotation, string field, JObject task)
        {
            if (rotation != null && (rotation.Type is not (JTokenType.Integer or JTokenType.Float) || (double)rotation != 0))
            {
                throw new InvalidDataException($"Label Studio polygon {field} must be zero for task '{task["id"]}'.");
            }
        }

        private static bool TryImportTask(
            LabelingProjectData data,
            LabelStudioSegmentationTask task,
            string imageDirectory,
            LabelStudioSegmentationImportResult result)
        {
            string imageValue = task?.Data?.Image ?? string.Empty;
            if (string.IsNullOrWhiteSpace(imageValue))
            {
                return false;
            }

            string sourcePath = YoloDatasetImportPathService.ResolveSourceImagePath(result.ImageRoot, imageValue);
            if (!File.Exists(sourcePath))
            {
                return false;
            }

            string fileName = YoloDatasetImportPathService.GetFileName(imageValue);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            string targetImagePath = Path.Combine(imageDirectory, fileName);
            File.Copy(sourcePath, targetImagePath, overwrite: true);

            using Image sourceImage = Image.FromFile(sourcePath);
            Dictionary<string, List<LabelingSegmentationObject>> segmentsByClass = BuildSegments(
                data,
                task,
                sourceImage.Size,
                result);

            if (segmentsByClass.Count > 0)
            {
                SaveSegmentationArtifacts(data, result.TargetSplit, fileName, sourceImage, segmentsByClass);
                result.ImportedSegmentFileCount++;
                result.ImportedResultCount += segmentsByClass.Values.Sum(list => list.Count);
            }

            result.ImportedTaskCount++;
            result.ImportedImagePaths.Add(targetImagePath);
            return true;
        }

        private static Dictionary<string, List<LabelingSegmentationObject>> BuildSegments(
            LabelingProjectData data,
            LabelStudioSegmentationTask task,
            Size fallbackImageSize,
            LabelStudioSegmentationImportResult result)
        {
            var segmentsByClass = new Dictionary<string, List<LabelingSegmentationObject>>(StringComparer.OrdinalIgnoreCase);
            IEnumerable<LabelStudioSegmentationResult> results = (task?.Annotations ?? new List<LabelStudioSegmentationAnnotation>())
                .SelectMany(annotation => annotation?.Result ?? new List<LabelStudioSegmentationResult>());

            foreach (LabelStudioSegmentationResult item in results)
            {
                if (!TryBuildSegment(data, item, fallbackImageSize, out string className, out LabelingSegmentationObject segment))
                {
                    result.SkippedResultCount++;
                    continue;
                }

                if (!segmentsByClass.TryGetValue(className, out List<LabelingSegmentationObject> segments))
                {
                    segments = new List<LabelingSegmentationObject>();
                    segmentsByClass.Add(className, segments);
                }

                segments.Add(segment);
            }

            return segmentsByClass;
        }

        private static bool TryBuildSegment(
            LabelingProjectData data,
            LabelStudioSegmentationResult item,
            Size fallbackImageSize,
            out string className,
            out LabelingSegmentationObject segment)
        {
            className = string.Empty;
            segment = null;
            if (item == null
                || !string.Equals(item.Type, "polygonlabels", StringComparison.OrdinalIgnoreCase)
                || item.Value?.PolygonLabels == null
                || item.Value.PolygonLabels.Length == 0)
            {
                return false;
            }

            className = ClassCatalogService.NormalizeClassName(item.Value.PolygonLabels[0]);
            int classIndex = ClassCatalogService.FindOrAddClass(data, className);
            Size imageSize = item.OriginalWidth > 0 && item.OriginalHeight > 0
                ? new Size(item.OriginalWidth, item.OriginalHeight)
                : fallbackImageSize;
            if (classIndex < 0 || imageSize.Width <= 0 || imageSize.Height <= 0)
            {
                return false;
            }

            List<Point> points = BuildPolygonPoints(item.Value.Points, imageSize);
            if (points.Count < 3)
            {
                return false;
            }

            segment = new LabelingSegmentationObject(points, data.ClassNamedList[classIndex]);
            return true;
        }

        private static List<Point> BuildPolygonPoints(IEnumerable<double[]> pointValues, Size imageSize)
        {
            var points = new List<Point>();
            foreach (double[] pointValue in pointValues ?? Enumerable.Empty<double[]>())
            {
                if (pointValue == null || pointValue.Length < 2)
                {
                    continue;
                }

                points.Add(new Point(
                    (int)Math.Round(pointValue[0] / 100D * imageSize.Width),
                    (int)Math.Round(pointValue[1] / 100D * imageSize.Height)));
            }

            return SegmentationGeometry.NormalizePolygon(points, imageSize, minimumDistance: 1);
        }

        private static void SaveSegmentationArtifacts(
            LabelingProjectData data,
            string targetSplit,
            string fileName,
            Image image,
            IReadOnlyDictionary<string, List<LabelingSegmentationObject>> segmentsByClass)
        {
            int originalValidationPercent = data.ProjectSettings.YoloDataset.ValidationPercent;
            int originalTestPercent = data.ProjectSettings.YoloDataset.TestPercent;
            try
            {
                if (string.Equals(targetSplit, YoloDatasetSplitService.ValidMode, StringComparison.OrdinalIgnoreCase))
                {
                    data.ProjectSettings.YoloDataset.ValidationPercent = 100;
                    data.ProjectSettings.YoloDataset.TestPercent = 0;
                }
                else if (string.Equals(targetSplit, YoloDatasetSplitService.TestMode, StringComparison.OrdinalIgnoreCase))
                {
                    data.ProjectSettings.YoloDataset.ValidationPercent = 0;
                    data.ProjectSettings.YoloDataset.TestPercent = 100;
                }
                else
                {
                    data.ProjectSettings.YoloDataset.ValidationPercent = 0;
                    data.ProjectSettings.YoloDataset.TestPercent = 0;
                }

                YoloSegmentationAnnotationService.SaveSegmentationAnnotations(
                    fileName,
                    image,
                    segmentsByClass,
                    data.ClassNamedList,
                    data);
            }
            finally
            {
                data.ProjectSettings.YoloDataset.ValidationPercent = originalValidationPercent;
                data.ProjectSettings.YoloDataset.TestPercent = originalTestPercent;
            }
        }

    }

}
