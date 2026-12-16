using MvcVisionSystem._1._Core;
using MvcVisionSystem.DrawObject;
using MvcVisionSystem.Yolo;
using OpenVisionLab.ImageCanvas.CanvasShapes;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.CompilerServices;

namespace MvcVisionSystem
{
    /// <summary>
    /// Owns the WPF annotation history call path while the history service owns
    /// bounded undo/redo state. The adapter maps snapshots to the Shell's live
    /// collections and presentation callbacks without referencing WPF controls.
    /// </summary>
    internal sealed class AnnotationHistoryAdapter
    {
        private readonly AnnotationHistoryAdapterContext context;
        private readonly AnnotationHistoryWorkflowService workflowService;
        private readonly ConditionalWeakTable<WpfAnnotationHistorySnapshot, object> previousBoxSnapshots = new();
        private object previousBoxUndoScope;
        private long previousBoxDirtyRevision;
        private bool suppressAnnotationHistory;
        private string activeRoiEditHistoryOverlayId = string.Empty;

        internal AnnotationHistoryAdapter(AnnotationHistoryAdapterContext context)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
            workflowService = context.AnnotationHistoryWorkflowService ?? new AnnotationHistoryWorkflowService();
            ArgumentNullException.ThrowIfNull(context.ManualRois);
            ArgumentNullException.ThrowIfNull(context.ManualRoiClassNames);
            ArgumentNullException.ThrowIfNull(context.ManualRoiShapeKinds);
            ArgumentNullException.ThrowIfNull(context.ManualRoiOverlayIds);
            ArgumentNullException.ThrowIfNull(context.ManualSegments);
            ArgumentNullException.ThrowIfNull(context.PendingCandidates);
            ArgumentNullException.ThrowIfNull(context.ConfirmedCandidates);
            ArgumentNullException.ThrowIfNull(context.MarkAnnotationsDirty);
            ArgumentNullException.ThrowIfNull(context.ApplyToolState);
        }

        internal AnnotationHistoryWorkflowService WorkflowService => workflowService;

        internal WpfAnnotationHistorySnapshot CaptureAnnotationHistory(string actionName)
        {
            WpfAnnotationHistorySnapshot snapshot = AnnotationHistoryService.Capture(
                actionName,
                context.ManualRois.ToList(),
                context.ManualRoiClassNames.ToList(),
                context.ManualRoiShapeKinds.ToList(),
                context.ManualSegments.ToList(),
                context.PendingCandidates.ToList(),
                context.ConfirmedCandidates.ToList());
            snapshot.NoObjectSelected = context.NoObjectSelectionProvider?.Invoke();
            return snapshot;
        }

        internal WpfAnnotationHistorySnapshot CaptureManualRoiHistory(string actionName)
        {
            WpfAnnotationHistorySnapshot snapshot = AnnotationHistoryService.CaptureManualRoiList(
                actionName,
                context.ManualRois.ToList(),
                context.ManualRoiClassNames.ToList(),
                context.ManualRoiShapeKinds.ToList());
            snapshot.NoObjectSelected = context.NoObjectSelectionProvider?.Invoke();
            return snapshot;
        }

        internal void RegisterAnnotationHistoryBeforeChange(string actionName, bool markDirty = true)
            => PushAnnotationHistorySnapshot(CaptureAnnotationHistory(actionName), markDirty);

        internal bool RegisterPreviousBoxHistoryBeforeChange(string actionName)
        {
            if (suppressAnnotationHistory)
                return false;

            WpfAnnotationHistorySnapshot snapshot = CaptureAnnotationHistory(actionName);
            if (context.DirtyState?.IsDirty == false && context.IsUnlabeledBaseline?.Invoke() == true && IsEmptyAnnotation())
            {
                previousBoxUndoScope = context.GetPreviousBoxUndoScope?.Invoke();
                previousBoxDirtyRevision = context.DirtyState.Revision;
            }

            if (!IsPreviousBoxSequenceCurrent())
            {
                PushAnnotationHistorySnapshot(snapshot);
                return false;
            }

            workflowService.Push(snapshot);
            previousBoxSnapshots.Add(snapshot, previousBoxUndoScope);
            context.MarkAnnotationsDirty(actionName);
            previousBoxDirtyRevision = context.DirtyState.Revision;
            RefreshAnnotationHistoryToolState();
            return true;
        }

