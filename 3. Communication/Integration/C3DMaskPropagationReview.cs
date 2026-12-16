using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed record C3DRegisteredOffset(int DeltaColumn, int DeltaRow, bool Confirmed, bool Reflected);
    public sealed record C3DPropagationSite(string TargetPartId, bool? ManuallyEdited, IReadOnlyList<C3DRegisteredOffset> Matches);
    public sealed record C3DPropagationInput(C3DReviewSourceIdentity Source, int Revision, string ReviewSha256,
        string LabelBookSha256, string LayerSha256, string DefectId, bool HasUnsavedEdits, IReadOnlyList<C3DPropagationSite> Sites);
    public sealed record C3DPropagationPreview(C3DPropagationSite Site, IReadOnlyList<int> Cells, string HoldReason);
    public sealed record C3DPropagationDecision(string TargetPartId, bool Approved, string Reviewer, DateTimeOffset RecordedUtc, string Reason);

    /// <summary>Reviews supplied registrations on a single saved grid. The caller reports the current
    /// layer selection and manual edits (including deletions). Decisions never write masks or truth.</summary>
    public sealed class C3DMaskPropagationReview
    {
        private const int MaximumBytes = 16 * 1024 * 1024;
        private sealed record Receipt(C3DPropagationInput Input, IReadOnlyList<C3DPropagationDecision> History);

        private readonly LabelingIntegrationReviewInbox inbox;
        private readonly Func<C3DPropagationInput> readCurrent;
        private readonly C3DPropagationInput input;
        private readonly List<C3DPropagationDecision> history = new();
        private readonly HashSet<string> approved = new(StringComparer.Ordinal);

        private C3DMaskPropagationReview(LabelingIntegrationReviewInbox inbox, Func<C3DPropagationInput> readCurrent)
        {
            this.inbox = inbox;
            this.readCurrent = readCurrent;
            var current = readCurrent();
            if (current?.Source == null || current.HasUnsavedEdits || current.Sites == null || current.Sites.Count == 0)
                throw new InvalidDataException("Select a saved C3D source and at least one target without unsaved edits.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var sites = new List<C3DPropagationSite>();
            foreach (var site in current.Sites)
            {
                if (site == null || string.IsNullOrWhiteSpace(site.TargetPartId) || !ids.Add(site.TargetPartId)
                    || site.Matches == null || site.Matches.Any(match => match == null))
                    throw new InvalidDataException("Each target requires a unique part ID and a list of registration responses.");
                sites.Add(site with { Matches = Array.AsReadOnly(site.Matches.ToArray()) });
            }
            input = current with { Sites = sites.AsReadOnly() };
            var (layers, review) = ReadPinned();
            SourceDefect = layers.Defects.SingleOrDefault(d => d.Id == input.DefectId);
            if (SourceDefect == null || SourceDefect.ParentIds.Count != 1
                || !layers.GetParentChoices(input.DefectId).Single(choice => choice.PartId == SourceDefect.ParentIds[0]).ContainsDefect)
                throw new InvalidDataException("Select a defect fully contained in one explicitly selected parent.");
            var sourcePart = layers.Parts.Single(p => p.Id == SourceDefect.ParentIds[0]);
            var protectedCells = review.Added.Concat(review.Removed)
                .Select(cell => cell.Row * input.Source.Width + cell.Column).ToHashSet();
            protectedCells.UnionWith(layers.Defects.SelectMany(d => d.Cells));
            Previews = sites.Select(site => Preview(site, sourcePart, layers, protectedCells)).ToList().AsReadOnly();
        }

        public C3DDefectMask SourceDefect { get; }
        public IReadOnlyList<C3DPropagationPreview> Previews { get; }
        public IReadOnlyList<C3DPropagationDecision> History => history.AsReadOnly();

        public static C3DMaskPropagationReview Open(LabelingIntegrationReviewInbox inbox, Func<C3DPropagationInput> readCurrent) =>
            new(inbox, readCurrent);

        public bool IsApproved(string targetPartId) => approved.Contains(targetPartId);

        public void Approve(C3DPropagationPreview preview, string reviewer)
        {
            if (!Previews.Any(item => ReferenceEquals(item, preview)))
                throw new InvalidDataException("Approve only a preview from this review.");
            CheckCurrent();
            Apply(new C3DPropagationDecision(preview.Site.TargetPartId, true, reviewer, DateTimeOffset.UtcNow, null));
        }

        public void Revoke(string targetPartId, string reviewer, string reason)
        {
            CheckCurrent();
            Apply(new C3DPropagationDecision(targetPartId, false, reviewer, DateTimeOffset.UtcNow, reason));
        }

        public string Save()
        {
            CheckCurrent();
            var snapshot = new LabelingIntegrationFileSnapshot(Serialize());
            string path = ReceiptPath(snapshot.Sha256);
            try
            {
                AnnotationFilePersistence.WriteAtomically(path, snapshot.WriteNew, overwriteExisting: false);
            }
            catch (IOException error) when (File.Exists(path))
            {
                if (!snapshot.MatchesFile(path))
                    throw new InvalidDataException("The existing C3D propagation receipt differs from its fingerprint.", error);
            }
            return snapshot.Sha256;
        }

        public static C3DMaskPropagationReview Load(LabelingIntegrationReviewInbox inbox, Func<C3DPropagationInput> readCurrent, string id)
        {
            if (id?.Length != 64 || !id.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid C3D propagation fingerprint.");
            var review = Open(inbox, readCurrent);
            var snapshot = LabelingIntegrationFileSnapshot.Read(review.ReceiptPath(id), MaximumBytes);
            if (snapshot.Sha256 != id)
                throw new InvalidDataException("The C3D propagation receipt differs from its fingerprint.");
            byte[] bytes = snapshot.GetBytes();
            var receipt = JsonSerializer.Deserialize<Receipt>(bytes);
            if (receipt?.History == null)
                throw new InvalidDataException("Missing C3D propagation history.");
            foreach (var decision in receipt.History)
                review.Apply(decision);
            if (!bytes.AsSpan().SequenceEqual(review.Serialize()))
                throw new InvalidDataException("The C3D propagation receipt differs from the current selection or registration.");
            return review;
        }

        private (C3DMaskLayers Layers, C3DReviewReturn Review) ReadPinned()
        {
            var source = input.Source;
            var review = inbox.ReadC3DReviewReturn(source.TransactionId, source.Recipe, input.Revision, input.ReviewSha256);
            var layers = C3DMaskLayers.Load(inbox, source.TransactionId, input.LayerSha256);
            if (review.Source != source || layers.Source != source || layers.ReviewSha256 != review.ReviewSha256
                || layers.LabelBookSha256 != input.LabelBookSha256 || review.LabelBookSha256 != input.LabelBookSha256)
                throw new InvalidDataException("The registration must reference the same C3D source, review and Label Book.");
            return (layers, review);
        }

        private void CheckCurrent()
        {
            if (!JsonSerializer.SerializeToUtf8Bytes(input).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(readCurrent())))
                throw new InvalidDataException("The current layer selection, registration or manual edits changed.");
            ReadPinned();
        }

        private C3DPropagationPreview Preview(C3DPropagationSite site, C3DPartMask source, C3DMaskLayers layers, HashSet<int> protectedCells)
        {
            C3DPropagationPreview Hold(string reason) => new(site, Array.Empty<int>(), reason);
            var target = layers.Parts.SingleOrDefault(p => p.Id == site.TargetPartId);
            if (target == null || site.Matches.Count == 0) return Hold("MissingTarget");
            if (target.Id == source.Id || target.ClassCode != source.ClassCode) return Hold("IncompatiblePart");
            if (site.Matches.Count != 1) return Hold("MultipleMatches");
            var match = site.Matches[0];
            if (match.Reflected) return Hold("Reflection");
            if (!match.Confirmed) return Hold("Unconfirmed");
            if (site.ManuallyEdited != false) return Hold("ManualOrUnknown");

            var roi = target.Cells.ToHashSet();
            var translated = new List<int>();
            int width = input.Source.Width;
            foreach (int index in SourceDefect.Cells)
            {
                long x = index % width + (long)match.DeltaColumn;
                long y = index / width + (long)match.DeltaRow;
                if (x < 0 || x >= width || y < 0 || y >= input.Source.Height) return Hold("OutsideGrid");
                int cell = checked((int)(y * width + x));
                // A D01 part contains only valid sensor samples. A hole or invalid sample cannot be clipped away.
                if (!roi.Contains(cell)) return Hold("OutsideTarget");
                if (protectedCells.Contains(cell)) return Hold("ProtectedCell");
                translated.Add(cell);
            }
            var cells = translated.ToHashSet();
            if (layers.Parts.Any(part => part.Id != target.Id && cells.Overlaps(part.Cells))) return Hold("AmbiguousParent");
            return new C3DPropagationPreview(site, translated.AsReadOnly(), null);
        }

        private void Apply(C3DPropagationDecision decision)
        {
            if (decision == null || string.IsNullOrWhiteSpace(decision.Reviewer) || decision.RecordedUtc == default
                || (decision.Approved ? decision.Reason != null : string.IsNullOrWhiteSpace(decision.Reason)))
                throw new InvalidDataException("A decision needs a reviewer, timestamp and a reason for revocation.");
            var preview = Previews.SingleOrDefault(item => item.Site.TargetPartId == decision.TargetPartId);
            if (preview == null || preview.HoldReason != null || IsApproved(decision.TargetPartId) == decision.Approved)
                throw new InvalidDataException("Invalid decision for a missing, held or already decided target.");
            if (decision.Approved)
                approved.Add(decision.TargetPartId);
            else
                approved.Remove(decision.TargetPartId);
            history.Add(decision);
        }

        private byte[] Serialize()
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Receipt(input, history));
            if (bytes.Length > MaximumBytes)
                throw new InvalidDataException("The C3D propagation receipt exceeds the size limit.");
            return bytes;
        }

        private string ReceiptPath(string id) => LabelingIntegrationExchange.RequireContainedPath(inbox.Configuration.WorkspaceRoot,
            $"c3d-reviews/{input.Source.TransactionId:D}/propagation/{id}.json");
    }
}
