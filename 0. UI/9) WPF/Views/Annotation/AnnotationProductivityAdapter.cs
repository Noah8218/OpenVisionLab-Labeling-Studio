using MvcVisionSystem._1._Core;
using MvcVisionSystem.Yolo;
using OpenVisionLab.ImageCanvas.CanvasShapes;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OpenVisionLab;

namespace MvcVisionSystem
{
    /// <summary>
    /// Owns manual annotation duplication and previous-image label import.
    /// Geometry and cloning stay in existing services; the Shell supplies live state and presentation callbacks.
    /// </summary>
    internal sealed class AnnotationProductivityAdapter
    {
        private readonly AnnotationProductivityAdapterContext context;
        private bool isPreviousLabelImportRunning;
        private PreviousBoxSearch previousBoxSearch;

        private sealed record PreviousBoxSearch(LabelingProjectData Data, string RecipeName, PreviousBoxTransferService.Request Request)
        {
            internal PreviousBoxTransferService.Result Result { get; set; }
        }

        internal YoloWorkerSmokeCandidate PreviousBoxPreview
            => IsPreviousBoxTargetCurrent(previousBoxSearch) ? previousBoxSearch.Result?.Candidate : null;
        private LabelingProjectData clipboardData;
        private Size clipboardImageSize;
        private Rectangle? clipboardRectangle;
        private string clipboardClassName;
        private LabelingSegmentationObject clipboardSegment;
        private bool isPasteRunning;

        internal AnnotationProductivityAdapter(AnnotationProductivityAdapterContext context)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
        }

        internal bool TryDuplicateSelectedAnnotation()
        {
            context.CompleteMaskAnnotationStroke?.Invoke();
            context.FlushQueuedMaskStrokeCommits?.Invoke();
            WpfObjectReviewItemRef selectedItem = context.SelectedObjectReviewItemProvider?.Invoke();
            if (selectedItem == null)
            {
                context.SetYoloCommandStatus?.Invoke("복제할 저장 라벨을 먼저 선택하세요.", false);
                return false;
            }

            return selectedItem.Source switch
            {
                WpfObjectReviewSource.ManualRoi => TryDuplicateManualRoi(selectedItem.Index),
                WpfObjectReviewSource.ManualSegment => TryDuplicateManualSegment(selectedItem.Index),
                _ => RejectUnsupportedSelection()
            };
        }

        internal bool TryCopySelectedAnnotation()
        {
            if (isPasteRunning) return false;
            clipboardData = null; clipboardRectangle = null; clipboardSegment = null;
            if (context.IsLabelingStageActive?.Invoke() != true || context.IsOperationRunning?.Invoke() == true
                || context.HasWorkflowDraft?.Invoke() == true || context.IsAnnotationLoadBlocked?.Invoke() == true) return false;
            WpfObjectReviewItemRef item = context.SelectedObjectReviewItemProvider?.Invoke();
            if (item == null || !TryValidateMutation(item)) return false;
            LabelingProjectData data = context.DataProvider?.Invoke();
            Size size = context.ActiveImageSizeProvider?.Invoke() ?? Size.Empty;
            if (data == null || size.IsEmpty) return false;
            if (item.Source == WpfObjectReviewSource.ManualRoi && item.Index >= 0 && item.Index < context.ManualRois.Count
                && ObjectReviewPresentationService.GetManualRoiShapeKind(context.ManualRoiShapeKinds, item.Index) == CanvasRoiShapeKind.Rectangle)
            {
                clipboardRectangle = context.ManualRois[item.Index];
                clipboardClassName = ObjectReviewPresentationService.GetManualRoiClassName(context.ManualRoiClassNames, item.Index);
            }
            else if (item.Source == WpfObjectReviewSource.ManualSegment && item.Index >= 0 && item.Index < context.ManualSegments.Count)
            {
                clipboardSegment = AnnotationHistoryService.CloneSegment(context.ManualSegments[item.Index]);
                clipboardClassName = FirstNonEmpty(clipboardSegment.ClassName, clipboardSegment.ClassItem?.Text);
            }
            else return false;
            clipboardData = data; clipboardImageSize = size;
            context.SetYoloCommandStatus?.Invoke(OpenVisionLanguageService.T("ShellClipboard.Copied"), false);
            return true;
        }

