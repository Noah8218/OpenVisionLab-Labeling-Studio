using MvcVisionSystem.Yolo;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MvcVisionSystem._3._Communication.Integration
{
    /// <summary>Calibration is a caller-reported reference only. Null calibration or split means unknown.</summary>
    public sealed record C3DReviewedCapture(Guid TransactionId, string ExpectedReviewSha256,
        string CalibrationSha256 = null, string Split = null);

    public sealed record C3DReviewDatasetSample(
        string LotId, string SpecimenId, string PartId, string CaptureId,
        int Width, int Height, string FrameId, string CoordinateConvention, string Unit,
        double OriginX, double OriginY, double ColumnPitch, double RowPitch,
        string HeightSha256, string ValiditySha256, string DefectCode, string CellsSha256,
        string CalibrationSha256, string Split)
    {
        internal string GridKey => FormattableString.Invariant($"grid:{Width}:{Height}:{HeightSha256}:{ValiditySha256}");
    }

    public sealed record C3DReviewDatasetEntry(
        Guid TransactionId, string ReviewSha256, string SourceSha256, C3DReviewDatasetSample Sample);

    /// <summary>Immutable first receipt for a set of saved C3D reviews. No source, label or 2D history writes.</summary>
    public sealed record C3DReviewDatasetVersion(
        string VersionId, string Recipe, string Dsv2Id, string LabelBookSha256, string LabelBookContentSha256,
        IReadOnlyList<C3DReviewDatasetEntry> Entries)
    {
        private const string Prefix = "c3d-v1-";
        private const int MaximumReceiptBytes = 16 * 1024 * 1024;
        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private sealed record Receipt(C3DReviewDatasetVersion Version, string Sha256);

        [JsonIgnore] public int MissingCalibrationCount => Entries.Count(entry => entry.Sample.CalibrationSha256 == null);
        [JsonIgnore] public int UnassignedSplitCount => Entries.Count(entry => entry.Sample.Split == null);

        public static C3DReviewDatasetVersion Record(LabelingIntegrationReviewInbox inbox, string recipeName,
            string labelBookSha256, IReadOnlyList<C3DReviewedCapture> captures, string dsv2Id = null)
        {
            ArgumentNullException.ThrowIfNull(inbox);
            if (captures == null || captures.Count == 0)
                throw new InvalidDataException("A dataset version requires at least one saved C3D review.");

            string directory = IndustrialLabelBookService.GetRecipeDirectory(recipeName);
            IndustrialLabelBookRevision book = IndustrialLabelBookService.LoadPinned(directory, labelBookSha256);
            if (dsv2Id != null && !RecipeDatasetVersionService.LoadHistory(directory).Any(snapshot =>
                snapshot.DatasetVersionId == dsv2Id && snapshot.DatasetPurpose == nameof(LabelingDatasetPurpose.Segmentation)
                && snapshot.ClassContractSha256 == book.ClassContractSha256))
                throw new InvalidDataException("The linked dsv2 history is missing or incompatible with the C3D class contract.");

            var entries = new List<C3DReviewDatasetEntry>();
            foreach (C3DReviewedCapture capture in captures.Distinct())
            {
                if (capture == null || capture.TransactionId == Guid.Empty || !IsSha256(capture.ExpectedReviewSha256)
                    || (capture.CalibrationSha256 != null && !IsSha256(capture.CalibrationSha256))
                    || capture.Split is not (null or "train" or "valid" or "test"))
                    throw new InvalidDataException("Invalid C3D review, calibration reference or split.");

                C3DReviewCandidate candidate = inbox.ReadC3D(capture.TransactionId);
                C3DReviewSourceIdentity source = C3DReviewSourceIdentity.From(candidate, recipeName);
                C3DReviewRevisionFile file = C3DReviewRevisionStore.ReadLatest(
                    inbox.Configuration.WorkspaceRoot, source, candidate.Source, book);
                if (file == null || !file.Sha256.Equals(capture.ExpectedReviewSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The requested C3D review is missing or no longer current.");

                YoloDatasetIndustrialIdentity id = candidate.IndustrialIdentity;
                var grid = FingerprintGrid(candidate.Source);
                var sample = new C3DReviewDatasetSample(id.LotId, id.SpecimenId, id.PartId, id.CaptureId,
                    source.Width, source.Height, source.FrameId, source.CoordinateConvention, source.Unit,
                    source.OriginX == 0 ? 0 : source.OriginX, source.OriginY == 0 ? 0 : source.OriginY,
                    source.ColumnPitch, source.RowPitch, grid.Heights, grid.Validity, file.Review.Defect.Code,
                    Digest(file.Review.Cells), capture.CalibrationSha256?.ToUpperInvariant(), capture.Split);
                entries.Add(new C3DReviewDatasetEntry(capture.TransactionId, file.Sha256, source.SourceSha256, sample));
            }

            var ordered = CanonicalEntries(entries);
            string bookContent = Digest(book.Classes);
            string versionId = ComputeId(recipeName, dsv2Id, bookContent, ordered);
            var version = new C3DReviewDatasetVersion(versionId, recipeName, dsv2Id, book.RevisionSha256, bookContent, ordered);
            string path = ReceiptPath(inbox, versionId);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Receipt(version, Digest(version)), JsonOptions);
            if (bytes.Length > MaximumReceiptBytes)
                throw new InvalidDataException("The C3D dataset version exceeds the receipt size limit.");
            if (File.Exists(path))
                return Load(inbox, versionId);
            try
            {
                AnnotationFilePersistence.WriteAtomically(path, temporary => File.WriteAllBytes(temporary, bytes), overwriteExisting: false);
                return version;
            }
            catch (IOException error) when ((error.HResult == unchecked((int)0x80070050) || error.HResult == unchecked((int)0x800700B7)) && File.Exists(path))
            {
                return Load(inbox, versionId);
            }
        }

        /// <summary>Verify the historical receipt independently of the current inbox transactions or recipe.</summary>
        public static C3DReviewDatasetVersion Load(LabelingIntegrationReviewInbox inbox, string versionId)
        {
            ArgumentNullException.ThrowIfNull(inbox);
            if (versionId == null || !versionId.StartsWith(Prefix, StringComparison.Ordinal) || !IsSha256(versionId[Prefix.Length..]))
                throw new InvalidDataException("Invalid C3D dataset version identifier.");

            byte[] bytes = LabelingIntegrationFileSnapshot.Read(ReceiptPath(inbox, versionId), MaximumReceiptBytes).GetBytes();
            Receipt receipt = JsonSerializer.Deserialize<Receipt>(bytes, JsonOptions);
            C3DReviewDatasetVersion version = receipt?.Version;
            if (version?.VersionId != versionId || version.Entries == null || version.Entries.Count == 0
                || version.Entries.Any(entry => entry?.Sample == null) || receipt.Sha256 != Digest(version)
                || !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt, JsonOptions))
                || !version.Entries.SequenceEqual(CanonicalEntries(version.Entries))
                || versionId != ComputeId(version.Recipe, version.Dsv2Id, version.LabelBookContentSha256, version.Entries))
                throw new InvalidDataException("The C3D dataset receipt failed its integrity or version check.");
            return version;
        }

        internal static C3DReviewDatasetEntry[] CanonicalEntries(IEnumerable<C3DReviewDatasetEntry> entries)
        {
            var result = new List<C3DReviewDatasetEntry>();
            foreach (C3DReviewDatasetEntry entry in entries.OrderBy(x => x.Sample.LotId, StringComparer.Ordinal)
                .ThenBy(x => x.Sample.SpecimenId, StringComparer.Ordinal).ThenBy(x => x.Sample.PartId, StringComparer.Ordinal)
                .ThenBy(x => x.Sample.CaptureId, StringComparer.Ordinal).ThenBy(x => x.TransactionId))
            {
                C3DReviewDatasetSample sample = entry.Sample;
                C3DReviewDatasetSample previous = result.LastOrDefault()?.Sample;
                if (previous != null && previous.LotId == sample.LotId && previous.SpecimenId == sample.SpecimenId
                    && previous.PartId == sample.PartId && previous.CaptureId == sample.CaptureId)
                {
                    if (previous != sample)
                        throw new InvalidDataException("One industrial capture has conflicting C3D reviews or assignments.");
                    continue;
                }
                result.Add(entry);
            }

            // Keep unassigned captures in A10's graph: they can connect two otherwise separate lots.
            var assignments = result.Select(x => x.Sample).ToDictionary(sample => new YoloDatasetSplitImage
            {
                GroupKeys = new[] { "lot:" + sample.LotId, sample.GridKey }
            }, sample => sample.Split);
            foreach (var group in YoloDatasetSplitService.BuildConnectedGroups(assignments.Keys, null))
            {
                if (group.Select(image => assignments[image]).Where(split => split != null).Distinct().Count() > 1)
                    throw new InvalidDataException("A connected C3D lot or identical grid cannot span dataset splits.");
            }
            return result.ToArray();
        }

        // v1 hashes valid float32 values in row-major order and their positions separately (low bit first).
        internal static (string Heights, string Validity) FingerprintGrid(C3DHeightGridInput grid)
        {
            var mask = new byte[(grid.SampleCount + 7) / 8];
            using var heights = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[4096];
            int used = 0;
            for (int i = 0; i < grid.SampleCount; i++)
            {
                if (!grid.IsValidAtIndex(i))
                    continue;
                mask[i / 8] |= (byte)(1 << (i % 8));
                BinaryPrimitives.WriteSingleLittleEndian(buffer[used..], grid.GetSample(i / grid.Width, i % grid.Width));
                used += sizeof(float);
                if (used == buffer.Length)
                {
                    heights.AppendData(buffer);
                    used = 0;
                }
            }
            heights.AppendData(buffer[..used]);
            return (Convert.ToHexString(heights.GetHashAndReset()), Convert.ToHexString(SHA256.HashData(mask)));
        }

        internal static string ComputeId(string recipe, string dsv2Id, string bookContent, IReadOnlyList<C3DReviewDatasetEntry> entries) =>
            Prefix + Digest(new { schema = Prefix, recipe, dsv2Id, bookContent, samples = entries.Select(entry => entry.Sample) }).ToLowerInvariant();

        private static string ReceiptPath(LabelingIntegrationReviewInbox inbox, string versionId) =>
            LabelingIntegrationExchange.RequireContainedPath(inbox.Configuration.WorkspaceRoot, $"c3d-reviews/dataset.versions/{versionId}.json");

        private static bool IsSha256(string value) => value?.Length == 64 && value.All(Uri.IsHexDigit);

        private static string Digest<T>(T value) =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions)));
    }
}
