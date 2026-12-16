using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Threading;

namespace MvcVisionSystem
{
    internal enum PointCloudBoxConvention
    {
        // Forward/left/up coordinates, length/width/height, rotation columns are local axes in world space.
        ForwardLeftUpBoxToWorld,
        // Right/down/forward coordinates, width/height/length, rotation rows are local axes in world space.
        RightDownForwardWorldToBox
    }

    internal readonly record struct PointCloudBoxCoordinates(
        PointCloudBoxConvention Convention, Point3d Center, Point3d Dimensions,
        Point3d Row0, Point3d Row1, Point3d Row2, bool UpLocked, bool FrontLocked);

    /// <summary>Oriented annotation in the source's right-handed XYZ frame and length unit.</summary>
    internal sealed class PointCloudOrientedBox
    {
        private const double AxisTolerance = 1e-9;

        private PointCloudOrientedBox(
            Point3d center, Point3d dimensions, Point3d front, Point3d left, Point3d up, bool upLocked, bool frontLocked)
        {
            if (!Finite(center) || !Finite(dimensions) || dimensions.X <= 0 || dimensions.Y <= 0 || dimensions.Z <= 0)
                throw new ArgumentException("A box requires a finite center and positive dimensions.");
            if (!UnitAxis(front) || !UnitAxis(left) || !UnitAxis(up) || Math.Abs(Dot(front, up)) > AxisTolerance
                || Largest(Cross(up, front) - left) > AxisTolerance)
                throw new ArgumentException("Box axes must be a right-handed orthonormal frame.");

            Center = center;
            Dimensions = dimensions;
            Front = front;
            Left = left;
            Up = up;
            UpLocked = upLocked;
            FrontLocked = frontLocked;
            var corners = new HashSet<Point3d>();
            foreach (Point3d corner in Corners())
                if (!Finite(corner) || !corners.Add(corner))
                    throw new ArgumentException("Box corners cannot be represented in the source coordinate range.");
        }

        internal Point3d Center { get; }
        internal Point3d Dimensions { get; }
        internal Point3d Front { get; }
        internal Point3d Left { get; }
        internal Point3d Up { get; }
        internal bool UpLocked { get; }
        internal bool FrontLocked { get; }

        // Heading equivalence about the fitted up axis. A marked front makes a half-turn significant.
        internal int HeadingPeriodDegrees => FrontLocked ? 360
            : Math.Abs(Dimensions.X - Dimensions.Y) <= 1e-6 * Math.Max(Dimensions.X, Dimensions.Y) ? 90 : 180;

        internal static PointCloudOrientedBox Fit(
            PointCloudInput source, IReadOnlyCollection<uint> pointIds, Point3d? upLock = null, Point3d? frontLock = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(pointIds);
            cancellationToken.ThrowIfCancellationRequested();
            if (!source.HasStablePointIds || pointIds.Count < 4 || pointIds.Count > source.PointCount)
                throw new ArgumentException("A box requires at least four identified points.", nameof(pointIds));

            var ids = new HashSet<uint>(pointIds);
            if (ids.Count != pointIds.Count)
                throw new ArgumentException("The selection contains duplicate point IDs.", nameof(pointIds));

            // Order the fit by ID rather than file row, display index or gesture order.
            var points = new Point3d[ids.Count];
            var keys = new uint[ids.Count];
            int index = 0;
            for (int row = 0; row < source.PointCount; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                uint id = source.GetPointId(row).Value;
                if (!ids.Contains(id)) continue;
                var (x, y, z) = source.GetPosition(row);
                keys[index] = id;
                points[index++] = new Point3d(x, y, z);
            }
            if (index != ids.Count)
                throw new ArgumentException("A selected point ID is absent from this cloud.", nameof(pointIds));
            Array.Sort(keys, points);

            Point3d origin = points[0];
            double scale = 0;
            for (int i = 0; i < points.Length; i++)
            {
                points[i] -= origin;
                scale = Math.Max(scale, Largest(points[i]));
            }
            if (!double.IsFinite(scale) || scale == 0)
                throw new ArgumentException("The selected points have no representable extent.", nameof(pointIds));

            // A principal axis defines a candidate plane, not a minimum-volume guarantee.
            using var samples = new Mat(points.Length, 3, MatType.CV_64FC1);
            using var mean = new Mat();
            using var axes = new Mat();
            using var variance = new Mat();
            for (int i = 0; i < points.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                samples.Set(i, 0, points[i].X / scale);
                samples.Set(i, 1, points[i].Y / scale);
                samples.Set(i, 2, points[i].Z / scale);
            }
            Cv2.PCACompute(samples, mean, axes, variance, 3);
            cancellationToken.ThrowIfCancellationRequested();
            double major = variance.Get<double>(0), middle = variance.Get<double>(1), minor = variance.Get<double>(2);
            if (!(major > 0 && minor > 1e-12 * major))
                throw new ArgumentException("The selected points do not resolve three independent dimensions.", nameof(pointIds));

            Point3d front, up;
            if (frontLock.HasValue)
            {
                front = Normalize(frontLock.Value);
                up = upLock.HasValue ? Normalize(upLock.Value)
                    : Canonical(Cross(front, LongEdge(points, scale, front, cancellationToken)));
            }
            else
            {
                if (!upLock.HasValue && middle - minor <= 1e-9 * major)
                    throw new ArgumentException("The up axis is ambiguous. Supply an up or front direction.", nameof(upLock));
                up = upLock.HasValue ? Normalize(upLock.Value)
                    : Canonical(new Point3d(axes.Get<double>(2, 0), axes.Get<double>(2, 1), axes.Get<double>(2, 2)));
                front = Canonical(LongEdge(points, scale, up, cancellationToken));
            }
            if (Math.Abs(Dot(front, up)) > AxisTolerance)
                throw new ArgumentException("Locked front and up axes must be perpendicular.");

            Point3d left = Normalize(Cross(up, front));
            // Recompute support distances in full source precision after the projected rectangle fit.
            var low = new Point3d();
            var high = new Point3d();
            foreach (Point3d point in points)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double x = Dot(point, front), y = Dot(point, left), z = Dot(point, up);
                low = new Point3d(Math.Min(low.X, x), Math.Min(low.Y, y), Math.Min(low.Z, z));
                high = new Point3d(Math.Max(high.X, x), Math.Max(high.Y, y), Math.Max(high.Z, z));
            }
            Point3d extent = high - low;
            Point3d midpoint = low + extent * 0.5;
            Point3d center = origin + (front * midpoint.X + left * midpoint.Y + up * midpoint.Z);
            return new PointCloudOrientedBox(center, extent, front, left, up, upLock.HasValue, frontLock.HasValue);
        }