        internal void RegisterRoiEditHistoryBeforeChange(string overlayId, string actionName)
        {
            string normalizedOverlayId = overlayId ?? string.Empty;
            if (string.Equals(activeRoiEditHistoryOverlayId, normalizedOverlayId, StringComparison.Ordinal))
            {
                return;
            }

            RegisterAnnotationHistoryBeforeChange(actionName);
            activeRoiEditHistoryOverlayId = normalizedOverlayId;
        }

        internal void PushAnnotationHistorySnapshot(WpfAnnotationHistorySnapshot snapshot, bool markDirty = true)
        {
            if (suppressAnnotationHistory || snapshot == null)
            {
                return;
            }

            previousBoxUndoScope = null;
            if (workflowService.Push(snapshot) && markDirty)
            {
                context.MarkAnnotationsDirty(snapshot.ActionName);
            }

            RefreshAnnotationHistoryToolState();
        }

        internal void ClearAnnotationHistory()
        {
            previousBoxUndoScope = null;
            workflowService.Clear();
            activeRoiEditHistoryOverlayId = string.Empty;
            RefreshAnnotationHistoryToolState();
        }

        internal void ResetActiveRoiEditHistory()
            => activeRoiEditHistoryOverlayId = string.Empty;

        internal void RefreshAnnotationHistoryToolState()
        {
            bool hasPendingMaskStrokeUndo = context.HasPendingMaskStrokeUndoWork?.Invoke() == true;
            AnnotationHistoryToolState toolState = workflowService.GetToolState(
                hasPendingMaskStrokeUndo,
                context.GetPendingMaskStrokeUndoActionName?.Invoke());
            context.ApplyToolState(toolState);
            context.ApplyRecentHistory?.Invoke(workflowService.GetRecentUndoActionNames());
        }

        internal bool UndoWpfAnnotationHistory()
        {
            context.CompleteMaskAnnotationStroke?.Invoke();
            context.FlushQueuedMaskStrokeCommits?.Invoke();
            if (!workflowService.TryUndo(
                    CaptureHistoryForOppositeStack,
                    out AnnotationHistoryTransition transition))
            {
                context.SetYoloCommandStatus?.Invoke("되돌릴 편집 이력이 없습니다.", false);
                return false;
            }

            bool restoredUnlabeled = RestoreHistoryTransition(transition.Target);
            string displayActionName = transition.DisplayActionName;
            context.SetYoloCommandStatus?.Invoke($"되돌리기: {displayActionName}", false);
            context.AppendLog?.Invoke($"되돌리기: {displayActionName}");
            if (!restoredUnlabeled) MarkHistoryTransitionDirty($"되돌리기 {displayActionName}");
            RefreshAnnotationHistoryToolState();
            return true;
        }

        internal void ExecuteUndoAnnotationCommand()
            => UndoWpfAnnotationHistory();

        internal void ExecuteRedoAnnotationCommand()
            => RedoWpfAnnotationHistory();

