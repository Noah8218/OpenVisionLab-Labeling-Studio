using OpenVisionLab.ImageCanvas.CanvasShapes;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;

namespace MvcVisionSystem
{
    // Owns the labeling command entry points that used to live in the Shell
    // workflow partial. Annotation persistence and queue services remain the
    // existing owners; this adapter only coordinates their UI-facing effects.
    internal sealed class AnnotationWorkflowCommandAdapter
    {
        private readonly AnnotationWorkflowCommandAdapterContext context;
        private bool isNoObjectCompletionRunning;
        private bool isSaveAndNextRunning;

        internal AnnotationWorkflowCommandAdapter(AnnotationWorkflowCommandAdapterContext context)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
        }

        #region Commands
        internal void ExecuteLoadSampleCommand()
        {
            if (IsCloseApproved())
            {
                return;
            }

            context.TryLoadStartupSampleImage?.Invoke();
        }

        internal void ExecuteAddSampleRoiCommand()
        {
            if (IsCloseApproved())
            {
                return;
            }

            Size activeImageSize = context.ActiveImageSizeProvider?.Invoke() ?? Size.Empty;
            if (activeImageSize.IsEmpty)
            {
                context.AppendLog?.Invoke("박스 라벨을 추가하려면 이미지를 먼저 불러오세요.");
                return;
            }

            int width = Math.Max(20, activeImageSize.Width / 5);
            int height = Math.Max(20, activeImageSize.Height / 5);
            int x = Math.Max(0, (activeImageSize.Width - width) / 2);
            int y = Math.Max(0, (activeImageSize.Height - height) / 2);
            var roi = new Rectangle(x, y, width, height);

            context.RegisterAnnotationHistoryBeforeChange?.Invoke("가이드 박스 추가");
            context.ManualRois?.Add(roi);
            context.ManualRoiClassNames?.Add(FirstNonEmpty(
                context.SelectedClassNameProvider?.Invoke(),
                "Defect"));
            context.ManualRoiShapeKinds?.Add(CanvasRoiShapeKind.Rectangle);
            context.ManualRoiOverlayIds?.Add(string.Empty);
            context.RedrawReviewRois?.Invoke();
            context.RefreshObjectList?.Invoke();
            context.ShowSavedLabelsWorkflowView?.Invoke();
            context.AppendLog?.Invoke($"박스 라벨 추가: {roi.X},{roi.Y},{roi.Width},{roi.Height}");
        }

        internal void ExecuteSaveAnnotationsCommand()
            => SaveAnnotations();

        internal bool SaveAnnotationsForReview()
        {
            if (IsCloseApproved() || context.IsLabelingStageActive?.Invoke() == false) return false;
            context.CompletePendingAnnotationEdits?.Invoke();
            return SaveAnnotations().Succeeded;
        }

        private AnnotationSaveOutcome SaveAnnotations()
        {
            if (IsCloseApproved())
            {
                return AnnotationSaveOutcome.Failed;
            }

            context.AppendLog?.Invoke("라벨 저장 명령 호출");
            AnnotationSaveOutcome save = context.SaveCurrentAnnotations?.Invoke()
                ?? AnnotationSaveOutcome.Failed;
            context.AppendLog?.Invoke(
                $"라벨 저장 결과: 성공:{save.Succeeded} 객체:{save.SavedCount}");
            if (save.Succeeded)
            {
                if (save.SavedCount > 0)
                {
                    context.MarkActiveImageConfirmed?.Invoke();
                }
                else if ((context.PendingCandidateCountProvider?.Invoke() ?? 0) == 0)
                {
                    context.MarkActiveImageNoCandidate?.Invoke();
                }

                context.AppendLog?.Invoke(save.SavedCount == 0
                    ? OpenVisionLab.OpenVisionLanguageService.T("WpfCanvas.Save.EmptyState.Log")
                    : $"YOLO 라벨 저장. 객체:{save.SavedCount}  {context.BuildLabelPathSummary?.Invoke()}");
                return save;
            }

            context.MarkAnnotationSaveFailed?.Invoke(
                "라벨 파일을 저장하지 못했습니다. 저장 경로 상태를 확인한 뒤 다시 시도하세요.");
            context.AppendLog?.Invoke(
                "라벨 저장이 완료되지 않았습니다. 저장 상태를 확인하고 다시 시도하세요.");
            return save;
        }

