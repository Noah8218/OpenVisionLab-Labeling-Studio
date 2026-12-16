using MvcVisionSystem.Yolo;
using OpenVisionLab.Vision3D.FeatureExtraction;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Vertex = (double X, double Y, double Z);

namespace MvcVisionSystem._3._Communication.Integration
{
    internal sealed record CadPoseLimits(
        double TranslationMm, double RotationDegrees, double WorkPointMm, double WitnessDistanceMm);

    /// <summary>Independent, versioned metric reference. All rotations act about the CAD model origin.</summary>
    internal sealed record CadPoseReference(
        string PartId, int Revision, string ModelFrameId, string SceneFrameId, string Unit, string CalibrationSha256,
        IReadOnlyList<MeshTriangle> Triangles, IReadOnlyList<ThreeDPoint> WorkPoints, RigidSurfacePose ModelToScene,
        RigidPoseSymmetry Symmetry, RigidPoseSymmetryAxis AssemblyAxis, CadPoseLimits Limits)
    {
        internal string ComputeSha256()
        {
            using var hash = SHA256.Create();
            using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
            JsonSerializer.Serialize(stream, this);
            stream.FlushFinalBlock();
            return Convert.ToHexString(hash.Hash);
        }
    }

    /// <summary>Witness IDs identify one measured scene point per distinct reference vertex, in any order.</summary>
    internal sealed record CadPoseObservation(
        string ReferenceSha256, int Revision, string ModelFrameId, string SceneFrameId, string Unit,
        string CalibrationSha256, YoloDatasetIndustrialIdentity Capture, string SourceSha256,
        RigidSurfacePose ModelToScene, IReadOnlyList<uint> WitnessIds);

    internal enum CadPoseStatus
    {
        MissingInput, ReferenceMismatch, SourceMismatch, FrameMismatch, CalibrationMismatch, UnitMismatch,
        InvalidPose, InvalidMesh, UnsupportedSymmetry, IncompleteCoverage,
        ReverseAssembly, OutsidePoseLimits, WorkPointMismatch, Equivalent
    }

