using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace MvcVisionSystem._3._Communication.Integration
{
    internal enum PointCloudObservationState { Visible = 1, Occluded, Unobserved }

    internal enum PointCloudTrackOutcome
    {
        KeyframeRequired, ManualKeyframe, Preview, Occluded, Unobserved, Ambiguous, InvalidKeyframe,
        MissingPoint, TrackMismatch, ReidentificationRequired, RegistrationHeld, StaleRegistration, CorrespondenceMismatch
    }

    // RGB, height and the derived cloud have separate byte identities. Batch positions are not frame identifiers.
    internal sealed record PointCloudTrackStamp(
        long FrameNumber, C3DAcquisitionMeasurement Rgb, C3DAcquisitionMeasurement Height,
        string CloudSha256, string CloudFrameId, string Unit, long EditGeneration);

    internal sealed record PointCloudManualKeyframe(
        PointCloudTrackStamp Frame, string ObjectId, uint PointId, string TrackId,
        string Reviewer, string ReviewSha256, DateTimeOffset RecordedAt, TimeSpan Elapsed);

    internal sealed record PointCloudTrackObservation(
        string ObjectId, PointCloudObservationState State, uint? PointId, string ProposedTrackId,
        PointCloudManualKeyframe Keyframe = null, PointCloudRegistration Registration = null);

    internal sealed record PointCloudTrackFrame(
        PointCloudTrackStamp Stamp, PointCloudRegistrationFrame Cloud, IReadOnlyList<PointCloudTrackObservation> Observations);

    internal sealed record PointCloudTrackDecision(
        PointCloudTrackStamp Frame, string ObjectId, PointCloudTrackOutcome Outcome, string ProposedTrackId,
        string TrackId, uint? PointId, PointCloudManualKeyframe Keyframe, bool Switched, bool Broken, bool Reidentified)
    {
        internal bool IsGroundTruth => Outcome == PointCloudTrackOutcome.ManualKeyframe;
    }

    /// <summary>
    /// Offline review of explicitly identified physical objects. A proposal never becomes the next keyframe or a saved label.
    /// All registrations must originate at that object's last manually established keyframe.
    /// </summary>
    internal sealed class PointCloudTrackReview
    {
        private sealed class Track
        {
            internal PointCloudManualKeyframe Anchor;
            internal PointCloudRegistrationFrame Source;
            internal bool Continuous;
        }

        private PointCloudTrackReview(List<PointCloudTrackDecision> decisions, long missingFrames, TimeSpan correctionTime)
        {
            Decisions = decisions.AsReadOnly();
            MissingFrames = missingFrames;
            CorrectionTime = correctionTime;
            Switches = decisions.Count(d => d.Switched);
            Breaks = decisions.Count(d => d.Broken);
            Reidentifications = decisions.Count(d => d.Reidentified);
            Occluded = decisions.Count(d => d.Outcome == PointCloudTrackOutcome.Occluded);
            Unobserved = decisions.Count(d => d.Outcome == PointCloudTrackOutcome.Unobserved);
        }

        internal IReadOnlyList<PointCloudTrackDecision> Decisions { get; }
        internal long MissingFrames { get; }
        internal int Switches { get; }
        internal int Breaks { get; }
        internal int Reidentifications { get; }
        internal int Occluded { get; }
        internal int Unobserved { get; }
        internal TimeSpan CorrectionTime { get; }

        internal static PointCloudTrackReview Evaluate(C3DAcquisitionPairingResult acquisitions,
            IReadOnlyList<string> objectIds, IReadOnlyList<PointCloudTrackFrame> frames, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (acquisitions?.Pairs == null || acquisitions.Quarantined == null || acquisitions.Limits == null
                || objectIds is not { Count: > 0 } || frames is not { Count: > 0 })
                throw new InvalidDataException("A paired acquisition ledger, physical object roster and ordered frames are required.");

            var pairs = new Dictionary<Guid, C3DAcquisitionPair>();
            foreach (var pair in acquisitions.Pairs)
                if (pair?.Height == null || pair.Rgb == null || !pairs.TryAdd(pair.Height.TransactionId, pair))
                    throw new InvalidDataException("Ambiguous acquisition transaction.");
            var excluded = acquisitions.Quarantined.Where(q => q?.Measurement != null)
                .Select(q => q.Measurement.TransactionId).ToHashSet();
            var tracks = new Dictionary<string, Track>(StringComparer.Ordinal);
            foreach (string id in objectIds)
                if (string.IsNullOrWhiteSpace(id) || !tracks.TryAdd(id, new Track()))
                    throw new InvalidDataException("Each tracked physical object needs a unique identifier.");

            var owners = new Dictionary<string, string>(StringComparer.Ordinal);
            var captures = new HashSet<string>(StringComparer.Ordinal);
            var triggers = new HashSet<string>(StringComparer.Ordinal);
            var decisions = new List<PointCloudTrackDecision>();
            PointCloudTrackFrame previous = null;
            long missing = 0;
            TimeSpan corrections = TimeSpan.Zero;
            foreach (var frame in frames)
            {
                token.ThrowIfCancellationRequested();
                var stamp = frame?.Stamp;
                if (stamp?.Height == null || stamp.Rgb == null || !pairs.TryGetValue(stamp.Height.TransactionId, out var pair)
                    || !Matches(frame, pair, acquisitions.Limits, previous)
                    || !excluded.Add(stamp.Height.TransactionId) || !excluded.Add(stamp.Rgb.TransactionId)
                    || !captures.Add(frame.Cloud.Identity.CaptureId) || !triggers.Add(stamp.Height.TriggerId))
                    throw new InvalidDataException("Unverified, stale, reused or out-of-order tracking frame.");

                if (frame.Observations == null || frame.Observations.Count != tracks.Count)
                    throw new InvalidDataException("Every object requires an explicit visibility at every supplied frame.");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var points = new HashSet<uint>();
                var ambiguousPoints = new HashSet<uint>();
                var ids = new HashSet<string>(StringComparer.Ordinal);
                var ambiguousIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in frame.Observations)
                {
                    if (row?.ObjectId == null || !tracks.ContainsKey(row.ObjectId) || !seen.Add(row.ObjectId) || !Enum.IsDefined(row.State))
                        throw new InvalidDataException("Unknown object, repeated observation or unknown visibility.");
                    if (row.State != PointCloudObservationState.Visible) continue;
                    if (row.PointId is uint point && !points.Add(point)) ambiguousPoints.Add(point);
                    string claimed = row.Keyframe?.TrackId ?? row.ProposedTrackId;
                    if (!string.IsNullOrWhiteSpace(claimed) && !ids.Add(claimed)) ambiguousIds.Add(claimed);
                }

                long gap = previous == null ? 0 : stamp.FrameNumber - previous.Stamp.FrameNumber - 1;
                missing += gap;
                foreach (var row in frame.Observations)
                {
                    token.ThrowIfCancellationRequested();
                    var track = tracks[row.ObjectId];
                    bool active = track.Continuous;
                    bool switched = active && gap == 0 && row.State == PointCloudObservationState.Visible
                        && !string.IsNullOrWhiteSpace(row.ProposedTrackId) && row.ProposedTrackId != track.Anchor.TrackId;
                    if (gap > 0) track.Continuous = false;
                    bool ambiguous = row.PointId is uint id && ambiguousPoints.Contains(id)
                        || ambiguousIds.Contains(row.Keyframe?.TrackId ?? row.ProposedTrackId);
                    var outcome = Review(frame, row, track, owners, ambiguous);
                    bool manual = outcome == PointCloudTrackOutcome.ManualKeyframe;
                    bool recovered = manual && track.Anchor != null && !track.Continuous;
                    if (manual)
                    {
                        if (recovered || switched) corrections += row.Keyframe.Elapsed;
                        owners[row.Keyframe.TrackId] = row.ObjectId;
                        track.Anchor = row.Keyframe;
                        track.Source = frame.Cloud;
                    }

                    track.Continuous = manual || outcome == PointCloudTrackOutcome.Preview;
                    decisions.Add(new PointCloudTrackDecision(stamp, row.ObjectId, outcome, row.ProposedTrackId,
                        track.Continuous ? track.Anchor.TrackId : null, track.Continuous ? row.PointId : null,
                        manual ? row.Keyframe : null, switched, active && (gap > 0 || !track.Continuous), recovered));
                }
                previous = frame;
            }
            return new PointCloudTrackReview(decisions, missing, corrections);
        }

        private static PointCloudTrackOutcome Review(PointCloudTrackFrame frame, PointCloudTrackObservation row,
            Track track, IReadOnlyDictionary<string, string> owners, bool ambiguous)
        {
            if (row.State == PointCloudObservationState.Occluded) return PointCloudTrackOutcome.Occluded;
            if (row.State == PointCloudObservationState.Unobserved) return PointCloudTrackOutcome.Unobserved;
            if (ambiguous) return PointCloudTrackOutcome.Ambiguous;
            if (row.PointId is not uint point || !frame.Cloud.Cloud.ContainsPointId(point))
                return PointCloudTrackOutcome.MissingPoint;

            if (row.Keyframe is { } key)
            {
                if (key.Frame != frame.Stamp || key.ObjectId != row.ObjectId || key.PointId != point
                    || string.IsNullOrWhiteSpace(key.TrackId) || string.IsNullOrWhiteSpace(key.Reviewer)
                    || !Digest(key.ReviewSha256) || key.Elapsed < TimeSpan.Zero
                    || key.Elapsed > key.RecordedAt - frame.Stamp.Height.AcquiredAt.Value
                    || key.Elapsed > key.RecordedAt - frame.Stamp.Rgb.AcquiredAt.Value
                    || !frame.Cloud.Labels.TryGetValue(point, out string label) || string.IsNullOrWhiteSpace(label)
                    || track.Anchor != null && track.Anchor.TrackId != key.TrackId
                    || owners.TryGetValue(key.TrackId, out string owner) && owner != row.ObjectId)
                    return PointCloudTrackOutcome.InvalidKeyframe;
                return PointCloudTrackOutcome.ManualKeyframe;
            }

            if (track.Anchor == null) return PointCloudTrackOutcome.KeyframeRequired;
            if (!track.Continuous) return PointCloudTrackOutcome.ReidentificationRequired;
            if (row.ProposedTrackId != track.Anchor.TrackId) return PointCloudTrackOutcome.TrackMismatch;
            if (row.Registration?.Hold != PointCloudRegistrationHold.None) return PointCloudTrackOutcome.RegistrationHeld;
            if (!row.Registration.TryReadCurrent(track.Source, frame.Cloud, out var proposals))
                return PointCloudTrackOutcome.StaleRegistration;
            return proposals.Any(p => p.ModelPointId == track.Anchor.PointId && p.ScenePointId == point)
                ? PointCloudTrackOutcome.Preview : PointCloudTrackOutcome.CorrespondenceMismatch;
        }

        private static bool Matches(PointCloudTrackFrame frame, C3DAcquisitionPair pair,
            C3DAcquisitionLimits limits, PointCloudTrackFrame previous)
        {
            var stamp = frame.Stamp;
            var height = stamp.Height;
            var rgb = stamp.Rgb;
            if (stamp.FrameNumber < 0 || frame.Cloud?.Verified != true || pair.Identity != frame.Cloud.Identity
                || stamp.CloudSha256 != frame.Cloud.SourceSha256 || stamp.EditGeneration != frame.Cloud.EditGeneration
                || stamp.CloudFrameId != frame.Cloud.FrameId || stamp.Unit != frame.Cloud.Unit
                || rgb != pair.Rgb || height != pair.Height || !Digest(rgb.SourceSha256) || !Digest(height.SourceSha256)
                || rgb.Kind != C3DAcquisitionKind.Rgb || height.Kind != C3DAcquisitionKind.Height
                || rgb.TransactionId == Guid.Empty || height.TransactionId == Guid.Empty
                || !rgb.AcquiredAt.HasValue || !height.AcquiredAt.HasValue || string.IsNullOrWhiteSpace(height.TriggerId)
                || rgb.TriggerId != height.TriggerId || string.IsNullOrWhiteSpace(height.StageFrameId)
                || rgb.StageFrameId != height.StageFrameId || string.IsNullOrWhiteSpace(height.ClockDomain)
                || rgb.ClockDomain != height.ClockDomain || !Digest(limits.ClockSyncEvidenceSha256)
                || !Digest(limits.StageCalibrationEvidenceSha256) || pair.Skew != (rgb.AcquiredAt.Value - height.AcquiredAt.Value).Duration()
                || pair.Skew > limits.MaxSkew || !double.IsFinite(pair.TravelMm) || !double.IsFinite(limits.MaxTravelMm)
                || pair.TravelMm < 0 || pair.TravelMm > limits.MaxTravelMm
                || pair.TravelMm != double.Hypot(double.Hypot(rgb.StageXmm - height.StageXmm, rgb.StageYmm - height.StageYmm),
                    rgb.StageZmm - height.StageZmm))
                return false;

            if (previous == null) return true;
            var prior = previous.Stamp;
            return stamp.FrameNumber > prior.FrameNumber && height.AcquiredAt > prior.Height.AcquiredAt
                && rgb.AcquiredAt > prior.Rgb.AcquiredAt && height.ClockDomain == prior.Height.ClockDomain
                && height.StageFrameId == prior.Height.StageFrameId && frame.Cloud.Unit == previous.Cloud.Unit
                && frame.Cloud.FrameId == previous.Cloud.FrameId && pair.Identity.PartGroupKey == previous.Cloud.Identity.PartGroupKey;
        }

        private static bool Digest(string value) => value?.Length == 64 && value.All(Uri.IsHexDigit) && value.Any(c => c != '0');
    }
}
