using System;
using System.Collections.Generic;
using System.Drawing;

namespace MvcVisionSystem
{
    /// <summary>
    /// Applies one explicit QA marker repair to a copy of a binary mask. The
    /// caller owns preview, confirmation, history, and canonical replacement.
    /// </summary>
    public sealed class MaskQualityRepairService
    {
        private static readonly Point[] Neighbors =
        {
            new Point(-1, 0),
            new Point(1, 0),
            new Point(0, -1),
            new Point(0, 1)
        };

        public bool TryApply(
            byte[] maskData,
            Size maskSize,
            MaskQualityMarker marker,
            out byte[] repairedMask,
            out Rectangle changedBounds)
        {
            repairedMask = Array.Empty<byte>();
            changedBounds = Rectangle.Empty;
            if (maskData == null
                || marker == null
                || maskSize.Width <= 0
                || maskSize.Height <= 0
                || maskData.Length != (long)maskSize.Width * maskSize.Height
                || marker.Kind is not (MaskQualityMarkerKind.SmallComponent or MaskQualityMarkerKind.Hole))
            {
                return false;
            }

            Rectangle bounds = marker.Bounds;
            if (bounds.X < 0 || bounds.Y < 0 || bounds.Width <= 0 || bounds.Height <= 0
                || (long)bounds.X + bounds.Width > maskSize.Width
                || (long)bounds.Y + bounds.Height > maskSize.Height
                || marker.Area <= 0 || marker.Area > bounds.Width * bounds.Height)
            {
                return false;
            }

            bool foreground = marker.Kind == MaskQualityMarkerKind.SmallComponent;
            if (!foreground && (bounds.Left == 0 || bounds.Top == 0
                || bounds.Right == maskSize.Width || bounds.Bottom == maskSize.Height))
            {
                return false;
            }

            var visited = new bool[bounds.Width * bounds.Height];
            var region = new List<Point>();
            IReadOnlyList<Point> matched = null;
            bool Matches(Point point) => (maskData[point.Y * maskSize.Width + point.X] != 0) == foreground;
            int VisitIndex(Point point) => (point.Y - bounds.Top) * bounds.Width + point.X - bounds.Left;

            bool Collect(Point start)
            {
                region.Clear();
                region.Add(start);
                visited[VisitIndex(start)] = true;
                int left = start.X, top = start.Y, right = start.X, bottom = start.Y;
                bool extendsOutside = false;
                for (int i = 0; i < region.Count; i++)
                {
                    Point point = region[i];
                    left = Math.Min(left, point.X);
                    top = Math.Min(top, point.Y);
                    right = Math.Max(right, point.X);
                    bottom = Math.Max(bottom, point.Y);

                    foreach (Point offset in Neighbors)
                    {
                        Point next = new Point(point.X + offset.X, point.Y + offset.Y);
                        if (next.X < 0 || next.X >= maskSize.Width || next.Y < 0 || next.Y >= maskSize.Height
                            || !Matches(next))
                        {
                            continue;
                        }

                        if (!bounds.Contains(next))
                        {
                            extendsOutside = true;
                            continue;
                        }

                        int index = VisitIndex(next);
                        if (visited[index]) continue;
                        visited[index] = true;
                        region.Add(next);
                    }
                }

                return !extendsOutside && region.Count == marker.Area
                    && Rectangle.FromLTRB(left, top, right + 1, bottom + 1) == bounds;
            }

            if (marker.Seed is Point seed)
            {
                if (!bounds.Contains(seed) || !Matches(seed) || !Collect(seed))
                {
                    return false;
                }

                matched = region;
            }
            else
            {
                // Markers from the public constructor can only identify an unambiguous region.
                for (int y = bounds.Top; y < bounds.Bottom; y++)
                {
                    for (int x = bounds.Left; x < bounds.Right; x++)
                    {
                        var point = new Point(x, y);
                        if (visited[VisitIndex(point)] || !Matches(point) || !Collect(point)) continue;
                        if (matched != null) return false;
                        matched = region.ToArray();
                    }
                }
            }

            if (matched == null) return false;
            repairedMask = (byte[])maskData.Clone();
            foreach (Point point in matched)
            {
                repairedMask[point.Y * maskSize.Width + point.X] = foreground ? (byte)0 : (byte)255;
            }

            changedBounds = bounds;
            return true;
        }
    }
}