        internal bool TryPasteAnnotation()
        {
            if (isPasteRunning || clipboardData == null || context.IsLabelingStageActive?.Invoke() != true
                || context.IsOperationRunning?.Invoke() == true || context.HasWorkflowDraft?.Invoke() == true
                || context.IsAnnotationLoadBlocked?.Invoke() == true || context.IsAnomalyDatasetPurpose?.Invoke() == true) return false;
            LabelingProjectData data = context.DataProvider?.Invoke();
            Size size = context.ActiveImageSizeProvider?.Invoke() ?? Size.Empty;
            LabelClass labelClass = data?.ClassNamedList?.FirstOrDefault(item => string.Equals(item.Text, clipboardClassName, StringComparison.OrdinalIgnoreCase));
            if (!ReferenceEquals(data, clipboardData) || size != clipboardImageSize || labelClass == null
                || (context.IsSegmentationDatasetPurpose?.Invoke() == true) != (clipboardSegment != null))
            {
                context.SetYoloCommandStatus?.Invoke(OpenVisionLanguageService.T("ShellClipboard.Incompatible"), false);
                return false;
            }
            LabelingSegmentationObject segment = clipboardSegment == null ? null
                : AnnotationProductivityService.CreateOffsetSegment(clipboardSegment, size, context.MaskAnnotationService);
            if (clipboardRectangle == null && segment == null) return false;
            isPasteRunning = true;
            try
            {
                context.RegisterAnnotationHistoryBeforeChange?.Invoke(OpenVisionLanguageService.T("ShellClipboard.Paste"));
                WpfObjectReviewItemRef added;
                if (clipboardRectangle.HasValue)
                {
                    context.ManualRois.Add(AnnotationProductivityService.CreateOffsetRectangle(clipboardRectangle.Value, size));
                    context.ManualRoiClassNames.Add(labelClass.Text); context.ManualRoiShapeKinds.Add(CanvasRoiShapeKind.Rectangle); context.ManualRoiOverlayIds.Add(string.Empty);
                    added = WpfObjectReviewItemRef.Manual(context.ManualRois.Count - 1);
                    context.RedrawReviewRois?.Invoke();
                }
                else
                {
                    segment.ClassItem = labelClass; segment.ClassName = labelClass.Text;
                    segment.ZOrder = SegmentationZOrderService.GetNextZOrder(context.ManualSegments); context.ManualSegments.Add(segment);
                    added = WpfObjectReviewItemRef.ManualSegment(context.ManualSegments.Count - 1);
                    context.RefreshPolygonOverlays?.Invoke();
                }
                context.RefreshObjectListWithSelection?.Invoke(added); context.ShowSavedLabelsWorkflowView?.Invoke();
                context.QueueActiveImageQueueStatusRefresh?.Invoke(context.PendingCandidateCountProvider?.Invoke() > 0);
                context.SetYoloCommandStatus?.Invoke(OpenVisionLanguageService.T("ShellClipboard.Pasted"), false);
                return true;
            }
            finally { isPasteRunning = false; }
        }

