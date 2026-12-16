using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace MvcVisionSystem
{
    /// <summary>XYZ-only region growing. Only replay needs a target digest for pairing.</summary>
    internal static class PointCloudRegionGrow
    {
        internal static IReadOnlyList<uint> Preview(PointCloudInput source, IReadOnlyList<PointCloudClick> prompts,
            double radius, int? maxHops = null, CancellationToken cancellationToken = default, Func<int, bool> includeRow = null)
        {
            ValidateSource(source, prompts, cancellationToken);
            var (ids, mask) = Compute(source, prompts, radius, maxHops, cancellationToken, null, includeRow);
            var selected = new List<uint>();
            for (int row = 0; row < ids.Length; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (mask[row]) selected.Add(ids[row]);
            }
            return selected.AsReadOnly();
        }

        internal static PointCloudPredictionStream Replay(PointCloudInput source, string targetSha256,
            IReadOnlyList<PointCloudClick> prompts, double radius, CancellationToken cancellationToken = default, int? maxHops = null)
        {
            ValidateSource(source, prompts, cancellationToken);
            if (targetSha256?.Length != 64 || !targetSha256.All(Uri.IsHexDigit))
                throw new ArgumentException("A target SHA-256 is required.", nameof(targetSha256));
            var responses = new List<PointCloudResponse>();
            var (ids, _) = Compute(source, prompts, radius, maxHops, cancellationToken, responses, null);
            string method = FormattableString.Invariant($"region-grow-v1:radius={radius:R}");
            if (maxHops.HasValue) method += FormattableString.Invariant($":hops={maxHops.Value}");
            return new(method, source.SourceSha256,
                targetSha256, false, Array.AsReadOnly(ids), responses.AsReadOnly(), PointCloudRunEnd.Completed, null);
        }

        private static void ValidateSource(PointCloudInput source, IReadOnlyList<PointCloudClick> prompts,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(prompts);
            if (!source.HasStablePointIds || source.PointCount == 0)
                throw new ArgumentException("Region growing requires stable source point IDs.", nameof(source));
        }

        private static (uint[] Ids, bool[] Mask) Compute(PointCloudInput source, IReadOnlyList<PointCloudClick> prompts,
            double radius, int? maxHops, CancellationToken cancellationToken, List<PointCloudResponse> responses,
            Func<int, bool> includeRow)
        {
            if (prompts.Count == 0)
                throw new ArgumentException("At least one click is required.", nameof(prompts));
            if (responses != null && prompts.Count > Array.MaxLength / source.PointCount)
                throw new ArgumentOutOfRangeException(nameof(prompts), "The full replay masks exceed the supported element count.");
            if (maxHops < 0) throw new ArgumentOutOfRangeException(nameof(maxHops));
            double squared = radius * radius;
            if (!(radius > 0) || !double.IsFinite(squared) || squared == 0)
                throw new ArgumentOutOfRangeException(nameof(radius));

            var timer = responses == null ? null : Stopwatch.StartNew();
            var clicks = new PointCloudClick[prompts.Count];
            var clickedRows = new Dictionary<uint, int>();
            for (int i = 0; i < clicks.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var click = prompts[i];
                if (!source.ContainsPointId(click.PointId))
                    throw new ArgumentException("Click ID is absent from the source.", nameof(prompts));
                clicks[i] = click;
                clickedRows[click.PointId] = -1;
            }

            // Round the cell width up to a power of two. Only 27 cells can contain radius neighbors.
            int exponent = Math.ILogB(radius);
            if (Math.ScaleB(1, exponent) < radius) exponent++;
            double scaledRadius = Math.ScaleB(radius, -exponent);
            double limit = scaledRadius * scaledRadius;
            long Cell(double value)
            {
                double index = Math.Floor(Math.ScaleB(value, -exponent));
                if (!double.IsFinite(index) || index <= long.MinValue || index >= long.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(radius), "Point coordinates exceed the spatial index range.");
                return (long)index;
            }

            int count = source.PointCount;
            var ids = new uint[count];
            var buckets = new Dictionary<(long X, long Y, long Z), int>();
            var bucketByRow = new int[count];
            int eligibleCount = 0;
            for (int row = 0; row < count; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                uint id = source.GetPointId(row).Value;
                ids[row] = id;
                // Filter before indexing so a hidden point cannot connect two visible surfaces.
                if (includeRow != null && !includeRow(row))
                {
                    bucketByRow[row] = -1;
                    continue;
                }
                eligibleCount++;
                if (clickedRows.ContainsKey(id)) clickedRows[id] = row;
                var point = source.GetPosition(row);
                var key = (Cell(point.X), Cell(point.Y), Cell(point.Z));
                if (!buckets.TryGetValue(key, out int bucket))
                {
                    bucket = buckets.Count;
                    buckets.Add(key, bucket);
                }
                bucketByRow[row] = bucket;
            }

            var first = new int[buckets.Count];
            var next = new int[count];
            var queue = new int[count];
            var signs = new sbyte[count];
            bool[] lastMask = null;
            foreach (var click in clicks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int seed = clickedRows[click.PointId];
                if (seed < 0) continue;
                signs[seed] = click.Positive ? (sbyte)1 : (sbyte)-1;
                if (responses == null) continue;
                lastMask = Grow();
                responses.Add(new(click, Array.AsReadOnly(lastMask), timer.Elapsed.TotalMilliseconds));
                timer.Restart();
            }

            // Preview needs only the final seed state. Replay already grew the last prefix.
            lastMask ??= Grow();
            cancellationToken.ThrowIfCancellationRequested();
            return (ids, lastMask);

            bool[] Grow()
            {
                // Every seed owns its own row, even if several rows occupy exactly the same position.
                // Negative seeds enter first. FIFO preserves this precedence at every hop distance.
                var mask = new bool[count];
                int tail = 0;
                Array.Fill(first, -1);
                for (int row = 0; row < count; row++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (signs[row] < 0) queue[tail++] = row;
                    if (signs[row] != 0) continue;
                    int bucket = bucketByRow[row];
                    if (bucket < 0) continue;
                    next[row] = first[bucket];
                    first[bucket] = row;
                }
                int negatives = tail;
                foreach (int row in clickedRows.Values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (row < 0 || signs[row] <= 0) continue;
                    mask[row] = true;
                    queue[tail++] = row;
                }
                if (tail == negatives) return mask;

                int layerEnd = 0, hops = 0;
                for (int head = 0; head < tail && tail < eligibleCount; head++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Freeze the current layer before appending neighbors one hop farther away.
                    if (head == layerEnd)
                    {
                        if (hops == maxHops) break;
                        layerEnd = tail;
                        hops++;
                    }
                    int from = queue[head];
                    var point = source.GetPosition(from);
                    long x = Cell(point.X), y = Cell(point.Y), z = Cell(point.Z);
                    for (int i = -1; i <= 1; i++)
                    for (int j = -1; j <= 1; j++)
                    for (int k = -1; k <= 1; k++)
                    {
                        if (!buckets.TryGetValue((x + i, y + j, z + k), out int bucket)) continue;
                        // Unlink claimed rows immediately so dense neighborhoods never rescan their members.
                        int previous = -1;
                        for (int row = first[bucket]; row >= 0; row = next[row])
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var other = source.GetPosition(row);
                            double dx = Math.ScaleB(point.X - other.X, -exponent);
                            double dy = Math.ScaleB(point.Y - other.Y, -exponent);
                            double dz = Math.ScaleB(point.Z - other.Z, -exponent);
                            if (dx * dx + dy * dy + dz * dz > limit)
                            {
                                previous = row;
                                continue;
                            }
                            if (previous < 0) first[bucket] = next[row];
                            else next[previous] = next[row];
                            mask[row] = mask[from];
                            queue[tail++] = row;
                        }
                    }
                }
                return mask;
            }
        }
    }
}
