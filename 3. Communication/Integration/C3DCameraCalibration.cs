using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace MvcVisionSystem._3._Communication.Integration
{
    /// <summary>Column and row increase along world X and Y. Raw height scales along world Z.</summary>
    public sealed record C3DCameraGrid(int Width, int Height, double OriginXmm, double OriginYmm, double OriginZmm,
        double ColumnPitchMm, double RowPitchMm, double ZScaleMm);

    /// <summary>RGB pixel coordinates and Brown–Conrady lens coefficients ordered as k1, k2, p1, p2, k3.</summary>
    public sealed record C3DCameraIntrinsics(int Width, int Height, double Fx, double Fy, double Cx, double Cy,
        double K1 = 0, double K2 = 0, double P1 = 0, double P2 = 0, double K3 = 0);

    /// <summary>Row-major proper rotation and translation for cameraMm = R * worldMm + t.</summary>
    public sealed record C3DCameraExtrinsics(double R11, double R12, double R13, double R21, double R22, double R23,
        double R31, double R32, double R33, double TxMm, double TyMm, double TzMm);

    public sealed record C3DCameraCalibrationParameters(string FrameId, C3DCameraGrid Grid,
        C3DCameraIntrinsics Intrinsics, C3DCameraExtrinsics Extrinsics);

    /// <summary>A caller-supplied independent world coordinate and its observed RGB pixel.</summary>
    public sealed record C3DCameraCheckpoint(string Id, double WorldXmm, double WorldYmm, double WorldZmm,
        double ObservedX, double ObservedY);

    public sealed record C3DCameraValidationLimits(double MaxPixelError, double MaxLateralErrorMm);

    public sealed record C3DCameraCheckpointResult(C3DCameraCheckpoint Checkpoint, double ProjectedX, double ProjectedY,
        double PixelError, double LateralErrorMm);

    /// <summary>Immutable, independently checked RGB and height-grid calibration pinned to the stored file bytes.</summary>
    public sealed class C3DCameraCalibration
    {
        private const int CurrentSchemaVersion = 1;
        private const int MaximumFileBytes = 4 * 1024 * 1024;
        private const double RotationTolerance = 1e-8;
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers = { type =>
                    {
                        foreach (JsonPropertyInfo property in type.Properties)
                            property.IsRequired = true;
                    }
                }
            }
        };

        private sealed record CalibrationDocument(int SchemaVersion, C3DCameraCalibrationParameters Parameters,
            C3DCameraValidationLimits Limits, C3DCameraCheckpointResult[] Checkpoints);

        private C3DCameraCalibration(CalibrationDocument document, string sha256)
        {
            Parameters = document.Parameters;
            ValidationLimits = document.Limits;
            ValidationResults = Array.AsReadOnly(document.Checkpoints);
            Sha256 = sha256;
        }

        public C3DCameraCalibrationParameters Parameters { get; }
        public C3DCameraValidationLimits ValidationLimits { get; }
        public IReadOnlyList<C3DCameraCheckpointResult> ValidationResults { get; }
        public string Sha256 { get; }
        public string FrameId => Parameters.FrameId;
        public int GridWidth => Parameters.Grid.Width;
        public int GridHeight => Parameters.Grid.Height;
        public int RgbWidth => Parameters.Intrinsics.Width;
        public int RgbHeight => Parameters.Intrinsics.Height;

        public static C3DCameraCalibration Save(string path, C3DCameraCalibrationParameters parameters,
            IEnumerable<C3DCameraCheckpoint> checkpoints, C3DCameraValidationLimits limits)
        {
            ArgumentNullException.ThrowIfNull(checkpoints);
            var results = EvaluateCheckpoints(parameters, checkpoints, limits);
            var document = new CalibrationDocument(CurrentSchemaVersion, parameters, limits, results);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
            if (bytes.Length > MaximumFileBytes)
                throw new InvalidDataException("The C3D camera calibration exceeds the file size limit.");

            var snapshot = new LabelingIntegrationFileSnapshot(bytes);
            AnnotationFilePersistence.WriteAtomically(path, snapshot.WriteNew, overwriteExisting: false);
            return new C3DCameraCalibration(document, snapshot.Sha256);
        }

        public static C3DCameraCalibration Load(string path, string expectedSha256)
        {
            if (expectedSha256?.Length != 64 || !expectedSha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("A pinned C3D camera calibration SHA-256 is required.");

            var snapshot = LabelingIntegrationFileSnapshot.Read(path, MaximumFileBytes);
            if (!string.Equals(expectedSha256, snapshot.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The C3D camera calibration does not match its pinned SHA-256.");

            CalibrationDocument document;
            try
            {
                document = JsonSerializer.Deserialize<CalibrationDocument>(snapshot.GetBytes(), JsonOptions);
            }
            catch (JsonException error)
            {
                throw new InvalidDataException("Invalid C3D camera calibration JSON.", error);
            }

            if (document?.SchemaVersion != CurrentSchemaVersion || document.Checkpoints == null)
                throw new InvalidDataException("Unsupported or incomplete C3D camera calibration.");
            var results = EvaluateCheckpoints(document.Parameters, document.Checkpoints.Select(result => result?.Checkpoint), document.Limits);
            for (int index = 0; index < results.Length; index++)
            {
                var computed = results[index];
                var stored = document.Checkpoints[index];
                if (!SameMeasurement(computed.ProjectedX, stored.ProjectedX) || !SameMeasurement(computed.ProjectedY, stored.ProjectedY)
                    || !SameMeasurement(computed.PixelError, stored.PixelError) || !SameMeasurement(computed.LateralErrorMm, stored.LateralErrorMm)
                    || stored.PixelError < 0 || stored.PixelError > document.Limits.MaxPixelError
                    || stored.LateralErrorMm < 0 || stored.LateralErrorMm > document.Limits.MaxLateralErrorMm)
                    throw new InvalidDataException("Stored C3D camera checkpoint errors do not match the calibration.");
            }
            return new C3DCameraCalibration(document, snapshot.Sha256);
        }

        /// <summary>Projects an original cell to subpixel RGB coordinates. Nonpositive camera depth has undefined pixel coordinates.</summary>
        public (double X, double Y, double Depth) Project(int row, int column, double rawZ)
        {
            if ((uint)row >= (uint)GridHeight) throw new ArgumentOutOfRangeException(nameof(row));
            if ((uint)column >= (uint)GridWidth) throw new ArgumentOutOfRangeException(nameof(column));
            if (!double.IsFinite(rawZ)) throw new ArgumentOutOfRangeException(nameof(rawZ));

            var grid = Parameters.Grid;
            var cameraPoint = ToCamera(Parameters.Extrinsics,
                (grid.OriginXmm + column * grid.ColumnPitchMm, grid.OriginYmm + row * grid.RowPitchMm,
                    grid.OriginZmm + rawZ * grid.ZScaleMm));
            var pixel = ProjectCamera(Parameters.Intrinsics, cameraPoint);
            return (pixel.X, pixel.Y, cameraPoint.Z);
        }

        /// <summary>Uses positive camera-axis depth in millimetres and returns unclipped fractional grid coordinates.</summary>
        public (double Row, double Column, double RawZ) Unproject(double x, double y, double depth)
        {
            if (!double.IsFinite(x)) throw new ArgumentOutOfRangeException(nameof(x));
            if (!double.IsFinite(y)) throw new ArgumentOutOfRangeException(nameof(y));
            if (!double.IsFinite(depth) || depth <= 0) throw new ArgumentOutOfRangeException(nameof(depth));

            var cameraPoint = UnprojectCamera(Parameters.Intrinsics, x, y, depth);
            var transform = Parameters.Extrinsics;
            double dx = cameraPoint.X - transform.TxMm;
            double dy = cameraPoint.Y - transform.TyMm;
            double dz = depth - transform.TzMm;
            double worldX = transform.R11 * dx + transform.R21 * dy + transform.R31 * dz;
            double worldY = transform.R12 * dx + transform.R22 * dy + transform.R32 * dz;
            double worldZ = transform.R13 * dx + transform.R23 * dy + transform.R33 * dz;

            var grid = Parameters.Grid;
            double row = (worldY - grid.OriginYmm) / grid.RowPitchMm;
            double column = (worldX - grid.OriginXmm) / grid.ColumnPitchMm;
            double rawZ = (worldZ - grid.OriginZmm) / grid.ZScaleMm;
            if (!double.IsFinite(row) || !double.IsFinite(column) || !double.IsFinite(rawZ))
                throw new InvalidDataException("The RGB ray cannot be represented in the C3D grid coordinates.");
            return (row, column, rawZ);
        }

        private static C3DCameraCheckpointResult[] EvaluateCheckpoints(C3DCameraCalibrationParameters parameters,
            IEnumerable<C3DCameraCheckpoint> checkpoints, C3DCameraValidationLimits limits)
        {
            ValidateParameters(parameters, limits);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var worldPoints = new HashSet<(double X, double Y, double Z)>();
            var observedPixels = new HashSet<(double X, double Y, double Z)>();
            var results = new List<C3DCameraCheckpointResult>();
            var lens = parameters.Intrinsics;
            foreach (var point in checkpoints)
            {
                if (point == null || string.IsNullOrWhiteSpace(point.Id) || point.Id != point.Id.Trim() || !ids.Add(point.Id))
                    throw new InvalidDataException("Each C3D camera checkpoint must have a unique ID.");
                if (!AllFinite(point.WorldXmm, point.WorldYmm, point.WorldZmm, point.ObservedX, point.ObservedY)
                    || point.ObservedX < 0 || point.ObservedX >= lens.Width || point.ObservedY < 0 || point.ObservedY >= lens.Height)
                    throw new InvalidDataException($"C3D camera checkpoint '{point.Id}' is nonfinite or its observation is outside the RGB dimensions.");

                var world = (point.WorldXmm, point.WorldYmm, point.WorldZmm);
                if (!worldPoints.Add(world) || !observedPixels.Add((point.ObservedX, point.ObservedY, 0)))
                    throw new InvalidDataException("C3D camera checkpoints need distinct world positions and observations.");

                var cameraPoint = ToCamera(parameters.Extrinsics, world);
                if (!double.IsFinite(cameraPoint.Z) || cameraPoint.Z <= 0)
                    throw new InvalidDataException($"C3D camera checkpoint '{point.Id}' has no positive camera depth.");
                var pixel = ProjectCamera(lens, cameraPoint);
                var observed = UnprojectCamera(lens, point.ObservedX, point.ObservedY, cameraPoint.Z);
                double pixelError = double.Hypot(pixel.X - point.ObservedX, pixel.Y - point.ObservedY);
                double lateralError = double.Hypot(cameraPoint.X - observed.X, cameraPoint.Y - observed.Y);
                if (!AllFinite(pixelError, lateralError) || pixelError > limits.MaxPixelError || lateralError > limits.MaxLateralErrorMm)
                    throw new InvalidDataException(FormattableString.Invariant(
                        $"C3D camera checkpoint '{point.Id}' exceeds its calibration limits ({pixelError:G17} px, {lateralError:G17} mm)."));
                results.Add(new C3DCameraCheckpointResult(point, pixel.X, pixel.Y, pixelError, lateralError));
            }

            if (!HasNoncollinearPoints(worldPoints) || !HasNoncollinearPoints(observedPixels))
                throw new InvalidDataException("C3D camera validation needs at least three noncollinear world points and RGB observations.");
            return results.ToArray();
        }

        private static void ValidateParameters(C3DCameraCalibrationParameters parameters, C3DCameraValidationLimits limits)
        {
            if (string.IsNullOrWhiteSpace(parameters?.FrameId) || parameters.FrameId != parameters.FrameId.Trim())
                throw new InvalidDataException("A C3D camera calibration requires a coordinate frame ID.");
            var grid = parameters.Grid;
            if (grid == null || grid.Width <= 0 || grid.Height <= 0
                || !AllFinite(grid.OriginXmm, grid.OriginYmm, grid.OriginZmm, grid.ColumnPitchMm, grid.RowPitchMm, grid.ZScaleMm,
                    grid.OriginXmm + (grid.Width - 1) * grid.ColumnPitchMm, grid.OriginYmm + (grid.Height - 1) * grid.RowPitchMm)
                || grid.ColumnPitchMm <= 0 || grid.RowPitchMm <= 0 || grid.ZScaleMm <= 0)
                throw new InvalidDataException("Invalid C3D camera grid dimensions or millimetre geometry.");

            var lens = parameters.Intrinsics;
            if (lens == null || lens.Width <= 0 || lens.Height <= 0 || lens.Fx <= 0 || lens.Fy <= 0
                || !AllFinite(lens.Fx, lens.Fy, lens.Cx, lens.Cy, lens.K1, lens.K2, lens.P1, lens.P2, lens.K3))
                throw new InvalidDataException("Invalid RGB dimensions or camera intrinsics.");
            if (limits == null || limits.MaxPixelError < 0 || limits.MaxLateralErrorMm < 0
                || !AllFinite(limits.MaxPixelError, limits.MaxLateralErrorMm))
                throw new InvalidDataException("C3D camera validation requires finite nonnegative pixel and lateral limits.");

            var rotation = parameters.Extrinsics;
            if (rotation == null || !AllFinite(rotation.R11, rotation.R12, rotation.R13, rotation.R21, rotation.R22,
                    rotation.R23, rotation.R31, rotation.R32, rotation.R33, rotation.TxMm, rotation.TyMm, rotation.TzMm))
                throw new InvalidDataException("The C3D camera extrinsics contain missing or nonfinite values.");

            var first = (rotation.R11, rotation.R12, rotation.R13);
            var second = (rotation.R21, rotation.R22, rotation.R23);
            var third = (rotation.R31, rotation.R32, rotation.R33);
            if (Math.Abs(Dot(first, first) - 1) > RotationTolerance || Math.Abs(Dot(second, second) - 1) > RotationTolerance
                || Math.Abs(Dot(third, third) - 1) > RotationTolerance || Math.Abs(Dot(first, second)) > RotationTolerance
                || Math.Abs(Dot(first, third)) > RotationTolerance || Math.Abs(Dot(second, third)) > RotationTolerance
                || Math.Abs(Dot(Cross(first, second), third) - 1) > RotationTolerance)
                throw new InvalidDataException("The C3D camera world-to-camera rotation must be orthonormal with determinant +1.");
        }

        private static (double X, double Y, double Z) ToCamera(C3DCameraExtrinsics rotation, (double X, double Y, double Z) world) =>
            (Dot((rotation.R11, rotation.R12, rotation.R13), world) + rotation.TxMm,
                Dot((rotation.R21, rotation.R22, rotation.R23), world) + rotation.TyMm,
                Dot((rotation.R31, rotation.R32, rotation.R33), world) + rotation.TzMm);

        private static (double X, double Y) ProjectCamera(C3DCameraIntrinsics lens, (double X, double Y, double Z) camera)
        {
            if (!double.IsFinite(camera.Z) || camera.Z <= 0)
                return (double.NaN, double.NaN);

            double x = camera.X / camera.Z;
            double y = camera.Y / camera.Z;
            double radiusSquared = x * x + y * y;
            var distorted = Distort(lens, x, y, radiusSquared, Radial(lens, radiusSquared));
            return (lens.Fx * distorted.X + lens.Cx, lens.Fy * distorted.Y + lens.Cy);
        }

        private static (double X, double Y) UnprojectCamera(C3DCameraIntrinsics lens, double pixelX, double pixelY, double depth)
        {
            double targetX = (pixelX - lens.Cx) / lens.Fx;
            double targetY = (pixelY - lens.Cy) / lens.Fy;
            double x = targetX;
            double y = targetY;
            if (lens.K1 == 0 && lens.K2 == 0 && lens.K3 == 0 && lens.P1 == 0 && lens.P2 == 0)
                return (x * depth, y * depth);

            // Newton's method on the two Brown–Conrady equations, with the analytic Jacobian.
            for (int iteration = 0; iteration < 32; iteration++)
            {
                double radiusSquared = x * x + y * y;
                double radial = Radial(lens, radiusSquared);
                var distorted = Distort(lens, x, y, radiusSquared, radial);
                double errorX = distorted.X - targetX;
                double errorY = distorted.Y - targetY;

                double gradient = lens.K1 + radiusSquared * (2 * lens.K2 + 3 * lens.K3 * radiusSquared);
                double dx = radial + 2 * x * x * gradient + 2 * lens.P1 * y + 6 * lens.P2 * x;
                double dy = radial + 2 * y * y * gradient + 6 * lens.P1 * y + 2 * lens.P2 * x;
                double cross = 2 * x * y * gradient + 2 * lens.P1 * x + 2 * lens.P2 * y;
                double determinant = dx * dy - cross * cross;
                if (!double.IsFinite(determinant) || determinant <= 1e-14)
                    break;
                if (Math.Abs(errorX) <= 1e-13 * Math.Max(1, Math.Abs(targetX))
                    && Math.Abs(errorY) <= 1e-13 * Math.Max(1, Math.Abs(targetY)))
                    return (x * depth, y * depth);

                x -= (dy * errorX - cross * errorY) / determinant;
                y -= (dx * errorY - cross * errorX) / determinant;
            }
            throw new InvalidDataException("The C3D camera lens distortion could not be inverted for this RGB pixel.");
        }

        private static double Radial(C3DCameraIntrinsics lens, double radiusSquared) =>
            1 + radiusSquared * (lens.K1 + radiusSquared * (lens.K2 + radiusSquared * lens.K3));

        private static (double X, double Y) Distort(C3DCameraIntrinsics lens, double x, double y, double radiusSquared, double radial) =>
            (x * radial + 2 * lens.P1 * x * y + lens.P2 * (radiusSquared + 2 * x * x),
                y * radial + lens.P1 * (radiusSquared + 2 * y * y) + 2 * lens.P2 * x * y);

        private static bool HasNoncollinearPoints(HashSet<(double X, double Y, double Z)> points)
        {
            if (points.Count < 3) return false;

            var anchor = points.First();
            var offsets = points.Select(point => (point.X - anchor.X, point.Y - anchor.Y, point.Z - anchor.Z)).ToArray();
            var baseline = offsets.MaxBy(Length);
            double extent = Length(baseline);
            if (!double.IsFinite(extent) || extent <= 0) return false;

            var axis = (baseline.Item1 / extent, baseline.Item2 / extent, baseline.Item3 / extent);
            return offsets.Any(offset =>
                Length(Cross(axis, (offset.Item1 / extent, offset.Item2 / extent, offset.Item3 / extent))) > 1e-8);
        }

        private static double Dot((double X, double Y, double Z) a, (double X, double Y, double Z) b) =>
            a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        private static (double X, double Y, double Z) Cross((double X, double Y, double Z) a, (double X, double Y, double Z) b) =>
            (a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

        private static double Length((double X, double Y, double Z) point) => double.Hypot(double.Hypot(point.X, point.Y), point.Z);
        private static bool AllFinite(params double[] values) => values.All(double.IsFinite);
        private static bool SameMeasurement(double computed, double stored) =>
            double.IsFinite(stored) && Math.Abs(computed - stored) <= 1e-10 * Math.Max(1, Math.Abs(computed));
    }
}