        internal bool RedoWpfAnnotationHistory()
        {
            context.CompleteMaskAnnotationStroke?.Invoke();
            context.FlushQueuedMaskStrokeCommits?.Invoke();
            if (!workflowService.TryRedo(
                    CaptureHistoryForOppositeStack,
                    out AnnotationHistoryTransition transition))
            {
                context.SetYoloCommandStatus?.Invoke("다시 실행할 편집 이력이 없습니다.", false);
                return false;
            }

            RestoreHistoryTransition(transition.Target);
            string displayActionName = transition.DisplayActionName;
            context.SetYoloCommandStatus?.Invoke(string.Format(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.AnnotationHistoryAdapter.RedoStatus"), displayActionName), false);
            context.AppendLog?.Invoke(string.Format(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.AnnotationHistoryAdapter.RedoStatus"), displayActionName));
            MarkHistoryTransitionDirty(string.Format(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.AnnotationHistoryAdapter.RedoReason"), displayActionName));
            RefreshAnnotationHistoryToolState();
            return true;
        }

        private WpfAnnotationHistorySnapshot CaptureHistoryForOppositeStack(
            string actionName,
            WpfAnnotationHistorySnapshot target)
        {
            WpfAnnotationHistorySnapshot opposite = AnnotationHistoryService.CaptureMaskDeltaInverse(
                    actionName,
                    target,
                    context.ManualSegments.ToList())
                ?? CaptureAnnotationHistory(actionName);

            // Only the recorded transfer and its actual Undo/Redo counterparts can return to the unlabeled baseline.
            if (previousBoxSnapshots.TryGetValue(target, out object sequence)
                && ReferenceEquals(sequence, previousBoxUndoScope) && IsPreviousBoxSequenceCurrent())
                previousBoxSnapshots.Add(opposite, sequence);
            else
                previousBoxUndoScope = null;

            return opposite;
        }

        private bool RestoreHistoryTransition(WpfAnnotationHistorySnapshot target)
        {
            bool trackedTransfer = previousBoxUndoScope != null;
            RestoreAnnotationHistorySnapshot(target, refreshQueueStatus: !trackedTransfer);
            if (!trackedTransfer)
                return false;

            if (!IsPreviousBoxSequenceCurrent())
            {
                previousBoxUndoScope = null;
                context.RefreshActiveImageQueueStatus?.Invoke(context.PendingCandidates.Count > 0);
                return false;
            }

            if (!IsEmptyAnnotation())
                return false;

            context.RestoreUnlabeledBaseline();
            previousBoxDirtyRevision = context.DirtyState.Revision;
            return true;
        }

        private bool IsPreviousBoxSequenceCurrent()
            => previousBoxUndoScope != null && context.RestoreUnlabeledBaseline != null
                && context.DirtyState?.Revision == previousBoxDirtyRevision
                && Equals(previousBoxUndoScope, context.GetPreviousBoxUndoScope?.Invoke());

        private bool IsEmptyAnnotation()
            => context.ManualRois.Count == 0 && context.ManualRoiClassNames.Count == 0
                && context.ManualRoiShapeKinds.Count == 0 && context.ManualRoiOverlayIds.Count == 0
                && context.ManualSegments.Count == 0 && context.PendingCandidates.Count == 0
                && context.ConfirmedCandidates.Count == 0 && context.NoObjectSelectionProvider?.Invoke() == false;

        private void MarkHistoryTransitionDirty(string reason)
        {
            context.MarkAnnotationsDirty(reason);
            if (previousBoxUndoScope != null)
                previousBoxDirtyRevision = context.DirtyState.Revision;
        }

        internal void RestoreAnnotationHistorySnapshot(WpfAnnotationHistorySnapshot snapshot)
        {
            previousBoxUndoScope = null;
            RestoreAnnotationHistorySnapshot(snapshot, refreshQueueStatus: true);
        }

        private void RestoreAnnotationHistorySnapshot(WpfAnnotationHistorySnapshot snapshot, bool refreshQueueStatus)
        {
            context.CancelPendingIntelligentScissors?.Invoke();
            suppressAnnotationHistory = true;
            try
            {
                AnnotationHistoryService.Restore(
                    snapshot,
                    context.ManualRois,
                    context.ManualRoiClassNames,
                    context.ManualRoiShapeKinds,
                    context.ManualRoiOverlayIds,
                    context.ManualSegments,
                    context.PendingCandidates,
                    context.ConfirmedCandidates);

                activeRoiEditHistoryOverlayId = string.Empty;
                context.ResetPolygonAnnotation?.Invoke();
                context.ResetMaskStrokeStateAfterHistoryRestore?.Invoke();
                context.ClearMaskStrokePreview?.Invoke();
                context.EnsureManualRoiMetadataCount?.Invoke();
                context.RefreshPolygonOverlays?.Invoke();
                context.RefreshObjectList?.Invoke();
                context.RefreshCandidateList?.Invoke();
                context.RedrawReviewRois?.Invoke();
                context.PopulateClassList?.Invoke();
                context.UpdateDetectionResultOverlay?.Invoke();
                if (refreshQueueStatus)
                    context.RefreshActiveImageQueueStatus?.Invoke(context.PendingCandidates.Count > 0);
                context.RefreshSmartMaskCommandState?.Invoke();
                if (snapshot.NoObjectSelected.HasValue) context.RestoreNoObjectSelection?.Invoke(snapshot.NoObjectSelected.Value);
                context.SetPythonStatus?.Invoke($"추론: 대기 {context.PendingCandidates.Count} / 확정 {context.ConfirmedCandidates.Count}");
            }
            finally
            {
                suppressAnnotationHistory = false;
            }
        }
    }

    internal sealed class AnnotationHistoryAdapterContext
    {
        internal AnnotationHistoryWorkflowService AnnotationHistoryWorkflowService { get; init; }
        internal Func<bool> NoObjectSelectionProvider { get; init; }
        internal Action<bool> RestoreNoObjectSelection { get; init; }
        internal IList<Rectangle> ManualRois { get; init; }
        internal IList<string> ManualRoiClassNames { get; init; }
        internal IList<CanvasRoiShapeKind> ManualRoiShapeKinds { get; init; }
        internal IList<string> ManualRoiOverlayIds { get; init; }
        internal IList<LabelingSegmentationObject> ManualSegments { get; init; }
        internal IList<YoloWorkerSmokeCandidate> PendingCandidates { get; init; }
        internal IList<YoloWorkerSmokeCandidate> ConfirmedCandidates { get; init; }
        internal Func<bool> HasPendingMaskStrokeUndoWork { get; init; }
        internal Func<string> GetPendingMaskStrokeUndoActionName { get; init; }
        internal Action CompleteMaskAnnotationStroke { get; init; }
        internal Action FlushQueuedMaskStrokeCommits { get; init; }
        internal Action CancelPendingIntelligentScissors { get; init; }
        internal Action ResetPolygonAnnotation { get; init; }
        internal Action ResetMaskStrokeStateAfterHistoryRestore { get; init; }
        internal Action ClearMaskStrokePreview { get; init; }
        internal Action EnsureManualRoiMetadataCount { get; init; }
        internal Action RefreshPolygonOverlays { get; init; }
        internal Action RefreshObjectList { get; init; }
        internal Action RefreshCandidateList { get; init; }
        internal Action RedrawReviewRois { get; init; }
        internal Action PopulateClassList { get; init; }
        internal Action UpdateDetectionResultOverlay { get; init; }
        internal Action<bool> RefreshActiveImageQueueStatus { get; init; }
        internal Action RefreshSmartMaskCommandState { get; init; }
        internal Action<string> SetPythonStatus { get; init; }
        internal Action<string, bool> SetYoloCommandStatus { get; init; }
        internal Action<string> AppendLog { get; init; }
        internal Action<string> MarkAnnotationsDirty { get; init; }
        internal AnnotationDirtyState DirtyState { get; init; }
        internal Func<bool> IsUnlabeledBaseline { get; init; }
        internal Func<object> GetPreviousBoxUndoScope { get; init; }
        internal Action RestoreUnlabeledBaseline { get; init; }
        internal Action<AnnotationHistoryToolState> ApplyToolState { get; init; }
        internal Action<IReadOnlyList<string>> ApplyRecentHistory { get; init; }
    }
}
