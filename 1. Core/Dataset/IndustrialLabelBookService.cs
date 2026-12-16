using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MvcVisionSystem.Yolo;

namespace MvcVisionSystem
{
    public sealed record IndustrialLabelBookClass(
        int ClassIndex, string Code, string Name, string Kind, string Cause, string Severity, string BoundaryRule, bool IsArchived);

    public sealed record IndustrialLabelBookMapping(
        string SourceRevisionSha256, string SourceCode, string TargetRevisionSha256, string TargetCode);

    public sealed record IndustrialLabelBookConversionRow(
        IndustrialLabelBookClass Source, IndustrialLabelBookClass Target, string PendingReason);

    public sealed record IndustrialLabelBookConversionPlan(
        string SourceRevisionSha256,
        string TargetRevisionSha256,
        IReadOnlyList<IndustrialLabelBookConversionRow> Rows,
        IReadOnlyList<string> MappingErrors)
    {
        public bool IsReady => MappingErrors.Count == 0 && Rows.All(row => row.Target != null);
    }

    internal sealed record IndustrialLabelBookRevision(
        byte[] Bytes, string RevisionSha256, string ClassContractSha256, IReadOnlyList<IndustrialLabelBookClass> Classes);

    public static class IndustrialLabelBookService
    {
        public const string FileName = "dataset.label-book.json";
        public const string HistoryDirectoryName = "dataset.label-books";

        private const int MaxBookBytes = 4 * 1024 * 1024;
        private static readonly UTF8Encoding strictUtf8 = new UTF8Encoding(false, true);

        public static IndustrialLabelBookClass LoadPinnedClass(string recipeName, string revisionSha256, int classIndex)
        {
            IndustrialLabelBookRevision book = LoadPinned(GetRecipeDirectory(recipeName), revisionSha256);
            if (classIndex < 0 || classIndex >= book.Classes.Count)
            {
                throw new IOException($"Class index {classIndex} is outside label book revision {book.RevisionSha256}.");
            }

            return book.Classes[classIndex];
        }

