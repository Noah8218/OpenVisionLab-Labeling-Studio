using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;

namespace MvcVisionSystem._1._Core
{
    /// <summary>Reads top-down, headerless Mono8 tiles from a strided file.</summary>
    public sealed class LineScanImage : IDisposable
    {
        private readonly FileStream stream;
        private readonly object streamLock = new();
        private readonly int stride;
        private readonly int columns;
        private readonly int rows;
        private string sourceSha256;
        private bool disposed;

        public LineScanImage(string path, int width, int height, int stride, int tileWidth, int tileHeight)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            ArgumentOutOfRangeException.ThrowIfLessThan(stride, width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileWidth);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileHeight);
            if ((long)Math.Min(width, tileWidth) * Math.Min(height, tileHeight) > Array.MaxLength)
                throw new ArgumentException("A packed tile exceeds the maximum byte array length.");

            Width = width;
            Height = height;
            TileWidth = tileWidth;
            TileHeight = tileHeight;
            this.stride = stride;
            columns = (width - 1) / tileWidth + 1;
            rows = (height - 1) / tileHeight + 1;

            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (stream.Length != (long)stride * height)
                    throw new InvalidDataException("The raw image length must equal the stride multiplied by the height.");
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public int Width { get; }
        public int Height { get; }
        public int TileWidth { get; }
        public int TileHeight { get; }

        public string SourceSha256
        {
            get
            {
                lock (streamLock)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    if (sourceSha256 == null)
                    {
                        stream.Position = 0;
                        sourceSha256 = HashingService.ComputeStreamSha256(stream, lowerCase: true);
                    }

                    return sourceSha256;
                }
            }
        }

        /// <summary>Returns the tile rectangle in source-image pixels.</summary>
        public Rectangle GetBounds(int column, int row)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(column);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(column, columns);
            ArgumentOutOfRangeException.ThrowIfNegative(row);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, rows);
            int x = column * TileWidth;
            int y = row * TileHeight;
            return new Rectangle(x, y, Math.Min(TileWidth, Width - x), Math.Min(TileHeight, Height - y));
        }

        public byte[] ReadTile(int column, int row)
        {
            Rectangle bounds = GetBounds(column, row);
            lock (streamLock)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                var pixels = new byte[bounds.Width * bounds.Height];
                for (int line = 0; line < bounds.Height; line++)
                {
                    stream.Position = (long)(bounds.Y + line) * stride + bounds.X;
                    stream.ReadExactly(pixels.AsSpan(line * bounds.Width, bounds.Width));
                }

                return pixels;
            }
        }

        public IEnumerable<Rectangle> Tiles()
        {
            for (int row = 0; row < rows; row++)
            {
                for (int column = 0; column < columns; column++)
                    yield return GetBounds(column, row);
            }
        }

        public void Dispose()
        {
            lock (streamLock)
            {
                if (disposed)
                    return;

                disposed = true;
                stream.Dispose();
            }
        }
    }
}
