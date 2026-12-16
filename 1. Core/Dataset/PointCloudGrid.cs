using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace MvcVisionSystem
{
    /// <summary>Exact canonical XY grid coordinates and the original rows occupying their cells.</summary>
    internal sealed class PointCloudGrid
    {
        internal readonly record struct Range(int Left, int Top, int Right, int Bottom)
        {
            internal int Width => Right - Left + 1;
            internal int Height => Bottom - Top + 1;
        }

        internal sealed class Coverage(int[][] columns)
        {
            internal bool Covers(Range range)
            {
                for (int y = range.Top; y <= range.Bottom; y++)
                {
                    var row = columns[y];
                    int first = Array.BinarySearch(row, range.Left);
                    if (first < 0 || first + range.Width > row.Length || row[first + range.Width - 1] != range.Right)
                        return false;
                }
                return true;
            }
        }

        private readonly record struct Cell(int Column, int OriginalRow);
        private readonly double[] x, y;
        private readonly Cell[][] cells;
        internal readonly double PitchX, PitchY;
        internal Coverage All { get; }

        private PointCloudGrid(double[] x, double[] y, double pitchX, double pitchY, Cell[][] cells)
        {
            this.x = x;
            this.y = y;
            this.cells = cells;
            PitchX = pitchX;
            PitchY = pitchY;
            All = new Coverage(cells.Select(row => row.Select(cell => cell.Column).ToArray()).ToArray());
        }

        internal static PointCloudGrid Create(PointCloudInput source, CloudVector center, CancellationToken token)
        {
            if (!source.HasStablePointIds) return null;
            var horizontal = new HashSet<double>();
            var vertical = new HashSet<double>();
            for (int row = 0; row < source.PointCount; row++)
            {
                token.ThrowIfCancellationRequested();
                var (x, y, _) = source.GetPosition(row);
                horizontal.Add(x);
                vertical.Add(-y);
            }
            double[] xAxis = horizontal.Order().ToArray(), yAxis = vertical.Order().ToArray();
            if (!TryGetPitch(xAxis, out double dx) || !TryGetPitch(yAxis, out double dy)) return null;
            var rows = yAxis.Select(_ => new List<Cell>()).ToArray();
            for (int row = 0; row < source.PointCount; row++)
            {
                token.ThrowIfCancellationRequested();
                var (x, y, _) = source.GetPosition(row);
                rows[Array.BinarySearch(yAxis, -y)].Add(new Cell(Array.BinarySearch(xAxis, x), row));
            }
            var cells = new Cell[rows.Length][];
            for (int row = 0; row < rows.Length; row++)
            {
                token.ThrowIfCancellationRequested();
                rows[row].Sort((a, b) => a.Column.CompareTo(b.Column));
                cells[row] = rows[row].ToArray();
                for (int i = 1; i < cells[row].Length; i++)
                    if (cells[row][i - 1].Column == cells[row][i].Column) return null;
            }
            for (int i = 0; i < xAxis.Length; i++) xAxis[i] -= center.X;
            for (int i = 0; i < yAxis.Length; i++) yAxis[i] += center.Y;
            return new PointCloudGrid(xAxis, yAxis, dx, dy, cells);
        }

        private static bool TryGetPitch(double[] values, out double pitch)
        {
            pitch = values.Length < 3 ? 0 : values[1] - values[0];
            if (!(pitch > 0) || !double.IsFinite(pitch)) return false;
            for (int i = 2; i < values.Length; i++)
                if (values[i] - values[i - 1] != pitch) return false;
            return true;
        }

        internal Coverage Filter(Func<int, bool> eligible, CancellationToken token)
        {
            var columns = new int[cells.Length][];
            for (int y = 0; y < columns.Length; y++)
            {
                token.ThrowIfCancellationRequested();
                columns[y] = cells[y].Where(cell => eligible(cell.OriginalRow)).Select(cell => cell.Column).ToArray();
            }
            return new Coverage(columns);
        }

        internal Range GetRange(double left, double top, double right, double bottom) =>
            new(Lower(x, left), Lower(y, top), Upper(x, right), Upper(y, bottom));

        internal bool TryGetHalo(Range range, out Range halo)
        {
            halo = default;
            if (range.Width <= 0 || range.Height <= 0 || range.Left < 1 || range.Top < 1
                || range.Right >= x.Length - 1 || range.Bottom >= y.Length - 1) return false;
            halo = new(range.Left - 1, range.Top - 1, range.Right + 1, range.Bottom + 1);
            return true;
        }

        internal (double Left, double Top, double Right, double Bottom) Bounds(Range range) =>
            (x[range.Left], y[range.Top], x[range.Right], y[range.Bottom]);

        private static int Lower(double[] axis, double value)
        {
            int index = Array.BinarySearch(axis, value);
            return index >= 0 ? index : ~index;
        }

        private static int Upper(double[] axis, double value)
        {
            int index = Array.BinarySearch(axis, value);
            return index >= 0 ? index : ~index - 1;
        }
    }
}
