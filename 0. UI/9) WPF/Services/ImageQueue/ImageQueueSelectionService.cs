using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using MvcVisionSystem.Yolo;

namespace MvcVisionSystem
{
    public class ImageQueueOpenSelection
    {
        public WpfImageQueueItem Item { get; set; }

        public string OpenImagePath { get; set; } = string.Empty;

        public bool CanOpen => Item != null && !string.IsNullOrWhiteSpace(OpenImagePath);
    }

    [Obsolete("Use ImageQueueOpenSelection.", false)]
    public sealed class WpfImageQueueOpenSelection : ImageQueueOpenSelection
    {
    }

    public class ImageQueueSelectionService
    {
        private static readonly string[] ImageExtensions = { ".bmp", ".gif", ".jpg", ".jpeg", ".png", ".tif", ".tiff" };

        public List<string> EnumerateImageFiles(string imageRoot)
        {
            return EnumerateImageFiles(imageRoot, CancellationToken.None);
        }

        public List<string> EnumerateImageFiles(IEnumerable<string> imageRoots, CancellationToken cancellationToken = default)
        {
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in imageRoots ?? Array.Empty<string>())
            {
                foreach (string path in EnumerateImageFiles(root, cancellationToken))
                {
                    string fullPath = Path.GetFullPath(path);
                    if (seen.Add(fullPath)) paths.Add(fullPath);
                }
            }
            return paths;
        }

        public bool HasImageFiles(string imageRoot)
        {
            if (string.IsNullOrWhiteSpace(imageRoot) || !Directory.Exists(imageRoot))
            {
                return false;
            }

            return Directory.EnumerateFiles(imageRoot, "*", SearchOption.TopDirectoryOnly).Any(HasSupportedExtension)
                || Directory.EnumerateFiles(imageRoot, "*", SearchOption.AllDirectories).Any(HasSupportedExtension);
        }

        public string FindFirstImageFile(string imageRoot)
        {
            if (string.IsNullOrWhiteSpace(imageRoot) || !Directory.Exists(imageRoot))
            {
                return string.Empty;
            }

            try
            {
                return Directory.EnumerateFiles(imageRoot, "*", SearchOption.AllDirectories).FirstOrDefault(HasSupportedExtension)
                    ?? string.Empty;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                return string.Empty;
            }
        }

        public List<string> EnumerateImageFiles(string imageRoot, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(imageRoot) || !Directory.Exists(imageRoot))
            {
                return new List<string>();
            }

