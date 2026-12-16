using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;
using Size = System.Drawing.Size;

namespace MvcVisionSystem._1._Core
{
    /// <summary>An independent rotated box in source-image coordinates, with Y increasing downwards.</summary>
    public sealed record OrientedBoxAnnotation
    {
        private const int SchemaVersion = 1;

        private OrientedBoxAnnotation(string id, int classIndex, Point2d center, double longSide, double shortSide, double angleDegrees)
        {
            Id = id;
            ClassIndex = classIndex;
            Center = center;
            LongSide = longSide;
            ShortSide = shortSide;
            AngleDegrees = angleDegrees;
        }

        public string Id { get; }
        public int ClassIndex { get; }
        public Point2d Center { get; }
        public double LongSide { get; }
        public double ShortSide { get; }

        /// <summary>Clockwise from +X to the long axis, in [0, 180), or [0, 90) for squares.</summary>
        public double AngleDegrees { get; }

        /// <summary>Angle describes the first side. The image frame uses continuous edges from 0 to width and height.</summary>
        public static OrientedBoxAnnotation Create(
            string id, int classIndex, Point2d center, double firstSide, double secondSide, double angleDegrees, Size imageSize)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentOutOfRangeException.ThrowIfNegative(classIndex);
            if (imageSize.Width <= 0 || imageSize.Height <= 0)
                throw new ArgumentOutOfRangeException(nameof(imageSize), "Source image dimensions must be positive.");
            if (!double.IsFinite(center.X) || !double.IsFinite(center.Y))
                throw new ArgumentOutOfRangeException(nameof(center), "The center must be finite.");
            if (!double.IsFinite(firstSide) || firstSide <= 0)
                throw new ArgumentOutOfRangeException(nameof(firstSide), "Side length must be finite and positive.");
            if (!double.IsFinite(secondSide) || secondSide <= 0)
                throw new ArgumentOutOfRangeException(nameof(secondSide), "Side length must be finite and positive.");
            if (!double.IsFinite(angleDegrees))
                throw new ArgumentOutOfRangeException(nameof(angleDegrees), "Angle must be finite.");

            double angle = NormalizeAngle(angleDegrees, firstSide == secondSide ? 90 : 180);
            if (firstSide < secondSide)
            {
                (firstSide, secondSide) = (secondSide, firstSide);
                angle = angle < 90 ? NormalizeAngle(angle + 90, 180) : angle - 90;
            }

            var box = new OrientedBoxAnnotation(id, classIndex, center, firstSide, secondSide, angle);
            foreach (Point2d corner in box.GetCorners())
            {
                if (!(corner.X >= 0 && corner.X <= imageSize.Width && corner.Y >= 0 && corner.Y <= imageSize.Height))
                    throw new ArgumentException("The oriented box extends beyond the source image.", nameof(imageSize));
            }

            return box;
        }

        public OrientedBoxAnnotation MoveTo(Point2d center, Size imageSize)
            => Create(Id, ClassIndex, center, LongSide, ShortSide, AngleDegrees, imageSize);

        public OrientedBoxAnnotation Rotate(double clockwiseDegrees, Size imageSize)
            => Create(Id, ClassIndex, Center, LongSide, ShortSide, AngleDegrees + (clockwiseDegrees % 180), imageSize);

        public OrientedBoxAnnotation Resize(double firstSide, double secondSide, Size imageSize)
            => Create(Id, ClassIndex, Center, firstSide, secondSide, AngleDegrees, imageSize);

        /// <summary>Returns four clockwise corners, starting at the minimum of both local box axes.</summary>
        public IReadOnlyList<Point2d> GetCorners()
        {
            (double sin, double cos) = AngleDegrees switch
            {
                0 => (0, 1),
                90 => (1, 0),
                _ => Math.SinCos(AngleDegrees * (Math.PI / 180))
            };
            double halfLong = LongSide / 2;
            double halfShort = ShortSide / 2;
            return Array.AsReadOnly(new[]
            {
                At(-halfLong, -halfShort),
                At(halfLong, -halfShort),
                At(halfLong, halfShort),
                At(-halfLong, halfShort)
            });

            Point2d At(double x, double y)
                => new Point2d(Center.X + (x * cos - y * sin), Center.Y + (x * sin + y * cos));
        }

        public string ToJson()
            => JsonSerializer.Serialize(new Document(SchemaVersion, Id, ClassIndex, Center.X, Center.Y, LongSide, ShortSide, AngleDegrees));

        public static OrientedBoxAnnotation FromJson(string json, Size imageSize)
        {
            var document = JsonSerializer.Deserialize<Document>(json) ?? throw new JsonException("An oriented box document is required.");
            if (document.Version != SchemaVersion)
                throw new NotSupportedException($"Oriented box schema version {document.Version} is unsupported.");

            return Create(document.Id, document.ClassIndex, new Point2d(document.CenterX, document.CenterY),
                document.LongSide, document.ShortSide, document.AngleDegrees, imageSize);
        }

        private static double NormalizeAngle(double angle, double period)
        {
            double remainder = angle % period;
            if (remainder < 0)
                remainder += period;

            return remainder == 0 || remainder == period ? 0 : remainder;
        }

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        private sealed record Document(
            [property: JsonRequired] int Version,
            [property: JsonRequired] string Id,
            [property: JsonRequired] int ClassIndex,
            [property: JsonRequired] double CenterX,
            [property: JsonRequired] double CenterY,
            [property: JsonRequired] double LongSide,
            [property: JsonRequired] double ShortSide,
            [property: JsonRequired] double AngleDegrees);
    }
}
