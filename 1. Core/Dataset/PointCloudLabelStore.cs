using MvcVisionSystem.Yolo;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MvcVisionSystem
{
    internal sealed record PointCloudLabelSnapshot(int Revision, string Hash,
        IReadOnlyDictionary<uint, string> Labels, IReadOnlyDictionary<uint, string> PreviousLabels);

    internal static class PointCloudLabelStore
    {
        private const int MaximumRevisionBytes = 32 * 1024 * 1024;
        private const int MaximumRevisions = 10000;
        private static readonly object RecipeMismatchKey = new();
        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        private static readonly PointCloudLabelSnapshot Empty = new(0, "",
            ReadOnlyDictionary<uint, string>.Empty, ReadOnlyDictionary<uint, string>.Empty);

        private sealed record RevisionData(
            int Schema, int Revision, string ParentHash, string PathHash, string SourceHash, string GridHash,
            string Recipe, string[] Classes, uint[] PointIds, int[] ClassIndices);
        private sealed record RevisionFile(RevisionData Data, string Hash);

        internal static PointCloudLabelSnapshot Load(string path, PointCloudInput source, string recipe, IReadOnlyList<string> classes)
        {
            string fullPath = Path.GetFullPath(path);
            if (!HasDirectory(fullPath + ".labels"))
                return Empty;

            ValidateCatalog(source, recipe, classes);
            return ReadHistory(fullPath, source, recipe, classes, source.ComputeRowOrderIndependentSha256(), diagnoseRecipe: true);
        }

        internal static string MismatchedRecipe(Exception error) => error.Data[RecipeMismatchKey] as string;

        internal static PointCloudLabelSnapshot Save(
            string path, PointCloudInput source, string recipe, IReadOnlyList<string> classes,
            PointCloudLabelSnapshot previous, IReadOnlyDictionary<uint, string> labels, Func<bool> canCommit)
        {
            ValidateCatalog(source, recipe, classes);
            if (previous == null || labels == null || labels.Count > source.PointCount || canCommit == null)
                throw new InvalidDataException("Invalid point cloud label save request.");

            string fullPath = Path.GetFullPath(path);
            string directory = fullPath + ".labels";
            RequireRegularFile(fullPath);
            // Prevent replacement of the original between the byte check and publication.
            using var input = File.OpenRead(fullPath);
            if (input.Length != source.SourceBytes.Length || Convert.ToHexString(SHA256.HashData(input)) != source.SourceSha256)
                throw new InvalidDataException("The open point cloud has changed.");

            string gridHash = source.ComputeRowOrderIndependentSha256();
            var current = HasDirectory(directory) ? ReadHistory(fullPath, source, recipe, classes, gridHash) : Empty;
            if (previous.Revision != current.Revision || previous.Hash != current.Hash)
                throw new IOException("A newer point cloud label revision exists.");
            if (current.Revision == MaximumRevisions)
                throw new IOException("The point cloud revision limit has been reached.");

            string[] catalog = classes.ToArray();
            var indices = catalog.Select((name, index) => (name, index)).ToDictionary(item => item.name, item => item.index);
            uint[] ids = labels.Keys.Order().ToArray();
            int[] assignments = new int[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                if (labels[ids[i]] is not string name || !indices.TryGetValue(name, out assignments[i]))
                    throw new InvalidDataException("Unknown point cloud defect class.");
            }

            var data = new RevisionData(1, current.Revision + 1, current.Hash, PathHash(fullPath), source.SourceSha256,
                gridHash, recipe, catalog, ids, assignments);
            var file = new RevisionFile(data, Digest(data));
            var snapshot = Snapshot(file, source, current.Labels);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(file, Json);
            if (bytes.Length > MaximumRevisionBytes)
                throw new InvalidDataException("The point cloud label revision is too large.");

            string target = Path.Combine(directory, FileName(data.Revision));
            AnnotationFilePersistence.WriteAtomically(target, temporary =>
            {
                if (!HasDirectory(directory))
                    throw new IOException("The point cloud label directory disappeared.");
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    output.Write(bytes);
                if (!canCommit())
                    throw new IOException("The point cloud label session has changed.");
            }, overwriteExisting: false);
            return snapshot;
        }

        // Only archive import owns this private staging copy. The two permanent paths are identities, never I/O targets.
        internal static void RebindStagedHistory(
            string stagedPath, string originalPath, string destinationPath, string recipe, IReadOnlyList<string> classes)
        {
            if (!Path.IsPathFullyQualified(stagedPath) || !Path.IsPathFullyQualified(originalPath)
                || !Path.IsPathFullyQualified(destinationPath))
                throw new InvalidDataException("Point cloud archive paths must be absolute.");

            string staged = Path.GetFullPath(stagedPath);
            string original = Path.GetFullPath(originalPath);
            string destination = Path.GetFullPath(destinationPath);
            string directory = staged + ".labels";
            if (string.Equals(staged, original, StringComparison.OrdinalIgnoreCase)
                || string.Equals(staged, destination, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(staged) || !HasDirectory(directory))
                throw new InvalidDataException("A staged point cloud and its label directory are required.");

            RequireRegularFile(staged);
            using var lease = File.OpenRead(staged);
            var source = PointCloudInput.Read(staged);
            ValidateCatalog(source, recipe, classes);
            string gridHash = source.ComputeRowOrderIndependentSha256();

            // Validate the complete chain before changing any revision. Retain only hashes between passes.
            var hashes = new List<string>();
            ReadHistory(staged, source, recipe, classes, gridHash, identityPath: original, verifiedHashes: hashes);
            if (hashes.Count == 0)
                throw new InvalidDataException("The staged point cloud label history is empty.");

            string pathHash = PathHash(destination);
            string parent = Empty.Hash;
            for (int i = 0; i < hashes.Count; i++)
            {
                string entry = Path.Combine(directory, FileName(i + 1));
                var file = ReadRevision(entry);
                if (file.Hash != hashes[i])
                    throw new InvalidDataException("The staged point cloud label history changed during import.");

                var data = file.Data with { PathHash = pathHash, ParentHash = parent };
                parent = Digest(data);
                var rebound = new RevisionFile(data, parent);
                AnnotationFilePersistence.WriteAtomically(entry, temporary =>
                {
                    using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    JsonSerializer.Serialize(output, rebound, Json);
                });
            }

            var result = ReadHistory(staged, source, recipe, classes, gridHash, identityPath: destination);
            if (result.Revision != hashes.Count || result.Hash != parent)
                throw new InvalidDataException("The restored point cloud label history is incomplete.");
        }

        private static RevisionFile ReadRevision(string entry)
        {
            RequireRegularFile(entry);
            using var input = File.OpenRead(entry);
            if (input.Length is <= 0 or > MaximumRevisionBytes)
                throw new InvalidDataException("Invalid point cloud label file length.");
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            RevisionFile file;
            try { file = JsonSerializer.Deserialize<RevisionFile>(bytes, Json); }
            catch (JsonException error) { throw new InvalidDataException("Invalid point cloud label JSON.", error); }
            if (file?.Data == null || file.Hash != Digest(file.Data)
                || !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(file, Json)))
                throw new InvalidDataException("The point cloud revision, input or class list does not match.");
            return file;
        }

        private static PointCloudLabelSnapshot ReadHistory(
            string path, PointCloudInput source, string recipe, IReadOnlyList<string> classes, string gridHash,
            bool diagnoseRecipe = false, string identityPath = null, List<string> verifiedHashes = null)
        {
            string storedRecipe = diagnoseRecipe ? null : recipe;
            string pathHash = PathHash(identityPath ?? path);
            var current = Empty;
            var paths = Directory.EnumerateFileSystemEntries(path + ".labels", "*.json")
                .Take(MaximumRevisions + 1).Order(StringComparer.Ordinal).ToArray();
            if (paths.Length > MaximumRevisions)
                throw new InvalidDataException("Too many point cloud label revisions.");

            foreach (string entry in paths)
            {
                int revision = current.Revision + 1;
                if (Path.GetFileName(entry) != FileName(revision))
                    throw new InvalidDataException("Missing or unexpected point cloud label revision.");

                var file = ReadRevision(entry);
                var data = file.Data;
                if (data.Schema != 1 || data.Revision != revision || data.ParentHash != current.Hash
                    || data.PathHash != pathHash || data.GridHash != gridHash || data.SourceHash?.Length != 64
                    || !data.SourceHash.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(data.Recipe)
                    || (storedRecipe != null && data.Recipe != storedRecipe) || data.Classes == null
                    || !data.Classes.SequenceEqual(classes))
                    throw new InvalidDataException("The point cloud revision, input or class list does not match.");
                current = Snapshot(file, source, current.Labels);
                verifiedHashes?.Add(file.Hash);
                storedRecipe ??= data.Recipe;
            }
            // A damaged successor takes precedence over a name mismatch in the first revision.
            if (storedRecipe != null && storedRecipe != recipe)
            {
                var error = new InvalidDataException("The point cloud labels belong to another recipe.");
                error.Data[RecipeMismatchKey] = storedRecipe;
                throw error;
            }
            return current;
        }

        private static PointCloudLabelSnapshot Snapshot(RevisionFile file, PointCloudInput source,
            IReadOnlyDictionary<uint, string> previousLabels)
        {
            var data = file.Data;
            if (data.PointIds == null || data.PointIds.Length > source.PointCount || data.ClassIndices?.Length != data.PointIds.Length)
                throw new InvalidDataException("Invalid point cloud label count.");

            var labels = new Dictionary<uint, string>(data.PointIds.Length);
            for (int i = 0; i < data.PointIds.Length; i++)
            {
                uint id = data.PointIds[i];
                int index = data.ClassIndices[i];
                if ((i > 0 && data.PointIds[i - 1] >= id) || !source.ContainsPointId(id) || (uint)index >= data.Classes.Length)
                    throw new InvalidDataException("Invalid point ID or defect class index.");
                labels.Add(id, data.Classes[index]);
            }
            return new PointCloudLabelSnapshot(data.Revision, file.Hash, new ReadOnlyDictionary<uint, string>(labels), previousLabels);
        }

        private static void ValidateCatalog(PointCloudInput source, string recipe, IReadOnlyList<string> classes)
        {
            if (!source.HasStablePointIds || string.IsNullOrWhiteSpace(recipe) || classes == null || classes.Count == 0
                || classes.Any(string.IsNullOrWhiteSpace) || classes.Distinct(StringComparer.Ordinal).Count() != classes.Count)
                throw new InvalidDataException("Point labels require point IDs, a recipe and unique defect classes.");
        }

        private static string FileName(int revision) => revision.ToString("D8", CultureInfo.InvariantCulture) + ".json";
        private static string Digest(RevisionData data) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data, Json)));
        private static string PathHash(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));

        private static bool HasDirectory(string path)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                throw new InvalidDataException("A regular point label directory is required.");
            return true;
        }

        private static void RequireRegularFile(string path)
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new InvalidDataException("A regular point cloud file is required.");
        }
    }
}
