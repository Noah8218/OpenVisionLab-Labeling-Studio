using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;
using Size = System.Drawing.Size;

namespace MvcVisionSystem._1._Core
{
    public enum LandmarkAnnotationKind
    {
        Keypoints = 1,
        Diameter = 2,
        DirectedLine = 3,
        Polyline = 4
    }

    public enum LandmarkVisibility
    {
        Visible = 1,
        Occluded = 2,
        Absent = 3
    }

    public sealed record LandmarkPoint(string Id, string Role, LandmarkVisibility Visibility, Point2d? Position);

    /// <summary>Ordered landmarks in source-image pixels, with Y increasing downwards.</summary>
    public sealed class LandmarkAnnotation
    {
        private const int SchemaVersion = 1;

        private LandmarkAnnotation(string id, int classIndex, LandmarkAnnotationKind kind, Size imageSize, LandmarkPoint[] points)
        {
            Id = id;
            ClassIndex = classIndex;
            Kind = kind;
            ImageSize = imageSize;
            Points = Array.AsReadOnly(points);
        }

        public string Id { get; }
        public int ClassIndex { get; }
        public LandmarkAnnotationKind Kind { get; }
        public Size ImageSize { get; }
        public IReadOnlyList<LandmarkPoint> Points { get; }

        public double? DiameterPixels => Kind == LandmarkAnnotationKind.Diameter && GetEndpointDelta() is Point2d delta
            ? double.Hypot(delta.X, delta.Y) : null;

        /// <summary>Clockwise in [0, 360), from +X, from the first point toward the second.</summary>
        public double? DirectionDegrees
        {
            get
            {
                if (Kind != LandmarkAnnotationKind.DirectedLine || GetEndpointDelta() is not Point2d delta
                    || (delta.X == 0 && delta.Y == 0))
                    return null;

                double angle = Math.Atan2(delta.Y, delta.X) * (180 / Math.PI);
                if (angle < 0)
                    angle += 360;

                return angle == 0 || angle == 360 ? 0 : angle;
            }
        }

        /// <summary>Positions may be subpixel; the frame includes 0 and excludes width and height.</summary>
        public static LandmarkAnnotation Create(
            string id, int classIndex, LandmarkAnnotationKind kind, Size imageSize, IEnumerable<LandmarkPoint> points)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentOutOfRangeException.ThrowIfNegative(classIndex);
            if (imageSize.Width <= 0 || imageSize.Height <= 0)
                throw new ArgumentOutOfRangeException(nameof(imageSize), "Source image dimensions must be positive.");
            ArgumentNullException.ThrowIfNull(points);

            LandmarkPoint[] ordered = points.ToArray();
            bool validCount = kind switch
            {
                LandmarkAnnotationKind.Keypoints => ordered.Length >= 1,
                LandmarkAnnotationKind.Diameter or LandmarkAnnotationKind.DirectedLine => ordered.Length == 2,
                LandmarkAnnotationKind.Polyline => ordered.Length >= 2,
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
            if (!validCount)
                throw new ArgumentException("The point count does not match the annotation kind.", nameof(points));

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (LandmarkPoint point in ordered)
            {
                ArgumentNullException.ThrowIfNull(point);
                if (string.IsNullOrWhiteSpace(point.Id) || string.IsNullOrWhiteSpace(point.Role) || !ids.Add(point.Id))
                    throw new ArgumentException("Each landmark needs a unique ID and a nonempty role.", nameof(points));

                bool hasPosition = point.Position.HasValue;
                bool validVisibility = point.Visibility switch
                {
                    LandmarkVisibility.Visible => hasPosition,
                    LandmarkVisibility.Occluded => true,
                    LandmarkVisibility.Absent => !hasPosition,
                    _ => false
                };
                if (!validVisibility)
                    throw new ArgumentException("The point position does not match its visibility.", nameof(points));

                if (point.Position is Point2d position
                    && !(position.X >= 0 && position.X < imageSize.Width && position.Y >= 0 && position.Y < imageSize.Height))
                    throw new ArgumentException("A point position is outside the source image or is not finite.", nameof(points));
            }

            return new LandmarkAnnotation(id, classIndex, kind, imageSize, ordered);
        }

        public LandmarkAnnotation EditPoint(string pointId, LandmarkVisibility visibility, Point2d? position)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(pointId);
            LandmarkPoint[] edited = Points.ToArray();
            int index = Array.FindIndex(edited, point => string.Equals(point.Id, pointId, StringComparison.Ordinal));
            if (index < 0)
                throw new ArgumentException("The point ID does not exist in the annotation.", nameof(pointId));

            edited[index] = edited[index] with { Visibility = visibility, Position = position };
            return Create(Id, ClassIndex, Kind, ImageSize, edited);
        }

        public LandmarkAnnotation ReverseOrder() => Create(Id, ClassIndex, Kind, ImageSize, Points.Reverse());

        public string ToJson()
        {
            PointDocument[] points = Points.Select(point => new PointDocument(
                point.Id, point.Role, point.Visibility, point.Position?.X, point.Position?.Y)).ToArray();
            return JsonSerializer.Serialize(new Document(SchemaVersion, Id, ClassIndex, Kind, ImageSize.Width, ImageSize.Height, points));
        }

        public static LandmarkAnnotation FromJson(string json)
        {
            var document = JsonSerializer.Deserialize<Document>(json) ?? throw new JsonException("A landmark document is required.");
            if (document.Version != SchemaVersion)
                throw new NotSupportedException($"Landmark schema version {document.Version} is unsupported.");
            if (document.Points is null)
                throw new JsonException("An ordered landmark list is required.");

            return Create(document.Id, document.ClassIndex, document.Kind, new Size(document.Width, document.Height),
                document.Points.Select(RestorePoint));
        }

        private Point2d? GetEndpointDelta()
        {
            if (Points[0].Position is Point2d start && Points[1].Position is Point2d end)
                return new Point2d(end.X - start.X, end.Y - start.Y);

            return null;
        }

        private static LandmarkPoint RestorePoint(PointDocument point)
        {
            if (point is null || point.X.HasValue != point.Y.HasValue)
                throw new JsonException("Each landmark position must contain both coordinates or neither.");

            Point2d? position = point.X is double x && point.Y is double y ? new Point2d(x, y) : null;
            return new LandmarkPoint(point.Id, point.Role, point.Visibility, position);
        }

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        private sealed record Document(
            [property: JsonRequired] int Version,
            [property: JsonRequired] string Id,
            [property: JsonRequired] int ClassIndex,
            [property: JsonRequired] LandmarkAnnotationKind Kind,
            [property: JsonRequired] int Width,
            [property: JsonRequired] int Height,
            [property: JsonRequired] PointDocument[] Points);

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        private sealed record PointDocument(
            [property: JsonRequired] string Id,
            [property: JsonRequired] string Role,
            [property: JsonRequired] LandmarkVisibility Visibility,
            [property: JsonRequired] double? X,
            [property: JsonRequired] double? Y);
    }
}
