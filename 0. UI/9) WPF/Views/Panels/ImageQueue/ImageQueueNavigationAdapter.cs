using MvcVisionSystem._1._Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MvcVisionSystem
{
    /// <summary>
    /// Owns Image Queue next/open/adjacent navigation policy while the Shell supplies
    /// the WPF selection and image-load callbacks.
    /// </summary>
    internal sealed class ImageQueueNavigationAdapter
    {
        private readonly ImageQueueNavigationAdapterContext context;
        private bool isOpeningRecommendation;

        private bool IsRecommendationMode => context.IsRecommendationMode?.Invoke() == true;

        internal ImageQueueNavigationAdapter(ImageQueueNavigationAdapterContext context)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
            ArgumentNullException.ThrowIfNull(context.DataProvider);
        }

        internal void ExecuteNextUnlabeledQueueCommand()
        {
            if (context.IsApplicationCloseApproved?.Invoke() == true)
            {
                return;
            }

            if (!TryOpenNextIncompleteQueueImage())
            {
                context.AppendLog?.Invoke(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.Text.ImageQueueNavigationAdapter.1"));
            }
        }

        internal bool TryOpenNextIncompleteQueueImage()
            => TryOpenNextIncompleteQueueImage(context.ActiveImagePathProvider?.Invoke() ?? string.Empty);

        internal bool TryOpenNextIncompleteQueueImage(string currentImagePath)
            => OpenNextVisibleIncompleteQueueImage(GetVisibleQueueItems(), currentImagePath).Status == ImageQueueNavigationStatus.Opened;

        internal ImageQueueNavigationResult OpenNextIncompleteQueueImage()
        {
            LabelingProjectData data = context.DataProvider();
            bool isAnomaly = context.IsAnomalyDatasetPurpose?.Invoke() == true;
            bool canReview = isAnomaly
                ? context.AnomalyImageReviewSession.CanReview(data)
                : context.ImageQualityReviewWorkflowService.CanReview(data);
            if (!canReview)
            {
                return new(ImageQueueNavigationStatus.QueueUnavailable);
            }

            string currentImagePath = context.ActiveImagePathProvider?.Invoke() ?? string.Empty;
            IReadOnlyList<WpfImageQueueItem> visibleItems = GetVisibleQueueItems();
            ImageQueueNavigationResult result = OpenNextVisibleIncompleteQueueImage(visibleItems, currentImagePath);
            if (result.Status != ImageQueueNavigationStatus.NoIncompleteImages)
            {
                return result;
            }

            IReadOnlyList<WpfImageQueueItem> queueItems = context.QueueItemsProvider?.Invoke() ?? visibleItems;
            if (queueItems.Count == 0)
            {
                return new(ImageQueueNavigationStatus.QueueUnavailable);
            }

            var visiblePaths = visibleItems.Select(item => item.ImagePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string[] hiddenPaths = queueItems.Where(item => !visiblePaths.Contains(item.ImagePath)).Select(item => item.ImagePath).ToArray();
            if (queueItems.Any(item => !visiblePaths.Contains(item.ImagePath) && !ImageQueueFilterService.HasCompletedLabelWork(item))
                || (isAnomaly
                    ? context.AnomalyImageReviewSession.FindNextUnreviewed(hiddenPaths, currentImagePath, isAnomalyPurpose: true).HasNextImage
                    : context.ImageQualityReviewWorkflowService.TryFindNextUnlabeled(hiddenPaths, currentImagePath, out _)))
            {
                return new(ImageQueueNavigationStatus.IncompleteImagesOutsideFilter);
            }

            return queueItems.All(ImageQueueFilterService.HasCompletedLabelWork)
                ? result
                : new(ImageQueueNavigationStatus.QueueUnavailable);
        }

        private IReadOnlyList<WpfImageQueueItem> GetVisibleQueueItems()
            => context.VisibleQueueItemsProvider?.Invoke()
                ?? (IsRecommendationMode ? null : context.QueueItemsProvider?.Invoke())
                ?? Array.Empty<WpfImageQueueItem>();

        private ImageQueueNavigationResult OpenNextVisibleIncompleteQueueImage(
            IReadOnlyList<WpfImageQueueItem> visibleItems,
            string currentImagePath)
        {
            IReadOnlyList<string> orderedPaths = visibleItems.Select(item => item.ImagePath).ToList();
            if (context.IsAnomalyDatasetPurpose?.Invoke() == true)
            {
                AnomalyImageReviewNextResult nextResult = context.AnomalyImageReviewSession.FindNextUnreviewed(
                    orderedPaths,
                    currentImagePath,
                    isAnomalyPurpose: true);
                if (!nextResult.HasNextImage)
                {
                    return new(ImageQueueNavigationStatus.NoIncompleteImages);
                }

                if (IsRecommendationMode)
                {
                    WpfImageQueueItem nextItem = context.ImageQueueSelectionService.FindItem(visibleItems, nextResult.NextImagePath);
                    return OpenRecommendedNextImage(nextItem, nextResult.NextImagePath);
                }

                Func<string, bool> navigationOverride = context.NavigationLoadOverrideProvider?.Invoke();
                bool loaded = navigationOverride?.Invoke(nextResult.NextImagePath)
                    ?? context.LoadAnomalyImage?.Invoke(nextResult.NextImagePath) == true;
                if (loaded)
                {
                    // The queue already contains this image. Keep its rows intact and move only the active selection.
                    context.SelectImageQueueItem?.Invoke(nextResult.NextImagePath);
                    return new(ImageQueueNavigationStatus.Opened, nextResult.NextImagePath);
                }

                return new(ImageQueueNavigationStatus.LoadFailed, nextResult.NextImagePath);
            }

            if (!context.ImageQualityReviewWorkflowService.TryFindNextUnlabeled(orderedPaths, currentImagePath, out string nextImagePath))
            {
                return new(ImageQueueNavigationStatus.NoIncompleteImages);
            }

            if (IsRecommendationMode)
            {
                WpfImageQueueItem nextItem = context.ImageQueueSelectionService.FindItem(visibleItems, nextImagePath);
                return OpenRecommendedNextImage(nextItem, nextImagePath);
            }

            bool nextLoaded = context.LoadNextImage?.Invoke(nextImagePath) == true;
            if (nextLoaded) context.SelectImageQueueItem?.Invoke(nextImagePath);
            return new(nextLoaded ? ImageQueueNavigationStatus.Opened : ImageQueueNavigationStatus.LoadFailed, nextImagePath);
        }

        private ImageQueueNavigationResult OpenRecommendedNextImage(WpfImageQueueItem item, string path)
            => new(TryOpenRecommendedImage(item) ? ImageQueueNavigationStatus.Opened : ImageQueueNavigationStatus.LoadFailed, path);

        internal void ExecuteOpenSelectedQueueImageCommand()
        {
            if (context.IsApplicationCloseApproved?.Invoke() == true)
            {
                return;
            }

            TryOpenSelectedQueueImage(skipIfAlreadyActive: false);
        }

        internal bool TryOpenSelectedQueueImage(bool skipIfAlreadyActive = false)
            => TryOpenSelectedQueueImage(context.OpenSelectionProvider?.Invoke(), skipIfAlreadyActive);

        internal bool TryOpenSelectedQueueImage(WpfImageQueueItem item, bool skipIfAlreadyActive = false)
            => IsRecommendationMode
                ? TryOpenRecommendedImage(item)
                : TryOpenSelectedQueueImage(
                    context.ImageQueueSelectionService.ResolveOpenSelection(new[] { item }, context.DataProvider()),
                    skipIfAlreadyActive);

        internal bool TryOpenSelectedQueueImage(ImageQueueOpenSelection selection, bool skipIfAlreadyActive = false)
        {
            if (selection?.CanOpen != true)
            {
                context.AppendLog?.Invoke(context.BuildOpenQueueSelectionFailureMessage?.Invoke() ?? string.Empty);
                return false;
            }

            if (IsRecommendationMode)
                return string.Equals(selection.OpenImagePath, selection.Item.ImagePath, StringComparison.OrdinalIgnoreCase)
                    && TryOpenRecommendedImage(selection.Item);

            WpfImageQueueItem item = selection.Item;
            string openImagePath = selection.OpenImagePath;
            context.UpdateSelectedQueueImageButton?.Invoke(item);

            if (skipIfAlreadyActive
                && string.Equals(openImagePath, context.ActiveImagePathProvider?.Invoke(), StringComparison.OrdinalIgnoreCase))
            {
                context.SelectImageQueueItem?.Invoke(item.ImagePath);
                return true;
            }

            bool loaded = context.LoadSelectedImage?.Invoke(openImagePath) == true;
            if (loaded)
            {
                context.SelectImageQueueItem?.Invoke(item.ImagePath);
                context.UpdateSelectedQueueImageButton?.Invoke(item);
            }

            return loaded;
        }

        private bool CanOpenVisibleRecommendation(WpfImageQueueItem item)
            => item != null && context.IsRecommendedQueueItem?.Invoke(item) == true
                && context.ImageQueueSelectionService.CanOpen(item);

        private bool CanOpenRecommendation(WpfImageQueueItem item)
            => CanOpenVisibleRecommendation(item)
                && GetVisibleQueueItems().Any(visible => ReferenceEquals(visible, item));

        private bool TryOpenRecommendedImage(WpfImageQueueItem item)
        {
            if (isOpeningRecommendation || context.IsApplicationCloseApproved?.Invoke() == true)
                return false;

            isOpeningRecommendation = true;
            bool loaded = false;
            try
            {
                if (!CanOpenRecommendation(item))
                    return false;

                string path = item.ImagePath;
                // Hold read sharing through the image handoff so the verified bytes stay at this path.
                using FileStream source = File.OpenRead(path);
                if (!string.Equals(HashingService.ComputeStreamSha256(source), item.CandidateContentIdentity, StringComparison.OrdinalIgnoreCase))
                    return false;

                loaded = string.Equals(path, context.ActiveImagePathProvider?.Invoke(), StringComparison.OrdinalIgnoreCase)
                    || context.LoadRecommendedImage?.Invoke(path) == true;
                if (loaded)
                    context.SelectImageQueueItem?.Invoke(path);

                return loaded;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                if (!loaded)
                    context.RestoreRecommendationSelection?.Invoke();
                isOpeningRecommendation = false;
            }
        }

        internal bool TryOpenAdjacentQueueImage(int direction, bool includeFilteredItems = false)
        {
            IReadOnlyList<WpfImageQueueItem> queueItems = context.QueueItemsProvider?.Invoke();
            if (direction == 0 || queueItems == null || queueItems.Count == 0)
            {
                return false;
            }

            WpfImageQueueItem targetItem = context.ImageQueueSelectionService.FindAdjacentOpenableItem(
                includeFilteredItems && !IsRecommendationMode
                    ? queueItems
                    : context.VisibleQueueItemsProvider?.Invoke() ?? Array.Empty<WpfImageQueueItem>(),
                context.ActiveImagePathProvider?.Invoke() ?? string.Empty,
                context.SelectedQueueItemProvider?.Invoke()?.ImagePath,
                direction,
                IsRecommendationMode ? CanOpenVisibleRecommendation : CanOpenQueueItem);
            if (targetItem == null)
            {
                return false;
            }

            if (!IsRecommendationMode)
                context.SelectImageQueueItem?.Invoke(targetItem.ImagePath);

            return TryOpenSelectedQueueImage(targetItem, skipIfAlreadyActive: true);
        }

        internal bool TryOpenNextReviewPendingImage(string currentImagePath, IReadOnlyList<WpfImageQueueItem> orderedItems)
        {
            WpfImageQueueItem target = IsRecommendationMode
                ? context.ImageQueueSelectionService.FindNextReviewPendingItem(GetVisibleQueueItems(), currentImagePath, CanOpenVisibleRecommendation)
                : context.ImageQueueSelectionService.FindNextReviewPendingItem(orderedItems, currentImagePath, CanOpenQueueItem)
                    ?? context.ImageQueueSelectionService.FindNextReviewPendingItem(context.QueueItemsProvider?.Invoke(), currentImagePath, CanOpenQueueItem);
            return target != null && TryOpenSelectedQueueImage(target, skipIfAlreadyActive: true);
        }

        internal string GetPreviousImagePath()
        {
            IReadOnlyList<WpfImageQueueItem> items = context.QueueItemsProvider?.Invoke() ?? Array.Empty<WpfImageQueueItem>();
            string activePath = context.ActiveImagePathProvider?.Invoke() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(activePath)) return string.Empty;
            LabelingProjectData data = context.DataProvider();
            for (int index = 0; index < items.Count; index++)
            {
                WpfImageQueueItem item = items[index];
                bool isActive = string.Equals(item?.ImagePath, activePath, StringComparison.OrdinalIgnoreCase)
                    || context.ImageQueueSelectionService.TryResolveOpenImagePath(item, data, out string openPath)
                        && string.Equals(openPath, activePath, StringComparison.OrdinalIgnoreCase);
                if (!isActive) continue;
                return index > 0 && context.ImageQueueSelectionService.TryResolveOpenImagePath(items[index - 1], data, out string previousPath)
                    ? previousPath : string.Empty;
            }
            return string.Empty;
        }

        internal bool CanOpenQueueItem(WpfImageQueueItem item)
            => IsRecommendationMode
                ? CanOpenRecommendation(item)
                : context.ImageQueueSelectionService.TryResolveOpenImagePath(item, context.DataProvider(), out _);
    }

    internal enum ImageQueueNavigationStatus
    {
        QueueUnavailable,
        Opened,
        NoIncompleteImages,
        IncompleteImagesOutsideFilter,
        LoadFailed
    }

    internal readonly record struct ImageQueueNavigationResult(ImageQueueNavigationStatus Status, string ImagePath = "");

    internal sealed class ImageQueueNavigationAdapterContext
    {
        internal Func<LabelingProjectData> DataProvider { get; init; }
        internal ImageQualityReviewWorkflowService ImageQualityReviewWorkflowService { get; init; }
        internal AnomalyImageReviewSession AnomalyImageReviewSession { get; init; }
        internal ImageQueueSelectionService ImageQueueSelectionService { get; init; }
        internal Func<bool> IsApplicationCloseApproved { get; init; }
        internal Func<bool> IsAnomalyDatasetPurpose { get; init; }
        internal Func<bool> IsRecommendationMode { get; init; }
        internal Func<WpfImageQueueItem, bool> IsRecommendedQueueItem { get; init; }
        internal Func<string, bool> LoadRecommendedImage { get; init; }
        internal Action RestoreRecommendationSelection { get; init; }
        internal Func<IReadOnlyList<WpfImageQueueItem>> QueueItemsProvider { get; init; }
        internal Func<string> ActiveImagePathProvider { get; init; }
        internal Func<WpfImageQueueItem> SelectedQueueItemProvider { get; init; }
        internal Func<IReadOnlyList<WpfImageQueueItem>> VisibleQueueItemsProvider { get; init; }
        internal Func<ImageQueueOpenSelection> OpenSelectionProvider { get; init; }
        internal Func<Func<string, bool>> NavigationLoadOverrideProvider { get; init; }
        internal Func<string, bool> LoadAnomalyImage { get; init; }
        internal Func<string, bool> LoadNextImage { get; init; }
        internal Func<string, bool> LoadSelectedImage { get; init; }
        internal Action<string> SelectImageQueueItem { get; init; }
        internal Action<WpfImageQueueItem> UpdateSelectedQueueImageButton { get; init; }
        internal Func<string> BuildOpenQueueSelectionFailureMessage { get; init; }
        internal Action<string> AppendLog { get; init; }
    }
}
