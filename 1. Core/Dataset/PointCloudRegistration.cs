using MvcVisionSystem.Yolo;
using OpenVisionLab.Vision3D.FeatureExtraction;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace MvcVisionSystem
{
    /// <summary>Pin a local edit generation as well as the persisted revision before starting background work.</summary>
    internal sealed record PointCloudRegistrationFrame(
        PointCloudInput Cloud, string SourceSha256, YoloDatasetIndustrialIdentity Identity, string FrameId, string Unit,
        long EditGeneration, PointCloudLabelSnapshot Saved, ImmutableDictionary<uint, string> Labels)
    {
        internal static PointCloudRegistrationFrame Capture(PointCloudInput cloud, string expectedSourceSha256,
            YoloDatasetIndustrialIdentity identity, string frameId, string unit, long editGeneration, PointCloudLabelHistory history) =>
            new(cloud, expectedSourceSha256, identity, frameId, unit, editGeneration, history.Snapshot, history.Labels.ToImmutableDictionary());

        internal bool Verified => Cloud?.HasStablePointIds == true && SourceSha256 == Cloud.SourceSha256
            && EditGeneration >= 0 && Labels != null && Saved?.Labels != null && Saved.PreviousLabels != null
            && !string.IsNullOrWhiteSpace(FrameId) && !string.IsNullOrWhiteSpace(Identity?.LotId)
            && !string.IsNullOrWhiteSpace(Identity.SpecimenId) && !string.IsNullOrWhiteSpace(Identity.PartId)
            && !string.IsNullOrWhiteSpace(Identity.CaptureId) && Unit is "m" or "cm" or "mm" or "um" or "nm" or "in";

        internal bool IsProtected(uint id) =>
            Labels.ContainsKey(id) || Saved.Labels.ContainsKey(id) || Saved.PreviousLabels.ContainsKey(id);
    }

    internal sealed record PointCloudRegistrationLimits(
        double CorrespondenceDistance, double MinimumOverlap, double MaximumRmse, double MaximumAxisTranslation,
        double MaximumTranslationError, double MaximumDirectionErrorDegrees, double MaximumLabelError,
        int MaximumIterations, double RetainedFraction);

    internal enum PointCloudRegistrationHold
    {
        UnverifiedInput, InvalidPose, InsufficientOverlap, AlignmentRejected, Unconverged, PoseMismatch, ExcessResidual,
        MissingLabel, AmbiguousMatch, ManualConflict, None
    }

    internal sealed record PointCloudLabelProposal(uint ModelPointId, uint ScenePointId, string Defect, double Distance);

    /// <summary>Local model-to-scene pose refinement and immutable proposals. No label history or file is modified.</summary>
    internal sealed class PointCloudRegistration
    {
        private readonly PointCloudRegistrationFrame model;
        private readonly PointCloudRegistrationFrame scene;
        private readonly IReadOnlyList<PointCloudLabelProposal> proposals;

        private PointCloudRegistration(PointCloudRegistrationFrame model, PointCloudRegistrationFrame scene,
            PointCloudRegistrationHold hold, SurfacePoseRefinementResult fit, WorkPointPoseResult comparison,
            IReadOnlyList<PointCloudLabelProposal> proposals)
        {
            this.model = model;
            this.scene = scene;
            Hold = hold;
            Fit = fit;
            Comparison = comparison;
            this.proposals = proposals;
        }

        internal PointCloudRegistrationHold Hold { get; }
        internal SurfacePoseRefinementResult Fit { get; }
        internal WorkPointPoseResult Comparison { get; }
        internal double Overlap => Fit?.Coverage is { } coverage
            ? (double)coverage.MatchedModelSampleCount / Math.Max(coverage.ModelSampleCount, coverage.SceneSampleCount) : 0;

        internal bool TryReadCurrent(PointCloudRegistrationFrame currentModel, PointCloudRegistrationFrame currentScene,
            out IReadOnlyList<PointCloudLabelProposal> candidates)
        {
            candidates = Array.Empty<PointCloudLabelProposal>();
            if (Hold != PointCloudRegistrationHold.None || currentModel != model || currentScene != scene) return false;
            candidates = proposals;
            return true;
        }

        internal static PointCloudRegistration Preview(PointCloudRegistrationFrame model, PointCloudRegistrationFrame scene,
            RigidSurfacePose initial, RigidSurfacePose reference, PointCloudRegistrationLimits limits,
            CancellationToken cancellationToken = default)
        {
            SurfacePoseRefinementResult fit = null;
            WorkPointPoseResult comparison = null;
            PointCloudRegistration Stop(PointCloudRegistrationHold reason) =>
                new(model, scene, reason, fit, comparison, Array.Empty<PointCloudLabelProposal>());

            cancellationToken.ThrowIfCancellationRequested();
            if (model?.Verified != true || scene?.Verified != true || model.Unit != scene.Unit
                || model.Identity.PartGroupKey != scene.Identity.PartGroupKey || model.Identity.CaptureId == scene.Identity.CaptureId
                || model.Labels.IsEmpty || !Valid(limits))
                return Stop(PointCloudRegistrationHold.UnverifiedInput);
            if (initial?.IsRigid(1e-9) != true || reference?.IsRigid(1e-9) != true)
                return Stop(PointCloudRegistrationHold.InvalidPose);
            if (model.Cloud.PointCount < 4 || scene.Cloud.PointCount < 4)
                return Stop(PointCloudRegistrationHold.InsufficientOverlap);

            // The SDK claims the nearest unclaimed sample in traversal order. Keep file order out of that decision.
            var (modelIds, source) = Samples(model.Cloud, cancellationToken);
            var (sceneIds, target) = Samples(scene.Cloud, cancellationToken);
            var workPoints = new List<ThreeDPoint>(model.Labels.Count);
            foreach (var label in model.Labels.OrderBy(pair => pair.Key))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int index = Array.BinarySearch(modelIds, label.Key);
                if (index < 0 || string.IsNullOrWhiteSpace(label.Value)) return Stop(PointCloudRegistrationHold.MissingLabel);
                workPoints.Add(source[index].Position);
            }

            fit = new DeterministicSurfacePoseRefinementTool().Execute(source, target, initial, Options(limits), cancellationToken);
            if (!fit.Success || fit.Coverage?.Success != true) return Stop(PointCloudRegistrationHold.AlignmentRejected);

            // A symmetric shape can fit perfectly with its defect on the wrong side. Compare the physical direction.
            comparison = WorkPointPoseComparison.Evaluate(reference, fit.Pose, new RigidPoseSymmetryEquivalenceOptions
            {
                Symmetry = new RigidPoseSymmetry(RigidPoseSymmetryKind.None, RigidPoseSymmetryAxis.None, 1),
                RigidTransformTolerance = 1e-9,
                MaximumTranslationDifference = limits.MaximumTranslationError,
                MaximumRotationDifferenceDegrees = limits.MaximumDirectionErrorDegrees
            }, workPoints, limits.MaximumLabelError, cancellationToken);

            var coverage = fit.Coverage;
            if (coverage.MatchedModelSampleCount < 4
                || (double)coverage.MatchedModelSampleCount / Math.Max(source.Length, target.Length) < limits.MinimumOverlap)
                return Stop(PointCloudRegistrationHold.InsufficientOverlap);
            if (fit.StopReason == SurfacePoseRefinementStopReason.IterationLimit)
                return Stop(PointCloudRegistrationHold.Unconverged);
            if (fit.StopReason != SurfacePoseRefinementStopReason.NoImprovement)
                return Stop(PointCloudRegistrationHold.AlignmentRejected);
            if (!comparison.Accepted) return Stop(PointCloudRegistrationHold.PoseMismatch);
            if (!coverage.HasInlierRmse || !double.IsFinite(coverage.InlierRmse) || coverage.InlierRmse > limits.MaximumRmse)
                return Stop(PointCloudRegistrationHold.ExcessResidual);

            var proposals = new Dictionary<int, PointCloudLabelProposal>();
            foreach (var match in coverage.Matches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                uint from = modelIds[match.ModelSampleOrder];
                if (!model.Labels.TryGetValue(from, out string defect)) continue;
                uint to = sceneIds[match.SceneSampleOrder];
                if (scene.IsProtected(to)) return Stop(PointCloudRegistrationHold.ManualConflict);
                if (!double.IsFinite(match.Distance) || match.Distance > limits.MaximumLabelError)
                    return Stop(PointCloudRegistrationHold.ExcessResidual);
                proposals.Add(match.ModelSampleOrder, new PointCloudLabelProposal(from, to, defect, match.Distance));
            }
            if (proposals.Count != model.Labels.Count) return Stop(PointCloudRegistrationHold.MissingLabel);

            // Recheck the final pose in both opposite claim orders. Ambiguous IDs are not resolved by file ordering.
            if (!SameAssignments(true) || !SameAssignments(false)) return Stop(PointCloudRegistrationHold.AmbiguousMatch);
            return new PointCloudRegistration(model, scene, PointCloudRegistrationHold.None, fit, comparison,
                Array.AsReadOnly(proposals.Values.OrderBy(p => p.ModelPointId).ToArray()));

            bool SameAssignments(bool reverseModel)
            {
                var check = new DeterministicSurfaceCoverageTool().Execute(
                    reverseModel ? Reverse(source, cancellationToken) : source,
                    reverseModel ? target : Reverse(target, cancellationToken),
                    fit.Pose, limits.CorrespondenceDistance, cancellationToken);
                if (!check.Success) return false;
                int confirmed = 0;
                foreach (var match in check.Matches)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int i = reverseModel ? source.Length - 1 - match.ModelSampleOrder : match.ModelSampleOrder;
                    if (!proposals.TryGetValue(i, out var proposal)) continue;
                    int j = reverseModel ? match.SceneSampleOrder : target.Length - 1 - match.SceneSampleOrder;
                    if (sceneIds[j] != proposal.ScenePointId) return false;
                    confirmed++;
                }
                return confirmed == proposals.Count;
            }
        }

        private static (uint[] Ids, SurfaceMatchSample[] Samples) Samples(PointCloudInput cloud, CancellationToken token)
        {
            var ids = new uint[cloud.PointCount];
            var rows = new int[cloud.PointCount];
            for (int i = 0; i < rows.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                ids[i] = cloud.GetPointId(i).Value;
                rows[i] = i;
            }
            Array.Sort(ids, rows);
            var samples = new SurfaceMatchSample[rows.Length];
            for (int i = 0; i < rows.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var (x, y, z) = cloud.GetPosition(rows[i]);
                samples[i] = new SurfaceMatchSample(i, new ThreeDPoint(x, y, z));
            }
            return (ids, samples);
        }

        private static SurfaceMatchSample[] Reverse(SurfaceMatchSample[] samples, CancellationToken token)
        {
            var reverse = new SurfaceMatchSample[samples.Length];
            for (int i = 0; i < samples.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                reverse[i] = new SurfaceMatchSample(i, samples[samples.Length - 1 - i].Position);
            }
            return reverse;
        }

        private static bool Valid(PointCloudRegistrationLimits limits)
        {
            static bool NonNegative(double value) => double.IsFinite(value) && value >= 0;
            return limits != null && double.IsFinite(limits.CorrespondenceDistance) && limits.CorrespondenceDistance > 0
                && limits.MinimumOverlap is > 0 and <= 1 && NonNegative(limits.MaximumRmse)
                && NonNegative(limits.MaximumAxisTranslation) && NonNegative(limits.MaximumTranslationError)
                && NonNegative(limits.MaximumDirectionErrorDegrees) && limits.MaximumDirectionErrorDegrees < 180
                && NonNegative(limits.MaximumLabelError)
                && limits.MaximumIterations is >= 1 and <= DeterministicSurfacePoseRefinementTool.AbsoluteMaximumIterations
                && limits.RetainedFraction is > 0.5 and < 1;
        }

        private static DeterministicRigidSurfacePoseSearchOptions Options(PointCloudRegistrationLimits limits) => new()
        {
            // Refinement validates the enclosing Euler domain but does not perform a coarse grid search.
            MinimumRotationXDegrees = -180, MaximumRotationXDegrees = 180, RotationStepXDegrees = 360,
            MinimumRotationYDegrees = -90, MaximumRotationYDegrees = 90, RotationStepYDegrees = 180,
            MinimumRotationZDegrees = -180, MaximumRotationZDegrees = 180, RotationStepZDegrees = 360,
            MaximumCandidateCount = 8,
            MinimumTranslationX = -limits.MaximumAxisTranslation, MaximumTranslationX = limits.MaximumAxisTranslation,
            MinimumTranslationY = -limits.MaximumAxisTranslation, MaximumTranslationY = limits.MaximumAxisTranslation,
            MinimumTranslationZ = -limits.MaximumAxisTranslation, MaximumTranslationZ = limits.MaximumAxisTranslation,
            MaximumCorrespondenceDistance = limits.CorrespondenceDistance,
            MinimumMatchedSampleCount = 4,
            RefinementOptions = new SurfacePoseRefinementOptions
            {
                MaximumIterations = limits.MaximumIterations,
                RetainedCorrespondenceFraction = limits.RetainedFraction,
                UseSpatiallyBalancedFit = true
            }
        };
    }
}
