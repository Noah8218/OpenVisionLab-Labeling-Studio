using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace MvcVisionSystem
{
    internal readonly record struct CloudVector(double X, double Y, double Z);

    /// <summary>Immutable projection and pixel visibility in the point cloud's original row order.</summary>
    internal sealed class PointCloudViewFrame
    {
        private const double AxisTolerance = 1e-9;
        private const int MinimumCompactPointCount = 200_000;

        private readonly (double X, double Y, double Depth)[] projections;
        private readonly int[] pixelIndices;
        private readonly BitArray frontRows;
        private readonly BitArray tiedRows;
        private readonly CloudVector eye, right, up, forward;
        private readonly double pixelsPerUnit, near, far, centerX, centerY;

        internal PointCloudViewFrame(
            PointCloudInput source, int width, int height, CloudVector eye, CloudVector right, CloudVector up,
            CloudVector forward, double pixelsPerUnit, double near, double far, CancellationToken cancellationToken = default)
            : this(source, width, height, eye, right, up, forward, pixelsPerUnit, near, far, null, null, cancellationToken)
        {
        }

        private PointCloudViewFrame(
            PointCloudInput source, int width, int height, CloudVector eye, CloudVector right, CloudVector up,
            CloudVector forward, double pixelsPerUnit, double near, double far, int[] rows,
            (double X, double Y, double Depth)[] motionBuffer, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            if (!IsFinite(eye))
                throw new ArgumentException("The camera eye must be finite.", nameof(eye));
            ValidateAxes(right, up, forward);
            if (!double.IsFinite(pixelsPerUnit) || pixelsPerUnit <= 0)
                throw new ArgumentOutOfRangeException(nameof(pixelsPerUnit));
            if (!double.IsFinite(near) || near < 0)
                throw new ArgumentOutOfRangeException(nameof(near));
            if (!double.IsFinite(far) || far < near)
                throw new ArgumentOutOfRangeException(nameof(far));
            cancellationToken.ThrowIfCancellationRequested();

            this.eye = eye;
            this.right = right;
            this.up = up;
            this.forward = forward;
            this.near = near;
            this.far = far;
            this.pixelsPerUnit = pixelsPerUnit;
            Source = source;
            Width = width;
            Height = height;
            centerX = (width - 1) / 2d;
            centerY = (height - 1) / 2d;
            int rowCount = rows?.Length ?? source.PointCount;
            long pixels = (long)width * height;
            bool compact = rows == null && rowCount >= MinimumCompactPointCount && pixels <= int.MaxValue;
            if (compact)
                pixelIndices = new int[rowCount];
            else
                projections = motionBuffer ?? new (double X, double Y, double Depth)[rowCount];
            frontRows = new BitArray(rowCount);
            // Reuse bounded pixel owners during motion instead of rebuilding a dictionary per sample.
            // Keep large or very sparse projections on coordinate keys.
            int[] dense = pixels <= 4 * 1024 * 1024 && pixels <= (rows == null ? 16L : 128L) * rowCount
                ? ArrayPool<int>.Shared.Rent((int)pixels) : null;
            var sparse = dense == null ? new Dictionary<(int X, int Y), int>() : null;
            bool indexPixels = compact || dense != null;
            bool replacedTie = false;
            double[] depths = null;
            try
            {
                // Only the visibility pass needs a depth table. Every owner points to a
                // visible row written in this pass, so stale entries are never consulted.
                if (compact) depths = ArrayPool<double>.Shared.Rent(rowCount);
                if (dense != null)
                    Array.Clear(dense, 0, (int)pixels);
                // Hoist the camera components out of the full-resolution loop. Keep the same
                // operation order as ProjectCoordinates for subpixel picks.
                var (ex, ey, ez) = eye;
                var (rx, ry, rz) = right;
                var (ux, uy, uz) = up;
                var (fx, fy, fz) = forward;
                for (int row = 0; row < rowCount; row++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (sx, sy, sz) = source.GetPosition(rows?[row] ?? row);
                    double dx = sx - ex, dy = sy - ey, dz = sz - ez;
                    double x = centerX + (dx * rx + dy * ry + dz * rz) * pixelsPerUnit;
                    double y = centerY - (dx * ux + dy * uy + dz * uz) * pixelsPerUnit;
                    double depth = dx * fx + dy * fy + dz * fz;
                    if (!(x >= -0.5 && x < width - 0.5 && y >= -0.5 && y < height - 0.5
                        && depth >= near && depth <= far))
                    {
                        if (compact) pixelIndices[row] = -1;
                        else projections[row] = (0, 0, -1);
                        continue;
                    }

                    int px = GetPixel(x), py = GetPixel(y);
                    int pixelIndex = indexPixels ? py * width + px : -1;
                    if (compact)
                    {
                        pixelIndices[row] = pixelIndex;
                        depths[row] = depth;
                    }
                    else
                    {
                        projections[row] = (x, y, depth);
                    }
                    // Zero is empty. Keep the nearest row even for a tie so a later nearer point
                    // can resolve it. Only a unique nearest row has its front bit set.
                    ref int owner = ref (dense != null
                        ? ref dense[pixelIndex]
                        : ref CollectionsMarshal.GetValueRefOrAddDefault(sparse, (px, py), out _));
                    if (owner != 0)
                    {
                        int previous = owner - 1;
                        double nearestDepth = compact ? depths[previous] : projections[previous].Depth;
                        if (depth > nearestDepth)
                            continue;
                        if (depth == nearestDepth)
                        {
                            tiedRows ??= new BitArray(rowCount);
                            if (frontRows[previous])
                            {
                                tiedRows[previous] = true;
                                frontRows[previous] = false;
                            }
                            tiedRows[row] = true;
                            continue;
                        }
                        if (!frontRows[previous]) replacedTie = true;
                        frontRows[previous] = false;
                    }
                    owner = row + 1;
                    frontRows[row] = true;
                }
                // A nearer sample may supersede an entire group at the same depth.
                // Only those frames need to reconcile provisional ties with the final pixel owners.
                if (replacedTie)
                {
                    for (int row = 0; row < rowCount; row++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!tiedRows[row]) continue;
                        int owner;
                        double depth;
                        if (compact)
                        {
                            int pixel = pixelIndices[row];
                            owner = (dense != null ? dense[pixel] : sparse[(pixel % width, pixel / width)]) - 1;
                            depth = depths[row];
                        }
                        else
                        {
                            var (x, y, storedDepth) = projections[row];
                            int px = GetPixel(x), py = GetPixel(y);
                            owner = (dense != null ? dense[py * width + px] : sparse[(px, py)]) - 1;
                            depth = storedDepth;
                        }
                        tiedRows[row] = !frontRows[owner] && depth == (compact ? depths[owner] : projections[owner].Depth);
                    }
                }
                if (rows != null)
                    CullMotionOverlaps(dense, sparse, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                if (depths != null)
                    ArrayPool<double>.Shared.Return(depths);
                if (dense != null)
                    ArrayPool<int>.Shared.Return(dense);
            }
        }

        // On sparse motion frames, the two faces of a thin sheet can straddle a pixel
        // boundary. Only the three adjacent pixels towards the sample can be within 0.5 px.
        private void CullMotionOverlaps(int[] dense, Dictionary<(int X, int Y), int> sparse, CancellationToken token)
        {
            for (int row = 0; row < frontRows.Length; row++)
            {
                token.ThrowIfCancellationRequested();
                if (!frontRows[row]) continue;
                var (x, y, depth) = projections[row];
                int px = GetPixel(x), py = GetPixel(y);
                int nx = x < px ? px - 1 : px + 1;
                int ny = y < py ? py - 1 : py + 1;
                if (Occluded(nx, py) || Occluded(px, ny) || Occluded(nx, ny))
                    frontRows[row] = false;

                bool Occluded(int u, int v)
                {
                    if ((uint)u >= (uint)Width || (uint)v >= (uint)Height) return false;
                    int owner = dense != null ? dense[v * Width + u] : sparse.GetValueOrDefault((u, v));
                    if (owner == 0) return false;
                    var other = projections[owner - 1];
                    double dx = x - other.X, dy = y - other.Y;
                    return other.Depth < depth && dx * dx + dy * dy <= 0.25;
                }
            }
        }

        internal PointCloudInput Source { get; }
        internal int Width { get; }
        internal int Height { get; }

        internal static IEnumerable<PointCloudDisplayPoint> ProjectMotion(
            PointCloudInput source, int width, int height, CloudVector eye, CloudVector right, CloudVector up,
            CloudVector forward, double pixelsPerUnit, double near, double far, int[] rows,
            PointCloudSelection selection, CancellationToken token, PointCloudLabelRows labelRows = null)
        {
            ArgumentNullException.ThrowIfNull(rows);
            if (labelRows != null && !ReferenceEquals(source, labelRows.Source))
                throw new ArgumentException("Display rows must belong to the projected source.", nameof(labelRows));
            token.ThrowIfCancellationRequested();
            // This frame never escapes the iterator. Published precision frames own their storage.
            var buffer = ArrayPool<(double, double, double)>.Shared.Rent(rows.Length);
            try
            {
                var frame = new PointCloudViewFrame(source, width, height, eye, right, up, forward, pixelsPerUnit,
                    near, far, rows, buffer, token);
                for (int layer = 0; layer < 3; layer++)
                {
                    bool labeled = layer == 1;
                    bool highlight = layer == 2;
                    if ((labeled && labelRows == null) || (highlight && selection == null)) continue;
                    for (int row = 0; row < rows.Length; row++)
                    {
                        token.ThrowIfCancellationRequested();
                        int originalRow = rows[row];
                        if ((selection?.IsSelected(originalRow) ?? false) != highlight
                            || (layer == 0 && !frame.IsFront(row))
                            || (!highlight && (labelRows?.Contains(originalRow) ?? false) != labeled))
                            continue;
                        if (frame.TryGetProjection(row, out double x, out double y, out double depth))
                            yield return new PointCloudDisplayPoint(originalRow, GetPixel(x), GetPixel(y), depth, highlight, labeled);
                    }
                }
            }
            finally { ArrayPool<(double, double, double)>.Shared.Return(buffer); }
        }

        private double DepthAt(int row)
        {
            var (x, y, z) = Source.GetPosition(row);
            return (x - eye.X) * forward.X + (y - eye.Y) * forward.Y + (z - eye.Z) * forward.Z;
        }

        internal bool WithinDepth(int row)
        {
            double depth = DepthAt(row);
            return depth >= near && depth <= far;
        }

        // An enclosing box can extend beyond the point cloud. Clip its edges in the viewport.
        internal (double X, double Y) ProjectOverlay(CloudVector point)
        {
            var delta = new CloudVector(point.X - eye.X, point.Y - eye.Y, point.Z - eye.Z);
            return (Width * 0.5 + Dot(delta, right) * pixelsPerUnit, Height * 0.5 - Dot(delta, up) * pixelsPerUnit);
        }

        internal bool TryGetProjection(int originalRow, out double x, out double y, out double depth)
        {
            if (pixelIndices != null)
            {
                if (GetStoredPixel(originalRow) >= 0)
                {
                    var delta = CameraDelta(originalRow);
                    (x, y) = ProjectCoordinates(delta);
                    depth = Dot(delta, forward);
                    return true;
                }
            }
            else if ((uint)originalRow < (uint)frontRows.Length && projections[originalRow].Depth >= 0)
            {
                (x, y, depth) = projections[originalRow];
                return true;
            }

            x = y = depth = 0;
            return false;
        }

        // A cached pixel covers half a pixel on either side. Only reject cells wholly
        // outside the gesture; the exact test still uses the original double coordinates.
        internal bool MayIntersect(int row, double left, double top, double right, double bottom)
        {
            if (pixelIndices == null) return true;
            int pixel = pixelIndices[row];
            if (pixel < 0) return false;
            int y = Math.DivRem(pixel, Width, out int x);
            return x + 0.5 >= left && x - 0.5 <= right && y + 0.5 >= top && y - 0.5 <= bottom;
        }

        internal bool TryGetDisplayPixel(int originalRow, out int x, out int y, out double depth)
        {
            if (pixelIndices != null)
            {
                int pixel = GetStoredPixel(originalRow);
                if (pixel >= 0)
                {
                    y = Math.DivRem(pixel, Width, out x);
                    depth = DepthAt(originalRow);
                    return true;
                }
            }
            else if (TryGetProjection(originalRow, out double projectedX, out double projectedY, out depth))
            {
                x = GetPixel(projectedX);
                y = GetPixel(projectedY);
                return true;
            }

            x = y = 0;
            depth = 0;
            return false;
        }

        internal bool IsFront(int originalRow) => (uint)originalRow < (uint)frontRows.Length && frontRows[originalRow];

        internal bool IsFrontTie(int originalRow) =>
            tiedRows != null && (uint)originalRow < (uint)tiedRows.Length && tiedRows[originalRow];

        // DIP positions start at the viewport edge. Integer projection coordinates denote pixel centers.
        internal static (double X, double Y) ToPixel(double xDip, double yDip, double dpiScale)
        {
            if (!double.IsFinite(dpiScale) || dpiScale <= 0)
                throw new ArgumentOutOfRangeException(nameof(dpiScale));
            double x = xDip * dpiScale - 0.5;
            double y = yDip * dpiScale - 0.5;
            if (!double.IsFinite(x))
                throw new ArgumentOutOfRangeException(nameof(xDip));
            if (!double.IsFinite(y))
                throw new ArgumentOutOfRangeException(nameof(yDip));
            return (x, y);
        }

        internal static int GetPixel(double coordinate)
        {
            int lower = (int)Math.Floor(coordinate);
            return coordinate - lower < 0.5 ? lower : lower + 1;
        }

        private int GetStoredPixel(int row) => (uint)row < (uint)pixelIndices.Length ? pixelIndices[row] : -1;

        private CloudVector CameraDelta(int originalRow)
        {
            var (x, y, z) = Source.GetPosition(originalRow);
            return new CloudVector(x - eye.X, y - eye.Y, z - eye.Z);
        }

        private (double X, double Y) ProjectCoordinates(CloudVector delta) =>
            (centerX + Dot(delta, right) * pixelsPerUnit, centerY - Dot(delta, up) * pixelsPerUnit);

        private static bool IsFinite(CloudVector vector) =>
            double.IsFinite(vector.X) && double.IsFinite(vector.Y) && double.IsFinite(vector.Z);

        private static double Dot(CloudVector first, CloudVector second) =>
            first.X * second.X + first.Y * second.Y + first.Z * second.Z;

        private static bool IsUnit(CloudVector axis) => IsFinite(axis) && Math.Abs(Dot(axis, axis) - 1) <= AxisTolerance;

        private static void ValidateAxes(CloudVector right, CloudVector up, CloudVector forward)
        {
            if (!IsUnit(right))
                throw new ArgumentException("The right axis must be a finite unit vector.", nameof(right));
            if (!IsUnit(up))
                throw new ArgumentException("The up axis must be a finite unit vector.", nameof(up));
            if (!IsUnit(forward))
                throw new ArgumentException("The forward axis must be a finite unit vector.", nameof(forward));

            var cross = new CloudVector(right.Y * up.Z - right.Z * up.Y,
                right.Z * up.X - right.X * up.Z, right.X * up.Y - right.Y * up.X);
            if (Math.Abs(Dot(right, up)) > AxisTolerance || Math.Abs(Dot(right, forward)) > AxisTolerance
                || Math.Abs(Dot(up, forward)) > AxisTolerance || Math.Abs(cross.X - forward.X) > AxisTolerance
                || Math.Abs(cross.Y - forward.Y) > AxisTolerance || Math.Abs(cross.Z - forward.Z) > AxisTolerance)
                throw new ArgumentException("The camera axes must form a right-handed orthonormal basis.");
        }
    }
}
