using System;
using System.Collections.Generic;
using System.Threading;
using ScreenPoint = (double X, double Y);

namespace MvcVisionSystem
{
    internal enum PointCloudDepthMode
    {
        Front,
        Through
    }

    /// <summary>Immutable selection preview in the original point cloud's row order.</summary>
    internal sealed class PointCloudPick
    {
        private PointCloudPick(PointCloudViewFrame frame, List<int> rows)
        {
            Frame = frame;
            Rows = rows.AsReadOnly();
        }

        internal PointCloudViewFrame Frame { get; }
        internal IReadOnlyList<int> Rows { get; }

        internal static (int? Row, bool Ambiguous) NearestFront(PointCloudViewFrame frame, ScreenPoint pixel,
            double radius, Func<int, bool> includeRow = null)
        {
            ArgumentNullException.ThrowIfNull(frame);
            if (!double.IsFinite(pixel.X) || !double.IsFinite(pixel.Y))
                throw new ArgumentException("The click coordinates must be finite.", nameof(pixel));
            if (!double.IsFinite(radius) || radius <= 0)
                throw new ArgumentOutOfRangeException(nameof(radius));
            if (!frame.Source.HasStablePointIds) return default;

            int? nearest = null;
            uint nearestId = 0;
            double best = radius;
            bool ambiguous = false;
            for (int row = 0; row < frame.Source.PointCount; row++)
            {
                bool front = frame.IsFront(row);
                if (!front && (nearest.HasValue || ambiguous || !frame.IsFrontTie(row))) continue;
                if (!frame.MayIntersect(row, pixel.X - best, pixel.Y - best, pixel.X + best, pixel.Y + best)
                    || !frame.TryGetProjection(row, out double x, out double y, out _)) continue;
                double dx = x - pixel.X, dy = y - pixel.Y;
                if (Math.Abs(dx) > best || Math.Abs(dy) > best) continue;
                double distance = double.Hypot(dx, dy);
                if (distance > best || (includeRow != null && !includeRow(row))) continue;
                if (!front)
                {
                    ambiguous = true;
                    continue;
                }
                uint id = frame.Source.GetPointId(row).Value;
                if (nearest.HasValue && distance == best && id >= nearestId) continue;
                nearest = row;
                nearestId = id;
                best = distance;
            }
            return (nearest, !nearest.HasValue && ambiguous);
        }

        internal static PointCloudPick Brush(PointCloudViewFrame frame, IReadOnlyList<ScreenPoint> stroke,
            double radius, PointCloudDepthMode mode, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentNullException.ThrowIfNull(stroke);
            if (!double.IsFinite(radius) || radius <= 0)
                throw new ArgumentOutOfRangeException(nameof(radius));
            if (stroke.Count == 0)
                throw new ArgumentException("A brush stroke requires at least one point.", nameof(stroke));

            ScreenPoint[] path = CopyGesture(stroke, nameof(stroke), cancellationToken);
            return Collect(frame, mode, path, radius, point =>
            {
                ScreenPoint previous = path[0];
                foreach (ScreenPoint current in path)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (WithinBrushSegment(previous, current, point, radius))
                        return true;
                    previous = current;
                }

                return false;
            }, cancellationToken);
        }

        internal static PointCloudPick Lasso(PointCloudViewFrame frame, IReadOnlyList<ScreenPoint> vertices,
            PointCloudDepthMode mode, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentNullException.ThrowIfNull(vertices);
            ScreenPoint[] polygon = CopyGesture(vertices, nameof(vertices), cancellationToken);
            if (polygon.Length > 1 && polygon[0] == polygon[^1])
                Array.Resize(ref polygon, polygon.Length - 1);
            if (!IsSimplePolygon(polygon, cancellationToken))
                throw new ArgumentException("A lasso requires a nondegenerate simple polygon.", nameof(vertices));

            return Collect(frame, mode, polygon, 0, point => InsideOrOnPolygon(polygon, point, cancellationToken), cancellationToken);
        }

        private static ScreenPoint[] CopyGesture(IReadOnlyList<ScreenPoint> gesture, string parameterName,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = new ScreenPoint[gesture.Count];
            for (int i = 0; i < snapshot.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ScreenPoint point = gesture[i];
                if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                    throw new ArgumentException("The gesture coordinates must be finite.", parameterName);
                snapshot[i] = point;
            }

            return snapshot;
        }

