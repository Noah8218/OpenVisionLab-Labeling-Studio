using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MvcVisionSystem._3._Communication.Integration
{
    /// <summary>Part and defect rules use pinned class codes. The shared cell rule has no code.</summary>
    public sealed record C3DTruthRule(string Scope, string ClassCode, string Criterion, double BoundaryToleranceCells);

    public sealed record C3DTruthSource(
        Guid TransactionId, string HandoffSha256, string SourceSha256, int Width, int Height,
        string LotId, string SpecimenId, string PartId, string CaptureId)
    {
        public static C3DTruthSource From(C3DReviewCandidate candidate)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            var id = candidate.IndustrialIdentity;
            return new C3DTruthSource(candidate.TransactionId, candidate.HandoffSha256, candidate.Source.SourceSha256,
                candidate.Source.Width, candidate.Source.Height, id.LotId, id.SpecimenId, id.PartId, id.CaptureId);
        }
    }

    /// <summary>Marked means at least one defect cell is known. It does not establish complete coverage.</summary>
    public enum C3DDefectLocation
    {
        NotApplicable,
        Unknown,
        Marked
    }

    /// <summary>Expert and evidence references are supplied by the caller. They do not certify independence.</summary>
    public sealed record C3DTruthJudgment(
        C3DTruthSource Source, string PartCode, string CaseType, string ExpertId, string EvidenceSha256,
        string PartDisposition, string PartReason, IReadOnlyList<C3DCellReview> Cells)
    {
        [JsonIgnore]
        public C3DDefectLocation DefectLocation => PartDisposition != "defect" ? C3DDefectLocation.NotApplicable
            : Cells.Any(cell => cell.Disposition == C3DCellDisposition.Defect) ? C3DDefectLocation.Marked
            : C3DDefectLocation.Unknown;
    }

    /// <summary>Explicit evaluation input. No inferred normal cells, recipe saves or writes to reviewed labels.</summary>
    public sealed record C3DTruthStandard(
        string Recipe, string LabelBookSha256, IReadOnlyList<C3DTruthRule> Rules, IReadOnlyList<C3DTruthJudgment> Judgments)
    {
        private const string Prefix = "c3d-truth-v1-";
        private const int MaximumBytes = 16 * 1024 * 1024;
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter<C3DCellDisposition>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
        };

        [JsonIgnore] public string CriteriaSha256 => Digest(JsonSerializer.SerializeToUtf8Bytes(new { Recipe, LabelBookSha256, Rules }, JsonOptions));
        [JsonIgnore] public string VersionId => Prefix + Digest(JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions));

        public static C3DTruthStandard Record(LabelingIntegrationReviewInbox inbox, string recipeName,
            string labelBookSha256, IReadOnlyList<C3DTruthRule> rules, IReadOnlyList<C3DTruthJudgment> judgments)
        {
            C3DTruthStandard standard = Validate(inbox, recipeName, labelBookSha256, rules, judgments);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(standard, JsonOptions);
            if (bytes.Length > MaximumBytes)
                throw new InvalidDataException("The C3D truth standard exceeds the size limit.");
            string path = ReceiptPath(inbox, Prefix + Digest(bytes));
            try
            {
                AnnotationFilePersistence.WriteAtomically(path, temporary => File.WriteAllBytes(temporary, bytes), overwriteExisting: false);
            }
            catch (IOException error) when ((error.HResult == unchecked((int)0x80070050) || error.HResult == unchecked((int)0x800700B7)) && File.Exists(path))
            {
                if (!bytes.AsSpan().SequenceEqual(LabelingIntegrationFileSnapshot.Read(path, MaximumBytes).GetBytes()))
                    throw new InvalidDataException("An existing C3D truth standard differs from its version.", error);
            }
            return standard;
        }

        /// <summary>Recheck the pinned book and the original transactions before using the standard for evaluation.</summary>
        public static C3DTruthStandard Load(LabelingIntegrationReviewInbox inbox, string versionId) => Load(inbox, versionId, null);

        internal static C3DTruthStandard Load(LabelingIntegrationReviewInbox inbox, string versionId, Action<C3DReviewSourceIdentity> observeSource)
        {
            ArgumentNullException.ThrowIfNull(inbox);
            if (versionId == null || !versionId.StartsWith(Prefix, StringComparison.Ordinal) || !IsSha256(versionId[Prefix.Length..]))
                throw new InvalidDataException("Invalid C3D truth version identifier.");
            byte[] bytes = LabelingIntegrationFileSnapshot.Read(ReceiptPath(inbox, versionId), MaximumBytes).GetBytes();
            if (versionId != Prefix + Digest(bytes))
                throw new InvalidDataException("The C3D truth standard differs from its version.");
            C3DTruthStandard stored = JsonSerializer.Deserialize<C3DTruthStandard>(bytes, JsonOptions)
                ?? throw new InvalidDataException("Missing C3D truth standard.");
            C3DTruthStandard result = Validate(inbox, stored.Recipe, stored.LabelBookSha256, stored.Rules, stored.Judgments, observeSource);
            if (result.VersionId != versionId)
                throw new InvalidDataException("The C3D truth standard is not in canonical form.");
            return result;
        }

        private static C3DTruthStandard Validate(LabelingIntegrationReviewInbox inbox, string recipeName,
            string labelBookSha256, IReadOnlyList<C3DTruthRule> rules, IReadOnlyList<C3DTruthJudgment> judgments,
            Action<C3DReviewSourceIdentity> observeSource = null)
        {
            ArgumentNullException.ThrowIfNull(inbox);
            string directory = IndustrialLabelBookService.GetRecipeDirectory(recipeName);
            IndustrialLabelBookRevision book = IndustrialLabelBookService.LoadPinned(directory, labelBookSha256);
            var active = book.Classes.Where(item => !item.IsArchived).ToDictionary(item => item.Code, item => item.Kind, StringComparer.Ordinal);
            var assigned = new HashSet<(string Scope, string Code)>();
            ArgumentNullException.ThrowIfNull(rules);
            C3DTruthRule[] ordered = rules.ToArray();
            foreach (C3DTruthRule rule in ordered)
            {
                if (rule == null || string.IsNullOrWhiteSpace(rule.Criterion)
                    || !double.IsFinite(rule.BoundaryToleranceCells) || rule.BoundaryToleranceCells < 0)
                    throw new InvalidDataException("Each rule requires a criterion and a nonnegative finite tolerance in cells.");
                if (rule.Scope == "cell" ? rule.ClassCode != null
                    : rule.ClassCode == null || !active.TryGetValue(rule.ClassCode, out string kind) || kind != rule.Scope)
                    throw new InvalidDataException("A rule must match the pinned active class code and kind, or apply to cells without a code.");
                if (!assigned.Add((rule.Scope, rule.ClassCode)))
                    throw new InvalidDataException("Duplicate C3D truth rule.");
            }
            if (!assigned.Contains(("cell", null)) || judgments == null || judgments.Count == 0)
                throw new InvalidDataException("A C3D truth standard needs a cell rule and explicit judgments.");

            var captures = new HashSet<(string, string, string, string)>();
            var validated = new List<C3DTruthJudgment>();
            foreach (C3DTruthJudgment judgment in judgments)
            {
                if (judgment?.Source == null || judgment.Source.TransactionId == Guid.Empty
                    || string.IsNullOrWhiteSpace(judgment.CaseType) || string.IsNullOrWhiteSpace(judgment.ExpertId)
                    || !IsSha256(judgment.EvidenceSha256) || judgment.Cells == null)
                    throw new InvalidDataException("A judgment needs a source, case type, expert, evidence SHA-256 and a cell list.");
                if (judgment.Cells.Count == 0 && judgment.PartDisposition != "defect")
                    throw new InvalidDataException("Only a defect judgment with an unknown location may omit all explicit cells.");
                C3DTruthSource source = judgment.Source;
                if (!captures.Add((source.LotId, source.SpecimenId, source.PartId, source.CaptureId)))
                    throw new InvalidDataException("Duplicate industrial capture in a C3D truth standard.");
                C3DReviewCandidate candidate = inbox.ReadC3D(source.TransactionId);
                if (source != C3DTruthSource.From(candidate))
                    throw new InvalidDataException("The judgment source differs from the verified transaction.");
                observeSource?.Invoke(C3DReviewSourceIdentity.From(candidate, recipeName));
                if (!assigned.Contains(("part", judgment.PartCode)))
                    throw new InvalidDataException("The judgment requires a matching part rule.");
                if (judgment.PartDisposition is not ("normal" or "defect" or "deferred" or "ignored")
                    || (judgment.PartDisposition is "deferred" or "ignored" && string.IsNullOrWhiteSpace(judgment.PartReason)))
                    throw new InvalidDataException("An explicit part disposition and any exclusion reason are required.");

                var cells = judgment.Cells.OrderBy(cell => cell.Row).ThenBy(cell => cell.Column).ToArray();
                C3DGridReview review = C3DGridReview.Create(candidate.Source, source.SourceSha256, source.Width, source.Height,
                    cells, recipeName, book.RevisionSha256);
                if (cells.Any(cell => cell.Disposition == C3DCellDisposition.Defect && !assigned.Contains(("defect", cell.DefectCode))))
                    throw new InvalidDataException("A judged defect has no corresponding defect rule.");
                if (judgment.PartDisposition == "normal" && review.Counts.Defect != 0)
                    throw new InvalidDataException("A normal part cannot contain a judged defect.");
                validated.Add(judgment with { EvidenceSha256 = judgment.EvidenceSha256.ToLowerInvariant(), Cells = Array.AsReadOnly(cells) });
            }

            var sortedRules = ordered.OrderBy(rule => rule.Scope, StringComparer.Ordinal).ThenBy(rule => rule.ClassCode, StringComparer.Ordinal).ToArray();
            var sortedJudgments = validated.OrderBy(item => item.Source.TransactionId).ToArray();
            return new C3DTruthStandard(recipeName, book.RevisionSha256, Array.AsReadOnly(sortedRules), Array.AsReadOnly(sortedJudgments));
        }

        private static bool IsSha256(string value) => value?.Length == 64 && value.All(Uri.IsHexDigit);
        private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        private static string ReceiptPath(LabelingIntegrationReviewInbox inbox, string versionId) =>
            LabelingIntegrationExchange.RequireContainedPath(inbox.Configuration.WorkspaceRoot, $"c3d-reviews/truth.versions/{versionId}.json");
    }
}