        // Solve the remaining rotation around a known axis, even when the footprint is square.
        private static Point3d LongEdge(Point3d[] points, double scale, Point3d normal, CancellationToken token)
        {
            Point3d seed = Math.Abs(normal.X) < 0.8 ? new Point3d(1, 0, 0) : new Point3d(0, 1, 0);
            Point3d u = Normalize(seed - normal * Dot(seed, normal));
            Point3d v = Cross(normal, u);
            var projection = new Point2f[points.Length];
            for (int i = 0; i < points.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                projection[i] = new Point2f((float)(Dot(points[i], u) / scale), (float)(Dot(points[i], v) / scale));
            }
            RotatedRect rectangle = Cv2.MinAreaRect(projection);
            double angle = rectangle.Angle + (rectangle.Size.Width < rectangle.Size.Height ? 90 : 0);
            var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
            return Normalize(u * cos + v * sin);
        }

        internal IEnumerable<Point3d> Corners()
        {
            for (int i = 0; i < 8; i++)
            {
                Point3d offset = Front * ((i & 1) == 0 ? -Dimensions.X / 2 : Dimensions.X / 2)
                    + Left * ((i & 2) == 0 ? -Dimensions.Y / 2 : Dimensions.Y / 2)
                    + Up * ((i & 4) == 0 ? -Dimensions.Z / 2 : Dimensions.Z / 2);
                yield return Center + offset;
            }
        }

        internal PointCloudBoxCoordinates Export(PointCloudBoxConvention convention) => convention switch
        {
            PointCloudBoxConvention.ForwardLeftUpBoxToWorld => new(convention, Center, Dimensions,
                new Point3d(Front.X, Left.X, Up.X), new Point3d(Front.Y, Left.Y, Up.Y), new Point3d(Front.Z, Left.Z, Up.Z),
                UpLocked, FrontLocked),
            PointCloudBoxConvention.RightDownForwardWorldToBox => new(convention, ToCamera(Center),
                new Point3d(Dimensions.Y, Dimensions.Z, Dimensions.X), ToCamera(-Left), ToCamera(-Up), ToCamera(Front),
                UpLocked, FrontLocked),
            _ => throw new ArgumentOutOfRangeException(nameof(convention))
        };

        internal static PointCloudOrientedBox Import(PointCloudBoxCoordinates data)
        {
            var (a, b, c) = (data.Row0, data.Row1, data.Row2);
            return data.Convention switch
            {
                PointCloudBoxConvention.ForwardLeftUpBoxToWorld => new(data.Center, data.Dimensions,
                    new Point3d(a.X, b.X, c.X), new Point3d(a.Y, b.Y, c.Y), new Point3d(a.Z, b.Z, c.Z),
                    data.UpLocked, data.FrontLocked),
                PointCloudBoxConvention.RightDownForwardWorldToBox => new(FromCamera(data.Center),
                    new Point3d(data.Dimensions.Z, data.Dimensions.X, data.Dimensions.Y),
                    FromCamera(c), -FromCamera(a), -FromCamera(b), data.UpLocked, data.FrontLocked),
                _ => throw new ArgumentOutOfRangeException(nameof(data))
            };
        }

        private static Point3d ToCamera(Point3d p) => new(-p.Y, -p.Z, p.X);
        private static Point3d FromCamera(Point3d p) => new(p.Z, -p.X, -p.Y);
        private static bool Finite(Point3d p) => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z);
        private static double Largest(Point3d p) => Math.Max(Math.Abs(p.X), Math.Max(Math.Abs(p.Y), Math.Abs(p.Z)));
        private static double Dot(Point3d a, Point3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        private static bool UnitAxis(Point3d p) => Finite(p) && Math.Abs(Dot(p, p) - 1) <= AxisTolerance;
        private static Point3d Cross(Point3d a, Point3d b) =>
            new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

        private static Point3d Normalize(Point3d p)
        {
            double scale = Largest(p);
            if (!double.IsFinite(scale) || scale == 0)
                throw new ArgumentException("A box axis must be finite and nonzero.");
            var scaled = new Point3d(p.X / scale, p.Y / scale, p.Z / scale);
            return scaled * (1 / Math.Sqrt(Dot(scaled, scaled)));
        }

        private static Point3d Canonical(Point3d p)
        {
            double largest = Largest(p);
            double direction = Math.Abs(p.X) == largest ? p.X : Math.Abs(p.Y) == largest ? p.Y : p.Z;
            return direction < 0 ? -p : p;
        }
    }
}
