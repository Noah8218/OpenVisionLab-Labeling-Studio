using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed record C3DPartMask(string Id, string ClassCode, IReadOnlyList<int> Cells);
    public sealed record C3DDefectMask(string Id, string ClassCode, IReadOnlyList<int> Cells, IReadOnlyList<string> ParentIds);
    public sealed record C3DPartOverlap(string PartId, int SharedCells, bool ContainsDefect);

    /// <summary>Separate instance masks on one saved review's original grid. Edits never replace that review.</summary>
    public sealed record C3DMaskLayers(
        C3DReviewSourceIdentity Source, string ReviewSha256, string LabelBookSha256,
        IReadOnlyList<C3DPartMask> Parts, IReadOnlyList<C3DDefectMask> Defects)
    {
        private const int MaximumBytes = 16 * 1024 * 1024;
        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        public static C3DMaskLayers Open(LabelingIntegrationReviewInbox inbox, Guid transactionId, string recipeName,
            string expectedReviewSha256, string defectId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(defectId);
            var (file, _, _) = ReadReview(inbox, transactionId, recipeName, expectedReviewSha256);
            var defect = new C3DDefectMask(defectId, file.Review.Defect.Code, Array.AsReadOnly(file.Review.Cells), Array.Empty<string>());
            return new C3DMaskLayers(file.Review.Source, file.Sha256, file.Review.LabelBookSha256,
                Array.Empty<C3DPartMask>(), Array.AsReadOnly(new[] { defect }));
        }

        /// <summary>Return every intersecting part, including unselected alternatives. No parent is inferred.</summary>
        public IReadOnlyList<C3DPartOverlap> GetParentChoices(string defectId) =>
            Overlaps(Parts, Defects.Single(defect => defect.Id == defectId));

        public string Save(LabelingIntegrationReviewInbox inbox)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(Validate(inbox), JsonOptions);
            if (bytes.Length > MaximumBytes)
                throw new InvalidDataException("The C3D mask layers exceed the size limit.");
            string id = Convert.ToHexString(SHA256.HashData(bytes));
            string path = LayerPath(inbox, Source.TransactionId, id);
            try
            {
                AnnotationFilePersistence.WriteAtomically(path, temporary => File.WriteAllBytes(temporary, bytes), overwriteExisting: false);
            }
            catch (IOException error) when ((error.HResult == unchecked((int)0x80070050) || error.HResult == unchecked((int)0x800700B7)) && File.Exists(path))
            {
                if (!bytes.AsSpan().SequenceEqual(LabelingIntegrationFileSnapshot.Read(path, MaximumBytes).GetBytes()))
                    throw new InvalidDataException("The existing C3D mask layers differ from their fingerprint.", error);
            }
            return id;
        }

        public static C3DMaskLayers Load(LabelingIntegrationReviewInbox inbox, Guid transactionId, string id)
        {
            if (id?.Length != 64 || !id.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid C3D layer fingerprint.");
            var snapshot = LabelingIntegrationFileSnapshot.Read(LayerPath(inbox, transactionId, id), MaximumBytes);
            if (snapshot.Sha256 != id)
                throw new InvalidDataException("The C3D mask layers differ from their fingerprint.");
            byte[] bytes = snapshot.GetBytes();
            var stored = JsonSerializer.Deserialize<C3DMaskLayers>(bytes, JsonOptions);
            if (stored?.Source?.TransactionId != transactionId)
                throw new InvalidDataException("The C3D mask layers belong to another transaction.");
            var result = stored.Validate(inbox);
            if (!bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions)))
                throw new InvalidDataException("The C3D mask layers are not in canonical form.");
            return result;
        }

        private static (C3DReviewRevisionFile File, C3DHeightGridInput Grid, IndustrialLabelBookRevision Book) ReadReview(
            LabelingIntegrationReviewInbox inbox, Guid transactionId, string recipeName, string reviewSha256)
        {
            var candidate = inbox.ReadC3D(transactionId);
            var identity = C3DReviewSourceIdentity.From(candidate, recipeName);
            var book = C3DReviewRevisionStore.LoadBook(recipeName)
                ?? throw new InvalidDataException("The C3D mask layers need a pinned label book.");
            var file = C3DReviewRevisionStore.ReadLatest(inbox.Configuration.WorkspaceRoot, identity, candidate.Source, book);
            if (file == null || !file.Sha256.Equals(reviewSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The saved C3D review is missing or no longer current.");
            return (file, candidate.Source, book);
        }

        private C3DMaskLayers Validate(LabelingIntegrationReviewInbox inbox)
        {
            if (Source == null || Parts == null || Parts.Count == 0 || Defects == null || Defects.Count == 0)
                throw new InvalidDataException("C3D layers need a source and nonempty part and defect masks.");
            var (file, grid, book) = ReadReview(inbox, Source.TransactionId, Source.Recipe, ReviewSha256);
            if (Source != file.Review.Source || LabelBookSha256 != book.RevisionSha256)
                throw new InvalidDataException("The C3D layer source or label book differs from the saved review.");

            var ids = new HashSet<string>(StringComparer.Ordinal);
            var active = book.Classes.Where(item => !item.IsArchived).ToDictionary(item => item.Code, item => item.Kind, StringComparer.Ordinal);
            IReadOnlyList<int> ValidateMask(string id, string code, string kind, IReadOnlyList<int> cells)
            {
                if (string.IsNullOrWhiteSpace(id) || id != id.Trim() || !ids.Add(id))
                    throw new InvalidDataException("Each C3D mask needs a unique instance ID.");
                if (code == null || !active.TryGetValue(code, out string actual) || actual != kind)
                    throw new InvalidDataException("A C3D mask must match an active class of the correct kind.");
                if (cells == null || cells.Count == 0 || cells.Count > grid.SampleCount)
                    throw new InvalidDataException("A C3D mask needs a nonempty set of original cells.");
                int[] ordered = cells.Order().ToArray();
                for (int i = 0; i < ordered.Length; i++)
                {
                    int cell = ordered[i];
                    if ((uint)cell >= grid.SampleCount || !grid.IsValidAtIndex(cell) || (i > 0 && ordered[i - 1] == cell))
                        throw new InvalidDataException("A C3D mask contains an invalid or duplicate cell.");
                }
                return Array.AsReadOnly(ordered);
            }

            var parts = new List<C3DPartMask>();
            foreach (var part in Parts)
            {
                if (part == null)
                    throw new InvalidDataException("Missing C3D part mask.");
                parts.Add(part with { Cells = ValidateMask(part.Id, part.ClassCode, "part", part.Cells) });
            }
            var defects = new List<C3DDefectMask>();
            foreach (var defect in Defects)
            {
                if (defect?.ParentIds == null || defect.ParentIds.Count == 0)
                    throw new InvalidDataException("Select one or more intersecting parents for each C3D defect.");
                var mask = defect with { Cells = ValidateMask(defect.Id, defect.ClassCode, "defect", defect.Cells) };
                var choices = Overlaps(parts, mask).Select(choice => choice.PartId).ToHashSet(StringComparer.Ordinal);
                var parents = mask.ParentIds.Order(StringComparer.Ordinal).ToArray();
                if (parents.Any(id => !choices.Remove(id)))
                    throw new InvalidDataException("Each parent ID must identify a distinct overlapping part.");
                defects.Add(mask with { ParentIds = Array.AsReadOnly(parents) });
            }
            parts.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            defects.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            return this with { ReviewSha256 = file.Sha256, Parts = parts.AsReadOnly(), Defects = defects.AsReadOnly() };
        }

        private static IReadOnlyList<C3DPartOverlap> Overlaps(IReadOnlyList<C3DPartMask> parts, C3DDefectMask defect)
        {
            var cells = defect.Cells.ToHashSet();
            var choices = new List<C3DPartOverlap>();
            foreach (var part in parts)
            {
                int shared = part.Cells.Count(cells.Contains);
                if (shared > 0)
                    choices.Add(new C3DPartOverlap(part.Id, shared, shared == cells.Count));
            }
            return choices.AsReadOnly();
        }

        private static string LayerPath(LabelingIntegrationReviewInbox inbox, Guid transactionId, string id) =>
            LabelingIntegrationExchange.RequireContainedPath(inbox.Configuration.WorkspaceRoot,
                $"c3d-reviews/{transactionId:D}/layers/{id}.json");
    }
}
