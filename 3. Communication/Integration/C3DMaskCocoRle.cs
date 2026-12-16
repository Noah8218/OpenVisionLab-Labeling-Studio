using MvcVisionSystem.Yolo;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MvcVisionSystem._3._Communication.Integration
{
    public sealed record C3DMaskCocoRleResult(string Path, string Sha256, int AnnotationCount)
    {
        public IReadOnlyList<string> Limitations => C3DMaskCocoRle.Limitations;
    }

    /// <summary>Export saved C3D instance masks as COCO uncompressed RLE on the original grid.</summary>
    public static class C3DMaskCocoRle
    {
        private const int ImageId = 1;
        private const ulong AnnotationIdMask = (1UL << 52) - 1;
        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

        public static IReadOnlyList<string> Limitations { get; } = Array.AsReadOnly(new[]
        {
            "openvisionlab_c3d is a nonstandard extension for source grid registration, fingerprints, Label Book identity, and C3D instance and parent IDs.",
            "Source height samples, per-cell sensor validity, and cell review decisions remain in the original C3D data. Ignore and defer decisions block export.",
            "The caller supplies a same-grid image file name. The export does not create or validate the referenced image."
        });

        public static C3DMaskCocoRleResult Export(LabelingIntegrationReviewInbox inbox, Guid transactionId, string layerSha256,
            string imageFileName, string outputPath, C3DGridReview gridReview = null)
        {
            string path = GetOutputPath(outputPath);
            var (document, annotationCount) = Prepare(inbox, transactionId, layerSha256, imageFileName, gridReview);
            AnnotationFilePersistence.WriteAtomically(path, temporary =>
            {
                document.WriteNew(temporary);
                RequireMatch(document, temporary);
            }, overwriteExisting: false);
            return new C3DMaskCocoRleResult(path, document.Sha256, annotationCount);
        }

        /// <summary>Verify an export from this writer against its pinned, current saved C3D inputs.</summary>
        public static C3DMaskCocoRleResult Verify(LabelingIntegrationReviewInbox inbox, Guid transactionId, string layerSha256,
            string imageFileName, string outputPath, C3DGridReview gridReview = null)
        {
            string path = GetOutputPath(outputPath);
            var (document, annotationCount) = Prepare(inbox, transactionId, layerSha256, imageFileName, gridReview);
            RequireMatch(document, path);
            return new C3DMaskCocoRleResult(path, document.Sha256, annotationCount);
        }

        private static string GetOutputPath(string outputPath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
            return Path.GetFullPath(outputPath);
        }

        private static (LabelingIntegrationFileSnapshot Document, int AnnotationCount) Prepare(LabelingIntegrationReviewInbox inbox,
            Guid transactionId, string layerSha256, string imageFileName, C3DGridReview gridReview)
        {
            if (string.IsNullOrWhiteSpace(imageFileName) || imageFileName != imageFileName.Trim() || imageFileName.EndsWith('.')
                || imageFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("COCO export requires the image file name without a directory.");

            C3DMaskExportPreview preview = C3DMaskExportPreflight.Preview(inbox, transactionId, layerSha256, gridReview);
            if (preview.GridReviewCounts is { } reviewCounts && (reviewCounts.Ignored != 0 || reviewCounts.Deferred != 0))
                throw new InvalidDataException($"COCO mask export cannot represent ignored ({reviewCounts.Ignored}) or deferred ({reviewCounts.Deferred}) cells.");

            int width = preview.Source.Width, height = preview.Source.Height;
            var annotationIds = new HashSet<long>();
            var annotations = preview.Instances.Select(instance =>
            {
                long id = GetAnnotationId(transactionId, instance.Id);
                if (!annotationIds.Add(id))
                    throw new InvalidDataException("The C3D mask IDs produce a duplicate COCO annotation ID.");

                var (counts, bbox) = EncodeMask(instance.Cells, width, height);
                return new
                {
                    id,
                    image_id = ImageId,
                    category_id = instance.Class.CocoCategoryId,
                    segmentation = new { size = new[] { height, width }, counts },
                    area = instance.Cells.Count,
                    bbox,
                    iscrowd = 0
                };
            }).ToArray();

            var document = new
            {
                images = new[] { new { id = ImageId, file_name = imageFileName, width, height } },
                annotations,
                categories = preview.Classes.Select(item => new { id = item.CocoCategoryId, item.Name }).ToArray(),
                openvisionlab_c3d = new
                {
                    schema_version = 1,
                    source_grid = preview.Source,
                    preview.ReviewSha256,
                    preview.LabelBookSha256,
                    preview.LayerSha256,
                    classes = preview.Classes.Select(item => new
                    {
                        category_id = item.CocoCategoryId,
                        item.ClassIndex,
                        item.Code,
                        item.Kind,
                        item.IsArchived
                    }).ToArray(),
                    instances = preview.Instances.Select((item, index) => new
                    {
                        annotation_id = annotations[index].id,
                        source_id = item.Id,
                        parent_ids = item.ParentIds
                    }).ToArray(),
                    limitations = Limitations
                }
            };

            return (new LabelingIntegrationFileSnapshot(JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions)), annotations.Length);
        }

        private static void RequireMatch(LabelingIntegrationFileSnapshot expected, string path)
        {
            // The same pinned inputs produce canonical bytes, including provenance and all mask runs.
            if (new FileInfo(path).Length != expected.ByteLength
                || LabelingIntegrationFileSnapshot.Read(path, checked((int)expected.ByteLength)).Sha256 != expected.Sha256)
                throw new InvalidDataException("The COCO RLE file differs from the pinned C3D export.");
        }

        private static long GetAnnotationId(Guid transactionId, string instanceId)
        {
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{transactionId:D}/{instanceId}"));
            // Keep IDs positive and precisely representable by JSON consumers using IEEE 754 numbers.
            return (long)(BinaryPrimitives.ReadUInt64BigEndian(digest) & AnnotationIdMask) + 1;
        }

        private static (int[] Counts, int[] Bbox) EncodeMask(IReadOnlyList<int> cells, int width, int height)
        {
            var positions = new int[cells.Count];
            int left = width, top = height, right = 0, bottom = 0;
            for (int i = 0; i < cells.Count; i++)
            {
                int x = cells[i] % width, y = cells[i] / width;
                positions[i] = x * height + y;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = Math.Max(bottom, y);
            }

            Array.Sort(positions);
            var runs = new List<int>();
            int end = 0, start = positions[0], previous = start;
            foreach (int position in positions.AsSpan(1))
            {
                if (position > previous + 1)
                {
                    runs.Add(start - end);
                    runs.Add(previous + 1 - start);
                    end = previous + 1;
                    start = position;
                }
                previous = position;
            }

            runs.Add(start - end);
            runs.Add(previous + 1 - start);
            int trailing = width * height - previous - 1;
            if (trailing > 0)
                runs.Add(trailing);

            return (runs.ToArray(), new[] { left, top, right - left + 1, bottom - top + 1 });
        }
    }
}
