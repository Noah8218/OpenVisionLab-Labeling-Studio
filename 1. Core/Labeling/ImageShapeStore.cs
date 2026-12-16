using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace MvcVisionSystem._1._Core
{
    internal sealed record ImageShapeSnapshot(
        string ImagePath, string ImageSha256, Size ImageSize, IReadOnlyList<(string Name, bool IsArchived)> Classes,
        int Revision, string Hash, IReadOnlyList<OrientedBoxAnnotation> Boxes, IReadOnlyList<LandmarkAnnotation> Landmarks);

    /// <summary>One explicit-save sidecar. Source pixels and ordinary detection/segmentation files are never written.</summary>
    internal static class ImageShapeStore
    {
        private const int MaximumBytes = 32 * 1024 * 1024;
        private static readonly JsonSerializerOptions Json = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

        private sealed record ClassEntry(string Name, bool IsArchived);
        private sealed record Document(int Schema, int Revision, string ImageSha256, int Width, int Height,
            ClassEntry[] Classes, JsonElement[] Boxes, JsonElement[] Landmarks);
        private sealed record Envelope(Document Data, string Checksum);

        internal static ImageShapeSnapshot Load(string imagePath, Size imageSize,
            IReadOnlyList<(string Name, bool IsArchived)> classes, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);
            ArgumentNullException.ThrowIfNull(classes);
            string source = Path.GetFullPath(imagePath);
            var roster = Array.AsReadOnly(classes.ToArray());
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in roster)
                if (string.IsNullOrWhiteSpace(item.Name) || !names.Add(ClassCatalogService.NormalizeClassName(item.Name)))
                    throw new InvalidDataException("A shape catalog needs unambiguous class names in original index order.");

            using var input = OpenSource(source);
            string hash = HashingService.ComputeStreamSha256(input);
            cancellationToken.ThrowIfCancellationRequested();
            input.Position = 0;
            ValidateDimensions(input, imageSize);

            var empty = new ImageShapeSnapshot(source, hash, imageSize, roster, 0, string.Empty,
                Array.Empty<OrientedBoxAnnotation>(), Array.Empty<LandmarkAnnotation>());
            string path = source + ".shapes.json";
            cancellationToken.ThrowIfCancellationRequested();
            if (!Exists(path)) return empty;
            using var stream = File.OpenRead(path);
            ValidateLength(stream.Length);
            byte[] bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var file = JsonSerializer.Deserialize<Envelope>(bytes, Json);
                var data = file?.Data;
                if (data == null || data.Schema != 1 || data.Revision < 1 || data.ImageSha256 != hash
                    || data.Width != imageSize.Width || data.Height != imageSize.Height || data.Classes == null
                    || !data.Classes.SequenceEqual(Catalog(empty)) || data.Boxes == null || data.Landmarks == null
                    || file.Checksum != Checksum(data) || !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(file, Json)))
                    throw new InvalidDataException("The shape revision, image, class roster or checksum does not match.");

                var boxes = new OrientedBoxAnnotation[data.Boxes.Length];
                var landmarks = new LandmarkAnnotation[data.Landmarks.Length];
                for (int i = 0; i < boxes.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string raw = data.Boxes[i].GetRawText();
                    boxes[i] = OrientedBoxAnnotation.FromJson(raw, imageSize);
                    if (boxes[i].ToJson() != raw) throw new InvalidDataException("Noncanonical oriented box.");
                }
                for (int i = 0; i < landmarks.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string raw = data.Landmarks[i].GetRawText();
                    landmarks[i] = LandmarkAnnotation.FromJson(raw);
                    if (landmarks[i].ToJson() != raw) throw new InvalidDataException("Noncanonical landmark.");
                }

                ValidateObjects(empty, boxes, landmarks, cancellationToken);
                return empty with
                {
                    Revision = data.Revision,
                    Hash = Convert.ToHexString(SHA256.HashData(bytes)),
                    Boxes = Array.AsReadOnly(boxes),
                    Landmarks = Array.AsReadOnly(landmarks)
                };
            }
            catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException)
            {
                throw new InvalidDataException("The image shape document contains invalid geometry or JSON.", error);
            }
        }

        internal static ImageShapeSnapshot Save(ImageShapeSnapshot previous, IReadOnlyList<OrientedBoxAnnotation> boxes,
            IReadOnlyList<LandmarkAnnotation> landmarks, Func<bool> canCommit, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(previous);
            ArgumentNullException.ThrowIfNull(boxes);
            ArgumentNullException.ThrowIfNull(landmarks);
            ArgumentNullException.ThrowIfNull(canCommit);
            if (previous.Revision < 0 || previous.Revision == int.MaxValue)
                throw new InvalidDataException("The image shape revision cannot advance.");

            var boxSnapshot = Array.AsReadOnly(boxes.ToArray());
            var landmarkSnapshot = Array.AsReadOnly(landmarks.ToArray());
            ValidateObjects(previous, boxSnapshot, landmarkSnapshot, cancellationToken);
            var data = new Document(1, previous.Revision + 1, previous.ImageSha256, previous.ImageSize.Width,
                previous.ImageSize.Height, Catalog(previous), boxSnapshot.Select(box => Element(box.ToJson())).ToArray(),
                landmarkSnapshot.Select(mark => Element(mark.ToJson())).ToArray());
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(data, Checksum(data)), Json);
            ValidateLength(bytes.Length);
            var result = previous with
            {
                Revision = data.Revision,
                Hash = Convert.ToHexString(SHA256.HashData(bytes)),
                Boxes = boxSnapshot,
                Landmarks = landmarkSnapshot
            };

            cancellationToken.ThrowIfCancellationRequested();
            using var input = OpenSource(previous.ImagePath);
            if (HashingService.ComputeStreamSha256(input) != previous.ImageSha256)
                throw new IOException("The source image changed after opening.");

            string path = previous.ImagePath + ".shapes.json";
            // Only a writer creates the exclusive sibling lease. A second process cannot publish from the same revision.
            using var lease = new FileStream(path + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            VerifyCurrent(path, previous);
            AnnotationFilePersistence.WriteAtomically(path, temporary =>
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    output.Write(bytes);
                cancellationToken.ThrowIfCancellationRequested();
                if (!canCommit()) throw new IOException("The active image or class roster changed before saving.");
                VerifyCurrent(path, previous);
                cancellationToken.ThrowIfCancellationRequested();
            }, overwriteExisting: previous.Revision != 0);
            return result;
        }

        private static void ValidateObjects(ImageShapeSnapshot snapshot, IReadOnlyList<OrientedBoxAnnotation> boxes,
            IReadOnlyList<LandmarkAnnotation> landmarks, CancellationToken token)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            void Register(string id, int index)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                    throw new InvalidDataException("Shape IDs must be unique across boxes and landmarks.");
                if ((uint)index >= (uint)snapshot.Classes.Count || snapshot.Classes[index].IsArchived)
                    throw new InvalidDataException("A shape must refer to an active class by original index.");
            }

            foreach (var box in boxes)
            {
                if (box == null) throw new InvalidDataException("An oriented box is missing.");
                Register(box.Id, box.ClassIndex);
                // A box does not carry its original image size. Check it against this image, not its creation canvas.
                try { _ = box.MoveTo(box.Center, snapshot.ImageSize); }
                catch (ArgumentException error) { throw new InvalidDataException("An oriented box is outside the source image.", error); }
            }
            foreach (var mark in landmarks)
            {
                if (mark == null || mark.ImageSize != snapshot.ImageSize)
                    throw new InvalidDataException("Landmark image dimensions do not match the source.");
                Register(mark.Id, mark.ClassIndex);
            }
        }

        private static void ValidateDimensions(Stream input, Size expected)
        {
            try
            {
                // Inspect metadata on the pinned stream without allocating a second full-resolution bitmap.
                using var image = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: false);
                var format = image.RawFormat.Guid;
                if (image.Size != expected || (format != ImageFormat.Png.Guid && format != ImageFormat.Jpeg.Guid
                    && format != ImageFormat.Bmp.Guid && format != ImageFormat.Tiff.Guid))
                    throw new InvalidDataException("Unsupported source image or different image dimensions.");
            }
            catch (Exception error) when (error is ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
            {
                throw new InvalidDataException("Cannot read the source image dimensions.", error);
            }
        }

        private static FileStream OpenSource(string path)
        {
            if (!Exists(path)) throw new FileNotFoundException("The source image is missing.", path);
            return File.OpenRead(path);
        }

        private static bool Exists(string path)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { return false; }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("A regular file is required for image shapes.");
            return true;
        }

        private static void VerifyCurrent(string path, ImageShapeSnapshot previous)
        {
            if (Exists(path) != (previous.Revision > 0))
                throw new IOException("The image shape file was created or removed after opening.");
            if (previous.Revision == 0) return;
            using var stream = File.OpenRead(path);
            ValidateLength(stream.Length);
            if (HashingService.ComputeStreamSha256(stream) != previous.Hash)
                throw new IOException("The image shape file changed after opening.");
        }

        private static void ValidateLength(long length)
        {
            if (length <= 0 || length > MaximumBytes)
                throw new InvalidDataException("The image shape file is empty or beyond the supported size.");
        }

        private static ClassEntry[] Catalog(ImageShapeSnapshot snapshot) =>
            snapshot.Classes.Select(c => new ClassEntry(c.Name, c.IsArchived)).ToArray();

        private static JsonElement Element(string json) => JsonSerializer.Deserialize<JsonElement>(json);
        private static string Checksum(Document data) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data, Json)));
    }
}