        internal async Task FindPreviousBoxAsync()
        {
            if (previousBoxSearch != null) return;
            if (IsPreviousBoxBlocked())
            {
                ReportPreviousBoxStatus("Blocked");
                return;
            }

            LabelingProjectData data = context.DataProvider?.Invoke();
            string recipe = context.RecipeNameProvider?.Invoke();
            Size size = context.ActiveImageSizeProvider?.Invoke() ?? Size.Empty;
            string previousPath = context.PreviousImagePathProvider?.Invoke();
            string activePath = context.ActiveImagePathProvider?.Invoke();
            if (data == null || string.IsNullOrWhiteSpace(recipe) || size.Width <= 0 || size.Height <= 0
                || string.IsNullOrWhiteSpace(previousPath) || string.IsNullOrWhiteSpace(activePath) || SamePath(previousPath, activePath))
            {
                ReportPreviousBoxStatus("NeedSingleBox");
                return;
            }

            PreviousBoxTransferService.Request request;
            try
            {
                request = new PreviousBoxTransferService.Request(previousPath, activePath, size,
                    YoloAnnotationService.GetCandidateLabelPaths(previousPath, data).ToArray(),
                    YoloAnnotationService.GetCandidateLabelPaths(activePath, data).ToArray(), GetPreviousBoxClassNames(data));
            }
            catch (Exception error) when (PreviousBoxTransferService.IsInputError(error))
            {
                ReportPreviousBoxStatus("Unavailable");
                return;
            }

            var search = new PreviousBoxSearch(data, recipe, request);
            previousBoxSearch = search;
            context.SetPreviousBoxState?.Invoke(true, false);
            ReportPreviousBoxStatus("Searching");
            PreviousBoxTransferService.Result result = await Task.Run(() => PreviousBoxTransferService.Search(request));
            if (!ReferenceEquals(previousBoxSearch, search))
                return;

            if (!IsPreviousBoxTargetCurrent(search))
            {
                ClearPreviousBox();
                return;
            }

            if (result.Candidate == null || !result.InputsAreCurrent())
            {
                ClearPreviousBox();
                ReportPreviousBoxStatus(result.Candidate == null ? result.Status : "Unavailable");
                return;
            }

            search.Result = result;
            context.SetPreviousBoxState?.Invoke(false, true);
            context.RefreshPreviousBoxOverlay?.Invoke();
            ReportPreviousBoxStatus(result.Status);
        }

        internal bool ApplyPreviousBox()
        {
            PreviousBoxSearch search = previousBoxSearch;
            YoloWorkerSmokeCandidate candidate = search?.Result?.Candidate;
            if (candidate == null) return false;
            if (!IsPreviousBoxTargetCurrent(search) || !ArePreviousBoxInputsCurrent(search))
            {
                ClearPreviousBox();
                ReportPreviousBoxStatus("Unavailable");
                return false;
            }

            // Consume the preview before invoking history or render callbacks.
            previousBoxSearch = null;
            bool trackedTransfer = RegisterPreviousBoxHistory("WpfCanvas.PreviousBox.Applied");
            int index = context.ManualRois.Count;
            context.ManualRois.Add(candidate.ToRectangle());
            context.ManualRoiClassNames.Add(candidate.ClassName);
            context.ManualRoiShapeKinds.Add(CanvasRoiShapeKind.Rectangle);
            context.ManualRoiOverlayIds.Add(string.Empty);
            context.SetPreviousBoxState?.Invoke(false, false);
            context.ShowSavedLabelsWorkflowView?.Invoke();
            context.RedrawReviewRois?.Invoke();
            context.RefreshObjectListWithSelection?.Invoke(WpfObjectReviewItemRef.Manual(index));
            if (!trackedTransfer) context.QueueActiveImageQueueStatusRefresh?.Invoke(false);
            ReportPreviousBoxStatus("Applied");
            return true;
        }

        internal void CancelPreviousBox() => CancelPreviousBox(reportStatus: true);

        internal void CancelPreviousBox(bool reportStatus)
        {
            if (ClearPreviousBox() && reportStatus) ReportPreviousBoxStatus("Cancelled");
        }

        internal void InvalidatePreviousBoxIfNeeded()
        {
            if (previousBoxSearch != null && !IsPreviousBoxTargetCurrent(previousBoxSearch))
                ClearPreviousBox();
        }

        private bool ClearPreviousBox()
        {
            if (previousBoxSearch == null) return false;
            bool hadPreview = previousBoxSearch.Result?.Candidate != null;
            previousBoxSearch = null;
            context.SetPreviousBoxState?.Invoke(false, false);
            if (hadPreview) context.RefreshPreviousBoxOverlay?.Invoke();
            return true;
        }

        private bool IsPreviousBoxBlocked()
            => context.IsLabelingStageActive?.Invoke() != true || context.IsPreviousBoxBlocked?.Invoke() == true
                || context.IsOperationRunning?.Invoke() == true || context.HasWorkflowDraft?.Invoke() == true
                || context.IsAnnotationLoadBlocked?.Invoke() == true || context.IsAnomalyDatasetPurpose?.Invoke() == true
                || context.IsSegmentationDatasetPurpose?.Invoke() == true || isPreviousLabelImportRunning || isPasteRunning
                || context.ManualRois.Count > 0 || context.ManualSegments.Count > 0 || context.PendingCandidateCountProvider?.Invoke() > 0;