        public static IndustrialLabelBookConversionPlan BuildConversionPlan(
            string recipeName,
            string sourceRevisionSha256,
            string targetRevisionSha256,
            IReadOnlyList<IndustrialLabelBookMapping> mappings = null)
        {
            string recipeDirectory = GetRecipeDirectory(recipeName);
            IndustrialLabelBookRevision source = LoadPinned(recipeDirectory, sourceRevisionSha256);
            IndustrialLabelBookRevision target = string.Equals(sourceRevisionSha256, targetRevisionSha256, StringComparison.OrdinalIgnoreCase)
                ? source
                : LoadPinned(recipeDirectory, targetRevisionSha256);
            var sourceCodes = source.Classes.Select(item => item.Code).ToHashSet(StringComparer.Ordinal);
            var targetClasses = target.Classes.ToDictionary(item => item.Code, StringComparer.Ordinal);
            var mappingGroups = new Dictionary<string, List<IndustrialLabelBookMapping>>(StringComparer.Ordinal);
            var errors = new List<string>();
            foreach (IndustrialLabelBookMapping mapping in mappings ?? Array.Empty<IndustrialLabelBookMapping>())
            {
                if (mapping?.SourceCode == null || !sourceCodes.Contains(mapping.SourceCode))
                {
                    errors.Add($"Mapping source code '{mapping?.SourceCode}' is missing from the source revision.");
                    continue;
                }

                if (!mappingGroups.TryGetValue(mapping.SourceCode, out List<IndustrialLabelBookMapping> group))
                {
                    group = new List<IndustrialLabelBookMapping>();
                    mappingGroups.Add(mapping.SourceCode, group);
                }

                group.Add(mapping);
            }

            var rows = new List<IndustrialLabelBookConversionRow>(source.Classes.Count);
            foreach (IndustrialLabelBookClass oldClass in source.Classes)
            {
                if (!mappingGroups.TryGetValue(oldClass.Code, out List<IndustrialLabelBookMapping> group))
                {
                    targetClasses.TryGetValue(oldClass.Code, out IndustrialLabelBookClass sameCode);
                    bool unchanged = sameCode != null && !sameCode.IsArchived
                        && sameCode == (oldClass with { ClassIndex = sameCode.ClassIndex });
                    rows.Add(unchanged
                        ? new IndustrialLabelBookConversionRow(oldClass, sameCode, null)
                        : new IndustrialLabelBookConversionRow(oldClass, null, "Changed or retired class requires an explicit mapping."));
                    continue;
                }

                if (group.Count != 1)
                {
                    rows.Add(new IndustrialLabelBookConversionRow(oldClass, null, "Multiple mappings for the source code."));
                    continue;
                }

                IndustrialLabelBookMapping mapping = group[0];
                string pendingReason = null;
                IndustrialLabelBookClass mappedClass = null;
                if (!string.Equals(mapping.SourceRevisionSha256, source.RevisionSha256, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(mapping.TargetRevisionSha256, target.RevisionSha256, StringComparison.OrdinalIgnoreCase))
                {
                    pendingReason = "Mapping revisions do not match the requested source and target.";
                }
                else if (mapping.TargetCode == null || !targetClasses.TryGetValue(mapping.TargetCode, out mappedClass))
                {
                    pendingReason = "Mapped target code is missing from the target revision.";
                }
                else if (mappedClass.IsArchived)
                {
                    pendingReason = "Mapped target class is archived.";
                }

                rows.Add(new IndustrialLabelBookConversionRow(oldClass, pendingReason == null ? mappedClass : null, pendingReason));
            }

            return new IndustrialLabelBookConversionPlan(source.RevisionSha256, target.RevisionSha256, rows.AsReadOnly(), errors.AsReadOnly());
        }

        internal static string GetRecipeDirectory(string recipeName)
        {
            if (!ProjectRecipeService.IsValidRecipeName(recipeName)
                || recipeName.EndsWith('.') || recipeName.EndsWith(' '))
            {
                throw new IOException("An industrial label book requires a valid recipe directory name.");
            }

            return Path.GetFullPath(Path.Combine(ProjectRecipeService.GetRecipeRootDirectory(), recipeName));
        }

        internal static IndustrialLabelBookRevision CaptureCurrent(string recipeDirectory, LabelingProjectData data)
        {
            string path = Path.Combine(recipeDirectory, FileName);
            if (!GetSafePathAttributes(path, isDirectory: false))
            {
                return null;
            }

            GetSafePathAttributes(recipeDirectory, isDirectory: true);
            IndustrialLabelBookRevision book = Parse(path, ReadBookBytes(path));
            IReadOnlyList<LabelClass> liveClasses = data?.ClassNamedList;
            if (book.Classes.Count != (liveClasses?.Count ?? 0))
            {
                throw new IOException($"Industrial label book '{path}' class count does not match the recipe's canonical class list.");
            }

            for (int index = 0; index < liveClasses.Count; index++)
            {
                IndustrialLabelBookClass item = book.Classes[index];
                LabelClass liveClass = liveClasses[index];
                if (liveClass == null || item.Name != liveClass.Text || item.IsArchived != liveClass.IsArchived)
                {
                    throw new IOException($"Industrial label book '{path}' class index {index} does not match the recipe's name and archived flag.");
                }
            }

            return book;
        }

        internal static void Pin(string recipeDirectory, IndustrialLabelBookRevision book)
        {
            string path = GetPinnedPath(recipeDirectory, book.RevisionSha256);
            if (!GetSafePathAttributes(path, isDirectory: false))
            {
                try
                {
                    AnnotationFilePersistence.WriteAtomically(path, temporaryPath => File.WriteAllBytes(temporaryPath, book.Bytes), overwriteExisting: false);
                    return;
                }
                catch (IOException error) when ((error.HResult == unchecked((int)0x80070050) || error.HResult == unchecked((int)0x800700B7))
                    && GetSafePathAttributes(path, isDirectory: false))
                {
                    // A matching file may have been pinned by another process while saving.
                }
            }

            if (!book.Bytes.AsSpan().SequenceEqual(ReadBookBytes(path)))
            {
                throw new IOException($"Pinned industrial label book '{path}' differs from the validated revision.");
            }
        }

        internal static IndustrialLabelBookRevision LoadPinned(string recipeDirectory, string revisionSha256)
        {
            string path = GetPinnedPath(recipeDirectory, revisionSha256);
            if (!GetSafePathAttributes(path, isDirectory: false))
            {
                throw new IOException($"Pinned industrial label book '{path}' is missing.");
            }

            byte[] bytes = ReadBookBytes(path);
            string actualSha256 = ComputeRevisionSha256(bytes);
            if (!string.Equals(actualSha256, revisionSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"Pinned industrial label book '{path}' does not match revision {revisionSha256}.");
            }

            return Parse(path, bytes, actualSha256);
        }

        private static string GetPinnedPath(string recipeDirectory, string revisionSha256)
        {
            if (revisionSha256?.Length != 64 || !revisionSha256.All(Uri.IsHexDigit))
            {
                throw new IOException("An industrial label book revision must be a 64-digit SHA-256 value.");
            }

            GetSafePathAttributes(recipeDirectory, isDirectory: true);
            string historyDirectory = Path.Combine(recipeDirectory, HistoryDirectoryName);
            GetSafePathAttributes(historyDirectory, isDirectory: true);
            return Path.Combine(historyDirectory, revisionSha256.ToLowerInvariant() + ".json");
        }

        private static bool GetSafePathAttributes(string path, bool isDirectory)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0 || ((attributes & FileAttributes.Directory) != 0) != isDirectory)
            {
                throw new IOException($"Industrial label book path '{path}' has an unsupported file or directory type.");
            }

