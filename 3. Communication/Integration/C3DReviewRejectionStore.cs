using MvcVisionSystem.Yolo;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MvcVisionSystem._3._Communication.Integration
{
    internal enum C3DRejectionReason { MissingMask = 1, ExcessMask, WrongDefect, BadSource, Other }

    internal sealed record C3DRejectionFile(
        int Revision, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Sha256,
        C3DReviewSourceIdentity Source, string LabelBookSha256, string MaskSha256, C3DRejectionReason Reason,
        string Detail, DateTimeOffset SavedUtc, string PreviousSha256, int SchemaVersion = 1);

    /// <summary>Append-only local rejection decisions. These files never enter the mask or exchange result sequence.</summary>
    internal static class C3DReviewRejectionStore
    {
        internal const int MaximumDetailLength = 160;
        private const int MaximumFileBytes = 64 * 1024;
        private const int MaximumRevisions = 10000;
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private static readonly JsonSerializerOptions Json = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter<C3DRejectionReason>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
        };

        /// <summary>Only reads the decision chain. A caller displaying current status must also match the mask and book hashes.</summary>
        internal static C3DRejectionFile ReadLatest(string workspace, C3DReviewSourceIdentity expectedSource)
        {
            string directory = DirectoryPath(workspace, expectedSource);
            if (!Directory.Exists(directory))
            {
                if (File.Exists(directory)) throw new InvalidDataException("The rejection path is not a directory.");
                return null;
            }

            C3DRejectionFile latest = null;
            var entries = Directory.EnumerateFileSystemEntries(directory, "*.json")
                .Take(MaximumRevisions + 1).Order(StringComparer.Ordinal).ToArray();
            if (entries.Length > MaximumRevisions)
                throw new InvalidDataException("Too many C3D rejection revisions.");
            foreach (string entry in entries)
            {
                int revision = (latest?.Revision ?? 0) + 1;
                string name = FileName(revision);
                if (Path.GetFileName(entry) != name)
                    throw new InvalidDataException("The C3D rejection history has a gap or an unexpected file name.");

                string path = LabelingIntegrationExchange.RequireContainedPath(directory, name);
                byte[] bytes = LabelingIntegrationFileSnapshot.Read(path, MaximumFileBytes).GetBytes();
                C3DRejectionFile file;
                try { file = JsonSerializer.Deserialize<C3DRejectionFile>(bytes, Json); }
                catch (JsonException error) { throw new InvalidDataException("Invalid C3D rejection document.", error); }
                if (file == null || file.SchemaVersion != 1 || file.Revision != revision || file.PreviousSha256 != latest?.Sha256
                    || file.Source != expectedSource || file.SavedUtc == default || file.SavedUtc.Offset != TimeSpan.Zero
                    || file.LabelBookSha256 != null && (!IsHash(file.LabelBookSha256) || string.IsNullOrEmpty(expectedSource.Recipe))
                    || file.MaskSha256 != null && (!IsHash(file.MaskSha256) || file.LabelBookSha256 == null)
                    || file.Detail != Normalize(file.Reason, file.Detail) || Duplicate(latest, file)
                    || file.Sha256 != Digest(file) || !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(file, Json)))
                    throw new InvalidDataException("The C3D rejection source, reason or revision integrity check failed.");
                latest = file;
            }
            return latest;
        }

        internal static C3DRejectionFile Save(
            LabelingIntegrationReviewInbox inbox, C3DReviewRecipe recipe, C3DReviewSourceIdentity expectedSource,
            string expectedBook, C3DReviewRevisionFile expectedMask, C3DRejectionReason reason, string detail,
            Func<bool> canCommit, C3DRejectionFile expectedPrevious = null)
        {
            ArgumentNullException.ThrowIfNull(inbox);
            ArgumentNullException.ThrowIfNull(canCommit);
            detail = Normalize(reason, detail);
            string workspace = inbox.Configuration.WorkspaceRoot;
            string directory = DirectoryPath(workspace, expectedSource);
            if (recipe?.Classes == null || recipe.Name != expectedSource.Recipe)
                throw new InvalidDataException("The active recipe does not match the rejection source.");

            var pinned = recipe with { Classes = recipe.Classes.ToArray() };
            void VerifyHeads()
            {
                var candidate = inbox.ReadC3D(expectedSource.TransactionId);
                if (!pinned.Matches(recipe) || C3DReviewSourceIdentity.From(candidate, pinned.Name) != expectedSource)
                    throw new InvalidDataException("The C3D source or recipe changed after opening.");
                var book = C3DReviewRevisionStore.LoadBook(pinned);
                if (book?.RevisionSha256 != expectedBook)
                    throw new InvalidDataException("The pinned label book changed after opening.");
                var current = C3DReviewRevisionStore.ReadLatest(workspace, expectedSource, candidate.Source, book);
                if (current == null ? expectedMask != null
                    : expectedMask?.Review == null || current.Sha256 != expectedMask.Sha256
                        || (current.Review with { Cells = null }) != (expectedMask.Review with { Cells = null })
                        || !current.Review.Cells.AsSpan().SequenceEqual(expectedMask.Review.Cells))
                    throw new InvalidDataException("The C3D mask revision changed after opening.");
                if (ReadLatest(workspace, expectedSource) != expectedPrevious)
                    throw new InvalidDataException("The C3D rejection revision changed after opening.");
            }

            VerifyHeads();
            int revision = (expectedPrevious?.Revision ?? 0) + 1;
            if (revision > MaximumRevisions)
                throw new InvalidDataException("The C3D rejection revision limit has been reached.");
            var file = new C3DRejectionFile(revision, null, expectedSource, expectedBook, expectedMask?.Sha256,
                reason, detail, DateTimeOffset.UtcNow, expectedPrevious?.Sha256);
            if (Duplicate(expectedPrevious, file))
                throw new InvalidDataException("The same rejection already exists for this mask revision.");
            file = file with { Sha256 = Digest(file) };
            byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(file, Json);
            if (serialized.Length > MaximumFileBytes)
                throw new InvalidDataException("The C3D rejection document exceeds its byte limit.");

            string target = LabelingIntegrationExchange.RequireContainedPath(directory, FileName(revision));
            AnnotationFilePersistence.WriteAtomically(target, temporary =>
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(serialized);
                if (!canCommit()) throw new InvalidDataException("The active C3D review changed during rejection.");
                VerifyHeads();
                if (!canCommit()) throw new InvalidDataException("The active C3D review changed before publication.");
            }, overwriteExisting: false);
            return file;
        }

        private static bool Duplicate(C3DRejectionFile previous, C3DRejectionFile file) =>
            previous != null && previous.MaskSha256 == file.MaskSha256 && previous.LabelBookSha256 == file.LabelBookSha256
            && previous.Reason == file.Reason && previous.Detail == file.Detail;

        private static string Normalize(C3DRejectionReason reason, string detail)
        {
            if (!Enum.IsDefined(reason) || detail?.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029') == true)
                throw new InvalidDataException("A known C3D rejection reason and a single line of text are required.");
            string clean = detail?.Trim();
            if (reason != C3DRejectionReason.Other)
            {
                if (!string.IsNullOrEmpty(clean))
                    throw new InvalidDataException("Only the Other reason accepts a note.");
                return null;
            }
            if (string.IsNullOrEmpty(clean) || clean.Length > MaximumDetailLength)
                throw new InvalidDataException($"Other requires a note of 1 through {MaximumDetailLength} characters.");
            if (GetDetailEncodingError(clean) is { } error)
                throw new InvalidDataException("Invalid Unicode rejection note.", error);
            return clean;
        }

        internal static EncoderFallbackException GetDetailEncodingError(ReadOnlySpan<char> detail)
        {
            try { StrictUtf8.GetByteCount(detail); }
            catch (EncoderFallbackException error) { return error; }
            return null;
        }

        private static string DirectoryPath(string workspace, C3DReviewSourceIdentity source)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
            if (source == null || source.TransactionId == Guid.Empty)
                throw new InvalidDataException("A C3D rejection requires a source transaction.");
            if (!string.IsNullOrEmpty(source.Recipe)) IndustrialLabelBookService.GetRecipeDirectory(source.Recipe);
            return LabelingIntegrationExchange.RequireContainedPath(workspace, $"c3d-rejections/{source.TransactionId:D}");
        }

        private static string FileName(int revision) => revision.ToString("D8", CultureInfo.InvariantCulture) + ".json";
        private static bool IsHash(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
        private static string Digest(C3DRejectionFile file) =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(file with { Sha256 = null }, Json)));
    }
}