        private bool IsPreviousBoxTargetCurrent(PreviousBoxSearch search)
            => search != null && !IsPreviousBoxBlocked() && ReferenceEquals(search.Data, context.DataProvider?.Invoke())
                && string.Equals(search.RecipeName, context.RecipeNameProvider?.Invoke(), StringComparison.Ordinal)
                && SamePath(search.Request.CurrentImage, context.ActiveImagePathProvider?.Invoke())
                && SamePath(search.Request.PreviousImage, context.PreviousImagePathProvider?.Invoke())
                && search.Request.Size == context.ActiveImageSizeProvider?.Invoke()
                && search.Request.ClassNames.SequenceEqual(GetPreviousBoxClassNames(search.Data), StringComparer.Ordinal);

        private static bool ArePreviousBoxInputsCurrent(PreviousBoxSearch search)
        {
            try
            {
                return search.Request.PreviousLabelPaths.SequenceEqual(
                        YoloAnnotationService.GetCandidateLabelPaths(search.Request.PreviousImage, search.Data), StringComparer.OrdinalIgnoreCase)
                    && search.Request.CurrentLabelPaths.SequenceEqual(
                        YoloAnnotationService.GetCandidateLabelPaths(search.Request.CurrentImage, search.Data), StringComparer.OrdinalIgnoreCase)
                    && search.Result.InputsAreCurrent();
            }
            catch (Exception error) when (PreviousBoxTransferService.IsInputError(error)) { return false; }
        }