        internal void ExecuteSaveAndNextCommand()
        {
            if (IsCloseApproved() || isSaveAndNextRunning || context.IsLabelingStageActive?.Invoke() == false)
            {
                return;
            }

            isSaveAndNextRunning = true;
            try
            {
                context.SetSaveAndNextGuidance?.Invoke(string.Empty);
                if (!(context.HasActiveImage?.Invoke() ?? false)) return;
                context.CompletePendingAnnotationEdits?.Invoke();
                if (!(context.HasCanvasLabelObjects?.Invoke() ?? false))
                {
                    if (context.IsNoObjectSelected?.Invoke() == true)
                    {
                        ExecuteCompleteNoObjectAndNextCommand();
                        return;
                    }
                    context.SetSaveAndNextGuidance?.Invoke("라벨이 없습니다. 객체가 없는 이미지면 ‘객체 없음’을 선택하세요.");
                    return;
                }

                AnnotationSaveOutcome save = SaveAnnotations();
                if (!save.Succeeded || IsCloseApproved()) return;
                NavigateAfterSave();
            }
            finally
            {
                isSaveAndNextRunning = false;
            }
        }

        internal void ExecuteNoObjectSelectionChanged(bool selected)
        {
            if (IsCloseApproved() || context.IsLabelingStageActive?.Invoke() == false || context.HasActiveImage?.Invoke() != true) return;
            context.MarkAnnotationsDirty?.Invoke(selected ? "객체 없음 선택" : "객체 없음 해제");
            context.SetSaveAndNextGuidance?.Invoke(selected ? "객체 없음으로 표시 · Ctrl+Enter로 저장하고 다음" : string.Empty);
        }

        internal void ExecuteCompleteNoObjectAndNextCommand()
        {
            if (IsCloseApproved() || isNoObjectCompletionRunning)
            {
                return;
            }

            isNoObjectCompletionRunning = true;
            try
            {
                ExecuteCompleteNoObjectAndNextCore();
            }
            finally
            {
                isNoObjectCompletionRunning = false;
            }
        }

        private void ExecuteCompleteNoObjectAndNextCore()
        {

            if (!(context.HasActiveImage?.Invoke() ?? false))
            {
                context.AppendLog?.Invoke("객체 없음으로 완료할 이미지를 먼저 열어주세요.");
                return;
            }

            int pendingCandidateCount = context.PendingCandidateCountProvider?.Invoke() ?? 0;
            if (pendingCandidateCount > 0)
            {
                context.ShowCandidateReviewWorkflowView?.Invoke();
                context.AppendLog?.Invoke(
                    $"남은 AI 후보 {pendingCandidateCount}개를 먼저 확정하거나 숨긴 뒤 객체 없음으로 완료하세요.");
                return;
            }

            if (context.HasCanvasLabelObjects?.Invoke() == true)
            {
                context.ShowSavedLabelsWorkflowView?.Invoke();
                context.AppendLog?.Invoke(
                    "현재 이미지에 라벨된 객체가 있습니다. 객체 없음으로 완료하려면 기존 라벨을 먼저 삭제하세요.");
                return;
            }

            if (!(context.SaveCurrentEmptyAnnotations?.Invoke() ?? false))
            {
                context.MarkAnnotationSaveFailed?.Invoke(
                    "객체 없음 라벨을 저장하지 못했습니다. 저장 경로 상태를 확인한 뒤 다시 시도하세요.");
                context.AppendLog?.Invoke(
                    "객체 없음 라벨 저장이 완료되지 않았습니다. 저장 상태를 확인하고 다시 시도하세요.");
                return;
            }

            if (IsCloseApproved()) return;
            context.MarkActiveImageNoCandidate?.Invoke();
            context.RefreshYoloTrainingStepCompletion?.Invoke();
            context.AppendLog?.Invoke(
                $"객체 없음으로 완료: {context.BuildLabelPathSummary?.Invoke()}");
            NavigateAfterSave();
        }

