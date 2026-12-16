using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace MvcVisionSystem.Yolo
{
    internal static class RasterMaskPolygonService
    {
        public static IReadOnlyList<SegmentationGeometry.SegmentationMaskRegion> BuildRegions(
            byte[] maskData,
            Size maskSize,
            Size imageSize,
            Rectangle knownBounds = default,
            bool preserveDiagonalRuns = false)
            => BuildRegions(maskData, maskSize, imageSize, knownBounds, preserveDiagonalRuns, collectOwnership: false, out _, out _);

        internal static IReadOnlyList<SegmentationGeometry.SegmentationMaskRegion> BuildRegions(
            byte[] maskData,
            Size maskSize,
            Size imageSize,
            Rectangle knownBounds,
            bool preserveDiagonalRuns,
            bool collectOwnership,
            out RegionOwnership ownership,
            out List<Rectangle> unrepresentedSpans)
        {
            ownership = null;
            unrepresentedSpans = null;
            if (maskData == null
                || maskSize.Width <= 0
                || maskSize.Height <= 0
                || maskData.Length != maskSize.Width * maskSize.Height
                || maskSize != imageSize)
            {
                return Array.Empty<SegmentationGeometry.SegmentationMaskRegion>();
            }

            List<BoundaryEdge> edges = BuildBoundaryEdges(maskData, maskSize, knownBounds);
            if (edges.Count == 0)
            {
                return Array.Empty<SegmentationGeometry.SegmentationMaskRegion>();
            }

            var outgoing = edges
                .GroupBy(edge => edge.Start)
                .ToDictionary(group => group.Key, group => group.ToList());
            var discarded = preserveDiagonalRuns ? new List<List<Point>>() : null;
            var outerCorners = preserveDiagonalRuns ? new HashSet<Point>() : null;
            List<BoundaryLoop> loops = TraceBoundaries(edges, outgoing, imageSize, discarded: discarded, outerCorners: outerCorners);
            if (discarded?.Count > 0)
            {
                var switches = FindDiagonalRunConnections(discarded, outerCorners, outgoing, out List<Rectangle> recoverableBounds);

                if (switches.Count > 0)
                {
                    var retryDiscarded = collectOwnership ? new List<List<Point>>() : null;
                    List<BoundaryLoop> retry = TraceBoundaries(edges, outgoing, imageSize, switches, retryDiscarded);
                    Rectangle[] previousBounds = GetOuterBounds(loops);
                    Rectangle[] retryBounds = GetOuterBounds(retry);
                    // RasterMask reload samples the authoritative PNG inside these bounds.
                    if (previousBounds.All(bounds => retryBounds.Any(candidate => candidate.Contains(bounds)))
                        && recoverableBounds.Any(bounds => retryBounds.Any(candidate => candidate.Contains(bounds))
                            && !previousBounds.Any(candidate => candidate.Contains(bounds))))
                    {
                        StabilizeNonExpandingContours(loops, retry);
                        loops = retry;
                        discarded = retryDiscarded;
                    }
                }
            }

            List<BoundaryLoop> outerLoops = loops
                .Where(loop => loop.SignedArea > 0)
                .OrderByDescending(loop => loop.AbsoluteArea)
                .ToList();
            BoundaryLoop promotedOuter = null;
            if (outerLoops.Count == 0 && loops.Count > 0)
            {
                promotedOuter = loops.OrderByDescending(loop => loop.AbsoluteArea).First();
                List<Point> reversed = promotedOuter.Points.AsEnumerable().Reverse().ToList();
                outerLoops.Add(new BoundaryLoop(reversed, promotedOuter.GridPoints, promotedOuter.AbsoluteArea));
            }

            var entries = outerLoops
                .Select(loop => new RegionEntry(
                    loop,
                    new SegmentationGeometry.SegmentationMaskRegion { Points = loop.Points }))
                .ToList();
            foreach (BoundaryLoop cutout in loops.Where(loop => loop.SignedArea < 0 && !ReferenceEquals(loop, promotedOuter)))
            {
                Point foreground = ForegroundBesideEdge(cutout.GridPoints[0], cutout.GridPoints[1]);
                RegionEntry owner = entries
                    .Where(entry => ContainsGridCell(entry.Loop.GridPoints, foreground))
                    .OrderBy(entry => entry.Loop.GridArea)
                    .FirstOrDefault();
                if (owner != null)
                {
                    owner.Region.Cutouts.Add(cutout.Points);
                    if (collectOwnership && entries.Count > 1)
                    {
                        (owner.CutoutLoops ??= new List<BoundaryLoop>()).Add(cutout);
                    }
                }
            }

            if (collectOwnership && entries.Count > 1)
            {
                ownership = BuildRegionOwnership(entries, imageSize);
            }

            if (collectOwnership && discarded?.Count > 0 && entries.Count > 0)
            {
                unrepresentedSpans = BuildUnrepresentedSpans(discarded);
            }

            return entries
                .OrderByDescending(entry => entry.Loop.AbsoluteArea)
                .Select(entry => entry.Region)
                .ToList();
        }

        private static void StabilizeNonExpandingContours(List<BoundaryLoop> original, List<BoundaryLoop> retry)
        {
            var anchors = new Dictionary<(Point Start, Point End), BoundaryLoop>();
            foreach (BoundaryLoop loop in original.Where(item => item.SignedArea > 0))
            {
                if (!anchors.TryAdd((loop.GridPoints[0], loop.GridPoints[1]), loop))
                {
                    return;
                }
            }

            if (anchors.Count < 2 || retry.Count(loop => loop.SignedArea > 0) != anchors.Count)
            {
                return;
            }

            var matches = new Dictionary<int, BoundaryLoop>();
            var seen = new HashSet<BoundaryLoop>();
            for (int i = 0; i < retry.Count; i++)
            {
                BoundaryLoop contour = retry[i];
                if (contour.SignedArea <= 0)
                {
                    continue;
                }

                BoundaryLoop matched = null;
                for (int edge = 0; edge < contour.GridPoints.Count; edge++)
                {
                    var pair = (contour.GridPoints[edge], contour.GridPoints[(edge + 1) % contour.GridPoints.Count]);
                    if (anchors.TryGetValue(pair, out BoundaryLoop candidate))
                    {
                        if (matched != null)
                        {
                            return;
                        }
                        matched = candidate;
                    }
                }

                if (matched == null || !seen.Add(matched))
                {
                    return;
                }

                matches.Add(i, matched);
            }

            foreach (var match in matches)
            {
                BoundaryLoop contour = retry[match.Key];
                BoundaryLoop baseline = match.Value;
                if (!baseline.Points.SequenceEqual(contour.Points)
                    && SegmentationGeometry.GetBounds(baseline.Points) == SegmentationGeometry.GetBounds(contour.Points)
                    && new HashSet<Point>(contour.Points).IsSupersetOf(baseline.Points))
                {
                    // Preserve the retry grid contour, cutouts, mask ownership, sorting area, and record slots.
                    retry[match.Key] = new BoundaryLoop(baseline.Points, contour.GridPoints, contour.SignedArea);
                }
            }
        }

        private static Point ForegroundBesideEdge(Point start, Point end)
        {
            // Boundary edges put the foreground cell on their right.
            return new Point(
                start.X - (end.Y > start.Y || end.X < start.X ? 1 : 0),
                start.Y - (end.Y < start.Y || end.X < start.X ? 1 : 0));
        }

        private static List<Rectangle> BuildUnrepresentedSpans(List<List<Point>> discarded)
        {
            var crossings = new Dictionary<int, List<int>>();
            foreach (List<Point> loop in discarded)
            {
                AddGridCrossings(loop, crossings);
            }

            var spans = new List<Rectangle>();
            foreach (var row in crossings.OrderBy(pair => pair.Key))
            {
                row.Value.Sort();
                for (int index = 0; index + 1 < row.Value.Count; index += 2)
                {
                    int left = row.Value[index];
                    int width = row.Value[index + 1] - left;
                    if (width > 0)
                    {
                        spans.Add(new Rectangle(left, row.Key, width, 1));
                    }
                }
            }

            return spans;
        }

        private static bool ContainsGridCell(IReadOnlyList<Point> loop, Point cell)
        {
            bool contains = false;
            for (int index = 0; index < loop.Count; index++)
            {
                Point start = loop[index];
                Point end = loop[(index + 1) % loop.Count];
                if (start.X > cell.X && start.Y != end.Y && Math.Min(start.Y, end.Y) == cell.Y)
                {
                    contains = !contains;
                }
            }

            return contains;
        }

        private static RegionOwnership BuildRegionOwnership(List<RegionEntry> entries, Size imageSize)
        {
            Rectangle[] loadBounds = entries.Select(entry => SegmentationGeometry.GetBounds(
                SegmentationGeometry.NormalizePolygon(entry.Region.Points, imageSize, minimumDistance: 1))).ToArray();
            var overlapping = new bool[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                for (int j = i + 1; j < entries.Count; j++)
                {
                    if (loadBounds[i].IntersectsWith(loadBounds[j]))
                    {
                        overlapping[i] = true;
                        overlapping[j] = true;
                    }
                }
            }

            if (!overlapping.Contains(true))
            {
                return null;
            }

            var ownership = new RegionOwnership();
            for (int i = 0; i < entries.Count; i++)
            {
                if (!overlapping[i])
                {
                    continue;
                }

                RegionEntry entry = entries[i];
                Rectangle bounds = loadBounds[i];
                ownership.Regions.Add(entry.Region);
                var crossings = new Dictionary<int, List<int>>();
                AddGridCrossings(entry.Loop.GridPoints, crossings);
                if (entry.CutoutLoops != null)
                {
                    foreach (BoundaryLoop cutout in entry.CutoutLoops)
                    {
                        AddGridCrossings(cutout.GridPoints, crossings);
                    }
                }

                foreach (var row in crossings)
                {
                    if (row.Key < bounds.Top || row.Key >= bounds.Bottom)
                    {
                        continue;
                    }

                    row.Value.Sort();
                    for (int x = 0; x + 1 < row.Value.Count; x += 2)
                    {
                        int left = Math.Max(bounds.Left, row.Value[x]);
                        int right = Math.Min(bounds.Right, row.Value[x + 1]);
                        if (left >= right)
                        {
                            continue;
                        }

                        if (!ownership.Rows.TryGetValue(row.Key, out List<RegionSpan> spans))
                        {
                            spans = new List<RegionSpan>();
                            ownership.Rows.Add(row.Key, spans);
                        }

                        spans.Add(new RegionSpan(left, right, entry.Region));
                    }
                }
            }

            foreach (List<RegionSpan> spans in ownership.Rows.Values)
            {
                spans.Sort((a, b) => a.Left.CompareTo(b.Left));
            }

            return ownership;
        }

        private static void AddGridCrossings(IReadOnlyList<Point> loop, Dictionary<int, List<int>> crossings)
        {
            for (int index = 0; index < loop.Count; index++)
            {
                Point start = loop[index];
                Point end = loop[(index + 1) % loop.Count];
                if (start.Y == end.Y)
                {
                    continue;
                }

                int row = Math.Min(start.Y, end.Y);
                if (!crossings.TryGetValue(row, out List<int> columns))
                {
                    columns = new List<int>();
                    crossings.Add(row, columns);
                }

                columns.Add(start.X);
            }
        }

        private static HashSet<Point> FindDiagonalRunConnections(
            IReadOnlyList<List<Point>> discarded,
            ISet<Point> outerCorners,
            IReadOnlyDictionary<Point, List<BoundaryEdge>> outgoing,
            out List<Rectangle> recoverableBounds)
        {
            var touchingRuns = new Dictionary<Point, List<int>>();
            for (int index = 0; index < discarded.Count; index++)
            {
                foreach (Point corner in discarded[index])
                {
                    if (outgoing[corner].Count < 2)
                    {
                        continue;
                    }

                    if (!touchingRuns.TryGetValue(corner, out List<int> runs))
                    {
                        runs = new List<int>();
                        touchingRuns.Add(corner, runs);
                    }

                    runs.Add(index);
                }
            }

            var switches = new HashSet<Point>();
            recoverableBounds = new List<Rectangle>();
            var reached = new bool[discarded.Count];
            var queued = new HashSet<Point>(outerCorners);
            var contacts = new Queue<Point>(outerCorners);
            while (contacts.TryDequeue(out Point corner))
            {
                if (!touchingRuns.TryGetValue(corner, out List<int> runs))
                {
                    continue;
                }

                foreach (int index in runs)
                {
                    if (reached[index])
                    {
                        continue;
                    }

                    // Each run attaches through one junction. A later contact cannot merge two outer loops.
                    reached[index] = true;
                    switches.Add(corner);
                    List<Point> gridLoop = discarded[index];
                    recoverableBounds.Add(Rectangle.FromLTRB(
                        gridLoop.Min(point => point.X),
                        gridLoop.Min(point => point.Y),
                        gridLoop.Max(point => point.X),
                        gridLoop.Max(point => point.Y)));
                    foreach (Point contact in gridLoop)
                    {
                        if (touchingRuns.ContainsKey(contact) && queued.Add(contact))
                        {
                            contacts.Enqueue(contact);
                        }
                    }
                }
            }

            return switches;
        }

        private static Rectangle[] GetOuterBounds(IEnumerable<BoundaryLoop> loops)
            => loops.Where(loop => loop.SignedArea > 0)
                .Select(loop => SegmentationGeometry.GetBounds(loop.Points))
                .ToArray();

        private static List<BoundaryLoop> TraceBoundaries(
            IReadOnlyList<BoundaryEdge> edges,
            IReadOnlyDictionary<Point, List<BoundaryEdge>> outgoing,
            Size imageSize,
            ISet<Point> switches = null,
            List<List<Point>> discarded = null,
            ISet<Point> outerCorners = null)
        {
            var used = new HashSet<BoundaryEdge>();
            var loops = new List<BoundaryLoop>();
            foreach (BoundaryEdge edge in edges)
            {
                if (used.Contains(edge))
                {
                    continue;
                }

                List<Point> gridLoop = TraceLoop(edge, outgoing, used, edges.Count, switches);
                List<Point> polygon = ConvertGridLoopToPolygon(gridLoop, imageSize);
                long signedArea = polygon.Count < 3 ? 0 : GetSignedArea(polygon);
                if (signedArea == 0)
                {
                    if (discarded != null && GetSignedArea(gridLoop) > 0)
                    {
                        discarded.Add(gridLoop);
                    }

                    continue;
                }

                loops.Add(new BoundaryLoop(polygon, gridLoop, signedArea));
                if (outerCorners != null && signedArea > 0)
                {
                    outerCorners.UnionWith(gridLoop.Where(corner => outgoing[corner].Count > 1));
                }
            }

            return loops;
        }

        private static List<BoundaryEdge> BuildBoundaryEdges(byte[] maskData, Size size, Rectangle knownBounds)
        {
            Rectangle imageBounds = new Rectangle(Point.Empty, size);
            Rectangle bounds = knownBounds.IsEmpty
                ? SegmentationGeometry.GetMaskBounds(maskData, size)
                : Rectangle.Intersect(knownBounds, imageBounds);
            var edges = new List<BoundaryEdge>();
            for (int y = bounds.Top; y < bounds.Bottom; y++)
            {
                int rowOffset = y * size.Width;
                for (int x = bounds.Left; x < bounds.Right; x++)
                {
                    if (maskData[rowOffset + x] == 0)
                    {
                        continue;
                    }

                    if (y == 0 || maskData[((y - 1) * size.Width) + x] == 0)
                    {
                        edges.Add(new BoundaryEdge(new Point(x, y), new Point(x + 1, y)));
                    }
                    if (x == size.Width - 1 || maskData[rowOffset + x + 1] == 0)
                    {
                        edges.Add(new BoundaryEdge(new Point(x + 1, y), new Point(x + 1, y + 1)));
                    }
                    if (y == size.Height - 1 || maskData[((y + 1) * size.Width) + x] == 0)
                    {
                        edges.Add(new BoundaryEdge(new Point(x + 1, y + 1), new Point(x, y + 1)));
                    }
                    if (x == 0 || maskData[rowOffset + x - 1] == 0)
                    {
                        edges.Add(new BoundaryEdge(new Point(x, y + 1), new Point(x, y)));
                    }
                }
            }

            return edges;
        }

        private static List<Point> TraceLoop(
            BoundaryEdge first,
            IReadOnlyDictionary<Point, List<BoundaryEdge>> outgoing,
            ISet<BoundaryEdge> used,
            int edgeCount,
            ISet<Point> switches)
        {
            var points = new List<Point> { first.Start };
            BoundaryEdge current = first;
            for (int guard = 0; guard <= edgeCount; guard++)
            {
                if (!used.Add(current))
                {
                    return new List<Point>();
                }

                bool atStart = current.End == first.Start;
                bool reverseTurn = switches?.Contains(current.End) == true;
                if (atStart && !reverseTurn)
                {
                    return points;
                }

                BoundaryEdge? closingEdge = atStart ? first : (BoundaryEdge?)null;
                if (!TrySelectNextEdge(current, outgoing, used, reverseTurn, closingEdge, out BoundaryEdge next))
                {
                    return new List<Point>();
                }

                if (next.Equals(first))
                {
                    return points;
                }

                points.Add(current.End);
                current = next;
            }

            return new List<Point>();
        }

        private static bool TrySelectNextEdge(
            BoundaryEdge current,
            IReadOnlyDictionary<Point, List<BoundaryEdge>> outgoing,
            ISet<BoundaryEdge> used,
            bool reverseTurn,
            BoundaryEdge? closingEdge,
            out BoundaryEdge next)
        {
            next = default;
            if (!outgoing.TryGetValue(current.End, out List<BoundaryEdge> candidates))
            {
                return false;
            }

            int direction = GetDirection(current);
            int[] priorities = reverseTurn
                ? new[] { (direction + 3) % 4, direction, (direction + 1) % 4, (direction + 2) % 4 }
                : new[] { (direction + 1) % 4, direction, (direction + 3) % 4, (direction + 2) % 4 };
            foreach (int preferredDirection in priorities)
            {
                foreach (BoundaryEdge candidate in candidates)
                {
                    if (GetDirection(candidate) == preferredDirection
                        && (!used.Contains(candidate) || (closingEdge.HasValue && candidate.Equals(closingEdge.Value))))
                    {
                        next = candidate;
                        return true;
                    }
                }
            }

            return false;
        }

        private static int GetDirection(BoundaryEdge edge)
        {
            if (edge.End.X > edge.Start.X)
            {
                return 0;
            }
            if (edge.End.Y > edge.Start.Y)
            {
                return 1;
            }
            if (edge.End.X < edge.Start.X)
            {
                return 2;
            }

            return 3;
        }

        private static List<Point> ConvertGridLoopToPolygon(IReadOnlyList<Point> gridLoop, Size imageSize)
        {
            if (gridLoop == null || gridLoop.Count < 4)
            {
                return new List<Point>();
            }

            int maxX = gridLoop.Max(point => point.X);
            int maxY = gridLoop.Max(point => point.Y);
            var gridCorners = new List<Point>();
            for (int index = 0; index < gridLoop.Count; index++)
            {
                Point previous = gridLoop[(index + gridLoop.Count - 1) % gridLoop.Count];
                Point current = gridLoop[index];
                Point following = gridLoop[(index + 1) % gridLoop.Count];
                int cross = ((current.X - previous.X) * (following.Y - current.Y))
                    - ((current.Y - previous.Y) * (following.X - current.X));
                if (cross != 0)
                {
                    gridCorners.Add(current);
                }
            }

            List<Point> mapped = gridCorners
                .Select(point => new Point(
                    Math.Clamp(point.X == maxX ? point.X - 1 : point.X, 0, imageSize.Width - 1),
                    Math.Clamp(point.Y == maxY ? point.Y - 1 : point.Y, 0, imageSize.Height - 1)))
                .ToList();

            return SegmentationGeometry.NormalizePolygon(
                mapped,
                imageSize,
                minimumDistance: 1,
                simplificationTolerance: 0D);
        }

        private static long GetSignedArea(IReadOnlyList<Point> points)
        {
            long area = 0;
            for (int index = 0; index < points.Count; index++)
            {
                Point current = points[index];
                Point next = points[(index + 1) % points.Count];
                area += ((long)current.X * next.Y) - ((long)next.X * current.Y);
            }

            return area;
        }

        private readonly struct BoundaryEdge : IEquatable<BoundaryEdge>
        {
            public BoundaryEdge(Point start, Point end)
            {
                Start = start;
                End = end;
            }

            public Point Start { get; }

            public Point End { get; }

            public bool Equals(BoundaryEdge other) => Start == other.Start && End == other.End;

            public override bool Equals(object obj) => obj is BoundaryEdge other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(Start, End);
        }

        private sealed class BoundaryLoop
        {
            public BoundaryLoop(List<Point> points, List<Point> gridPoints, long signedArea)
            {
                Points = points;
                GridPoints = gridPoints;
                SignedArea = signedArea;
            }

            public List<Point> Points { get; }

            public List<Point> GridPoints { get; }

            public long GridArea => Math.Abs(GetSignedArea(GridPoints));

            public long SignedArea { get; }

            public long AbsoluteArea => Math.Abs(SignedArea);
        }

        private sealed class RegionEntry
        {
            public RegionEntry(BoundaryLoop loop, SegmentationGeometry.SegmentationMaskRegion region)
            {
                Loop = loop;
                Region = region;
            }

            public BoundaryLoop Loop { get; }

            public SegmentationGeometry.SegmentationMaskRegion Region { get; }

            public List<BoundaryLoop> CutoutLoops { get; set; }
        }

        internal sealed class RegionOwnership
        {
            public HashSet<SegmentationGeometry.SegmentationMaskRegion> Regions { get; } = new();

            public Dictionary<int, List<RegionSpan>> Rows { get; } = new();
        }

        internal readonly record struct RegionSpan(
            int Left,
            int Right,
            SegmentationGeometry.SegmentationMaskRegion Region);
    }
}