        private static bool SamePath(string first, string second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

        private static string[] GetPreviousBoxClassNames(LabelingProjectData data)
            => data.ClassNamedList?.Select(item => item?.Text).ToArray() ?? Array.Empty<string>();

        private bool RegisterPreviousBoxHistory(string actionKey)
        {
            string action = OpenVisionLanguageService.T(actionKey);
            if (context.RegisterPreviousBoxHistoryBeforeChange != null)
                return context.RegisterPreviousBoxHistoryBeforeChange(action);

            context.RegisterAnnotationHistoryBeforeChange?.Invoke(action);
            return false;
        }

        private void ReportPreviousBoxStatus(string status)
            => context.SetYoloCommandStatus?.Invoke(OpenVisionLanguageService.T("WpfCanvas.PreviousBox." + status), false);


        internal bool TryImportPreviousLabels()
        {
            if (isPreviousLabelImportRunning || context.IsLabelingStageActive?.Invoke() != true) return false;
            if (context.IsOperationRunning?.Invoke() == true || context.HasWorkflowDraft?.Invoke() == true)
                return ReportImportFailure("WpfCanvas.PreviousLabels.FinishWork");
            if (context.IsAnnotationLoadBlocked?.Invoke() == true)
                return ReportImportFailure("WpfCanvas.PreviousLabels.LoadBlocked");
            if (context.IsAnomalyDatasetPurpose?.Invoke() == true)
                return ReportImportFailure("WpfCanvas.PreviousLabels.AnnotationOnly");

            Size imageSize = context.ActiveImageSizeProvider?.Invoke() ?? Size.Empty;
            LabelingProjectData data = context.DataProvider?.Invoke();
            if (imageSize.Width <= 0 || imageSize.Height <= 0 || data == null)
                return ReportImportFailure("WpfCanvas.PreviousLabels.OpenImage");

            isPreviousLabelImportRunning = true;
            try
            {
                string previousPath;
                var rectangles = new List<KeyValuePair<string, Rectangle>>();
                var segments = new List<LabelingSegmentationObject>();
                try
                {
                    previousPath = context.PreviousImagePathProvider?.Invoke() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(previousPath))
                        return ReportImportFailure("WpfCanvas.PreviousLabels.Empty");

                    if (context.IsSegmentationDatasetPurpose?.Invoke() == true)
                    {
                        IReadOnlyDictionary<string, List<LabelingSegmentationObject>> savedSegments =
                            YoloSegmentationAnnotationService.LoadSegmentationObjectsForImage(previousPath, data.ClassNamedList, data, imageSize);
                        foreach (KeyValuePair<string, List<LabelingSegmentationObject>> group in savedSegments)
                        {
                            LabelClass classItem = data.ClassNamedList?.FirstOrDefault(item => string.Equals(item?.Text, group.Key, StringComparison.OrdinalIgnoreCase));
                            if (classItem == null) throw new InvalidDataException(OpenVisionLanguageService.T("WpfCanvas.PreviousLabels.UnknownClass"));
                            foreach (LabelingSegmentationObject saved in group.Value)
                            {
                                LabelingSegmentationObject segment = AnnotationHistoryService.CloneSegment(saved);
                                segment.ObjectId = string.Empty;
                                segment.ComponentIndex = -1;
                                segment.LastStructuralOperation = string.Empty;
                                segment.ClassItem = classItem;
                                segment.ClassName = classItem.Text;
                                segment.Selected = false;
                                if (segment.IsRasterMask)
                                {
                                    segment.RenderVersion = Math.Max(1, segment.RenderVersion);
                                    segment.RenderDirtyBounds = segment.Bounds;
                                }
                                segments.Add(segment);
                            }
                        }
                        segments = segments.OrderBy(segment => segment.ZOrder).ToList();
                    }
                    else
                    {
                        YoloAnnotationLoadResult saved = YoloAnnotationService.LoadAnnotationRectanglesForImageWithDiagnostics(previousPath, data.ClassNamedList, data, imageSize);
                        if (saved.HasErrors) throw new InvalidDataException(saved.ErrorSummary);
                        rectangles.AddRange(saved.Annotations.SelectMany(group => group.Value.Select(rectangle => new KeyValuePair<string, Rectangle>(group.Key, rectangle))));
                    }
                }
                catch (Exception exception) when (exception is IOException || exception is InvalidDataException
                    || exception is UnauthorizedAccessException || exception is ArgumentException || exception is NotSupportedException
                    || exception is YoloImageIdentityCollisionException || exception is System.Runtime.InteropServices.ExternalException)
                {
                    string message = string.Format(OpenVisionLanguageService.T("WpfCanvas.PreviousLabels.ReadFailed"), exception.Message);
                    context.SetYoloCommandStatus?.Invoke(message, false);
                    context.AppendLog?.Invoke(message);
                    return false;
                }

                int count = rectangles.Count + segments.Count;
                if (count == 0) return ReportImportFailure("WpfCanvas.PreviousLabels.Empty");

                ClearPreviousBox();

                const string actionKey = "WpfCanvas.PreviousLabels.Name";
                bool trackedTransfer = false;
                if (segments.Count == 0)
                    trackedTransfer = RegisterPreviousBoxHistory(actionKey);
                else
                    context.RegisterAnnotationHistoryBeforeChange?.Invoke(OpenVisionLanguageService.T(actionKey));
                foreach (KeyValuePair<string, Rectangle> rectangle in rectangles)
                {
                    context.ManualRois.Add(rectangle.Value);
                    context.ManualRoiClassNames.Add(rectangle.Key);
                    context.ManualRoiShapeKinds.Add(CanvasRoiShapeKind.Rectangle);
                    context.ManualRoiOverlayIds.Add(string.Empty);
                }
                int nextZOrder = SegmentationZOrderService.GetNextZOrder(context.ManualSegments);
                foreach (LabelingSegmentationObject segment in segments)
                {
                    segment.ZOrder = nextZOrder++;
                    context.ManualSegments.Add(segment);
                }

                WpfObjectReviewItemRef imported = rectangles.Count > 0
                    ? WpfObjectReviewItemRef.Manual(context.ManualRois.Count - rectangles.Count)
                    : WpfObjectReviewItemRef.ManualSegment(context.ManualSegments.Count - segments.Count);
                context.ShowSavedLabelsWorkflowView?.Invoke();
                if (rectangles.Count > 0) context.RedrawReviewRois?.Invoke();
                if (segments.Count > 0) context.RefreshPolygonOverlays?.Invoke();
                context.RefreshObjectListWithSelection?.Invoke(imported);
                if (!trackedTransfer) context.QueueActiveImageQueueStatusRefresh?.Invoke(context.PendingCandidateCountProvider?.Invoke() > 0);
                string status = string.Format(OpenVisionLanguageService.T("WpfCanvas.PreviousLabels.Imported"), Path.GetFileName(previousPath), count);
                context.SetYoloCommandStatus?.Invoke(status, false);
                context.AppendLog?.Invoke(status);
                return true;
            }
            finally
            {
                isPreviousLabelImportRunning = false;
            }
        }

