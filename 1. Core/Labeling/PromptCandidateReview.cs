using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace MvcVisionSystem._1._Core
{
    internal sealed record PromptReference(string ClassCode, IReadOnlyList<string> Aliases,
        string ExampleSha256, Bitmap Example);

    internal sealed record PromptDictionary(string LabelBookSha256, IReadOnlyList<PromptReference> References);
    internal sealed record CandidatePrompt(string Kind, string Text = null, Bitmap Example = null);
    internal enum PromptHold { None, Identity, Dictionary, Unmapped, Ambiguous, Conflict, MissingExample, Search }

    // One registered visual reference per class. Text selects a reference, never a label to publish.
    internal sealed record PromptCandidateReview(PromptHold Hold, IndustrialLabelBookClass Mapped,
        string ExampleSha256, LogicalAssemblyReview Review)
    {
        internal IReadOnlyList<AssemblyPart> Proposals =>
            Review?.Parts.Where(part => part.Representative != null).ToArray() ?? [];

        // A held frame is unscored, including when the underlying search produced partial hits.
        internal string[] FalsePositiveIds => Hold == PromptHold.None
            ? Proposals.Where(part => part.Slot.MustBeEmpty).Select(part => part.Slot.Target.Id).ToArray() : null;

        internal string[] MissedIds => Hold == PromptHold.None
            ? Review.Parts.Where(part => !part.Slot.MustBeEmpty && part.Representative == null)
                .Select(part => part.Slot.Target.Id).ToArray() : null;

        internal static PromptCandidateReview Assess(IndustrialLabelBookRevision book, PromptDictionary dictionary,
            CandidatePrompt query, Bitmap source, AssemblyFrame frame, bool alignmentConfirmed,
            AssemblyLayout layout, IReadOnlyDictionary<string, AssemblyCoverage> coverage)
        {
            PromptCandidateReview Held(PromptHold reason) => new(reason, null, null, null);

            if (book == null || frame == null || source == null || frame.ImageSize != source.Size
                || !Same(frame.LabelBookSha256, book.RevisionSha256) || !Same(frame.ImageSha256, PngSha256(source)))
                return Held(PromptHold.Identity);
            if (dictionary?.References == null || !Same(dictionary.LabelBookSha256, book.RevisionSha256))
                return Held(PromptHold.Dictionary);
            if (query?.Kind is not ("part" or "defect") || (string.IsNullOrWhiteSpace(query.Text) && query.Example == null))
                return Held(PromptHold.Unmapped);

            var active = book.Classes.Where(item => !item.IsArchived).ToDictionary(item => item.Code, StringComparer.OrdinalIgnoreCase);
            var references = new Dictionary<string, PromptReference>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in dictionary.References)
            {
                if (entry?.ClassCode == null || !active.ContainsKey(entry.ClassCode) || !references.TryAdd(entry.ClassCode, entry)
                    || entry.Aliases == null || entry.Aliases.Any(string.IsNullOrWhiteSpace)
                    || entry.ExampleSha256?.Length != 64 || !entry.ExampleSha256.All(Uri.IsHexDigit))
                    return Held(PromptHold.Dictionary);
            }

            IndustrialLabelBookClass mapped = null;
            var scope = active.Values.Where(item => item.Kind == query.Kind);
            if (!string.IsNullOrWhiteSpace(query.Text))
            {
                string term = Normalize(query.Text);
                bool Matches(string name) => Same(term, Normalize(name));
                var names = scope.Where(item => Matches(item.Code) || Matches(item.Name)
                    || references.TryGetValue(item.Code, out var entry) && entry.Aliases.Any(Matches)).ToArray();
                if (names.Length != 1) return Held(names.Length == 0 ? PromptHold.Unmapped : PromptHold.Ambiguous);
                mapped = names[0];
            }
            if (query.Example != null)
            {
                string hash = PngSha256(query.Example);
                var examples = scope.Where(item => references.TryGetValue(item.Code, out var entry)
                    && Same(entry.ExampleSha256, hash)).ToArray();
                if (examples.Length != 1) return Held(examples.Length == 0 ? PromptHold.Unmapped : PromptHold.Ambiguous);
                if (mapped != null && mapped != examples[0]) return Held(PromptHold.Conflict);
                mapped = examples[0];
            }

            if (!references.TryGetValue(mapped.Code, out var reference) || reference.Example == null)
                return Held(PromptHold.MissingExample);
            if (!Same(reference.ExampleSha256, PngSha256(reference.Example))) return Held(PromptHold.Identity);
            if (layout?.SearchClasses is not { Count: 1 } || layout.SearchClasses[0] != mapped.Name)
                return Held(PromptHold.Conflict);

            // Validate slot ownership, coverage and alignment before spending time on a full-frame search.
            LogicalAssemblyReview Check(IReadOnlyList<AssemblySearch> searches) =>
                LogicalAssemblyReview.Assess(frame, alignmentConfirmed, layout, coverage, searches, AnomalyImageReviewState.Unreviewed);
            var review = Check([]);
            if (review.Hold == AssemblyHold.IncompleteSearch)
            {
                var plan = TemplateRepeatReview.Plan(source, reference.Example, mapped.Name,
                    layout.Slots.Select(slot => slot.Target).ToArray(), new TemplateMatchingAutoLabelOptions
                    {
                        MinimumScore = layout.MinimumConfidence,
                        MatchMode = OpenCvSharp.TemplateMatchModes.SqDiffNormed
                    });
                review = Check([new AssemblySearch(frame, plan)]);
            }
            return new(review.Hold == AssemblyHold.None ? PromptHold.None : PromptHold.Search,
                mapped, reference.ExampleSha256, review);
        }

        // Digest of a bitmap re-encoded to PNG, not of an arbitrary source file on disk.
        internal static string PngSha256(Bitmap image)
        {
            using var buffer = new MemoryStream();
            image.Save(buffer, ImageFormat.Png);
            return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
        }

        private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

        private static string Normalize(string text) => string.Join(" ",
            text.Normalize(NormalizationForm.FormKC).Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
    }
}
