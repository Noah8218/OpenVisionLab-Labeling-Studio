using OpenVisionLab.Integration.Contracts;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace MvcVisionSystem._3._Communication.Integration
{
    internal enum C3DTeamRole { Author = 1, Approver }
    internal enum C3DTeamAction { Acquire, Release, Submit, Reject, Resolve }
    internal enum C3DTeamOutcome
    {
        Granted, UnknownActor, WrongRole, OutsideGrant, ClockRollback, Busy, WrongLease, ExpiredLease,
        StalePacket, InvalidAssignment, InvalidReview, AlreadyResolved
    }

    internal sealed record C3DTeamGrant(string ActorId, C3DTeamRole Role, DateTimeOffset From, DateTimeOffset Until);
    internal sealed record C3DTeamLease(Guid Id, Guid AssignmentId, string AuthorId, string PacketSha256, DateTimeOffset Until);
    internal sealed record C3DTeamResponse(C3DTeamOutcome Outcome, C3DTeamLease Lease, LabelingIntegrationFileSnapshot Snapshot);

    internal sealed record C3DTeamAuditEntry(
        int Sequence, DateTimeOffset At, C3DTeamAction Action, string ActorId, C3DTeamRole? Role, C3DTeamOutcome Outcome,
        Guid AssignmentId, string ExpectedPacketSha256, Guid OtherAssignmentId, string OtherPacketSha256,
        Guid? LeaseId, DateTimeOffset? LeaseUntil, string OutputSha256);

    /// <summary>The roster is supplied by a trusted caller. An actor cannot choose a role on each request.</summary>
    internal sealed class C3DTeamPlan
    {
        internal C3DTeamPlan(C3DOfflineReviewAnchor anchor, IEnumerable<C3DTeamGrant> grants, TimeSpan maximumLease)
        {
            ArgumentNullException.ThrowIfNull(anchor);
            ArgumentNullException.ThrowIfNull(grants);
            if (maximumLease <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(maximumLease));
            var roster = new Dictionary<string, C3DTeamGrant>(StringComparer.OrdinalIgnoreCase);
            foreach (var grant in grants)
            {
                if (grant == null || NormalizeId(grant.ActorId) is not string identity
                    || !Enum.IsDefined(grant.Role) || grant.From == default || grant.From >= grant.Until)
                    throw new InvalidDataException("A team grant needs an actor, one role and a finite authorization window.");
                var normalized = grant with
                {
                    ActorId = identity, From = grant.From.ToUniversalTime(), Until = grant.Until.ToUniversalTime()
                };
                if (!roster.TryAdd(normalized.ActorId, normalized))
                    throw new InvalidDataException("An actor can have only one grant on this review.");
            }
            if (roster.Values.Count(g => g.Role == C3DTeamRole.Author) < 2 || !roster.Values.Any(g => g.Role == C3DTeamRole.Approver))
                throw new InvalidDataException("Offline conflict review requires two authors and a separate approver.");

            Anchor = anchor;
            MaximumLease = maximumLease;
            Grants = Array.AsReadOnly(roster.Values.OrderBy(g => g.ActorId, StringComparer.OrdinalIgnoreCase).ToArray());
            Sha256 = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Anchor, MaximumLease, Grants })));
        }

        internal static string NormalizeId(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)) return null;
            try { return value.Trim().Normalize(); }
            catch (ArgumentException) { return null; }
        }

        internal C3DOfflineReviewAnchor Anchor { get; }
        internal TimeSpan MaximumLease { get; }
        internal IReadOnlyList<C3DTeamGrant> Grants { get; }
        internal string Sha256 { get; }
    }

    /// <summary>
    /// Optional in-process coordinator for a single E07 anchor. Share this instance for the target.
    /// Identity and time are caller declarations. The lease does not lock files or other processes.
    /// </summary>
    internal sealed class C3DTeamReview
    {
        private sealed record Request(
            C3DTeamAction Action, string Actor, Guid Assignment, string Expected, C3DTeamLease Lease = null,
            string TruthVersion = null, Guid Other = default, string OtherHash = null, string Reason = null, string Evidence = null);

        private sealed record Audit(int Schema, C3DOfflineReviewAnchor Anchor, string PlanSha256, C3DTeamAuditEntry[] Entries);

        private readonly object sync = new();
        private readonly C3DOfflineReview review;
        private readonly C3DTeamPlan plan;
        private readonly Func<DateTimeOffset> clock;
        private readonly Dictionary<string, C3DTeamGrant> grants;
        private readonly Dictionary<Guid, LabelingIntegrationFileSnapshot> packets = new();
        private readonly List<C3DTeamAuditEntry> audit = new();
        private DateTimeOffset latest;
        private C3DTeamLease active;
        private bool resolved;

        internal C3DTeamReview(C3DOfflineReview review, C3DTeamPlan plan, string approvedPlanSha256, Func<DateTimeOffset> clock)
        {
            ArgumentNullException.ThrowIfNull(review);
            ArgumentNullException.ThrowIfNull(clock);
            if (plan?.Anchor != review.Anchor || !string.Equals(plan.Sha256, approvedPlanSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The offline review or approved roster has changed.");
            this.review = review;
            this.plan = plan;
            this.clock = clock;
            grants = plan.Grants.ToDictionary(g => g.ActorId, StringComparer.OrdinalIgnoreCase);
        }

        internal C3DTeamResponse Acquire(string actor, Guid assignment, string expectedPacketSha256 = null) =>
            Execute(new Request(C3DTeamAction.Acquire, actor, assignment, expectedPacketSha256));

        internal C3DTeamResponse Release(string actor, C3DTeamLease lease) =>
            Execute(new Request(C3DTeamAction.Release, actor, lease?.AssignmentId ?? Guid.Empty, lease?.PacketSha256, lease));

        internal C3DTeamResponse Submit(string actor, C3DTeamLease lease, string truthVersion) =>
            Execute(new Request(C3DTeamAction.Submit, actor, lease?.AssignmentId ?? Guid.Empty, lease?.PacketSha256, lease, truthVersion));

        internal C3DTeamResponse Reject(string actor, Guid assignment, string expectedPacketSha256, string reason) =>
            Execute(new Request(C3DTeamAction.Reject, actor, assignment, expectedPacketSha256, Reason: reason));

        internal C3DTeamResponse Resolve(string actor, Guid selectedAssignment, string selectedPacketSha256,
            Guid otherAssignment, string otherPacketSha256, string reason, string evidenceSha256) =>
            Execute(new Request(C3DTeamAction.Resolve, actor, selectedAssignment, selectedPacketSha256,
                Other: otherAssignment, OtherHash: otherPacketSha256, Reason: reason, Evidence: evidenceSha256));

        internal LabelingIntegrationFileSnapshot ExportAudit()
        {
            lock (sync)
                return new LabelingIntegrationFileSnapshot(JsonSerializer.SerializeToUtf8Bytes(
                    new Audit(1, plan.Anchor, plan.Sha256, audit.ToArray())));
        }

        internal IReadOnlyList<C3DTeamAuditEntry> ReadAudit(string expectedSha256, ReadOnlySpan<byte> bytes)
        {
            byte[] owned = bytes.ToArray();
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(owned)), expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The audit snapshot differs from the independently pinned SHA-256.");
            Audit document;
            try { document = JsonSerializer.Deserialize<Audit>(owned); }
            catch (JsonException error) { throw new InvalidDataException("Malformed team audit.", error); }
            if (document?.Schema != 1 || document.Anchor != plan.Anchor || document.PlanSha256 != plan.Sha256
                || document.Entries == null || document.Entries.Where((entry, index) => !ValidEntry(entry, index + 1)).Any()
                || !owned.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(document)))
                throw new InvalidDataException("The team audit is not a canonical receipt for this review.");
            return Array.AsReadOnly(document.Entries);
        }

        private bool ValidEntry(C3DTeamAuditEntry entry, int sequence)
        {
            if (entry?.Sequence != sequence || !Enum.IsDefined(entry.Action) || !Enum.IsDefined(entry.Outcome)) return false;
            if (entry.ActorId == null) return entry.Role == null && entry.Outcome != C3DTeamOutcome.Granted && entry.OutputSha256 == null;
            if (!grants.TryGetValue(entry.ActorId, out var grant) || grant.ActorId != entry.ActorId || grant.Role != entry.Role)
                return false;
            if (entry.Outcome != C3DTeamOutcome.Granted) return entry.OutputSha256 == null;
            return grant.Role == Required(entry.Action) && entry.At >= grant.From && entry.At < grant.Until
                && entry.AssignmentId != Guid.Empty && Pin(entry.OutputSha256) != null;
        }

        private static C3DTeamRole Required(C3DTeamAction action) =>
            action is C3DTeamAction.Reject or C3DTeamAction.Resolve ? C3DTeamRole.Approver : C3DTeamRole.Author;

        private C3DTeamResponse Execute(Request request)
        {
            lock (sync)
            {
                grants.TryGetValue(C3DTeamPlan.NormalizeId(request.Actor) ?? "", out var grant);
                var now = clock().ToUniversalTime();

                C3DTeamResponse Finish(C3DTeamOutcome decision, LabelingIntegrationFileSnapshot snapshot = null, C3DTeamLease issued = null)
                {
                    var lease = issued ?? request.Lease;
                    audit.Add(new C3DTeamAuditEntry(audit.Count + 1, now, request.Action, grant?.ActorId, grant?.Role, decision,
                        request.Assignment, Pin(request.Expected), request.Other, Pin(request.OtherHash),
                        lease?.Id, lease?.Until, snapshot?.Sha256));
                    return new C3DTeamResponse(decision, issued, snapshot);
                }

                var outcome = Check(request, grant, now);
                if (outcome != C3DTeamOutcome.Granted) return Finish(outcome);
                packets.TryGetValue(request.Assignment, out var current);
                if (current == null
                    ? request.Action != C3DTeamAction.Acquire || request.Expected != null
                    : current.Sha256 != Pin(request.Expected))
                    return Finish(C3DTeamOutcome.StalePacket);

                LabelingIntegrationFileSnapshot output;
                try
                {
                    switch (request.Action)
                    {
                        case C3DTeamAction.Acquire:
                            if (current == null)
                            {
                                if (packets.Count == 2 || packets.Values.Any(p => Read(p).ReviewerId == grant.ActorId))
                                    return Finish(C3DTeamOutcome.InvalidAssignment);
                                output = review.Assign(request.Assignment, grant.ActorId);
                            }
                            else
                            {
                                var packet = Read(current);
                                if (packet.ReviewerId != grant.ActorId
                                    || packet.Submissions.Count != 0 && packet.Submissions[^1].Rejection == null)
                                    return Finish(C3DTeamOutcome.InvalidAssignment);
                                output = current;
                            }
                            break;
                        case C3DTeamAction.Release:
                            output = current;
                            break;
                        case C3DTeamAction.Submit:
                            output = review.Submit(current, request.TruthVersion);
                            break;
                        case C3DTeamAction.Reject:
                        case C3DTeamAction.Resolve:
                            var submitted = Read(current).Submissions;
                            if (submitted.Count == 0) return Finish(C3DTeamOutcome.InvalidReview);
                            string version = submitted[^1].TruthVersionId;
                            if (request.Action == C3DTeamAction.Reject)
                                output = review.Reject(current, version, grant.ActorId, request.Reason);
                            else
                            {
                                if (!packets.TryGetValue(request.Other, out var other) || other.Sha256 != Pin(request.OtherHash))
                                    return Finish(C3DTeamOutcome.StalePacket);
                                var conflict = review.Merge(current, other);
                                output = review.Resolve(conflict, grant.ActorId, request.Assignment, version, request.Reason, request.Evidence);
                            }
                            break;
                        default:
                            return Finish(C3DTeamOutcome.InvalidAssignment);
                    }
                }
                catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException
                    or InvalidOperationException or UnauthorizedAccessException or JsonException
                    or Newtonsoft.Json.JsonException or IntegrationContractException)
                {
                    return Finish(C3DTeamOutcome.InvalidReview);
                }

                // E07 may have read multiple versions. Recheck the window immediately before publishing its result.
                now = clock().ToUniversalTime();
                outcome = Check(request, grant, now);
                if (outcome != C3DTeamOutcome.Granted) return Finish(outcome);
                if (request.Action == C3DTeamAction.Resolve)
                    resolved = true;
                else
                    packets[request.Assignment] = output;

                if (request.Action == C3DTeamAction.Acquire)
                {
                    DateTimeOffset end = grant.Until - now <= plan.MaximumLease ? grant.Until : now + plan.MaximumLease;
                    active = new C3DTeamLease(Guid.NewGuid(), request.Assignment, grant.ActorId, output.Sha256, end);
                    return Finish(C3DTeamOutcome.Granted, output, active);
                }
                active = null;
                return Finish(C3DTeamOutcome.Granted, output);
            }
        }

        private C3DTeamOutcome Check(Request request, C3DTeamGrant grant, DateTimeOffset now)
        {
            if (now < latest) return C3DTeamOutcome.ClockRollback;
            latest = now;
            if (grant == null) return C3DTeamOutcome.UnknownActor;
            if (grant.Role != Required(request.Action)) return C3DTeamOutcome.WrongRole;
            if (now < grant.From || now >= grant.Until) return C3DTeamOutcome.OutsideGrant;
            if (resolved) return C3DTeamOutcome.AlreadyResolved;
            if (request.Assignment == Guid.Empty) return C3DTeamOutcome.InvalidAssignment;
            if (active != null && now >= active.Until) active = null;
            if (request.Action is C3DTeamAction.Submit or C3DTeamAction.Release)
            {
                if (request.Lease == null || request.Lease.AuthorId != grant.ActorId) return C3DTeamOutcome.WrongLease;
                if (now >= request.Lease.Until) return C3DTeamOutcome.ExpiredLease;
                if (!ReferenceEquals(request.Lease, active)) return C3DTeamOutcome.WrongLease;
            }
            else if (active != null)
                return C3DTeamOutcome.Busy;
            return C3DTeamOutcome.Granted;
        }

        private C3DOfflinePacket Read(LabelingIntegrationFileSnapshot packet) => review.ReadPacket(packet.Sha256, packet.GetBytes());

        private static string Pin(string value) => value?.Length == 64 && value.All(Uri.IsHexDigit) ? value.ToUpperInvariant() : null;
    }
}