        private void NavigateAfterSave()
        {
            ImageQueueNavigationResult result = context.OpenNextIncompleteQueueImage?.Invoke() ?? default;
            if (IsCloseApproved()) return;

            switch (result.Status)
            {
                case ImageQueueNavigationStatus.NoIncompleteImages:
                    context.FinishQueueCompletionAndGuideDatasetCheck?.Invoke();
                    break;
                case ImageQueueNavigationStatus.IncompleteImagesOutsideFilter:
                    context.SetLocalizedSaveAndNextGuidance?.Invoke("WpfCanvas.SaveNext.OutsideFilter", string.Empty);
                    break;
                case ImageQueueNavigationStatus.LoadFailed:
                    context.SetLocalizedSaveAndNextGuidance?.Invoke("WpfCanvas.SaveNext.LoadFailed", Path.GetFileName(result.ImagePath));
                    break;
                case ImageQueueNavigationStatus.QueueUnavailable:
                    context.SetLocalizedSaveAndNextGuidance?.Invoke("WpfCanvas.SaveNext.QueueUnavailable", string.Empty);
                    break;
            }
        }

        private bool IsCloseApproved()
            => context.IsApplicationCloseApproved?.Invoke() == true;

        private static string FirstNonEmpty(string value, string fallback)
            => string.IsNullOrWhiteSpace(value) ? fallback : value;
        #endregion
    }

    internal readonly struct AnnotationSaveOutcome
    {
        internal static AnnotationSaveOutcome Failed => new AnnotationSaveOutcome(false, 0);

        internal AnnotationSaveOutcome(bool succeeded, int savedCount)
        {
            Succeeded = succeeded;
            SavedCount = savedCount;
        }

        internal bool Succeeded { get; }
        internal int SavedCount { get; }
    }

    internal sealed class AnnotationWorkflowCommandAdapterContext
    {
        internal Func<bool> IsApplicationCloseApproved { get; init; }
        internal Func<bool> TryLoadStartupSampleImage { get; init; }
        internal Func<Size> ActiveImageSizeProvider { get; init; }
        internal Func<string> ActiveImagePathProvider { get; init; }
        internal Func<string> SelectedClassNameProvider { get; init; }
        internal Action<string> RegisterAnnotationHistoryBeforeChange { get; init; }
        internal IList<Rectangle> ManualRois { get; init; }
        internal IList<string> ManualRoiClassNames { get; init; }
        internal IList<CanvasRoiShapeKind> ManualRoiShapeKinds { get; init; }
        internal IList<string> ManualRoiOverlayIds { get; init; }
        internal Action RedrawReviewRois { get; init; }
        internal Action RefreshObjectList { get; init; }
        internal Action ShowSavedLabelsWorkflowView { get; init; }
        internal Func<AnnotationSaveOutcome> SaveCurrentAnnotations { get; init; }
        internal Action<string> MarkAnnotationSaveFailed { get; init; }
        internal Action MarkActiveImageConfirmed { get; init; }
        internal Func<bool> HasActiveImage { get; init; }
        internal Func<bool> IsLabelingStageActive { get; init; }
        internal Action CompletePendingAnnotationEdits { get; init; }
        internal Action<string> SetSaveAndNextGuidance { get; init; }
        internal Action<string, string> SetLocalizedSaveAndNextGuidance { get; init; }
        internal Func<bool> IsNoObjectSelected { get; init; }
        internal Action<string> MarkAnnotationsDirty { get; init; }
        internal Func<int> PendingCandidateCountProvider { get; init; }
        internal Action ShowCandidateReviewWorkflowView { get; init; }
        internal Func<bool> HasCanvasLabelObjects { get; init; }
        internal Func<bool> SaveCurrentEmptyAnnotations { get; init; }
        internal Action MarkActiveImageNoCandidate { get; init; }
        internal Action RefreshYoloTrainingStepCompletion { get; init; }
        internal Func<ImageQueueNavigationResult> OpenNextIncompleteQueueImage { get; init; }
        internal Action FinishQueueCompletionAndGuideDatasetCheck { get; init; }
        internal Func<string> BuildLabelPathSummary { get; init; }
        internal Action<string> AppendLog { get; init; }
    }
}