        private static PointCloudPick Collect(PointCloudViewFrame frame, PointCloudDepthMode mode,
            ScreenPoint[] gesture, double padding, Func<ScreenPoint, bool> contains, CancellationToken cancellationToken)
        {
            if (mode is not (PointCloudDepthMode.Front or PointCloudDepthMode.Through))
                throw new ArgumentOutOfRangeException(nameof(mode));

            double left = double.PositiveInfinity, top = double.PositiveInfinity;
            double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
            foreach (var point in gesture)
            {
                left = Math.Min(left, point.X - padding);
                top = Math.Min(top, point.Y - padding);
                right = Math.Max(right, point.X + padding);
                bottom = Math.Max(bottom, point.Y + padding);
            }

            var rows = new List<int>();
            for (int row = 0; row < frame.Source.PointCount; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((mode == PointCloudDepthMode.Through || frame.IsFront(row))
                    && frame.MayIntersect(row, left, top, right, bottom)
                    && frame.TryGetProjection(row, out double x, out double y, out _) && contains((x, y)))
                    rows.Add(row);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new PointCloudPick(frame, rows);
        }

        private static bool WithinBrushSegment(ScreenPoint a, ScreenPoint b, ScreenPoint point, double radius)
        {
            // Halve extreme coordinates before subtracting so a finite segment cannot overflow.
            double magnitude = Math.Max(MaxMagnitude(a), MaxMagnitude(b));
            if (magnitude > double.MaxValue / 4)
            {
                a = (a.X * 0.25, a.Y * 0.25);
                b = (b.X * 0.25, b.Y * 0.25);
                point = (point.X * 0.25, point.Y * 0.25);
                radius *= 0.25;
            }

            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double length = double.Hypot(dx, dy);
            double fromStartX = point.X - a.X;
            double fromStartY = point.Y - a.Y;
            if (length == 0)
                return double.Hypot(fromStartX, fromStartY) <= radius;

            double unitX = dx / length;
            double unitY = dy / length;
            if (fromStartX * unitX + fromStartY * unitY <= 0)
                return double.Hypot(fromStartX, fromStartY) <= radius;

            double fromEndX = point.X - b.X;
            double fromEndY = point.Y - b.Y;
            if (fromEndX * unitX + fromEndY * unitY >= 0)
                return double.Hypot(fromEndX, fromEndY) <= radius;

            double normalOffset = (point.X * unitY - point.Y * unitX) - (a.X * unitY - a.Y * unitX);
            return Math.Abs(normalOffset) <= radius;
        }

        private static bool IsSimplePolygon(ScreenPoint[] polygon, CancellationToken cancellationToken)
        {
            if (polygon.Length < 3)
                return false;

            // ponytail: compare edge pairs directly while gesture sizes remain bounded by interactive input.
            for (int i = 0; i < polygon.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ScreenPoint a = polygon[i];
                ScreenPoint b = polygon[(i + 1) % polygon.Length];
                ScreenPoint c = polygon[(i + 2) % polygon.Length];
                if (a == b || (Orientation(a, b, c) == 0 && (InSegmentBounds(a, b, c) || InSegmentBounds(b, c, a))))
                    return false;

                for (int j = i + 2; j < polygon.Length; j++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (i == 0 && j == polygon.Length - 1)
                        continue;
                    if (SegmentsIntersect(a, b, polygon[j], polygon[(j + 1) % polygon.Length]))
                        return false;
                }
            }

            return true;
        }

        private static bool InsideOrOnPolygon(ScreenPoint[] polygon, ScreenPoint point, CancellationToken cancellationToken)
        {
            bool inside = false;
            ScreenPoint previous = polygon[^1];
            foreach (ScreenPoint current in polygon)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double side = Orientation(previous, current, point);
                if (side == 0 && InSegmentBounds(previous, current, point))
                    return true;
                if ((previous.Y > point.Y) != (current.Y > point.Y) && (side > 0) == (current.Y > previous.Y))
                    inside = !inside;
                previous = current;
            }

            return inside;
        }

        private static bool SegmentsIntersect(ScreenPoint a, ScreenPoint b, ScreenPoint c, ScreenPoint d)
        {
            double abc = Orientation(a, b, c);
            double abd = Orientation(a, b, d);
            double cda = Orientation(c, d, a);
            double cdb = Orientation(c, d, b);
            if ((abc == 0 && InSegmentBounds(a, b, c)) || (abd == 0 && InSegmentBounds(a, b, d))
                || (cda == 0 && InSegmentBounds(c, d, a)) || (cdb == 0 && InSegmentBounds(c, d, b)))
                return true;

            return OppositeSigns(abc, abd) && OppositeSigns(cda, cdb);
        }

        private static bool OppositeSigns(double first, double second) =>
            (first > 0 && second < 0) || (first < 0 && second > 0);

        private static bool InSegmentBounds(ScreenPoint a, ScreenPoint b, ScreenPoint point) =>
            point.X >= Math.Min(a.X, b.X) && point.X <= Math.Max(a.X, b.X)
            && point.Y >= Math.Min(a.Y, b.Y) && point.Y <= Math.Max(a.Y, b.Y);

        private static double Orientation(ScreenPoint a, ScreenPoint b, ScreenPoint point)
        {
            double magnitude = Math.Max(MaxMagnitude(a), Math.Max(MaxMagnitude(b), MaxMagnitude(point)));
            if (magnitude > 1e150 || (magnitude > 0 && magnitude < 1e-150))
            {
                int exponent = -Math.ILogB(magnitude);
                a = (Math.ScaleB(a.X, exponent), Math.ScaleB(a.Y, exponent));
                b = (Math.ScaleB(b.X, exponent), Math.ScaleB(b.Y, exponent));
                point = (Math.ScaleB(point.X, exponent), Math.ScaleB(point.Y, exponent));
            }

            return (b.X - a.X) * (point.Y - a.Y) - (b.Y - a.Y) * (point.X - a.X);
        }

        private static double MaxMagnitude(ScreenPoint point) => Math.Max(Math.Abs(point.X), Math.Abs(point.Y));
    }
}