    /// <summary>Checks an externally supplied pose against one approved triangulation. No pose estimation or label mutation.</summary>
    internal sealed record CadPoseReview(
        CadPoseStatus Status, string ReferenceSha256, int? Revision, string SourceSha256, string CalibrationSha256,
        double? RawRotationDegrees = null, double? AssemblyDirectionDegrees = null, double? WitnessRmseMm = null,
        WorkPointPoseResult Comparison = null)
    {
        private const double RigidTolerance = 1e-9;
        private static readonly RigidPoseSymmetry NoSymmetry = new(RigidPoseSymmetryKind.None, RigidPoseSymmetryAxis.None, 1);

        public bool Equivalent => Status == CadPoseStatus.Equivalent;
        public double? TranslationMm => Comparison?.Pose.TranslationDifference;
        public double? RotationErrorDegrees => Comparison?.Pose.RotationDifferenceDegrees;

        internal static CadPoseReview Evaluate(CadPoseReference reference, string approvedReferenceSha256,
            C3DCameraCalibration calibration, PointCloudRegistrationFrame scene, CadPoseObservation observation,
            CancellationToken cancellationToken = default)
        {
            CadPoseReview Hold(CadPoseStatus status) =>
                new(status, approvedReferenceSha256, reference?.Revision, scene?.Cloud?.SourceSha256, calibration?.Sha256);

            cancellationToken.ThrowIfCancellationRequested();
            if (reference == null || calibration == null || scene == null || observation == null
                || reference.Symmetry == null || reference.Triangles is not { Count: > 0 }
                || reference.WorkPoints is not { Count: > 0 } || observation.WitnessIds is not { Count: > 0 })
                return Hold(CadPoseStatus.MissingInput);
            if (reference.Unit != "mm" || scene.Unit != "mm" || observation.Unit != "mm")
                return Hold(CadPoseStatus.UnitMismatch);
            if (!scene.Verified || scene.Identity != observation.Capture || scene.SourceSha256 != observation.SourceSha256
                || scene.Identity.PartId != reference.PartId)
                return Hold(CadPoseStatus.SourceMismatch);
            if (string.IsNullOrWhiteSpace(reference.ModelFrameId) || reference.ModelFrameId != observation.ModelFrameId
                || scene.FrameId != calibration.FrameId || scene.FrameId != reference.SceneFrameId || scene.FrameId != observation.SceneFrameId)
                return Hold(CadPoseStatus.FrameMismatch);
            if (reference.CalibrationSha256 != calibration.Sha256 || observation.CalibrationSha256 != calibration.Sha256)
                return Hold(CadPoseStatus.CalibrationMismatch);
            if (reference.Revision < 1 || reference.Revision != observation.Revision || !Valid(reference.Limits)
                || !IsAxis(reference.AssemblyAxis) || observation.ReferenceSha256 != approvedReferenceSha256)
                return Hold(CadPoseStatus.ReferenceMismatch);
            if (reference.ModelToScene?.IsRigid(RigidTolerance) != true || observation.ModelToScene?.IsRigid(RigidTolerance) != true)
                return Hold(CadPoseStatus.InvalidPose);

            reference = reference with { Triangles = reference.Triangles.ToArray(), WorkPoints = reference.WorkPoints.ToArray() };
            if (!CheckMesh(reference, cancellationToken, out var vertices, out var faces))
                return Hold(CadPoseStatus.InvalidMesh);
            if (reference.ComputeSha256() != approvedReferenceSha256)
                return Hold(CadPoseStatus.ReferenceMismatch);
            if (!PreservesFaces(reference, faces, cancellationToken))
                return Hold(CadPoseStatus.UnsupportedSymmetry);

            var limits = reference.Limits;
            var witnesses = Witnesses(scene.Cloud, observation.WitnessIds, vertices.Length, cancellationToken);
            if (witnesses == null)
                return Hold(CadPoseStatus.IncompleteCoverage);
            var coverage = new DeterministicSurfaceCoverageTool().Execute(vertices, witnesses, observation.ModelToScene,
                limits.WitnessDistanceMm, cancellationToken);
            if (!coverage.Success || coverage.MatchedModelSampleCount != vertices.Length || !coverage.HasInlierRmse
                || !double.IsFinite(coverage.InlierRmse))
                return Hold(CadPoseStatus.IncompleteCoverage);

            var options = new RigidPoseSymmetryEquivalenceOptions
            {
                RigidTransformTolerance = RigidTolerance,
                Symmetry = NoSymmetry,
                MaximumTranslationDifference = limits.TranslationMm,
                MaximumRotationDifferenceDegrees = limits.RotationDegrees
            };
            var nominal = reference.ModelToScene;
            var pose = observation.ModelToScene;
            var raw = new RigidPoseSymmetryEquivalenceTool().Execute(nominal, pose, options);
            options.Symmetry = reference.Symmetry;
            var comparison = WorkPointPoseComparison.Evaluate(nominal, pose, options, reference.WorkPoints,
                limits.WorkPointMm, cancellationToken);
            if (!raw.Success || !comparison.Pose.Success || !comparison.MaximumWorkPointError.HasValue)
                return Hold(CadPoseStatus.InvalidPose);

            // Even a geometric symmetry cannot reverse the independently specified mounting direction.
            double direction = AxisAngle(nominal, pose, reference.AssemblyAxis);
            CadPoseStatus status = direction >= 90 ? CadPoseStatus.ReverseAssembly
                : !comparison.Pose.Equivalent || direction > limits.RotationDegrees ? CadPoseStatus.OutsidePoseLimits
                : !comparison.Accepted ? CadPoseStatus.WorkPointMismatch
                : CadPoseStatus.Equivalent;
            return new CadPoseReview(status, approvedReferenceSha256, reference.Revision, scene.SourceSha256,
                calibration.Sha256, raw.RotationDifferenceDegrees, direction, coverage.InlierRmse, comparison);
        }

        private static bool Valid(CadPoseLimits limits) => limits != null
            && limits.TranslationMm >= 0 && double.IsFinite(limits.TranslationMm)
            && limits.RotationDegrees is >= 0 and < 180
            && limits.WorkPointMm >= 0 && double.IsFinite(limits.WorkPointMm)
            && limits.WitnessDistanceMm > 0 && double.IsFinite(limits.WitnessDistanceMm);

        private static bool IsAxis(RigidPoseSymmetryAxis axis) =>
            axis is RigidPoseSymmetryAxis.X or RigidPoseSymmetryAxis.Y or RigidPoseSymmetryAxis.Z;

        private static double AxisAngle(RigidSurfacePose a, RigidSurfacePose b, RigidPoseSymmetryAxis axis)
        {
            double dot = axis switch
            {
                RigidPoseSymmetryAxis.X => a.M11 * b.M11 + a.M21 * b.M21 + a.M31 * b.M31,
                RigidPoseSymmetryAxis.Y => a.M12 * b.M12 + a.M22 * b.M22 + a.M32 * b.M32,
                _ => a.M13 * b.M13 + a.M23 * b.M23 + a.M33 * b.M33
            };
            return Math.Acos(Math.Clamp(dot, -1, 1)) * (180 / Math.PI);
        }

        private static SurfaceMatchSample[] Witnesses(PointCloudInput cloud, IReadOnlyList<uint> ids, int count,
            CancellationToken token)
        {
            if (ids.Count != count || count > cloud.PointCount) return null;
            var wanted = ids.ToHashSet();
            if (wanted.Count != count) return null;
            var points = new SortedDictionary<uint, ThreeDPoint>();
            for (int row = 0; row < cloud.PointCount; row++)
            {
                token.ThrowIfCancellationRequested();
                uint id = cloud.GetPointId(row).Value;
                if (!wanted.Contains(id)) continue;
                var (x, y, z) = cloud.GetPosition(row);
                points.Add(id, new ThreeDPoint(x, y, z));
            }
            return points.Count == count ? points.Values.Select((p, i) => new SurfaceMatchSample(i, p)).ToArray() : null;
        }

        private static Vertex Position(ThreeDPoint p) => (p.X, p.Y, p.Z);

        private static bool CheckMesh(CadPoseReference reference, CancellationToken token,
            out SurfaceMatchSample[] vertices, out HashSet<(Vertex, Vertex, Vertex)> faces)
        {
            vertices = null;
            var indices = new HashSet<long>();
            var points = new Dictionary<Vertex, ThreeDPoint>();
            var edges = new HashSet<(Vertex A, Vertex B)>();
            faces = new HashSet<(Vertex, Vertex, Vertex)>();
            foreach (var triangle in reference.Triangles)
            {
                token.ThrowIfCancellationRequested();
                if (triangle == null || triangle.SourceTriangleIndex < 0 || !indices.Add(triangle.SourceTriangleIndex)
                    || triangle.A == null || triangle.B == null || triangle.C == null)
                    return false;
                var a = Position(triangle.A);
                var b = Position(triangle.B);
                var c = Position(triangle.C);
                if (!edges.Add((a, b)) || !edges.Add((b, c)) || !edges.Add((c, a))) return false;
                if (faces.Contains((c, b, a)) || faces.Contains((a, c, b)) || faces.Contains((b, a, c))) return false;
                faces.Add((a, b, c));
                points.TryAdd(a, triangle.A);
                points.TryAdd(b, triangle.B);
                points.TryAdd(c, triangle.C);
            }
            if (points.Count < 4 || edges.Any(edge => !edges.Contains((edge.B, edge.A)))) return false;

            try
            {
                var mesh = new TriangleMeshDistanceTool(reference.Triangles);
                var origin = reference.Triangles[0].A;
                var normal = mesh.Execute(origin).TriangleNormal;
                if (!points.Values.Any(p => Math.Abs((p.X - origin.X) * normal.X + (p.Y - origin.Y) * normal.Y
                    + (p.Z - origin.Z) * normal.Z) > TriangleMeshDistanceTool.RobustSignDistanceEpsilon))
                    return false;
                foreach (var p in reference.WorkPoints)
                {
                    token.ThrowIfCancellationRequested();
                    if (p == null || !(mesh.Execute(p).UnsignedDistance <= TriangleMeshDistanceTool.RobustSignDistanceEpsilon))
                        return false;
                }
            }
            catch (ArgumentException) { return false; }
            vertices = points.OrderBy(pair => pair.Key).Select((pair, i) => new SurfaceMatchSample(i, pair.Value)).ToArray();
            return true;
        }

        // The generator of C2 or C4 must map every oriented triangle back onto the very same triangulation.
        // This intentionally holds alternative triangulations and unsupported continuous/arbitrary-axis symmetries.
        private static bool PreservesFaces(CadPoseReference reference, IReadOnlySet<(Vertex, Vertex, Vertex)> faces,
            CancellationToken token)
        {
            var symmetry = reference.Symmetry;
            if (symmetry.Kind == RigidPoseSymmetryKind.None)
                return symmetry.Axis == RigidPoseSymmetryAxis.None && symmetry.Order == 1;
            if (symmetry.Kind != RigidPoseSymmetryKind.DiscreteRotation || !IsAxis(symmetry.Axis)
                || symmetry.Order is not (2 or 4)) return false;
            int cos = symmetry.Order == 2 ? -1 : 0, sin = symmetry.Order == 2 ? 0 : 1;
            var turn = symmetry.Axis switch
            {
                RigidPoseSymmetryAxis.X => new RigidSurfacePose(1, 0, 0, 0, cos, -sin, 0, sin, cos, 0, 0, 0),
                RigidPoseSymmetryAxis.Y => new RigidSurfacePose(cos, 0, sin, 0, 1, 0, -sin, 0, cos, 0, 0, 0),
                _ => new RigidSurfacePose(cos, -sin, 0, sin, cos, 0, 0, 0, 1, 0, 0, 0)
            };
            foreach (var triangle in reference.Triangles)
            {
                token.ThrowIfCancellationRequested();
                var a = Position(turn.Transform(triangle.A));
                var b = Position(turn.Transform(triangle.B));
                var c = Position(turn.Transform(triangle.C));
                if (!faces.Contains((a, b, c)) && !faces.Contains((b, c, a)) && !faces.Contains((c, a, b))) return false;
            }
            return true;
        }
    }
}