        private bool ReportImportFailure(string key)
        {
            string message = OpenVisionLanguageService.T(key);
            context.SetYoloCommandStatus?.Invoke(message, false);
            context.AppendLog?.Invoke(message);
            return false;
        }

        internal bool TryDuplicateManualRoi(int sourceIndex)
        {
            if (context.ManualRois == null || sourceIndex < 0 || sourceIndex >= context.ManualRois.Count)
            {
                return false;
            }

            if (!TryValidateMutation(WpfObjectReviewItemRef.Manual(sourceIndex)))
            {
                return false;
            }

            if (ObjectReviewPresentationService.GetManualRoiShapeKind(context.ManualRoiShapeKinds, sourceIndex)
                != CanvasRoiShapeKind.Rectangle)
            {
                context.SetYoloCommandStatus?.Invoke(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.AnnotationProductivityAdapter.DuplicateSupportedShapes"), false);
                return false;
            }

            context.RegisterAnnotationHistoryBeforeChange?.Invoke("라벨 복제");
            Rectangle duplicate = AnnotationProductivityService.CreateOffsetRectangle(
                context.ManualRois[sourceIndex],
                context.ActiveImageSizeProvider?.Invoke() ?? Size.Empty);
            string className = ObjectReviewPresentationService.GetManualRoiClassName(
                context.ManualRoiClassNames,
                sourceIndex);
            context.ManualRois.Add(duplicate);
            context.ManualRoiClassNames?.Add(className);
            context.ManualRoiShapeKinds?.Add(ObjectReviewPresentationService.GetManualRoiShapeKind(
                context.ManualRoiShapeKinds,
                sourceIndex));
            context.ManualRoiOverlayIds?.Add(string.Empty);

            int duplicateIndex = context.ManualRois.Count - 1;
            context.RedrawReviewRois?.Invoke();
            context.RefreshObjectListWithSelection?.Invoke(WpfObjectReviewItemRef.Manual(duplicateIndex));
            context.ShowSavedLabelsWorkflowView?.Invoke();
            context.QueueActiveImageQueueStatusRefresh?.Invoke(context.PendingCandidateCountProvider?.Invoke() > 0);
            context.SetYoloCommandStatus?.Invoke(
                $"라벨 복제: {className} / x={duplicate.X}, y={duplicate.Y}, w={duplicate.Width}, h={duplicate.Height}",
                false);
            context.AppendLog?.Invoke($"Duplicated manual ROI: source={sourceIndex + 1}, target={duplicateIndex + 1}, class={className}");
            return true;
        }

        internal bool TryDuplicateManualSegment(int sourceIndex)
        {
            if (context.ManualSegments == null || sourceIndex < 0 || sourceIndex >= context.ManualSegments.Count)
            {
                return false;
            }

            if (!TryValidateMutation(WpfObjectReviewItemRef.ManualSegment(sourceIndex)))
            {
                return false;
            }

            LabelingSegmentationObject duplicate = AnnotationProductivityService.CreateOffsetSegment(
                context.ManualSegments[sourceIndex],
                context.ActiveImageSizeProvider?.Invoke() ?? Size.Empty,
                context.MaskAnnotationService);
            if (duplicate == null)
            {
                return false;
            }

            context.RegisterAnnotationHistoryBeforeChange?.Invoke("라벨 복제");
            duplicate.ZOrder = SegmentationZOrderService.GetNextZOrder(context.ManualSegments);
            context.ManualSegments.Add(duplicate);
            int duplicateIndex = context.ManualSegments.Count - 1;
            context.RefreshObjectListWithSelection?.Invoke(WpfObjectReviewItemRef.ManualSegment(duplicateIndex));
            context.RefreshPolygonOverlays?.Invoke();
            context.ShowSavedLabelsWorkflowView?.Invoke();
            context.QueueActiveImageQueueStatusRefresh?.Invoke(context.PendingCandidateCountProvider?.Invoke() > 0);

            string shapeName = duplicate.IsRasterMask ? "마스크" : "폴리곤";
            string className = FirstNonEmpty(duplicate.ClassName, duplicate.ClassItem?.Text, "Defect");
            context.SetYoloCommandStatus?.Invoke($"라벨 복제: {shapeName} / {className}", false);
            context.AppendLog?.Invoke($"Duplicated manual segment: source={sourceIndex + 1}, target={duplicateIndex + 1}, shape={shapeName}, class={className}");
            return true;
        }

        private bool TryValidateMutation(WpfObjectReviewItemRef item)
        {
            string error = context.MutationErrorProvider?.Invoke(item, true) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(error))
            {
                return true;
            }

            context.SetYoloCommandStatus?.Invoke(error, false);
            return false;
        }

