using MvcVisionSystem.Yolo;
using Newtonsoft.Json.Linq;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MvcVisionSystem._3._Communication.Integration
{
    internal sealed record C3DReviewRecipe(string Name, (string Name, bool IsArchived)[] Classes)
    {
        internal bool Matches(C3DReviewRecipe current) => current?.Name == Name && Classes.SequenceEqual(current.Classes);
    }

    public sealed record C3DReviewSourceIdentity(
        Guid TransactionId, string Recipe, string HandoffSha256, string SourceSha256,
        string RegionArtifactId, string RegionFileSha256, string RegionContentSha256,
        string FrameId, string CoordinateConvention, string Unit, int Width, int Height,
        double OriginX, double OriginY, double ColumnPitch, double RowPitch)
    {
        internal static C3DReviewSourceIdentity From(C3DReviewCandidate candidate, string recipe)
        {
            C3DReviewRegionInput region = candidate.Region;
            return new C3DReviewSourceIdentity(candidate.TransactionId, recipe, candidate.HandoffSha256,
                candidate.Source.SourceSha256, region.ArtifactId, region.FileSha256, region.ContentSha256,
                region.FrameId, region.CoordinateConvention, region.Unit, candidate.Source.Width,
                candidate.Source.Height, region.OriginX, region.OriginY, region.ColumnPitch, region.RowPitch);
        }
    }

    public sealed record C3DReviewDefect(int ClassIndex, string Code, string Name, string Cause)
    {
        internal static C3DReviewDefect From(IndustrialLabelBookClass item) =>
            new C3DReviewDefect(item.ClassIndex, item.Code, item.Name, item.Cause);
    }

    internal sealed record C3DReviewRevision(
        int SchemaVersion, int Revision, string PreviousSha256, DateTimeOffset SavedUtc,
        C3DReviewSourceIdentity Source, string LabelBookSha256, C3DReviewDefect Defect, int[] Cells);

    internal sealed record C3DReviewRevisionFile(C3DReviewRevision Review, string Sha256);

    public sealed record C3DReviewConflict(
        C3DReviewSourceIdentity Source, string LabelBookSha256, int BaseRevision, string BaseSha256,
        int ObservedRevision, string ObservedSha256, C3DReviewDefect Defect, int[] Cells);

    public static class C3DReviewRevisionStore
    {
        private const int MaximumMetadataBytes = 16 * 1024 * 1024;
        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static IndustrialLabelBookRevision LoadBook(C3DReviewRecipe recipe)
        {
            IndustrialLabelBookRevision book = LoadBook(recipe.Name);
            if (book != null && !recipe.Classes.SequenceEqual(book.Classes.Select(item => (item.Name, item.IsArchived))))
                throw new InvalidDataException("The pinned label book differs from the current recipe class list.");
            return book;
        }

        internal static IndustrialLabelBookRevision LoadBook(string recipeName)
        {
            if (string.IsNullOrWhiteSpace(recipeName))
                return null;
            string recipeRoot = ProjectRecipeService.GetRecipeRootDirectory();
            string directory = IndustrialLabelBookService.GetRecipeDirectory(recipeName);
            string manifestPath = LabelingIntegrationExchange.RequireContainedPath(recipeRoot, $"{recipeName}/{LabelingDatasetManifestService.FileName}");
            if (!File.Exists(manifestPath))
                return null;

            using var text = new StringReader(StrictUtf8.GetString(ReadBounded(manifestPath, MaximumMetadataBytes)).TrimStart('\uFEFF'));
            using var reader = new Newtonsoft.Json.JsonTextReader(text) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None };
            JObject manifest = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read())
                throw new InvalidDataException("Trailing content after the dataset manifest.");
            if (manifest["labelBook"] is null or { Type: JTokenType.Null })
                return null;
            if (!JToken.DeepEquals(manifest["schemaVersion"], new JValue(3))
                || !JToken.DeepEquals(manifest["recipeName"], new JValue(recipeName))
                || !JToken.DeepEquals(manifest["datasetPurpose"], new JValue(nameof(LabelingDatasetPurpose.Segmentation)))
                || manifest["labelBook"] is not JObject pin || pin["revisionSha256"]?.Type != JTokenType.String
                || manifest["contentIdentity"] is not JObject content || manifest["classes"] is not JArray manifestClasses)
                throw new InvalidDataException("The dataset manifest does not pin a segmentation label book for this recipe.");

            string currentPath = LabelingIntegrationExchange.RequireContainedPath(directory, IndustrialLabelBookService.FileName);
            if (!File.Exists(currentPath))
                return null;
            IndustrialLabelBookRevision book = IndustrialLabelBookService.LoadPinned(directory, (string)pin["revisionSha256"]);
            if (!ReadBounded(currentPath, book.Bytes.Length).AsSpan().SequenceEqual(book.Bytes)
                || !JToken.DeepEquals(pin["classContractSha256"], new JValue(book.ClassContractSha256))
                || !JToken.DeepEquals(content["classContractSha256"], pin["classContractSha256"])
                || !JToken.DeepEquals(manifestClasses, new JArray(book.Classes.Select(item => item.Name))))
                throw new InvalidDataException("The pinned label book differs from the current recipe, manifest, or class list.");
            return book;
        }

        internal static C3DReviewRevisionFile ReadLatest(
            string workspace, C3DReviewSourceIdentity identity, C3DHeightGridInput grid, IndustrialLabelBookRevision book,
            C3DReviewConflict conflict = null, Action<C3DReviewRevisionFile> observeRevision = null)
        {
            string directory = ReviewDirectory(workspace, identity.TransactionId);
            if (!Directory.Exists(directory))
                return null;
            C3DReviewRevisionFile latest = null;
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory, "*.json").OrderBy(path => path, StringComparer.Ordinal))
            {
                int revision = (latest?.Review.Revision ?? 0) + 1;
                string fileName = Path.GetFileName(entry);
                if (fileName != RevisionFileName(revision))
                    throw new InvalidDataException("The C3D review revision chain has a gap or invalid file name.");
                string path = LabelingIntegrationExchange.RequireContainedPath(directory, fileName);
                byte[] bytes = ReadBounded(path, MaximumMetadataBytes + 10L * grid.SampleCount);
                C3DReviewRevisionFile file = JsonSerializer.Deserialize<C3DReviewRevisionFile>(bytes, JsonOptions);
                C3DReviewRevision review = file?.Review;
                if (review == null || review.SchemaVersion != 1 || review.Revision != revision
                    || review.PreviousSha256 != latest?.Sha256 || review.SavedUtc == default
                    || review.Source != identity || string.IsNullOrEmpty(review.LabelBookSha256)
                    || review.LabelBookSha256 != book?.RevisionSha256
                    || file.Sha256 != Digest(review) || !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(file, JsonOptions)))
                    throw new InvalidDataException("The C3D review revision identity or integrity check failed.");
                if (conflict != null && ((revision == conflict.BaseRevision && file.Sha256 != conflict.BaseSha256)
                    || (revision == conflict.ObservedRevision && file.Sha256 != conflict.ObservedSha256)))
                    throw new InvalidDataException("The conflict does not match the saved C3D review history.");
                ValidateDefect(book, review.Defect);
                ValidateCells(grid, review.Cells);
                latest = file;
                observeRevision?.Invoke(file);
            }
            return latest;
        }

        internal static C3DReviewRevisionFile Save(
            LabelingIntegrationReviewInbox inbox, C3DReviewRecipe recipe, C3DReviewSourceIdentity expectedSource,
            string expectedBook, C3DReviewRevisionFile expectedPrevious, C3DReviewDefect defect, int[] cells, Func<bool> canCommit)
        {
            C3DReviewCandidate candidate = inbox.ReadC3D(expectedSource.TransactionId);
            C3DReviewSourceIdentity identity = C3DReviewSourceIdentity.From(candidate, recipe.Name);
            IndustrialLabelBookRevision book = LoadBook(recipe);
            if (identity != expectedSource || book == null || book.RevisionSha256 != expectedBook)
                throw new InvalidDataException("The C3D transaction, recipe, or pinned label book changed after opening.");
            ValidateDefect(book, defect);
            ValidateCells(candidate.Source, cells);

            string workspace = inbox.Configuration.WorkspaceRoot;
            C3DReviewRevisionFile latest = ReadLatest(workspace, identity, candidate.Source, book);
            if (latest?.Sha256 != expectedPrevious?.Sha256)
                throw new InvalidDataException("The C3D review revision changed after opening.");

            int revision = checked((latest?.Review.Revision ?? 0) + 1);
            var review = new C3DReviewRevision(1, revision, latest?.Sha256, DateTimeOffset.UtcNow,
                identity, book.RevisionSha256, defect, cells);
            var file = new C3DReviewRevisionFile(review, Digest(review));
            string target = LabelingIntegrationExchange.RequireContainedPath(
                ReviewDirectory(workspace, identity.TransactionId), RevisionFileName(revision));
            byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(file, JsonOptions);
            AnnotationFilePersistence.WriteAtomically(target, temporary =>
            {
                File.WriteAllBytes(temporary, serialized);
                if (!canCommit())
                    throw new InvalidDataException("The active 3D review or recipe changed during save.");
            }, overwriteExisting: false);
            return file;
        }

        // Only an explicit request can preserve a draft. Branches never enter the saved revision sequence.
        public static string PreserveConflict(LabelingIntegrationReviewInbox inbox, C3DReviewConflict draft)
        {
            if (draft?.Source == null || draft.Cells == null)
                throw new InvalidDataException("A C3D conflict requires the original source and draft cells.");
            C3DReviewCandidate candidate = inbox.ReadC3D(draft.Source.TransactionId);
            draft = draft with { Cells = draft.Cells.ToArray() };
            ValidateConflict(inbox, candidate, draft, requireCurrent: true);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(draft, JsonOptions);
            string id = Convert.ToHexString(SHA256.HashData(bytes));
            string path = ConflictPath(inbox, candidate.TransactionId, id);
            if (File.Exists(path))
            {
                if (!ReadBounded(path, bytes.Length).AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException("The existing C3D conflict is damaged.");
                return id;
            }
            AnnotationFilePersistence.WriteAtomically(path, temp => File.WriteAllBytes(temp, bytes), overwriteExisting: false);
            return id;
        }

        public static C3DReviewConflict ReadConflict(LabelingIntegrationReviewInbox inbox, Guid transactionId, string id)
        {
            if (id?.Length != 64 || !id.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid C3D conflict identifier.");
            C3DReviewCandidate candidate = inbox.ReadC3D(transactionId);
            byte[] bytes = ReadBounded(ConflictPath(inbox, transactionId, id), MaximumMetadataBytes + 10L * candidate.Source.SampleCount);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != id)
                throw new InvalidDataException("The C3D conflict failed its integrity check.");
            C3DReviewConflict draft = JsonSerializer.Deserialize<C3DReviewConflict>(bytes, JsonOptions);
            if (draft?.Source == null || !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(draft, JsonOptions)))
                throw new InvalidDataException("The C3D conflict has invalid content.");
            ValidateConflict(inbox, candidate, draft, requireCurrent: false);
            return draft;
        }

        private static void ValidateConflict(LabelingIntegrationReviewInbox inbox, C3DReviewCandidate candidate,
            C3DReviewConflict draft, bool requireCurrent)
        {
            if (draft.Source != C3DReviewSourceIdentity.From(candidate, draft.Source.Recipe)
                || draft.BaseRevision < 0 || (draft.BaseRevision == 0 && draft.BaseSha256 != null)
                || draft.ObservedRevision <= draft.BaseRevision)
                throw new InvalidDataException("The C3D draft must refer to an older revision of this source.");
            IndustrialLabelBookRevision book = LoadBook(draft.Source.Recipe);
            if (book == null || book.RevisionSha256 != draft.LabelBookSha256)
                throw new InvalidDataException("The C3D draft does not match the pinned label book.");
            ValidateDefect(book, draft.Defect);
            ValidateCells(candidate.Source, draft.Cells);
            C3DReviewRevisionFile latest = ReadLatest(inbox.Configuration.WorkspaceRoot, draft.Source, candidate.Source, book, draft);
            if (latest == null || latest.Review.Revision < draft.ObservedRevision
                || (requireCurrent && latest.Review.Revision != draft.ObservedRevision))
                throw new InvalidDataException("The observed C3D review revision is missing or has changed.");
        }

        private static string ConflictPath(LabelingIntegrationReviewInbox inbox, Guid transactionId, string id) =>
            LabelingIntegrationExchange.RequireContainedPath(
                ReviewDirectory(inbox.Configuration.WorkspaceRoot, transactionId), $"conflicts/{id}.json");

        private static string ReviewDirectory(string workspace, Guid transaction) =>
            LabelingIntegrationExchange.RequireContainedPath(workspace, $"c3d-reviews/{transaction:D}");

        private static string RevisionFileName(int revision) => revision.ToString("D10", CultureInfo.InvariantCulture) + ".json";

        private static string Digest(C3DReviewRevision review) =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(review, JsonOptions)));

        private static void ValidateDefect(IndustrialLabelBookRevision book, C3DReviewDefect defect)
        {
            if (defect == null || (uint)defect.ClassIndex >= (uint)book.Classes.Count)
                throw new InvalidDataException("The C3D review defect is missing or outside the label book.");
            IndustrialLabelBookClass entry = book.Classes[defect.ClassIndex];
            if (entry.IsArchived || entry.Kind != "defect" || C3DReviewDefect.From(entry) != defect)
                throw new InvalidDataException("The C3D review defect does not match an active pinned class.");
        }

        private static void ValidateCells(C3DHeightGridInput grid, int[] cells)
        {
            if (cells == null || cells.Length == 0 || cells.Length > grid.SampleCount)
                throw new InvalidDataException("The C3D review requires a nonempty selection of original-grid cells.");
            int previous = -1;
            foreach (int cell in cells)
            {
                if (cell <= previous || cell >= grid.SampleCount || !grid.IsValidAtIndex(cell))
                    throw new InvalidDataException("The C3D review contains an invalid or unordered cell index.");
                previous = cell;
            }
        }

        private static byte[] ReadBounded(string path, long limit)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > limit)
                throw new InvalidDataException("A C3D review input exceeds its byte limit.");
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return bytes;
        }
    }
}