            return true;
        }

        private static byte[] ReadBookBytes(string path)
        {
            using FileStream input = File.OpenRead(path);
            if (input.Length > MaxBookBytes)
            {
                throw new IOException($"Industrial label book '{path}' exceeds the 4 MiB size limit.");
            }

            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1)
            {
                throw new IOException($"Industrial label book '{path}' changed while reading.");
            }

            return bytes;
        }

        private static IndustrialLabelBookRevision Parse(string path, byte[] bytes, string revisionSha256 = null)
        {
            try
            {
                string text = strictUtf8.GetString(bytes);
                using JsonDocument document = JsonDocument.Parse(text.StartsWith('\uFEFF') ? text.Substring(1) : text);
                JsonElement root = document.RootElement;
                ValidateProperties(root, "schemaVersion", "classes");
                if (!root.TryGetProperty("schemaVersion", out JsonElement version)
                    || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int schemaVersion) || schemaVersion != 1)
                {
                    throw new IOException("schemaVersion must be 1.");
                }

                if (!root.TryGetProperty("classes", out JsonElement entries)
                    || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() == 0)
                {
                    throw new IOException("classes must be a nonempty array.");
                }

                var classes = new List<IndustrialLabelBookClass>();
                var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonElement entry in entries.EnumerateArray())
                {
                    try
                    {
                        ValidateProperties(entry, "code", "name", "kind", "cause", "severity", "boundaryRule", "isArchived");
                        string code = RequireString(entry, "code");
                        string name = RequireString(entry, "name");
                        string kind = RequireString(entry, "kind");
                        if (code != code.Trim() || code.Any(char.IsControl))
                        {
                            throw new IOException("code must have no leading or trailing whitespace or control characters.");
                        }
                        if (!codes.Add(code))
                        {
                            throw new IOException($"Duplicate class code '{code}'.");
                        }
                        if (!names.Add(name))
                        {
                            throw new IOException($"Duplicate class name '{name}'.");
                        }
                        if (kind != "part" && kind != "defect")
                        {
                            throw new IOException("kind must be 'part' or 'defect'.");
                        }
                        if (!entry.TryGetProperty("isArchived", out JsonElement archived)
                            || (archived.ValueKind != JsonValueKind.True && archived.ValueKind != JsonValueKind.False))
                        {
                            throw new IOException("isArchived must be a boolean.");
                        }

                        classes.Add(new IndustrialLabelBookClass(
                            classes.Count, code, name, kind, RequireString(entry, "cause"), RequireString(entry, "severity"),
                            RequireString(entry, "boundaryRule"), archived.GetBoolean()));
                    }
                    catch (IOException error)
                    {
                        throw new IOException($"Class index {classes.Count}: {error.Message}", error);
                    }
                }

                string classSha256 = RecipeDatasetVersionService.ComputeClassContractSha256(classes.Select(item => item.Name).ToArray());
                return new IndustrialLabelBookRevision(bytes, revisionSha256 ?? ComputeRevisionSha256(bytes), classSha256, classes.AsReadOnly());
            }
            catch (Exception error) when (error is JsonException or DecoderFallbackException or InvalidOperationException or IOException)
            {
                // The recipe save reports GetBaseException().Message, so include the path and detail there.
                throw new IOException($"Industrial label book '{path}' is invalid: {error.Message}");
            }
        }

        private static string ComputeRevisionSha256(byte[] bytes)
            => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        private static void ValidateProperties(JsonElement element, params string[] allowed)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new IOException("Expected a JSON object.");
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new IOException($"Duplicate property '{property.Name}'.");
                }
                if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                {
                    throw new IOException($"Unsupported property '{property.Name}'.");
                }
            }
        }

        private static string RequireString(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out JsonElement value)
                || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            {
                throw new IOException($"{property} must be a nonempty string.");
            }

            return value.GetString();
        }
    }
}
