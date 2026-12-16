using MvcVisionSystem._1._Core;
using MvcVisionSystem.Yolo;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Size = System.Drawing.Size;

namespace MvcVisionSystem
{
    internal static class PreviousBoxTransferService
    {
        internal sealed record Request(
            string PreviousImage, string CurrentImage, Size Size,
            string[] PreviousLabelPaths, string[] CurrentLabelPaths, string[] ClassNames);

        internal sealed record FileStamp(string Path, long Length, DateTime LastWriteUtc)
        {
            internal static FileStamp Read(string path)
            {
                var info = new FileInfo(path);
                return info.Exists ? new FileStamp(path, info.Length, info.LastWriteTimeUtc) : new FileStamp(path, -1, default);
            }
        }

        internal sealed record Result(string Status, YoloWorkerSmokeCandidate Candidate = null, FileStamp[] InputFiles = null)
        {
            internal bool InputsAreCurrent()
            {
                try { return InputFiles.All(stamp => stamp == FileStamp.Read(stamp.Path)); }
                catch (Exception error) when (IsInputError(error)) { return false; }
            }
        }

        internal static object ReadUnlabeledTargetIdentity(
            LabelingProjectData data, string recipe, string imagePath, Size imageSize)
        {
            if (data == null || string.IsNullOrWhiteSpace(imagePath) || imageSize.IsEmpty)
                return null;

            try
            {
                FileStamp image = FileStamp.Read(imagePath);
                if (image.Length < 0)
                    return null;

                string[] labelPaths = YoloAnnotationService.GetCandidateLabelPaths(imagePath, data).ToArray();
                foreach (string labelPath in labelPaths)
                {
                    try
                    {
                        File.GetAttributes(labelPath);
                        return null;
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                }

                return (data, recipe, image, imageSize, string.Join("|", labelPaths));
            }
            catch (Exception error) when (IsInputError(error) || error is System.Security.SecurityException) { return null; }
        }

        internal static Result Search(Request request)
        {
            try
            {
                FileStamp[] files = new[] { request.PreviousImage, request.CurrentImage }
                    .Concat(request.PreviousLabelPaths).Concat(request.CurrentLabelPaths)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Select(FileStamp.Read).ToArray();
                var classes = request.ClassNames.Select(name => new LabelClass { Text = name }).ToArray();
                if (request.CurrentLabelPaths.Any(path => FileStamp.Read(path).Length > 0))
                    return new Result("Blocked");

                string previousLabel = request.PreviousLabelPaths.FirstOrDefault(File.Exists);
                if (previousLabel == null)
                    return new Result("NeedSingleBox");

                using var previous = new Bitmap(request.PreviousImage);
                using var current = new Bitmap(request.CurrentImage);
                if (previous.Size != request.Size || current.Size != request.Size)
                    return new Result("Unavailable");

                YoloAnnotationService.EnsureAnnotationImageIdentity(request.PreviousImage, previousLabel);
                YoloAnnotationLoadResult saved = YoloAnnotationService.LoadAnnotationRectanglesWithDiagnostics(previousLabel, classes, previous.Size);
                if (saved.HasErrors || saved.Annotations.Count != 1)
                    return new Result("NeedSingleBox");

                var group = saved.Annotations.Single();
                if (group.Value.Count != 1 || request.ClassNames.Count(name => string.Equals(name, group.Key, StringComparison.OrdinalIgnoreCase)) != 1)
                    return new Result("NeedSingleBox");

                Rectangle originalBounds = group.Value[0];
                var matcher = new TemplateMatchingAutoLabelService();
                using Bitmap template = matcher.CloneTemplateImage(previous, originalBounds, out _);
                if (template == null) return new Result("Unavailable");

                using Mat templatePixels = BitmapConverter.ToMat(template);
                using var templateGray = new Mat();
                Cv2.CvtColor(templatePixels, templateGray, ColorConversionCodes.BGR2GRAY);
                Cv2.MinMaxLoc(templateGray, out double minimum, out double maximum);
                if (minimum >= maximum) return new Result("Unavailable");

                var options = new TemplateMatchingAutoLabelOptions { ExcludeSourceRegion = false };
                TemplateMatchingAutoLabelResult search = matcher.MatchImageWithTemplate(current, template, group.Key, options);
                if (!search.Succeeded) return new Result("Unavailable");
                if (search.CandidateLimitReached || search.Candidates.Count > 1) return new Result("Ambiguous");
                if (search.Candidates.Count == 0) return new Result("Missing");

                var candidate = search.Candidates[0];
                string refinementStatus = RefineTranslation(current, matcher, templateGray, options, candidate);
                if (refinementStatus != null) return new Result(refinementStatus);

                // ponytail: this path handles local translation of one object. Keep distant lookalikes out.
                if (!originalBounds.IntersectsWith(candidate.ToRectangle()))
                    return new Result("Outside");

                candidate.ClassName = group.Key;
                candidate.ClassId = Array.IndexOf(request.ClassNames, group.Key);
                var result = new Result("Preview", candidate, files);
                return result.InputsAreCurrent() ? result : new Result("Unavailable");
            }
            catch (Exception error) when (IsInputError(error))
            {
                return new Result("Unavailable");
            }
        }

        private static string RefineTranslation(
            Bitmap current, TemplateMatchingAutoLabelService matcher, Mat templateGray,
            TemplateMatchingAutoLabelOptions options, YoloWorkerSmokeCandidate candidate)
        {
            Rectangle estimate = candidate.ToRectangle();
            if (Math.Abs(estimate.Width - templateGray.Width) > 1 || Math.Abs(estimate.Height - templateGray.Height) > 1)
                return "Unavailable";

            // The SDK can refine on a half-size image. Resolve the last two
            // pixels at full resolution and preserve the saved box dimensions.
            var searchBounds = new Rectangle(estimate.X, estimate.Y, templateGray.Width, templateGray.Height);
            searchBounds.Inflate(2, 2);
            searchBounds.Intersect(new Rectangle(System.Drawing.Point.Empty, current.Size));
            if (searchBounds.Width < templateGray.Width || searchBounds.Height < templateGray.Height)
                return "Unavailable";

            using Bitmap patch = matcher.CloneTemplateImage(current, searchBounds, out _);
            if (patch == null) return "Unavailable";

            using Mat patchPixels = BitmapConverter.ToMat(patch);
            using var patchGray = new Mat();
            Cv2.CvtColor(patchPixels, patchGray, ColorConversionCodes.BGR2GRAY);
            using var scores = new Mat();
            Cv2.MatchTemplate(patchGray, templateGray, scores, options.MatchMode);
            Cv2.MinMaxLoc(scores, out _, out double confidence, out _, out OpenCvSharp.Point position);
            if (!double.IsFinite(confidence) || confidence < options.MinimumScore)
                return "Missing";

            for (int y = 0; y < scores.Rows; y++)
                for (int x = 0; x < scores.Cols; x++)
                    if ((x != position.X || y != position.Y) && Math.Abs(scores.At<float>(y, x) - confidence) <= 1e-6D)
                        return "Ambiguous";

            candidate.X = searchBounds.X + position.X;
            candidate.Y = searchBounds.Y + position.Y;
            candidate.Width = templateGray.Width;
            candidate.Height = templateGray.Height;
            candidate.Confidence = confidence;
            return null;
        }

        internal static bool IsInputError(Exception error)
            => error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                or InvalidDataException or YoloImageIdentityCollisionException or ExternalException or OpenCVException;
    }
}
