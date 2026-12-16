using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace MvcVisionSystem
{
    /// <summary>One C3D grid with the original row-major float32 samples and wire identity.</summary>
    public sealed class C3DHeightGridInput
    {
        private const int HeaderLength = sizeof(int) * 2;
        private const int MaximumSampleCount = 16_777_216;
        private const int MaximumByteLength = HeaderLength + sizeof(float) * MaximumSampleCount;
        private readonly byte[] bytes;

        private C3DHeightGridInput(byte[] bytes, int width, int height)
        {
            this.bytes = bytes;
            Width = width;
            Height = height;
            SourceSha256 = Convert.ToHexString(SHA256.HashData(bytes));

            int validSampleCount = 0;
            for (int index = 0; index < SampleCount; index++)
            {
                if (IsValidAtIndex(index))
                {
                    validSampleCount++;
                }
            }
            ValidSampleCount = validSampleCount;
        }

        public int Width { get; }
        public int Height { get; }
        public int SampleCount => Width * Height;
        public int ValidSampleCount { get; }
        public int InvalidSampleCount => SampleCount - ValidSampleCount;
        public string SourceSha256 { get; }

        internal System.Threading.Tasks.ValueTask WriteSnapshotAsync(Stream output, System.Threading.CancellationToken cancellationToken)
            => output.WriteAsync(bytes.AsMemory(), cancellationToken);

        public static C3DHeightGridInput Read(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length;
            ValidateLength(length);
            try
            {
                Span<byte> header = stackalloc byte[HeaderLength];
                stream.ReadExactly(header);
                (int width, int height) = ReadDimensions(header, length);
                var bytes = new byte[(int)length];
                header.CopyTo(bytes);
                stream.ReadExactly(bytes.AsSpan(HeaderLength));
                if (stream.ReadByte() != -1)
                {
                    throw new InvalidDataException("The C3D grid gained bytes while being read.");
                }
                return new C3DHeightGridInput(bytes, width, height);
            }
            catch (EndOfStreamException exception)
            {
                throw new InvalidDataException("The C3D grid was truncated while being read.", exception);
            }
        }

        public static C3DHeightGridInput Parse(ReadOnlySpan<byte> source)
        {
            ValidateLength(source.Length);
            byte[] bytes = source.ToArray();
            (int width, int height) = ReadDimensions(bytes, bytes.Length);
            return new C3DHeightGridInput(bytes, width, height);
        }

        public float GetSample(int row, int column) => ReadSample(GetIndex(row, column));

        public bool IsSampleValid(int row, int column) => IsValidAtIndex(GetIndex(row, column));

        internal bool MatchesIdentity(string sha256, int width, int height) =>
            Width == width && Height == height && string.Equals(SourceSha256, sha256, StringComparison.OrdinalIgnoreCase);

        internal int GetIndex(int row, int column)
        {
            if (row < 0 || row >= Height)
            {
                throw new ArgumentOutOfRangeException(nameof(row));
            }
            if (column < 0 || column >= Width)
            {
                throw new ArgumentOutOfRangeException(nameof(column));
            }
            return row * Width + column;
        }

        internal bool IsValidAtIndex(int index)
        {
            float value = ReadSample(index);
            return float.IsFinite(value) && value != 0;
        }

        private float ReadSample(int index) =>
            BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(HeaderLength + index * sizeof(float), sizeof(float)));

        private static void ValidateLength(long length)
        {
            if (length < HeaderLength || length > MaximumByteLength)
            {
                throw new InvalidDataException("The C3D grid byte length is outside the supported range.");
            }
        }

        private static (int Width, int Height) ReadDimensions(ReadOnlySpan<byte> header, long length)
        {
            int width = BinaryPrimitives.ReadInt32LittleEndian(header);
            int height = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(sizeof(int)));
            if (width <= 0 || height <= 0)
            {
                throw new InvalidDataException("C3D grid dimensions must be positive.");
            }
            long samples = (long)width * height;
            if (samples > MaximumSampleCount)
            {
                throw new InvalidDataException("C3D grid sample count exceeds the supported limit.");
            }
            if (length != HeaderLength + sizeof(float) * samples)
            {
                throw new InvalidDataException("C3D grid length does not match the declared dimensions.");
            }
            return (width, height);
        }
    }
}
