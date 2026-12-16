using MvcVisionSystem._1._Core;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace MvcVisionSystem._3._Communication.Integration
{
    internal enum BoxEstimateHold { None, Frame, Fit, Tilt, Precision }

    /// <summary>One pre-associated pair. Box overlap, directed front and CAD equivalence are separate measurements.</summary>
    internal sealed record OrientedEstimateReview(BoxEstimateHold Hold, PointCloudOrientedBox Estimate,
        double? VolumeIoU, double? FrontDegrees, CadPoseReview Pose)
    {
        internal static double? ImageIoU(AssemblyFrame expected, OrientedBoxAnnotation reference,
            AssemblyFrame actual, OrientedBoxAnnotation estimate)
        {
            static bool Digest(string value) => value?.Length == 64 && value.All(Uri.IsHexDigit);
            if (expected?.Capture == null || expected != actual || reference == null || estimate == null
                || string.IsNullOrWhiteSpace(expected.Capture.LotId) || string.IsNullOrWhiteSpace(expected.Capture.SpecimenId)
                || string.IsNullOrWhiteSpace(expected.Capture.PartId) || string.IsNullOrWhiteSpace(expected.Capture.CaptureId)
                || !Digest(expected.ImageSha256) || !Digest(expected.AlignmentSha256) || !Digest(expected.LabelBookSha256)
                || reference.ClassIndex != estimate.ClassIndex || !InFrame(reference) || !InFrame(estimate)) return null;

            Point2d delta = estimate.Center - reference.Center;
            var (sin, cos) = Math.SinCos(reference.AngleDegrees * Math.PI / 180);
            return Overlap(new Point3d(reference.LongSide, reference.ShortSide, 1),
                new Point3d(estimate.LongSide, estimate.ShortSide, 1),
                new Point3d(delta.X * cos + delta.Y * sin, delta.Y * cos - delta.X * sin, 0),
                estimate.AngleDegrees - reference.AngleDegrees);

            bool InFrame(OrientedBoxAnnotation box) => box.GetCorners().All(p =>
                p.X >= 0 && p.X <= expected.ImageSize.Width && p.Y >= 0 && p.Y <= expected.ImageSize.Height);
        }

        internal static OrientedEstimateReview FitAndCompare(PointCloudRegistrationFrame expected, PointCloudOrientedBox reference,
            PointCloudRegistrationFrame actual, IReadOnlyCollection<uint> pointIds, Point3d? upLock = null, Point3d? frontLock = null,
            CadPoseReference model = null, string approvedSha256 = null, C3DCameraCalibration calibration = null,
            CadPoseObservation pose = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reference == null || expected?.Verified != true || actual?.Verified != true
                || expected.Identity != actual.Identity || expected.SourceSha256 != actual.SourceSha256
                || expected.FrameId != actual.FrameId || expected.Unit != actual.Unit
                || expected.EditGeneration != actual.EditGeneration || expected.Saved.Revision != actual.Saved.Revision
                || expected.Saved.Hash != actual.Saved.Hash)
                return new(BoxEstimateHold.Frame, null, null, null, null);

            var cad = model == null && approvedSha256 == null && calibration == null && pose == null ? null
                : CadPoseReview.Evaluate(model, approvedSha256, calibration, actual, pose, cancellationToken);
            PointCloudOrientedBox estimate;
            try
            {
                estimate = PointCloudOrientedBox.Fit(actual.Cloud, pointIds, upLock, frontLock, cancellationToken);
            }
            catch (ArgumentException) { return new(BoxEstimateHold.Fit, null, null, null, cad); }

            double x = Dot(estimate.Front, reference.Front), y = Dot(estimate.Front, reference.Left);
            double? front = reference.FrontLocked && estimate.FrontLocked
                ? Math.Acos(Math.Clamp(x, -1, 1)) * 180 / Math.PI : null;
            // A shared extrusion axis is essential. A tilted solid cannot be scored from its projected footprint.
            if (Math.Abs(Dot(estimate.Up, reference.Front)) > 1e-9 || Math.Abs(Dot(estimate.Up, reference.Left)) > 1e-9)
                return new(BoxEstimateHold.Tilt, estimate, null, front, cad);

            Point3d delta = estimate.Center - reference.Center;
            var local = new Point3d(Dot(delta, reference.Front), Dot(delta, reference.Left), Dot(delta, reference.Up));
            var iou = Overlap(reference.Dimensions, estimate.Dimensions, local, Math.Atan2(y, x) * 180 / Math.PI);
            return new(iou.HasValue ? BoxEstimateHold.None : BoxEstimateHold.Precision, estimate, iou, front, cad);
        }

        // Work in the reference frame and scale before OpenCV's single-precision rectangle intersection.
        private static double? Overlap(Point3d a, Point3d b, Point3d offset, double angle)
        {
            double scale = Math.Max(Math.Max(a.X, a.Y), Math.Max(b.X, b.Y));
            double depth = Math.Max(a.Z, b.Z);
            double dx = offset.X / scale, dy = offset.Y / scale, dz = Math.Abs(offset.Z / depth);
            if (!double.IsFinite(dx) || !double.IsFinite(dy) || !double.IsFinite(dz)) return null;
            if (Math.Abs(dx) > 2 || Math.Abs(dy) > 2 || dz > 1) return 0;
            double w = a.X / scale, h = a.Y / scale, u = b.X / scale, v = b.Y / scale;
            double z1 = a.Z / depth, z2 = b.Z / depth;
            double thickness = Math.Min(Math.Min(z1, z2), (z1 + z2) / 2 - dz);
            if (thickness <= 0) return 0;
            if (Math.Min(Math.Min(w, h), Math.Min(u, v)) < 1e-5) return null;

            var first = new RotatedRect(new Point2f(), new Size2f((float)w, (float)h), 0);
            var second = new RotatedRect(new Point2f((float)dx, (float)dy), new Size2f((float)u, (float)v), (float)(angle % 180));
            var kind = Cv2.RotatedRectangleIntersection(first, second, out Point2f[] polygon);
            if (kind == RectanglesIntersectTypes.None || polygon.Length < 3) return 0;
            double area = kind == RectanglesIntersectTypes.Full ? Math.Min(w * h, u * v) : Cv2.ContourArea(polygon, false);
            if (!double.IsFinite(area) || area > Math.Min(w * h, u * v) * 1.00001) return null;
            double intersection = Math.Min(area, Math.Min(w * h, u * v)) * thickness;
            double union = w * h * z1 + u * v * z2 - intersection;
            return union > 0 ? Math.Clamp(intersection / union, 0, 1) : null;
        }

        private static double Dot(Point3d a, Point3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    }
}
