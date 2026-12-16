using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using OpenCvSharp;
using CvPoint = OpenCvSharp.Point;
using Point = System.Drawing.Point;
using Size = System.Drawing.Size;

namespace MvcVisionSystem
{
    internal static class MaskBoundaryRedrawService
    {
        private const int SnapRadiusSquared = 9;
        private const byte ExistingArc = 1;
        private const byte ReplacementLine = 2;

        internal static bool TryBuildRegion(
            byte[] mask,
            Size size,
            IReadOnlyList<Point> points,
            out byte[] region,
            out MaskRegionOperation operation)
        {
            region = Array.Empty<byte>();
            operation = default;
            if (size.Width <= 0 || size.Height <= 0 || (long)size.Width * size.Height != mask?.Length
                || points == null || points.Count < 3)
                return false;

            var bounds = new Rectangle(Point.Empty, size);
            if (points.Any(point => !bounds.Contains(point)))
                return false;

            using var source = new Mat(size.Height, size.Width, MatType.CV_8UC1);
            Marshal.Copy(mask, 0, source.Data, mask.Length);
            Cv2.FindContours(source, out CvPoint[][] contours, out HierarchyIndex[] hierarchy,
                RetrievalModes.CComp, ContourApproximationModes.ApproxNone);

            if (!TrySnap(contours, points[0], out var start)
                || !TrySnap(contours, points[^1], out var end)
                || start.Contour != end.Contour || start.Index == end.Index)
                return false;

            CvPoint[] contour = contours[start.Contour];
            List<CvPoint> arc = GetShorterArc(contour, start.Index, end.Index, out int arcDirection);
            if (arc == null || arc.Distinct().Count() != arc.Count)
                return false;

            CvPoint[] line = points.Select(point => new CvPoint(point.X, point.Y)).ToArray();
            line[0] = arc[0];
            line[^1] = arc[^1];

            // Close the drawn line along the old arc. Collapse straight runs for intersection checks.
            CvPoint[] polygon = line.Concat(arc.Skip(1).SkipLast(1).Reverse()).ToArray();
            if (polygon.Distinct().Count() != polygon.Length)
                return false;
            CvPoint[] corners = Cv2.ApproxPolyDP(polygon, 0, true);
            if (!PolygonAnnotationService.IsValidSimplePolygon(
                corners.Select(point => new Point(point.X, point.Y)).ToArray(), size))
                return false;

            using var area = new Mat(size.Height, size.Width, MatType.CV_8UC1, Scalar.Black);
            Cv2.FillPoly(area, new[] { polygon }, Scalar.White);
            Cv2.Polylines(area, new[] { line }, false, new Scalar(ReplacementLine), 1, LineTypes.Link8);
            var pixels = new byte[mask.Length];
            Marshal.Copy(area.Data, pixels, 0, pixels.Length);

            int Index(CvPoint point) => point.Y * size.Width + point.X;

            int first = Index(arc[0]), last = Index(arc[^1]);
            foreach (CvPoint point in arc)
            {
                int index = Index(point);
                if (pixels[index] == ReplacementLine && index != first && index != last)
                    return false;
                pixels[index] = ExistingArc;
            }

            // The closed area may touch only the selected arc, including its two anchors.
            int retainedSteps = contour.Length - arc.Count;
            int retainedIndex = end.Index;
            for (int step = 0; step < retainedSteps; step++)
            {
                retainedIndex = Advance(retainedIndex, arcDirection, contour.Length);
                if (pixels[Index(contour[retainedIndex])] != 0)
                    return false;
            }
            for (int i = 0; i < contours.Length; i++)
            {
                if (i == start.Contour)
                    continue;
                foreach (CvPoint point in contours[i])
                {
                    if (pixels[Index(point)] != 0)
                        return false;
                }
            }

            bool? subtract = null;
            for (int i = 0; i < pixels.Length; i++)
            {
                if (pixels[i] == 0 || pixels[i] == ExistingArc)
                    continue;
                bool foreground = mask[i] != 0;
                if (subtract.HasValue && subtract.Value != foreground)
                    return false;
                subtract = foreground;
            }
            if (!subtract.HasValue)
                return false;

            var updated = (byte[])mask.Clone();
            bool changed = false;
            for (int i = 0; i < pixels.Length; i++)
            {
                byte pixel = pixels[i];
                bool change = subtract.Value
                    ? pixel == byte.MaxValue || (pixel == ExistingArc && i != first && i != last)
                    : pixel == byte.MaxValue || pixel == ReplacementLine;
                pixels[i] = change ? byte.MaxValue : (byte)0;
                if (!change)
                    continue;
                updated[i] = subtract.Value ? (byte)0 : byte.MaxValue;
                changed = true;
            }
            if (!changed)
                return false;

            // A new line can connect to another contour without crossing it at pixel resolution.
            // Check component and hole counts to reject those changes and narrow-neck splits.
            Marshal.Copy(updated, 0, source.Data, updated.Length);
            Cv2.FindContours(source, out CvPoint[][] _, out HierarchyIndex[] updatedHierarchy,
                RetrievalModes.CComp, ContourApproximationModes.ApproxSimple);
            if (hierarchy.Length != updatedHierarchy.Length
                || hierarchy.Count(item => item.Parent >= 0) != updatedHierarchy.Count(item => item.Parent >= 0))
                return false;

            region = pixels;
            operation = subtract.Value ? MaskRegionOperation.Subtract : MaskRegionOperation.Add;
            return true;
        }

        private static bool TrySnap(
            CvPoint[][] contours,
            Point point,
            out (int Contour, int Index) anchor)
        {
            anchor = default;
            long best = SnapRadiusSquared + 1;
            bool unique = false;
            for (int i = 0; i < contours.Length; i++)
            {
                CvPoint[] contour = contours[i];
                for (int j = 0; j < contour.Length; j++)
                {
                    long dx = (long)contour[j].X - point.X;
                    long dy = (long)contour[j].Y - point.Y;
                    long distance = dx * dx + dy * dy;
                    if (distance > SnapRadiusSquared || distance > best)
                        continue;
                    unique = distance < best;
                    best = distance;
                    anchor = (i, j);
                }
            }
            return unique && contours[anchor.Contour].Length >= 3;
        }

        private static List<CvPoint> GetShorterArc(CvPoint[] contour, int start, int end, out int direction)
        {
            direction = 0;
            int forwardCount = start < end ? end - start : contour.Length - start + end;
            int diagonals = 0, forwardDiagonals = 0;
            for (int i = 0, cursor = start; i < contour.Length; i++)
            {
                int next = Advance(cursor, 1, contour.Length);
                if (contour[cursor].X != contour[next].X && contour[cursor].Y != contour[next].Y)
                {
                    diagonals++;
                    if (i < forwardCount)
                        forwardDiagonals++;
                }
                cursor = next;
            }
            double diagonalExtra = Math.Sqrt(2) - 1;
            double forwardLength = forwardCount + forwardDiagonals * diagonalExtra;
            double backwardLength = contour.Length - forwardCount + (diagonals - forwardDiagonals) * diagonalExtra;
            if (Math.Abs(forwardLength - backwardLength) < 1e-9)
                return null;

            var arc = new List<CvPoint> { contour[start] };
            direction = forwardLength < backwardLength ? 1 : -1;
            for (int cursor = start; cursor != end;)
            {
                cursor = Advance(cursor, direction, contour.Length);
                arc.Add(contour[cursor]);
            }
            return arc;
        }

        private static int Advance(int index, int direction, int length)
            => (index + direction + length) % length;
    }
}