        private bool RejectUnsupportedSelection()
        {
            context.SetYoloCommandStatus?.Invoke("수동 박스, 폴리곤, 브러시 마스크만 복제할 수 있습니다.", false);
            return false;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (string value in values ?? Array.Empty<string>())
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }

            return string.Empty;
        }
    }

    internal sealed class AnnotationProductivityAdapterContext
    {
        internal Func<LabelingProjectData> DataProvider { get; init; }
        internal Func<string> PreviousImagePathProvider { get; init; }
        internal Func<string> ActiveImagePathProvider { get; init; }
        internal Func<string> RecipeNameProvider { get; init; }
        internal Func<bool> IsPreviousBoxBlocked { get; init; }
        internal Action<bool, bool> SetPreviousBoxState { get; init; }
        internal Action RefreshPreviousBoxOverlay { get; init; }
        internal Func<bool> IsLabelingStageActive { get; init; }
        internal Func<bool> IsOperationRunning { get; init; }
        internal Func<bool> HasWorkflowDraft { get; init; }
        internal Func<bool> IsAnnotationLoadBlocked { get; init; }
        internal Func<bool> IsAnomalyDatasetPurpose { get; init; }
        internal Func<bool> IsSegmentationDatasetPurpose { get; init; }
        internal Func<WpfObjectReviewItemRef> SelectedObjectReviewItemProvider { get; init; }
        internal Action CompleteMaskAnnotationStroke { get; init; }
        internal Action FlushQueuedMaskStrokeCommits { get; init; }
        internal List<Rectangle> ManualRois { get; init; }
        internal List<string> ManualRoiClassNames { get; init; }
        internal List<CanvasRoiShapeKind> ManualRoiShapeKinds { get; init; }
        internal List<string> ManualRoiOverlayIds { get; init; }
        internal List<LabelingSegmentationObject> ManualSegments { get; init; }
        internal Func<Size> ActiveImageSizeProvider { get; init; }
        internal MaskAnnotationService MaskAnnotationService { get; init; }
        internal Func<WpfObjectReviewItemRef, bool, string> MutationErrorProvider { get; init; }
        internal Action<string> RegisterAnnotationHistoryBeforeChange { get; init; }
        internal Func<string, bool> RegisterPreviousBoxHistoryBeforeChange { get; init; }
        internal Action RedrawReviewRois { get; init; }
        internal Action<WpfObjectReviewItemRef> RefreshObjectListWithSelection { get; init; }
        internal Action RefreshPolygonOverlays { get; init; }
        internal Action ShowSavedLabelsWorkflowView { get; init; }
        internal Func<int> PendingCandidateCountProvider { get; init; }
        internal Action<bool> QueueActiveImageQueueStatusRefresh { get; init; }
        internal Action<string, bool> SetYoloCommandStatus { get; init; }
        internal Action<string> AppendLog { get; init; }
    }
}