            List<string> directImages = EnumerateImageFiles(imageRoot, SearchOption.TopDirectoryOnly, cancellationToken);
            return (directImages.Count > 0
                    ? directImages
                    : EnumerateImageFiles(imageRoot, SearchOption.AllDirectories, cancellationToken));
        }

        internal IReadOnlyList<WpfImageQueueCatalogEntry> ReadSingleFolderCatalog(string imageRoot, CancellationToken cancellationToken)
        {
            if (!OperatingSystem.IsWindows() || !Directory.Exists(imageRoot))
                return CreateCatalogEntries(EnumerateImageFiles(imageRoot, cancellationToken), cancellationToken);

            var directory = new DirectoryInfo(imageRoot);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                return CreateCatalogEntries(EnumerateImageFiles(imageRoot, cancellationToken), cancellationToken);

            string folderName = directory.Name;
            // Windows directory entries already include the length and modification time used in the queue.
            var files = new FileSystemEnumerable<WpfImageQueueCatalogEntry>(imageRoot, (ref FileSystemEntry entry) =>
            {
                string imagePath = entry.ToSpecifiedFullPath();
                return (entry.Attributes & FileAttributes.ReparsePoint) != 0
                    ? WpfImageQueueCatalogEntry.Create(imagePath)
                    : WpfImageQueueCatalogEntry.CreateFromDirectoryEntry(
                        imagePath, entry.FileName.ToString(), folderName, entry.Length, entry.LastWriteTimeUtc.LocalDateTime);
            }, new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
            files.ShouldIncludePredicate = (ref FileSystemEntry entry) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return !entry.IsDirectory && HasImageExtension(entry.FileName);
            };

            var entries = new List<WpfImageQueueCatalogEntry>(files);
            cancellationToken.ThrowIfCancellationRequested();
            if (entries.Count == 0)
                return CreateCatalogEntries(EnumerateImageFiles(imageRoot, SearchOption.AllDirectories, cancellationToken), cancellationToken);

            entries.Sort((first, second) => StringComparer.OrdinalIgnoreCase.Compare(first.ImagePath, second.ImagePath));
            return entries;
        }

        public List<string> InterleaveTopLevelFolderImages(
            string imageRoot,
            IEnumerable<string> imagePaths,
            CancellationToken cancellationToken)
        {
            string rootPath = string.IsNullOrWhiteSpace(imageRoot)
                ? string.Empty
                : Path.GetFullPath(imageRoot);
            List<string> orderedPaths = (imagePaths ?? Enumerable.Empty<string>())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (string.IsNullOrWhiteSpace(rootPath) || orderedPaths.Count < 2)
            {
                return orderedPaths;
            }

            // ponytail: only top-level child folders are interleaved; preserve nested source ordering unless explicit grouping is needed.
            List<Queue<string>> folderQueues = orderedPaths
                .GroupBy(path => ResolveTopLevelFolderName(rootPath, path), StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                .Select(group => new Queue<string>(group))
                .ToList();
            if (folderQueues.Count < 2 || folderQueues.Any(queue => queue.Count == 0))
            {
                return orderedPaths;
            }

            var interleaved = new List<string>(orderedPaths.Count);
            while (folderQueues.Any(queue => queue.Count > 0))
            {
                foreach (Queue<string> folderQueue in folderQueues)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (folderQueue.Count > 0)
                    {
                        interleaved.Add(folderQueue.Dequeue());
                    }
                }
            }

            return interleaved;
        }

        private List<string> EnumerateImageFiles(
            string imageRoot,
            SearchOption searchOption,
            CancellationToken cancellationToken)
        {
            var imagePaths = new List<string>();
            foreach (string imagePath in Directory.EnumerateFiles(imageRoot, "*", searchOption))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (HasSupportedExtension(imagePath))
                {
                    imagePaths.Add(imagePath);
                }
            }

            imagePaths.Sort(StringComparer.OrdinalIgnoreCase);
            return imagePaths;
        }

        private static string ResolveTopLevelFolderName(string rootPath, string imagePath)
        {
            string relativePath = Path.GetRelativePath(rootPath, imagePath ?? string.Empty);
            int separatorIndex = relativePath.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
            return separatorIndex > 0
                ? relativePath.Substring(0, separatorIndex)
                : string.Empty;
        }

        public IReadOnlyList<WpfImageQueueItem> CreateShellItems(IEnumerable<string> imagePaths)
        {
            return CreateShellItems(imagePaths, CancellationToken.None);
        }

        public IReadOnlyList<WpfImageQueueItem> CreateShellItems(
            IEnumerable<string> imagePaths,
            CancellationToken cancellationToken)
        {
            return CreateCatalogEntries(imagePaths, cancellationToken)
                .Select(WpfImageQueueItem.CreateShell)
                .ToList();
        }

        public IReadOnlyList<WpfImageQueueCatalogEntry> CreateCatalogEntries(
            IEnumerable<string> imagePaths,
            CancellationToken cancellationToken)
        {
            var entries = new List<WpfImageQueueCatalogEntry>();
            foreach (string imagePath in imagePaths ?? Array.Empty<string>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(imagePath))
                {
                    entries.Add(WpfImageQueueCatalogEntry.Create(imagePath));
                }
            }

            return entries;
        }

        public IReadOnlyList<WpfImageQueueCatalogEntry> CreateCatalogEntries(IEnumerable<string> imagePaths)
        {
            return CreateCatalogEntries(imagePaths, CancellationToken.None);
        }

        public IReadOnlyList<WpfImageQueueItem> CreateShellItemsFromCatalog(
            IEnumerable<WpfImageQueueCatalogEntry> entries)
        {
            var items = new List<WpfImageQueueItem>();
            foreach (WpfImageQueueCatalogEntry entry in entries ?? Array.Empty<WpfImageQueueCatalogEntry>())
            {
                if (entry != null)
                {
                    items.Add(WpfImageQueueItem.CreateShell(entry));
                }
            }

            return items;
        }

        public WpfImageQueueItem FindItem(IEnumerable<WpfImageQueueItem> items, string imagePath)
        {
            if (string.IsNullOrWhiteSpace(imagePath))
            {
                return null;
            }

            return (items ?? Array.Empty<WpfImageQueueItem>()).FirstOrDefault(item =>
                item != null && string.Equals(item.ImagePath, imagePath, StringComparison.OrdinalIgnoreCase));
        }

        public WpfImageQueueItem ResolveSelectedItem(WpfImageQueueItem selectedItem, IEnumerable<WpfImageQueueItem> items, string activeImagePath)
        {
            // Virtualized controls can briefly report null while recycling; keep selection anchored to the active image.
            return selectedItem ?? FindItem(items, activeImagePath);
        }

        public bool CanOpen(WpfImageQueueItem item)
        {
            return item != null
                && !string.IsNullOrWhiteSpace(item.ImagePath)
                && File.Exists(item.ImagePath);
        }

        public bool TryResolveOpenImagePath(WpfImageQueueItem item, LabelingProjectData data, out string imagePath)
        {
            imagePath = item?.ImagePath ?? string.Empty;
            if (CanOpen(item))
            {
                return true;
            }

            foreach (string candidatePath in EnumerateSavedDatasetImageCandidates(item, data))
            {
                if (File.Exists(candidatePath))
                {
                    imagePath = candidatePath;
                    return true;
                }
            }

            return false;
        }

        public WpfImageQueueItem FindAdjacentOpenableItem(
            IEnumerable<WpfImageQueueItem> visibleItems,
            string activeImagePath,
            string selectedImagePath,
            int direction,
            Func<WpfImageQueueItem, bool> canOpen = null)
        {
            if (direction == 0)
            {
                return null;
            }

            Func<WpfImageQueueItem, bool> openability = canOpen ?? CanOpen;
            List<WpfImageQueueItem> openableItems = (visibleItems ?? Array.Empty<WpfImageQueueItem>())
                .Where(item => item != null && openability(item))
                .ToList();
            if (openableItems.Count == 0)
            {
                return null;
            }

            int currentIndex = FindItemIndex(openableItems, activeImagePath);
            if (currentIndex < 0)
            {
                currentIndex = FindItemIndex(openableItems, selectedImagePath);
            }

            int targetIndex = currentIndex < 0
                ? (direction > 0 ? 0 : openableItems.Count - 1)
                : currentIndex + Math.Sign(direction);
            return targetIndex >= 0 && targetIndex < openableItems.Count
                ? openableItems[targetIndex]
                : null;
        }

        public WpfImageQueueItem FindNextReviewPendingItem(IEnumerable<WpfImageQueueItem> orderedItems, string currentImagePath, Func<WpfImageQueueItem, bool> canOpen = null)
        {
            List<WpfImageQueueItem> items = (orderedItems ?? Array.Empty<WpfImageQueueItem>()).Where(item => item != null).ToList();
            int currentIndex = FindItemIndex(items, currentImagePath);
            Func<WpfImageQueueItem, bool> openability = canOpen ?? CanOpen;
            for (int offset = 1; offset <= items.Count; offset++)
            {
                WpfImageQueueItem item = items[(Math.Max(-1, currentIndex) + offset) % items.Count];
                if (!string.Equals(item.ImagePath, currentImagePath, StringComparison.OrdinalIgnoreCase)
                    && ImageQueueFilterService.IsReviewPendingQueueItem(item) && openability(item)) return item;
            }
            return null;
        }

        private static int FindItemIndex(IReadOnlyList<WpfImageQueueItem> items, string imagePath)
        {
            if (items == null || string.IsNullOrWhiteSpace(imagePath))
            {
                return -1;
            }

            for (int index = 0; index < items.Count; index++)
            {
                if (string.Equals(items[index]?.ImagePath, imagePath, StringComparison.OrdinalIgnoreCase))
                {
                    return index;
                }
            }

            return -1;
        }

        public ImageQueueOpenSelection ResolveOpenSelection(IEnumerable<WpfImageQueueItem> candidates, LabelingProjectData data)
        {
            foreach (WpfImageQueueItem candidate in candidates ?? Array.Empty<WpfImageQueueItem>())
            {
                if (TryResolveOpenImagePath(candidate, data, out string imagePath))
                {
                    return new ImageQueueOpenSelection
                    {
                        Item = candidate,
                        OpenImagePath = imagePath
                    };
                }
            }

            return new ImageQueueOpenSelection();
        }

        private IEnumerable<string> EnumerateSavedDatasetImageCandidates(WpfImageQueueItem item, LabelingProjectData data)
        {
            string fileStem = Path.GetFileNameWithoutExtension(item?.ImagePath);
            if (string.IsNullOrWhiteSpace(fileStem))
            {
                fileStem = Path.GetFileNameWithoutExtension(item?.FileName);
            }

            if (string.IsNullOrWhiteSpace(fileStem) || data == null)
            {
                yield break;
            }

            data.NormalizeOutputPaths();
            if (string.IsNullOrWhiteSpace(data.OutputRootPath))
            {
                yield break;
            }

            // Saving labels writes an image copy into one split. The queue may still
            // hold the original staging path, so reopen has to recover that split copy.
            foreach (string mode in new[] { YoloDatasetSplitService.TrainMode, YoloDatasetSplitService.ValidMode, YoloDatasetSplitService.TestMode })
            {
                string imageDirectory = Path.Combine(data.OutputRootPath, "data", mode, "images");
                foreach (string extension in ImageExtensions)
                {
                    yield return Path.Combine(imageDirectory, $"{fileStem}{extension}");
                }
            }
        }

        public bool ShouldOpen(WpfImageQueueItem item, string activeImagePath, bool skipIfAlreadyActive)
        {
            if (!CanOpen(item))
            {
                return false;
            }

            return !skipIfAlreadyActive
                || !string.Equals(item.ImagePath, activeImagePath, StringComparison.OrdinalIgnoreCase);
        }

        public bool IsSameRoot(string firstRoot, string secondRoot)
        {
            if (string.IsNullOrWhiteSpace(firstRoot) || string.IsNullOrWhiteSpace(secondRoot))
            {
                return false;
            }

            try
            {
                return string.Equals(Path.GetFullPath(firstRoot), Path.GetFullPath(secondRoot), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) when (firstRoot.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || secondRoot.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return false;
            }
        }

        public bool HasSupportedExtension(string imagePath)
        {
            return !string.IsNullOrWhiteSpace(imagePath) && HasImageExtension(imagePath.AsSpan());
        }

        private static bool HasImageExtension(ReadOnlySpan<char> path)
        {
            ReadOnlySpan<char> extension = Path.GetExtension(path);
            foreach (string supported in ImageExtensions)
            {
                if (extension.Equals(supported.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }

    [Obsolete("Use ImageQueueSelectionService.", false)]
    public sealed class WpfImageQueueSelectionService : ImageQueueSelectionService
    {
        public new WpfImageQueueOpenSelection ResolveOpenSelection(IEnumerable<WpfImageQueueItem> candidates, LabelingProjectData data)
        {
            ImageQueueOpenSelection selection = base.ResolveOpenSelection(candidates, data);
            return new WpfImageQueueOpenSelection
            {
                Item = selection.Item,
                OpenImagePath = selection.OpenImagePath
            };
        }
    }
}
