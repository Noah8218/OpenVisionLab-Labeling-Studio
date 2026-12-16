using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed record C3DOfflineReviewAnchor(string BlindVersionId, string DatasetVersionId,
        string CriteriaVersionId, string CriteriaSha256, C3DTruthSource Source, string ReviewSha256);

    public sealed record C3DOfflineRejection(string ReviewerId, string Reason);

    public sealed record C3DOfflineSubmission(string TruthVersionId, C3DTruthJudgment Judgment, C3DOfflineRejection Rejection);

    public sealed record C3DOfflinePacket(C3DOfflineReviewAnchor Anchor, Guid AssignmentId,
        string ReviewerId, IReadOnlyList<C3DOfflineSubmission> Submissions);

    public sealed record C3DOfflineDecision(string ApproverId, Guid AssignmentId, string TruthVersionId,
        string Reason, string EvidenceSha256);

    public sealed record C3DOfflineReviewResult(C3DOfflinePacket First, C3DOfflinePacket Second, C3DOfflineDecision Decision)
    {
        // A decision preserves the disagreement that required it.
        [JsonIgnore]
        public bool HasConflict => C3DOfflineReview.DifferentChoices(First.Submissions[^1].Judgment, Second.Submissions[^1].Judgment);
    }

    /// <summary>Coordinates two assignment histories against verified originals in the same local workspace.
    /// Callers keep the returned snapshots and their SHA-256 pins. Identities and evidence references are declarations.</summary>
    public sealed class C3DOfflineReview
    {
        private const int MaximumPacketBytes = 32 * 1024 * 1024;
        private const int MaximumResultBytes = 2 * MaximumPacketBytes + 1024 * 1024;
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter<C3DCellDisposition>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
        };

        private readonly LabelingIntegrationReviewInbox inbox;
        private readonly C3DReviewDatasetSample sample;

        private C3DOfflineReview(LabelingIntegrationReviewInbox inbox, C3DOfflineReviewAnchor anchor, C3DReviewDatasetSample sample)
        {
            this.inbox = inbox;
            this.sample = sample;
            Anchor = anchor;
        }

        public C3DOfflineReviewAnchor Anchor { get; }

        public static C3DOfflineReview Open(LabelingIntegrationReviewInbox inbox, string blindVersionId, Guid transactionId)
        {
            ArgumentNullException.ThrowIfNull(inbox);
            var blind = C3DBlindReview.Load(inbox, blindVersionId);
            var dataset = C3DReviewDatasetVersion.Load(inbox, blind.DatasetVersionId);
            var entry = dataset.Entries.SingleOrDefault(item => item.TransactionId == transactionId)
                ?? throw new InvalidDataException("The requested transaction is outside the blind review.");
            var candidate = inbox.ReadC3D(transactionId);
            var source = C3DTruthSource.From(candidate);
            var identity = C3DReviewSourceIdentity.From(candidate, dataset.Recipe);
            if (!blind.Final.Judgments.Any(judgment => judgment.Source == source)
                || !C3DEvaluationPlan.Matches(source, entry) || !C3DEvaluationPlan.MatchesFrame(identity, entry.Sample))
                throw new InvalidDataException("The offline review source does not match the pinned transaction.");

            var directory = IndustrialLabelBookService.GetRecipeDirectory(dataset.Recipe);
            var book = IndustrialLabelBookService.LoadPinned(directory, dataset.LabelBookSha256);
            C3DReviewRevision pinned = null;
            C3DReviewRevisionStore.ReadLatest(inbox.Configuration.WorkspaceRoot, identity, candidate.Source, book,
                observeRevision: file =>
                {
                    if (file.Sha256 == entry.ReviewSha256)
                        pinned = file.Review;
                });
            if (pinned == null || pinned.Defect.Code != entry.Sample.DefectCode
                || Digest(JsonSerializer.SerializeToUtf8Bytes(pinned.Cells)) != entry.Sample.CellsSha256)
                throw new InvalidDataException("The offline review base is missing or differs from the pinned revision.");

            var anchor = new C3DOfflineReviewAnchor(blindVersionId, blind.DatasetVersionId, blind.CriteriaVersionId,
                blind.Final.CriteriaSha256, source, entry.ReviewSha256);
            return new C3DOfflineReview(inbox, anchor, entry.Sample);
        }

        public LabelingIntegrationFileSnapshot Assign(Guid assignmentId, string reviewerId)
        {
            var packet = new C3DOfflinePacket(Anchor, assignmentId, reviewerId, Array.Empty<C3DOfflineSubmission>());
            ValidateAssignment(packet);
            return Encode(packet, MaximumPacketBytes);
        }

        public LabelingIntegrationFileSnapshot Submit(LabelingIntegrationFileSnapshot snapshot, string truthVersionId)
        {
            var packet = ReadPacket(snapshot);
            var current = Current(packet);
            if (current != null && current.Rejection == null)
                throw new InvalidDataException("The previous submission must be explicitly rejected before resubmission.");
            if (packet.Submissions.Any(submission => submission.TruthVersionId == truthVersionId))
                throw new InvalidDataException("Resubmission requires a new truth version.");
            var submission = new C3DOfflineSubmission(truthVersionId, ReadJudgment(packet, truthVersionId), null);
            return Encode(packet with { Submissions = packet.Submissions.Append(submission).ToArray() }, MaximumPacketBytes);
        }

        public LabelingIntegrationFileSnapshot Reject(LabelingIntegrationFileSnapshot snapshot, string currentTruthVersionId,
            string reviewerId, string reason)
        {
            var packet = ReadPacket(snapshot);
            var current = Current(packet);
            if (current == null || current.Rejection != null || current.TruthVersionId != currentTruthVersionId)
                throw new InvalidDataException("Rejection requires the current submitted truth version.");
            var rejection = new C3DOfflineRejection(reviewerId, reason);
            ValidateRejection(packet, rejection);
            var history = packet.Submissions.ToArray();
            history[^1] = current with { Rejection = rejection };
            return Encode(packet with { Submissions = history }, MaximumPacketBytes);
        }

        public C3DOfflinePacket ReadPacket(string expectedSha256, ReadOnlySpan<byte> bytes) =>
            ValidatePacket(Decode<C3DOfflinePacket>(expectedSha256, bytes, MaximumPacketBytes));

        public LabelingIntegrationFileSnapshot ImportPacket(string expectedSha256, ReadOnlySpan<byte> bytes) =>
            Encode(ReadPacket(expectedSha256, bytes), MaximumPacketBytes);

        public LabelingIntegrationFileSnapshot Merge(LabelingIntegrationFileSnapshot first, LabelingIntegrationFileSnapshot second)
        {
            var left = ReadPacket(first);
            var right = ReadPacket(second);
            if (left.AssignmentId.CompareTo(right.AssignmentId) > 0)
                (left, right) = (right, left);
            var result = new C3DOfflineReviewResult(left, right, null);
            ValidateResult(result);
            return Encode(result, MaximumResultBytes);
        }

        public LabelingIntegrationFileSnapshot Resolve(LabelingIntegrationFileSnapshot snapshot, string approverId,
            Guid assignmentId, string currentTruthVersionId, string reason, string evidenceSha256)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            var result = ReadResult(snapshot.Sha256, snapshot.GetBytes());
            if (result.Decision != null)
                throw new InvalidDataException("This offline conflict already has a decision.");
            var decision = new C3DOfflineDecision(approverId, assignmentId, currentTruthVersionId, reason, evidenceSha256);
            result = result with { Decision = decision };
            ValidateResult(result);
            return Encode(result, MaximumResultBytes);
        }

        public C3DOfflineReviewResult ReadResult(string expectedSha256, ReadOnlySpan<byte> bytes)
        {
            var result = Decode<C3DOfflineReviewResult>(expectedSha256, bytes, MaximumResultBytes);
            result = result with { First = ValidatePacket(result.First), Second = ValidatePacket(result.Second) };
            ValidateResult(result);
            return result;
        }

        public LabelingIntegrationFileSnapshot ImportResult(string expectedSha256, ReadOnlySpan<byte> bytes) =>
            Encode(ReadResult(expectedSha256, bytes), MaximumResultBytes);

        private C3DOfflinePacket ReadPacket(LabelingIntegrationFileSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            return ReadPacket(snapshot.Sha256, snapshot.GetBytes());
        }

        private C3DOfflinePacket ValidatePacket(C3DOfflinePacket packet)
        {
            ValidateAssignment(packet);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var history = new List<C3DOfflineSubmission>();
            foreach (var submission in packet.Submissions)
            {
                if (submission?.Judgment?.Cells == null || !seen.Add(submission.TruthVersionId)
                    || (history.Count != 0 && history[^1].Rejection == null))
                    throw new InvalidDataException("The offline submission history is invalid.");
                var judgment = ReadJudgment(packet, submission.TruthVersionId);
                if ((submission.Judgment with { Cells = null }) != (judgment with { Cells = null })
                    || !submission.Judgment.Cells.SequenceEqual(judgment.Cells))
                    throw new InvalidDataException("The packet judgment differs from its cited truth version.");
                if (submission.Rejection != null)
                    ValidateRejection(packet, submission.Rejection);
                history.Add(submission with { Judgment = judgment });
            }
            return packet with { Submissions = history.AsReadOnly() };
        }

        private void ValidateAssignment(C3DOfflinePacket packet)
        {
            if (packet == null || packet.Anchor != Anchor)
                throw new InvalidDataException("The packet anchor differs from the transaction, criteria or review base.");
            if (packet.AssignmentId == Guid.Empty || string.IsNullOrWhiteSpace(packet.ReviewerId) || packet.Submissions == null)
                throw new InvalidDataException("An offline assignment requires an ID, reviewer and submission history.");
        }

        private C3DTruthJudgment ReadJudgment(C3DOfflinePacket packet, string versionId)
        {
            var truth = C3DTruthStandard.Load(inbox, versionId, source =>
            {
                if (source.TransactionId == Anchor.Source.TransactionId && !C3DEvaluationPlan.MatchesFrame(source, sample))
                    throw new InvalidDataException("The submitted truth coordinate frame differs from the offline transaction.");
            });
            if (truth.CriteriaSha256 != Anchor.CriteriaSha256 || truth.Judgments.Count != 1)
                throw new InvalidDataException("The submission must use the assigned criteria and a single transaction.");
            var judgment = truth.Judgments[0];
            if (judgment.Source != Anchor.Source || judgment.ExpertId != packet.ReviewerId)
                throw new InvalidDataException("The submitted judgment does not match the assigned source and reviewer.");
            return judgment;
        }

        private static C3DOfflineSubmission Current(C3DOfflinePacket packet) =>
            packet.Submissions.Count == 0 ? null : packet.Submissions[^1];

        private static void ValidateRejection(C3DOfflinePacket packet, C3DOfflineRejection rejection)
        {
            if (string.IsNullOrWhiteSpace(rejection.ReviewerId) || SameReviewer(rejection.ReviewerId, packet.ReviewerId)
                || string.IsNullOrWhiteSpace(rejection.Reason))
                throw new InvalidDataException("Rejection requires a separate reviewer and an explicit reason.");
        }

        private static void ValidateResult(C3DOfflineReviewResult result)
        {
            var (first, second, decision) = result;
            if (first.AssignmentId.CompareTo(second.AssignmentId) >= 0 || SameReviewer(first.ReviewerId, second.ReviewerId))
                throw new InvalidDataException("Merge requires distinct, ordered assignments and distinct reviewers.");
            var a = Current(first);
            var b = Current(second);
            if (a == null || b == null || a.Rejection != null || b.Rejection != null)
                throw new InvalidDataException("Merge requires two current, unrejected submissions.");
            if (decision == null)
                return;
            if (!result.HasConflict || string.IsNullOrWhiteSpace(decision.ApproverId)
                || SameReviewer(decision.ApproverId, first.ReviewerId) || SameReviewer(decision.ApproverId, second.ReviewerId)
                || string.IsNullOrWhiteSpace(decision.Reason) || decision.EvidenceSha256?.Length != 64
                || !decision.EvidenceSha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("A conflict decision requires a separate approver, reason and evidence SHA-256.");
            if (!(decision.AssignmentId == first.AssignmentId && decision.TruthVersionId == a.TruthVersionId)
                && !(decision.AssignmentId == second.AssignmentId && decision.TruthVersionId == b.TruthVersionId))
                throw new InvalidDataException("Select the current submission of one conflicting assignment.");
        }

        internal static bool DifferentChoices(C3DTruthJudgment first, C3DTruthJudgment second) =>
            first.PartCode != second.PartCode || first.PartDisposition != second.PartDisposition
            || !first.Cells.Select(Choice).SequenceEqual(second.Cells.Select(Choice));

        private static (int Row, int Column, C3DCellDisposition Disposition, string DefectCode) Choice(C3DCellReview cell) =>
            (cell.Row, cell.Column, cell.Disposition, cell.DefectCode);

        private static bool SameReviewer(string first, string second) =>
            string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);

        private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

        private static LabelingIntegrationFileSnapshot Encode<T>(T value, int limit)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
            CheckSize(bytes.Length, limit);
            return new LabelingIntegrationFileSnapshot(bytes);
        }

        private static T Decode<T>(string expectedSha256, ReadOnlySpan<byte> bytes, int limit) where T : class
        {
            CheckSize(bytes.Length, limit);
            byte[] owned = bytes.ToArray();
            if (Digest(owned) != expectedSha256)
                throw new InvalidDataException("The offline review failed its SHA-256 check.");
            try
            {
                var result = JsonSerializer.Deserialize<T>(owned, JsonOptions);
                if (result == null || !owned.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions)))
                    throw new InvalidDataException("The offline review is not in canonical form.");
                return result;
            }
            catch (JsonException error)
            {
                throw new InvalidDataException("The offline review JSON is invalid.", error);
            }
        }

        private static void CheckSize(int length, int limit)
        {
            if (length == 0 || length > limit)
                throw new InvalidDataException("The offline review exceeds its byte limit or is empty.");
        }
    }
}
