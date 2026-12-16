using MvcVisionSystem._1._Core;
using MvcVisionSystem.Yolo;
using OpenVisionLab.ImageCanvas.Canvas;
using OpenVisionLab.ImageCanvas.CanvasShapes;
using OpenVisionLab.ImageCanvas.ViewModels;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;

namespace MvcVisionSystem
{
    internal sealed record SmartMaskDifference(int Step, int Version, byte[] Added, byte[] Removed,
        int AddedCount, int RemovedCount);

    /// <summary>
    /// Owns the Smart Mask prompt and candidate workflow.
    /// Python execution and prompt-session state remain in their existing services;
    /// candidate confirmation and overlay rendering remain with their existing owners.
    /// </summary>
    internal sealed class SmartMaskWorkflowAdapter
    {
        private readonly SmartMaskWorkflowService workflowService;
        private readonly SmartMaskPromptSessionService promptSession;
        private readonly MaskCandidateEditBufferService candidateEditBuffer = new MaskCandidateEditBufferService();
        private readonly MaskAnnotationService maskAnnotationService = new MaskAnnotationService();
        private readonly SmartMaskWorkflowAdapterContext context;
        private SmartMaskDifference difference;
        internal bool KeptPreviousMask { get; private set; }
        private bool isLatestGenerationLoopActive;
        private bool hasLatestGenerationPending;
        private long latestGenerationVersion;
        private Point? lastCandidateStrokePoint;
        private bool candidateStrokeActive;
        private PolygonAnnotationService candidatePolygonDraft;
        private bool candidateRedrawEdgeDraft;
        private YoloWorkerSmokeCandidate candidatePolygonDraftOwner;
        private MaskRegionOperation candidateRegionOperation = MaskRegionOperation.Add;
        private bool candidateApplyToSelectedObject;
        private bool candidateReplaceSelectedObject;
        private (string ObjectId, int ComponentIndex) selectedObjectPromptTarget;

        private static readonly TimeSpan LatestGenerationDebounce = TimeSpan.FromMilliseconds(180);

        private LabelingProjectData Data => context.DataProvider?.Invoke();
        private CandidateReviewStateService CandidateReviewState => context.CandidateReviewState;
        private WpfCanvasPanelViewModel CanvasPanelViewModel => context.CanvasPanelViewModel;
        private RoiImageCanvasViewModel MainCanvasViewModel => context.MainCanvasViewModel;
        private Bitmap ActiveImageBitmap => context.ActiveImageBitmapProvider?.Invoke();
        private Size ActiveImageSize => context.ActiveImageSizeProvider?.Invoke() ?? Size.Empty;
        private string ActiveImagePath => context.ActiveImagePathProvider?.Invoke() ?? string.Empty;
        private WpfAnnotationTool ActiveAnnotationTool => context.ActiveAnnotationToolProvider?.Invoke() ?? WpfAnnotationTool.Select;
        private bool IsApplicationCloseApproved => context.IsApplicationCloseApproved?.Invoke() == true;

        internal SmartMaskWorkflowAdapter(
            SmartMaskWorkflowService workflowService,
            SmartMaskPromptSessionService promptSession,
            SmartMaskWorkflowAdapterContext context)
        {
            this.workflowService = workflowService ?? throw new ArgumentNullException(nameof(workflowService));
            this.promptSession = promptSession ?? throw new ArgumentNullException(nameof(promptSession));
            this.context = context ?? throw new ArgumentNullException(nameof(context));
            ArgumentNullException.ThrowIfNull(context.DataProvider);
            ArgumentNullException.ThrowIfNull(context.RecipeNameProvider);
            ArgumentNullException.ThrowIfNull(context.CandidateReviewState);
            ArgumentNullException.ThrowIfNull(context.ManualSegments);
            ArgumentNullException.ThrowIfNull(context.EnsureClassItem);
            promptSession.SessionReset += workflowService.Cancel;
        }

        internal void StartCandidateGeneration()
        {
            if (candidatePolygonDraft == null)
                _ = RunLatestGenerationLoopAsync(debounceFirstRequest: false);
        }

        internal void ActivateSmartMaskTool()
        {
            if (IsApplicationCloseApproved)
            {
                return;
            }

            RefreshSmartMaskCommandState();
            if (MainCanvasViewModel != null)
            {
                MainCanvasViewModel.IsTeachingMode = false;
                MainCanvasViewModel.IsImagePointInputMode = promptSession.HasSession
                    && promptSession.InputMode != WpfSmartMaskPointInputMode.None;
                MainCanvasViewModel.ImageViewer.SetViewMode(CanvasInteractionMode.None);
            }
        }

        private void RequestLatestCandidateGeneration()
        {
            hasLatestGenerationPending = true;
            latestGenerationVersion++;
            if (workflowService.IsRunning)
            {
                workflowService.Cancel();
                promptSession.InvalidatePendingGeneration();
            }

            if (!isLatestGenerationLoopActive)
            {
                _ = RunLatestGenerationLoopAsync(debounceFirstRequest: true);
            }
        }

        private async Task RunLatestGenerationLoopAsync(bool debounceFirstRequest)
        {
            if (isLatestGenerationLoopActive)
            {
                return;
            }

            isLatestGenerationLoopActive = true;
            bool shouldDebounce = debounceFirstRequest;
            try
            {
                do
                {
                    if (shouldDebounce)
                    {
                        await WaitForLatestGenerationDebounceAsync();
                        if (!hasLatestGenerationPending || !promptSession.HasSession)
                        {
                            break;
                        }
                    }

                    hasLatestGenerationPending = false;
                    await ExecuteCreateSmartMaskCandidateCommandAsync();
                    shouldDebounce = hasLatestGenerationPending;
                }
                while (hasLatestGenerationPending && !IsApplicationCloseApproved && promptSession.HasSession);
            }
            finally
            {
                isLatestGenerationLoopActive = false;
            }
        }

        private async Task WaitForLatestGenerationDebounceAsync()
        {
            long observedVersion;
            do
            {
                observedVersion = latestGenerationVersion;
                await Task.Delay(LatestGenerationDebounce);
            }
            while (observedVersion != latestGenerationVersion && !IsApplicationCloseApproved);
        }

        internal async Task ExecuteCreateSmartMaskCandidateCommandAsync()
        {
            if (IsApplicationCloseApproved || workflowService.IsRunning || candidateStrokeActive || candidatePolygonDraft != null)
            {
                return;
            }

            KeptPreviousMask = false;
            bool isStartingSession = !promptSession.HasSession;
            bool isStartingFromSelectedObject = false;
            int selectedObjectPromptIndex = -1;
            string promptOverlayId = string.Empty;
            Rectangle promptBounds = Rectangle.Empty;
            if (isStartingSession)
            {
                if (ActiveImageSize.IsEmpty || string.IsNullOrWhiteSpace(ActiveImagePath))
                {
                    RefreshSmartMaskCommandState(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.ImageRequired"));
                    AppendLog("스마트 마스크: 활성 이미지가 없습니다.");
                    return;
                }

                int promptIndex = FindSmartMaskPromptIndex();
                if (promptIndex >= 0)
                {
                    promptOverlayId = ObjectReviewSelectionService.GetManualRoiOverlayId(
                        context.ManualRoiOverlayIds,
                        promptIndex);
                    promptBounds = context.ManualRois[promptIndex];
                    string className = GetManualRoiClassName(promptIndex);
                    promptSession.Start(
                        ActiveImagePath,
                        GetCurrentSmartMaskRecipeName(),
                        promptBounds,
                        ResolveClassId(className),
                        className);
                }
                else if (TryGetSmartMaskStartingSegmentIndex(out selectedObjectPromptIndex))
                {
                    LabelingSegmentationObject selectedSegment = context.ManualSegments[selectedObjectPromptIndex];
                    promptBounds = selectedSegment?.Bounds ?? Rectangle.Empty;
                    if (!promptBounds.IsEmpty)
                    {
                        string className = string.IsNullOrWhiteSpace(selectedSegment.ClassName)
                            ? selectedSegment.ClassItem?.Text ?? "Defect"
                            : selectedSegment.ClassName;
                        promptSession.Start(
                            ActiveImagePath,
                            GetCurrentSmartMaskRecipeName(),
                            promptBounds,
                            ResolveClassId(className),
                            className);
                        isStartingFromSelectedObject = true;
                        selectedObjectPromptTarget = (selectedSegment.ObjectId, selectedSegment.ComponentIndex);
                        candidateReplaceSelectedObject = true;
                        candidateApplyToSelectedObject = true;
                    }
                }

                if (promptBounds.IsEmpty)
                {
                    RefreshSmartMaskCommandState(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.RegionRequired"));
                    AppendLog(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.RegionMissing"));
                    return;
                }
            }

            WpfSmartMaskPromptSnapshot snapshot = promptSession.Capture();
            Size requestSize = ActiveImageSize;
            if (!isStartingSession && !MatchesSmartMaskTarget())
            {
                return;
            }

            WpfSmartMaskPromptPoint localPoint = promptSession.GetLocalCorrectionPoint();
            if (promptSession.UseLocalCorrection)
            {
                if (localPoint == null) return;
                if (!IsCandidateEditAvailable() || !candidateEditBuffer.CanChangeLocalPoint(localPoint.Position, localPoint.Label == 1))
                {
                    KeepPreviousLocalMask(localPoint);
                    RefreshSmartMaskCommandState();
                    return;
                }
            }

            MobileSamBoxPromptRequest request = workflowService.BuildRequest(
                Data.ProjectSettings?.PythonModel,
                snapshot.ImagePath,
                snapshot.PromptBounds,
                snapshot.ClassId,
                snapshot.ClassName,
                snapshot.Points,
                promptSession.MaximumPolygonPoints);
            if (!request.IsValid)
            {
                string error = string.Join(" ", request.Errors);
                if (isStartingSession)
                {
                    ResetSmartMaskPromptSession();
                }

                KeepPreviousLocalMask(localPoint);
                RefreshSmartMaskCommandState(error);
                AppendLog("스마트 마스크 준비 실패: " + error);
                return;
            }

            if (MainCanvasViewModel != null)
            {
                MainCanvasViewModel.IsTeachingMode = false;
            }

            RefreshSmartMaskCommandState(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.Generating"));
            SetYoloCommandStatus("스마트 마스크 후보 생성 중...", isBusy: true);
            YoloWorkerSmokeCandidate previousCandidate = GetSelectedSmartMaskCandidate();
            var previousTarget = (candidateApplyToSelectedObject, candidateReplaceSelectedObject, selectedObjectPromptTarget);
            Task<SmartMaskWorkflowResult> workflowTask = workflowService.RunAsync(
                new SmartMaskWorkflowRequest { Prompt = request });
            RefreshSmartMaskCommandState(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.Generating"));
            SmartMaskWorkflowResult workflowResult = await workflowTask;

            if (IsApplicationCloseApproved)
            {
                return;
            }

            if (!workflowResult.Started)
            {
                KeepPreviousLocalMask(localPoint);
                RefreshSmartMaskCommandState("스마트 마스크 후보 생성이 이미 실행 중이거나 종료된 상태입니다.");
                return;
            }

            if (workflowResult.IsCanceled)
            {
                KeepPreviousLocalMask(localPoint);
                RefreshSmartMaskCommandState(OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Status.CancelGuide"));
                SetYoloCommandStatus(OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Status.Canceled"), isBusy: false);
                AppendLog(OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Log.Canceled"));
                return;
            }

            if (workflowResult.Error != null)
            {
                KeepPreviousLocalMask(localPoint);
                string workflowError = workflowResult.Error.Message;
                RefreshSmartMaskCommandState(workflowError);
                SetYoloCommandStatus(OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Status.FailedPrefix") + " " + workflowError, isBusy: false);
                AppendLog(OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Status.FailedPrefix") + " " + workflowError);
                return;
            }

            MobileSamBoxPromptResult result = workflowResult.Result;
            if (!promptSession.Matches(
                    snapshot,
                    ActiveImagePath,
                    GetCurrentSmartMaskRecipeName())
                || requestSize != ActiveImageSize
                || candidateStrokeActive || candidatePolygonDraft != null
                || (!isStartingSession && (!MatchesSmartMaskTarget()
                    || !ReferenceEquals(previousCandidate, GetSelectedSmartMaskCandidate())
                    || previousTarget != (candidateApplyToSelectedObject, candidateReplaceSelectedObject, selectedObjectPromptTarget))))
            {
                KeepPreviousLocalMask(localPoint);
                RefreshSmartMaskCommandState("이미지, 레시피 또는 프롬프트가 변경되어 이전 결과를 적용하지 않았습니다.");
                AppendLog("스마트 마스크 결과 무시: 실행 중 이미지, 레시피 또는 프롬프트가 변경되었습니다.");
                return;
            }

            var candidate = result?.Candidate;
            var alternative = snapshot.Points.Count > 0 ? result?.AlternativeCandidate : null;
            bool validPrimary = TryRasterizePreview(candidate, out var previewSource, out byte[] previewMask);
            if (result?.Succeeded != true || (!validPrimary && localPoint == null))
            {
                if (isStartingSession)
                {
                    ResetSmartMaskPromptSession();
                }

                KeepPreviousLocalMask(localPoint);
                KeptPreviousMask |= !isStartingSession && result?.ErrorCode == "EmptyMask" && IsCandidateEditAvailable();
                string resultError = string.IsNullOrWhiteSpace(result?.Error)
                    ? OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.NoResult")
                    : result.Error;
                RefreshSmartMaskCommandState(resultError);
                SetYoloCommandStatus(OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Status.FailedPrefix") + " " + resultError, isBusy: false);
                AppendLog(OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Status.FailedPrefix") + " " + resultError);
                return;
            }

            // Match both proposed masks against the same edited preview before changing review or history.
            BitArray edit = null;
            MaskCandidateEditBufferService.ManualEdits inheritedEdits = null;
            if (!isStartingSession && IsCandidateEditAvailable())
            {
                edit = candidateEditBuffer.PackEdit();
                inheritedEdits = candidateEditBuffer.CaptureManualEdits(edit);
            }

            byte[] localBaseline = null;
            byte[] alternativeLocalBaseline = null;
            bool validAlternative = TryRasterizePreview(alternative, out var alternateSource, out var alternateMask);
            if (localPoint != null)
            {
                if (IsCandidateEditAvailable() && candidateEditBuffer.TryGetSnapshot(out var current))
                {
                    localBaseline = validPrimary ? BuildProtectedLocalCorrection(current, previewMask, localPoint, inheritedEdits) : null;
                    alternativeLocalBaseline = validAlternative ? BuildProtectedLocalCorrection(current, alternateMask, localPoint, inheritedEdits) : null;
                }
                if (localBaseline == null)
                {
                    if (alternativeLocalBaseline == null)
                    {
                        KeepPreviousLocalMask(localPoint);
                        RefreshSmartMaskCommandState();
                        return;
                    }

                    candidate = alternative;
                    previewSource = alternateSource;
                    previewMask = alternateMask;
                    localBaseline = alternativeLocalBaseline;
                    alternativeLocalBaseline = null;
                }
                if (alternativeLocalBaseline == null || alternativeLocalBaseline.AsSpan().SequenceEqual(localBaseline))
                    alternative = null;
            }
            else if (!validAlternative || !(inheritedEdits?.HasUnprotectedDifference(previewMask, alternateMask)
                ?? !alternateMask.AsSpan().SequenceEqual(previewMask)))
            {
                alternative = null;
            }

            if (isStartingSession && !isStartingFromSelectedObject)
            {
                int currentPromptIndex = ObjectReviewSelectionService.FindManualRoiIndexByOverlayId(
                    context.ManualRoiOverlayIds,
                    promptOverlayId);
                if (currentPromptIndex < 0 || context.ManualRois[currentPromptIndex] != promptBounds)
                {
                    promptSession.Reset();
                    RefreshSmartMaskCommandState("프롬프트 박스가 변경되어 후보를 적용하지 않았습니다.");
                    AppendLog("스마트 마스크 결과 무시: 프롬프트 박스가 변경되었습니다.");
                    return;
                }

                RegisterAnnotationHistoryBeforeChange("박스를 스마트 마스크 프롬프트로 전환", markDirty: false);
                context.ManualRois.RemoveAt(currentPromptIndex);
                RemoveAtIfPresent(context.ManualRoiClassNames, currentPromptIndex);
                RemoveAtIfPresent(context.ManualRoiShapeKinds, currentPromptIndex);
                RemoveAtIfPresent(context.ManualRoiOverlayIds, currentPromptIndex);
            }
            else if (isStartingSession && isStartingFromSelectedObject)
            {
                if (!TryGetSmartMaskStartingSegmentIndex(out int currentSelectedIndex)
                    || currentSelectedIndex != selectedObjectPromptIndex
                    || context.ManualSegments[currentSelectedIndex]?.Bounds != promptBounds
                    || !MatchesSelectedObjectPromptTarget(context.ManualSegments[currentSelectedIndex]))
                {
                    promptSession.Reset();
                    candidateApplyToSelectedObject = false;
                    candidateReplaceSelectedObject = false;
                    selectedObjectPromptTarget = default;
                    RefreshSmartMaskCommandState("선택 객체가 변경되어 후보를 적용하지 않았습니다.");
                    AppendLog("스마트 마스크 결과 무시: 선택 객체가 변경되었습니다.");
                    return;
                }

                RegisterAnnotationHistoryBeforeChange("선택 폴리곤을 스마트 마스크 프롬프트로 전환", markDirty: false);
            }
            else
            {
                RegisterAnnotationHistoryBeforeChange("스마트 마스크 후보 다시 생성", markDirty: false);
            }

            if (!isStartingSession && IsCandidateEditAvailable())
                promptSession.SaveCurrentEdit(requestSize, edit);
            // Record the new step before review callbacks can reopen its edit buffer.
            ResetSmartMaskCandidateEditBuffer(clearSelectedObjectOrigin: false);
            promptSession.RecordCandidate(candidate, alternative, inheritedEdits,
                localBaseline, alternative == null ? null : alternativeLocalBaseline, requestSize);
            bool keepSegmentationLabelingWorkflow =
                Data.ProjectSettings?.DatasetPurpose == LabelingDatasetPurpose.Segmentation;
            if (isStartingFromSelectedObject || keepSegmentationLabelingWorkflow)
            {
                context.ApplyDetectionCandidatesPreservingConfirmedInCurrentWorkflow?.Invoke(
                    new[] { candidate },
                    true);
            }
            else
            {
                context.ApplyDetectionCandidatesPreservingConfirmed?.Invoke(
                    new[] { candidate },
                    true);
            }
            promptSession.SetInputMode(WpfSmartMaskPointInputMode.Positive);
            // Candidate point input is a labeling action in the reference workflow.
            // The polygon tool must not consume the next click as another polygon vertex.
            context.SelectAnnotationTool?.Invoke(WpfAnnotationTool.Select, false);
            if (MainCanvasViewModel != null)
            {
                MainCanvasViewModel.IsImagePointInputMode = true;
            }
            EnsureCandidateEditSession(candidate, previewSource, previewMask);
            RefreshPolygonOverlays();
            SetYoloCommandStatus(result.Summary + OpenVisionLab.OpenVisionLanguageService.T("WpfSmartMask.Status.Unaccepted"), isBusy: false);
            AppendLog($"{result.Summary} / {result.RuntimeSummary} / mask area {result.MaskArea}");
            RefreshSmartMaskCommandState("자동 후보가 부족할 때 보정 옵션에서 한 점을 추가하고 다시 생성해 비교하세요. 확정 전에는 저장되지 않습니다.");
        }

        private static byte[] BuildProtectedLocalCorrection(MaskCandidateEditSnapshot current, byte[] proposal,
            WpfSmartMaskPromptPoint point, MaskCandidateEditBufferService.ManualEdits inheritedEdits)
        {
            if (inheritedEdits != null)
            {
                proposal = (byte[])proposal.Clone();
                inheritedEdits.Apply(proposal);
            }
            return MaskRegionAlgebraService.BuildLocalCorrection(
                current.MaskData, proposal, current.MaskSize, point.Position, point.Label == 1);
        }

        private void KeepPreviousLocalMask(WpfSmartMaskPromptPoint point)
        {
            if (point == null || !promptSession.MatchesContext(ActiveImagePath, GetCurrentSmartMaskRecipeName())
                || !promptSession.TryUndoLocalCorrectionPoint(point))
                return;

            KeptPreviousMask = IsCandidateEditAvailable();
            RefreshPolygonOverlays();
        }

        internal void ExecuteSetSmartMaskLocalCorrection(bool local)
        {
            if (!IsCandidateEditAvailable() || !MatchesSmartMaskTarget() || !CanSetCorrectionScope())
                return;
            if (local && !promptSession.IsCorrectionAtCurrentPoints) return;

            promptSession.SetLocalCorrection(local);
            RefreshCorrectionHistory();
        }

        private bool CanSetCorrectionScope()
            => !IsApplicationCloseApproved && !workflowService.IsRunning && !hasLatestGenerationPending
                && !candidateStrokeActive && candidatePolygonDraft == null;

        internal void ExecuteSetSmartMaskPointModeCommand(WpfSmartMaskPointInputMode mode)
        {
            if (!MatchesSmartMaskTarget() || workflowService.IsRunning)
            {
                return;
            }

            WpfSmartMaskPointInputMode nextMode = mode;
            promptSession.SetInputMode(nextMode);
            if (MainCanvasViewModel != null)
            {
                MainCanvasViewModel.IsTeachingMode = false;
                MainCanvasViewModel.IsImagePointInputMode = nextMode != WpfSmartMaskPointInputMode.None;
                MainCanvasViewModel.ImageViewer.SetViewMode(
                    ActiveAnnotationTool == WpfAnnotationTool.PanZoom
                        ? CanvasInteractionMode.Drag
                        : CanvasInteractionMode.None);
            }

            RefreshSmartMaskCommandState(nextMode == WpfSmartMaskPointInputMode.Positive
                ? "캔버스에서 객체에 포함할 위치를 클릭하세요."
                : nextMode == WpfSmartMaskPointInputMode.Negative
                    ? "캔버스에서 후보에서 제외할 위치를 클릭하세요."
                    : "보정점 입력을 종료했습니다.");
        }

        internal bool CanCancelSmartMaskGeneration
            => workflowService.IsRunning || (promptSession.UseLocalCorrection && hasLatestGenerationPending);

        internal void ExecuteCancelSmartMaskGenerationCommand()
        {
            if (!CanCancelSmartMaskGeneration) return;

            bool running = workflowService.IsRunning;
            hasLatestGenerationPending = false;
            if (promptSession.UseLocalCorrection)
            {
                KeepPreviousLocalMask(promptSession.GetLocalCorrectionPoint());
            }

            if (running)
            {
                workflowService.Cancel();
                promptSession.InvalidatePendingGeneration();
                RefreshSmartMaskCommandState("후보 생성을 취소하는 중입니다.");
            }
            else
            {
                RefreshSmartMaskCommandState();
            }
        }

        internal void ExecuteUndoSmartMaskPointCommand()
        {
            if (IsApplicationCloseApproved || workflowService.IsRunning || candidateStrokeActive
                || candidatePolygonDraft != null || !MatchesSmartMaskTarget())
                return;
            if (promptSession.GetLocalCorrectionPoint() is { } pendingPoint)
            {
                hasLatestGenerationPending = false;
                KeepPreviousLocalMask(pendingPoint);
                RefreshSmartMaskCommandState();
                return;
            }
            int previous = promptSession.PreviousPointStep();
            if (previous >= 0 && TrySelectSmartMaskCorrection(previous))
            {
                RefreshSelectedCorrection();
                return;
            }

            if (promptSession.UndoPoint())
            {
                RefreshPolygonOverlays();
                RefreshSmartMaskCommandState(promptSession.UseLocalCorrection ? string.Empty
                    : "마지막 보정점을 취소했습니다. 후보 다시 생성을 눌러 반영하세요.");
            }
        }

        internal void ExecuteClearSmartMaskPointsCommand()
        {
            if (candidatePolygonDraft == null && MatchesSmartMaskTarget() && promptSession.ClearPoints())
            {
                hasLatestGenerationPending = false;
                if (promptSession.UseLocalCorrection && workflowService.IsRunning)
                    workflowService.Cancel();

                RefreshPolygonOverlays();
                RefreshSmartMaskCommandState(OpenVisionLab.OpenVisionLanguageService.T("WpfCanvas.SmartMask.Candidate.PointsCleared"));
            }
        }

        internal void ExecuteSetSmartMaskPolygonDetailCommand(WpfSmartMaskPolygonDetail detail)
        {
            if (candidateApplyToSelectedObject && !MatchesSmartMaskTarget())
                return;

            promptSession.SetPolygonDetail(detail);
            RefreshSmartMaskCommandState();
        }

        internal void ExecuteNextSmartMaskInstanceCommand()
        {
            if (!promptSession.HasSession
                || !promptSession.HasProducedCandidate
                || CandidateReviewState.HasPendingCandidates
                || workflowService.IsRunning)
            {
                RefreshSmartMaskCommandState("현재 후보를 먼저 확정하거나 건너뛰세요.");
                return;
            }

            ResetSmartMaskPromptSession();
            SelectAnnotationTool(WpfAnnotationTool.Rectangle);
            string nextDetail = CanvasPanelViewModel?.IsSmartMaskAutoContourEnabled == true
                ? OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.NextAuto")
                : OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.NextManual");
            RefreshSmartMaskCommandState(nextDetail);
            SetYoloCommandStatus("스마트 마스크: 다음 객체 박스를 기다립니다.", isBusy: false);
        }

        internal bool TryHandleSmartMaskConfirmation(int confirmableCandidateCount)
        {
            if (!CandidateReviewState.PendingCandidates.Any(promptSession.IsSelectedCandidate))
                return false;

            if (candidatePolygonDraft != null || HasStaleCandidateEditSize)
                return true;

            if (!candidateApplyToSelectedObject && !candidateStrokeActive && !promptSession.HasInheritedEdits
                && !promptSession.HasLocalCorrection && !candidateEditBuffer.CanUndo && !candidateEditBuffer.CanRedo)
                return false;

            if (confirmableCandidateCount == 1 && GetSelectedSmartMaskCandidate() != null)
            {
                ExecuteApplySmartMaskCandidateCommand();
            }

            // An edited or object-bound candidate must use Smart Mask apply, even if it cannot be applied now.
            return true;
        }

        internal void ExecuteApplySmartMaskCandidateCommand()
        {
            if (IsApplicationCloseApproved || workflowService.IsRunning || candidatePolygonDraft != null
                || ActiveImageSize.IsEmpty || HasStaleCandidateEditSize || !MatchesSmartMaskTarget())
            {
                return;
            }

            YoloWorkerSmokeCandidate candidate = CandidateReviewState.PendingCandidates
                .FirstOrDefault(promptSession.IsSelectedCandidate);
            IReadOnlyList<PointF> contour = CandidateReviewPresentationService.GetCandidateContourPoints(candidate, ActiveImageSize);
            if (candidate == null || contour.Count < 3)
            {
                string unavailable = OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.ApplyMissing");
                SetYoloCommandStatus(unavailable, isBusy: false);
                AppendLog(unavailable);
                return;
            }

            LabelingSegmentationObject source = BuildCandidateSource(candidate, contour, context.EnsureClassItem(candidate.ClassName), ActiveImageSize);
            if (!SegmentationMaskGeometryService.TryRasterize(source, ActiveImageSize, out byte[] sourceMask, out _))
            {
                string invalid = OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.ConversionFailed");
                SetYoloCommandStatus(invalid, isBusy: false);
                AppendLog(invalid);
                return;
            }

            CompleteSmartMaskCandidateStroke();
            MaskCandidateEditSessionToken token = EnsureCandidateEditSession(candidate, source, sourceMask)
                ? candidateEditBuffer.CaptureToken()
                : null;
            if (token == null
                || !candidateEditBuffer.TryBuildApplyResult(
                    token,
                    ActiveImagePath,
                    GetCurrentSmartMaskRecipeName(),
                    source.ObjectId,
                    out byte[] editedCandidateMask))
            {
                candidateEditBuffer.Cancel();
                string failed = OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.PrepareFailed");
                SetYoloCommandStatus(failed, isBusy: false);
                AppendLog(failed);
                return;
            }

            bool targetSelectedObject = candidateApplyToSelectedObject;
            bool replaceSelectedObject = targetSelectedObject && candidateReplaceSelectedObject;
            int selectedSegmentIndex = targetSelectedObject && TryGetEditableSelectedManualSegmentIndex(out int editableIndex)
                && MatchesSelectedObjectPromptTarget(context.ManualSegments[editableIndex])
                ? editableIndex
                : -1;
            bool changedCanonical = false;
            LabelingSegmentationObject replacement = null;
            bool removeSelectedObject = false;
            if (targetSelectedObject && selectedSegmentIndex < 0)
            {
                string missingTarget = OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.SelectionMissing");
                SetYoloCommandStatus(missingTarget, isBusy: false);
                AppendLog(missingTarget);
                return;
            }

            if (targetSelectedObject)
            {
                changedCanonical = replaceSelectedObject
                    ? TryBuildSelectedObjectMaskReplacement(
                        context.ManualSegments[selectedSegmentIndex],
                        editedCandidateMask,
                        out replacement,
                        out removeSelectedObject)
                    : TryBuildSelectedObjectReplacement(
                        context.ManualSegments[selectedSegmentIndex],
                        editedCandidateMask,
                        out replacement,
                        out removeSelectedObject);
            }
            else
            {
                changedCanonical = candidateEditBuffer.TryBuildCanonicalReplacement(
                    token,
                    ActiveImagePath,
                    GetCurrentSmartMaskRecipeName(),
                    source,
                    out replacement);
            }

            if (targetSelectedObject && !changedCanonical)
            {
                const string unchanged = "선택 객체와 후보 영역이 같아 적용할 변경이 없습니다.";
                SetYoloCommandStatus(unchanged, isBusy: false);
                AppendLog(unchanged);
                CandidateReviewState.SkipCandidate(candidate);
                candidateEditBuffer.Complete();
                candidateApplyToSelectedObject = false;
                RefreshSmartMaskCommandState(unchanged);
                return;
            }

            RegisterAnnotationHistoryBeforeChange(
                targetSelectedObject
                    ? replaceSelectedObject
                        ? OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.CorrectHistory")
                        : OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.SelectedApplyHistory")
                    : OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.ApplyHistory"),
                markDirty: true);
            if (targetSelectedObject)
            {
                if (removeSelectedObject)
                {
                    context.ManualSegments.RemoveAt(selectedSegmentIndex);
                }
                else if (replacement != null)
                {
                    replacement.Selected = true;
                    context.ManualSegments[selectedSegmentIndex] = replacement;
                }
            }
            else if (replacement != null)
            {
                replacement.ZOrder = SegmentationZOrderService.GetNextZOrder(context.ManualSegments);
                replacement.Selected = true;
                context.ManualSegments.Add(replacement);
            }
            CandidateReviewState.SkipCandidate(candidate);
            candidateEditBuffer.Complete();
            candidateApplyToSelectedObject = false;
            // Applying the candidate ends the prompt session. Keep the committed
            // mask visible, but release the upper-left Smart Mask popup so the
            // normal polygon/brush/eraser rail remains reachable for refinement.
            ResetSmartMaskPromptSession();
            ApplyCanvasDisplayMode(WpfCanvasDisplayMode.LabelsOnly, redraw: false, logChange: false);
            context.RefreshCandidateListWithPreferred?.Invoke(null);
            context.RefreshObjectList?.Invoke();
            RefreshPolygonOverlays();
            context.QueueActiveImageQueueStatusRefresh?.Invoke(CandidateReviewState.HasPendingCandidates);
            context.RefreshCanvasWorkflowContext?.Invoke();
            string applySummary = targetSelectedObject
                ? (replaceSelectedObject
                    ? OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.Corrected")
                    : removeSelectedObject
                    ? OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.RemovedEmpty")
                    : candidateRegionOperation == MaskRegionOperation.Add
                        ? OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.Added")
                        : OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.Subtracted"))
                : replacement == null
                    ? OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.Empty")
                    : OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.Applied");
            context.AddCandidateReviewHistory?.Invoke(applySummary + " 실행 취소 가능");
            SetYoloCommandStatus(applySummary, isBusy: false);
            AppendLog(applySummary + " / 실행 취소 1단계 등록 / 파일 저장 전");
            RefreshSmartMaskCommandState(applySummary);
        }

        private bool TryBuildSelectedObjectReplacement(
            LabelingSegmentationObject target,
            byte[] candidateMask,
            out LabelingSegmentationObject replacement,
            out bool removeObject)
        {
            replacement = null;
            removeObject = false;
            if (target == null
                || !SegmentationMaskGeometryService.TryRasterize(target, ActiveImageSize, out byte[] targetMask, out _))
            {
                return false;
            }

            MaskRegionAlgebraResult result = MaskRegionAlgebraService.Apply(
                targetMask,
                candidateMask,
                ActiveImageSize,
                candidateRegionOperation);
            if (!result.Changed)
            {
                return false;
            }

            if (result.IsEmpty)
            {
                removeObject = true;
                return true;
            }

            Rectangle bounds = SegmentationGeometry.GetMaskBounds(result.MaskData, ActiveImageSize);
            replacement = new LabelingSegmentationObject
            {
                ClassName = target.ClassName,
                ClassItem = target.ClassItem,
                ObjectId = target.ObjectId,
                ComponentIndex = target.ComponentIndex,
                ZOrder = target.ZOrder,
                LastStructuralOperation = candidateRegionOperation == MaskRegionOperation.Add
                    ? "SmartMaskCandidateAdd"
                    : "SmartMaskCandidateSubtract",
                MaskData = result.MaskData,
                MaskSize = ActiveImageSize,
                MaskBounds = bounds,
                RenderVersion = target.RenderVersion + 1,
                RenderDirtyBounds = Rectangle.Union(target.Bounds, bounds),
                Selected = target.Selected
            };
            return true;
        }

        private bool TryBuildSelectedObjectMaskReplacement(
            LabelingSegmentationObject target,
            byte[] candidateMask,
            out LabelingSegmentationObject replacement,
            out bool removeObject)
        {
            replacement = null;
            removeObject = false;
            if (target == null
                || candidateMask == null
                || ActiveImageSize.IsEmpty
                || candidateMask.Length != ActiveImageSize.Width * ActiveImageSize.Height
                || !SegmentationMaskGeometryService.TryRasterize(target, ActiveImageSize, out byte[] targetMask, out _))
            {
                return false;
            }

            if (candidateMask.SequenceEqual(targetMask))
            {
                return false;
            }

            Rectangle bounds = SegmentationGeometry.GetMaskBounds(candidateMask, ActiveImageSize);
            if (bounds.IsEmpty)
            {
                removeObject = true;
                return true;
            }

            replacement = new LabelingSegmentationObject
            {
                ClassName = target.ClassName,
                ClassItem = target.ClassItem,
                ObjectId = target.ObjectId,
                ComponentIndex = target.ComponentIndex,
                ZOrder = target.ZOrder,
                LastStructuralOperation = "SmartMaskCandidateReplace",
                MaskData = (byte[])candidateMask.Clone(),
                MaskSize = ActiveImageSize,
                MaskBounds = bounds,
                RenderVersion = target.RenderVersion + 1,
                RenderDirtyBounds = Rectangle.Union(target.Bounds, bounds),
                Selected = target.Selected
            };
            return true;
        }

        internal void TryStartAutoSmartMaskForNewRoi(CanvasRect<float> roiRect)
        {
            if (roiRect == null
                || roiRect.ShapeKind != CanvasRoiShapeKind.Rectangle
                || CanvasPanelViewModel?.IsSmartMaskAutoContourEnabled != true
                || Data.ProjectSettings?.DatasetPurpose != LabelingDatasetPurpose.Segmentation
                || ActiveAnnotationTool != WpfAnnotationTool.Rectangle
                || promptSession.HasSession
                || CandidateReviewState.HasPendingCandidates
                || workflowService.IsRunning)
            {
                return;
            }

            AppendLog(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.AutoContour"));
            StartCandidateGeneration();
        }

        internal void ContinueAutoSmartMaskAfterResolvedCandidate(string resolution)
        {
            if (CanvasPanelViewModel?.IsSmartMaskAutoContourEnabled != true
                || CandidateReviewState.HasPendingCandidates)
            {
                return;
            }

            ResetSmartMaskPromptSession();
            SelectAnnotationTool(WpfAnnotationTool.Rectangle);
            RefreshSmartMaskCommandState(string.Format(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.NextBox"), resolution));
            SetYoloCommandStatus($"자동 윤곽: {resolution} 완료 · 다음 박스 대기", isBusy: false);
        }

        internal void ExecuteSelectSmartMaskCandidateVersionCommand(WpfSmartMaskCandidateVersion version)
        {
            if (IsApplicationCloseApproved || workflowService.IsRunning || candidatePolygonDraft != null
                || !MatchesSmartMaskTarget() || GetSelectedSmartMaskCandidate() == null)
            {
                return;
            }

            if (!promptSession.TrySelectCandidate(version, out YoloWorkerSmokeCandidate candidate,
                    item => PrepareCorrectionPreview(item, version == WpfSmartMaskCandidateVersion.Initial ? 0 : promptSession.CorrectionCount - 1)))
            {
                RefreshSmartMaskCommandState(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.NoComparison"));
                return;
            }

            LoadSmartMaskCorrection(candidate);
            context.RefreshCandidateListWithPreferred?.Invoke(candidate);
            context.RefreshObjectList?.Invoke();
            RefreshPolygonOverlays();
            context.RefreshCanvasWorkflowContext?.Invoke();
            string versionText = version == WpfSmartMaskCandidateVersion.Initial ? OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.InitialVersion") : OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.CurrentVersion");
            context.AddCandidateReviewHistory?.Invoke(string.Format(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.VersionHistory"), versionText));
            SetYoloCommandStatus(string.Format(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.VersionSelected"), versionText), isBusy: false);
            AppendLog(string.Format(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.VersionChanged"), versionText));
            RefreshSmartMaskCommandState($"{versionText} 후보를 보고 있습니다. 확정 후 따로 저장하세요.");
        }

        internal void ExecuteNavigateSmartMaskCorrection(int delta)
        {
            if (delta is not (-1 or 1) || !TrySelectSmartMaskCorrection(promptSession.CorrectionIndex + delta)) return;
            RefreshSelectedCorrection();
        }

        internal void ExecuteSelectSmartMaskCorrectionVariant(bool alternative)
        {
            if (IsApplicationCloseApproved || workflowService.IsRunning || candidateStrokeActive
                || candidatePolygonDraft != null || !MatchesSmartMaskTarget() || !IsCandidateEditAvailable()
                || !promptSession.TrySwitchVariant(alternative, out var candidate,
                    item => PrepareCorrectionPreview(item, promptSession.CorrectionIndex, alternative)))
                return;

            LoadSmartMaskCorrection(candidate);
            RefreshSelectedCorrection();
        }

        private void RefreshSelectedCorrection()
        {
            var candidate = GetSelectedSmartMaskCandidate();
            context.RefreshCandidateListWithPreferred?.Invoke(candidate);
            context.RefreshObjectList?.Invoke();
            RefreshPolygonOverlays();
            context.RefreshCanvasWorkflowContext?.Invoke();
            RefreshSmartMaskCommandState();
        }

        internal bool TryGetCorrectionDifference(out byte[] added, out byte[] removed)
        {
            var change = GetCorrectionDifference();
            added = change?.Added ?? Array.Empty<byte>();
            removed = change?.Removed ?? Array.Empty<byte>();
            return change != null;
        }

        internal SmartMaskDifference GetCorrectionDifference()
        {
            if (candidateStrokeActive || !IsCandidateEditAvailable() || !MatchesSmartMaskTarget()
                || promptSession.PreviousCorrection is not { } previous)
                return null;
            if (difference != null && difference.Version == candidateEditBuffer.RenderVersion
                && difference.Step == promptSession.CorrectionIndex)
                return difference;
            if (!TryRasterizePreview(previous, out _, out var baseline)
                || !promptSession.ApplySavedEdit(promptSession.CorrectionIndex - 1, baseline, ActiveImageSize)
                || !candidateEditBuffer.TryGetSnapshot(out var current)
                || current.MaskSize != ActiveImageSize || current.MaskData.Length != baseline.Length)
                return null;

            var added = current.MaskData;
            int additions = 0, removals = 0;
            for (int i = 0; i < added.Length; i++)
            {
                bool now = added[i] != 0, before = baseline[i] != 0;
                added[i] = now && !before ? (byte)255 : (byte)0;
                baseline[i] = before && !now ? (byte)255 : (byte)0;
                if (added[i] != 0) additions++;
                if (baseline[i] != 0) removals++;
            }
            return difference = new SmartMaskDifference(promptSession.CorrectionIndex, current.RenderVersion,
                added, baseline, additions, removals);
        }

        private void RefreshCorrectionHistory()
        {
            if (CanvasPanelViewModel == null) return;
            bool active = IsCandidateEditAvailable() && MatchesSmartMaskTarget();
            var change = active ? GetCorrectionDifference() : null;
            CanvasPanelViewModel.SetSmartMaskCorrectionHistory(active ? promptSession.CorrectionIndex : -1,
                active ? promptSession.CorrectionCount : 0, change?.AddedCount ?? -1, change?.RemovedCount ?? -1,
                active && KeptPreviousMask, active && !candidateStrokeActive && candidatePolygonDraft == null && !workflowService.IsRunning,
                active && promptSession.CanSwitchVariant, promptSession.IsAlternativeSelected);
            CanvasPanelViewModel.SetSmartMaskRedrawEdgeState(active, active && CanSetCorrectionScope());
            CanvasPanelViewModel.SetSmartMaskCorrectionScope(active, promptSession.UseLocalCorrection,
                active && CanSetCorrectionScope() && (promptSession.UseLocalCorrection || promptSession.IsCorrectionAtCurrentPoints));
        }

        internal bool TrySelectSmartMaskCorrection(int index)
        {
            if (IsApplicationCloseApproved || workflowService.IsRunning || candidatePolygonDraft != null
                || !MatchesSmartMaskTarget() || GetSelectedSmartMaskCandidate() == null
                || !promptSession.TrySelectCorrection(index, out YoloWorkerSmokeCandidate candidate, item => PrepareCorrectionPreview(item, index)))
            {
                return false;
            }

            LoadSmartMaskCorrection(candidate);
            return true;
        }

        private bool PrepareCorrectionPreview(YoloWorkerSmokeCandidate candidate, int index, bool? alternative = null)
        {
            if (candidateStrokeActive || HasStaleCandidateEditSize || !TryRasterizePreview(candidate, out var source, out byte[] mask))
            {
                return false;
            }

            if (IsCandidateEditAvailable()) promptSession.SaveCurrentEdit(candidateEditBuffer);
            return OpenCandidateEditSession(source, mask, index, alternative);
        }

        private void LoadSmartMaskCorrection(YoloWorkerSmokeCandidate candidate)
        {
            hasLatestGenerationPending = false;
            KeptPreviousMask = false;
            CandidateReviewState.LoadPendingCandidates(new[] { candidate }, clearConfirmed: false);
        }

        internal bool TryCompareSmartMaskCorrection(
            string imagePath,
            string recipeName,
            LabelingSegmentationObject reference,
            out byte[] extra,
            out byte[] missing)
        {
            extra = missing = Array.Empty<byte>();
            if (!MatchesSmartMaskTarget() || !promptSession.MatchesContext(imagePath, recipeName)
                || reference?.IsRasterMask != true || reference.MaskSize != ActiveImageSize
                || (candidateApplyToSelectedObject && !MatchesSelectedObjectPromptTarget(reference))
                || !TryGetCandidateEditSnapshot(out MaskCandidateEditSnapshot current)
                || current.MaskSize != reference.MaskSize)
            {
                return false;
            }

            extra = MaskRegionAlgebraService.Apply(current.MaskData, reference.MaskData, current.MaskSize, MaskRegionOperation.Subtract).MaskData;
            missing = MaskRegionAlgebraService.Apply(reference.MaskData, current.MaskData, current.MaskSize, MaskRegionOperation.Subtract).MaskData;
            return true;
        }

        internal bool TryApplySmartMaskPointInput(CanvasImagePointEventArgs e)
        {
            if (e == null || !promptSession.HasSession || candidatePolygonDraft != null
                || ActiveAnnotationTool is WpfAnnotationTool.Brush or WpfAnnotationTool.Eraser or WpfAnnotationTool.Polygon)
            {
                return false;
            }

            if (e.Button == CanvasPointerButton.Right)
            {
                ExecuteUndoSmartMaskPointCommand();
                return true;
            }

            if (e.Button != CanvasPointerButton.Left)
            {
                return true;
            }

            if (!MatchesSmartMaskTarget())
                return true;

            WpfSmartMaskPointInputMode previousMode = promptSession.InputMode == WpfSmartMaskPointInputMode.None
                ? WpfSmartMaskPointInputMode.Positive
                : promptSession.InputMode;
            bool isAltExclude = (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;
            WpfSmartMaskPointInputMode effectiveMode =
                isAltExclude
                    ? WpfSmartMaskPointInputMode.Negative
                    : previousMode;
            if (promptSession.UseLocalCorrection)
            {
                if (!CanSetCorrectionScope() || !promptSession.IsCorrectionAtCurrentPoints) return true;
                if (!IsCandidateEditAvailable() || !candidateEditBuffer.CanChangeLocalPoint(e.ImagePoint,
                    effectiveMode == WpfSmartMaskPointInputMode.Positive))
                {
                    KeptPreviousMask = IsCandidateEditAvailable();
                    RefreshSmartMaskCommandState();
                    return true;
                }
            }
            if (effectiveMode != promptSession.InputMode)
            {
                promptSession.SetInputMode(effectiveMode);
            }

            if (!promptSession.TryAddPoint(e.ImagePoint, ActiveImageSize))
            {
                if (isAltExclude && previousMode != promptSession.InputMode)
                {
                    promptSession.SetInputMode(previousMode);
                }

                return true;
            }

            if (isAltExclude && previousMode != promptSession.InputMode)
            {
                promptSession.SetInputMode(previousMode);
            }

            RequestLatestCandidateGeneration();
            RefreshPolygonOverlays();
            RefreshSmartMaskCommandState("보정점을 추가했습니다. 마지막 입력만 반영해 후보를 다시 계산합니다.");
            return true;
        }

        internal bool TryApplySmartMaskCandidatePolygonInput(
            CanvasImagePointEventArgs e,
            PolygonAnnotationService polygonAnnotationService)
        {
            if (e == null || polygonAnnotationService == null || ActiveAnnotationTool != WpfAnnotationTool.Polygon)
                return false;

            bool ownsDraft = ReferenceEquals(candidatePolygonDraft, polygonAnnotationService);
            if (ownsDraft && !IsCandidatePolygonDraftCurrent())
            {
                ClearCandidatePolygonDraft();
                RefreshPolygonOverlays();
                RefreshSmartMaskCommandState();
                return true;
            }

            if (!ownsDraft && (polygonAnnotationService.Points.Count > 0 || !IsCandidateEditAvailable()))
                return false;

            if (e.Button == CanvasPointerButton.Right)
            {
                TryCancelSmartMaskCandidatePolygonDraft(polygonAnnotationService);
                return true;
            }

            if (e.Button != CanvasPointerButton.Left || ActiveImageSize.IsEmpty
                || workflowService.IsRunning || !MatchesSmartMaskTarget())
                return true;

            bool redrawEdge = ownsDraft ? candidateRedrawEdgeDraft : CanvasPanelViewModel?.IsSmartMaskRedrawEdge == true;
            if (redrawEdge && !ownsDraft && !CanSetCorrectionScope())
                return true;

            if (e.Clicks > 1 && polygonAnnotationService.Points.Count >= 3)
            {
                ApplySmartMaskCandidatePolygon(polygonAnnotationService);
                return true;
            }

            if (!polygonAnnotationService.TryAddPoint(e.ImagePoint, ActiveImageSize, closeNearStart: !redrawEdge, out bool closed))
                return true;

            if (!ownsDraft)
            {
                candidateRedrawEdgeDraft = redrawEdge;
                candidatePolygonDraft = polygonAnnotationService;
                candidatePolygonDraftOwner = GetSelectedSmartMaskCandidate();
                candidatePolygonDraft.DraftCleared += OnCandidatePolygonDraftCleared;
                RefreshSmartMaskCommandState();
            }

            if (closed)
            {
                ApplySmartMaskCandidatePolygon(polygonAnnotationService);
            }
            else
            {
                RefreshPolygonOverlays();
                string pointsKey = redrawEdge
                    ? "WpfCanvas.SmartMask.RedrawEdge.Points"
                    : "WpfLabeling.SmartMaskWorkflowAdapter.PolygonPoints";
                SetYoloCommandStatus(
                    string.Format(OpenVisionLab.OpenVisionLanguageService.T(pointsKey), polygonAnnotationService.Points.Count),
                    false);
            }

            return true;
        }

        internal bool TryCompleteSmartMaskCandidatePolygonDraft(PolygonAnnotationService polygonAnnotationService)
        {
            if (candidatePolygonDraft == null || !ReferenceEquals(candidatePolygonDraft, polygonAnnotationService))
                return false;

            if (!IsCandidatePolygonDraftCurrent())
            {
                ClearCandidatePolygonDraft();
                RefreshPolygonOverlays();
                RefreshSmartMaskCommandState();
            }
            else if (ActiveAnnotationTool == WpfAnnotationTool.Polygon && !workflowService.IsRunning && MatchesSmartMaskTarget())
            {
                if (polygonAnnotationService.Points.Count >= 3)
                    ApplySmartMaskCandidatePolygon(polygonAnnotationService);
                else if (candidateRedrawEdgeDraft)
                    SetYoloCommandStatus(OpenVisionLab.OpenVisionLanguageService.T("WpfCanvas.SmartMask.RedrawEdge.MorePoints"), false);
            }

            // Even an incomplete draft owns Enter. It must never fall through to candidate confirmation.
            return true;
        }

        internal bool TryCancelSmartMaskCandidatePolygonDraft(PolygonAnnotationService polygonAnnotationService)
        {
            if (candidatePolygonDraft == null || !ReferenceEquals(candidatePolygonDraft, polygonAnnotationService))
                return false;

            ClearCandidatePolygonDraft();
            RefreshPolygonOverlays();
            RefreshSmartMaskCommandState();
            SetYoloCommandStatus(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.PolygonCancelled"), false);
            return true;
        }

        private bool IsCandidatePolygonDraftCurrent()
            => IsCandidateEditAvailable()
                && ReferenceEquals(candidatePolygonDraftOwner, GetSelectedSmartMaskCandidate())
                && promptSession.MatchesContext(ActiveImagePath, GetCurrentSmartMaskRecipeName());

        private void OnCandidatePolygonDraftCleared()
        {
            ClearCandidatePolygonDraft();
            RefreshSmartMaskCommandState();
        }

        private bool ClearCandidatePolygonDraft()
        {
            PolygonAnnotationService draft = candidatePolygonDraft;
            if (draft == null)
                return false;

            candidatePolygonDraft = null;
            candidateRedrawEdgeDraft = false;
            candidatePolygonDraftOwner = null;
            draft.DraftCleared -= OnCandidatePolygonDraftCleared;
            if (draft.Points.Count > 0)
                draft.Reset();
            return true;
        }

        private void ApplySmartMaskCandidatePolygon(PolygonAnnotationService polygonAnnotationService)
        {
            if (candidateRedrawEdgeDraft)
            {
                if (!candidateEditBuffer.TryRedrawEdge(polygonAnnotationService.Points))
                {
                    SetYoloCommandStatus(OpenVisionLab.OpenVisionLanguageService.T("WpfCanvas.SmartMask.RedrawEdge.Invalid"), false);
                    return;
                }

                ClearCandidatePolygonDraft();
                RefreshPolygonOverlays();
                RefreshSmartMaskCommandState();
                SetYoloCommandStatus(OpenVisionLab.OpenVisionLanguageService.T("WpfCanvas.SmartMask.RedrawEdge.Applied"), false);
                return;
            }

            MaskRegionAlgebraResult result = candidateEditBuffer.ApplyPolygon(
                polygonAnnotationService.Points,
                cutouts: null,
                candidateRegionOperation);
            ClearCandidatePolygonDraft();
            RefreshPolygonOverlays();
            RefreshSmartMaskCommandState();
            SetYoloCommandStatus(
                result.Changed
                    ? candidateRegionOperation == MaskRegionOperation.Add
                        ? "후보 마스크에 폴리곤 영역을 더했습니다."
                        : "후보 마스크에서 폴리곤 영역을 뺐습니다."
                    : "폴리곤 영역이 후보 마스크를 변경하지 않았습니다.",
                false);
        }

        internal bool TryApplySmartMaskCandidateStroke(CanvasImagePointEventArgs e, bool resetStroke)
        {
            if (e == null
                || !IsCandidateEditAvailable()
                || (ActiveAnnotationTool != WpfAnnotationTool.Brush && ActiveAnnotationTool != WpfAnnotationTool.Eraser))
            {
                return false;
            }

            if (e.Button == CanvasPointerButton.Right)
            {
                bool canceled = candidateEditBuffer.CancelStroke();
                candidateStrokeActive = false;
                lastCandidateStrokePoint = null;
                RefreshPolygonOverlays();
                SetYoloCommandStatus(
                    canceled
                        ? OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.StrokeCancelled")
                        : OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.StrokeMissing"),
                    isBusy: false);
                return true;
            }

            if (e.Button != CanvasPointerButton.Left)
            {
                return true;
            }

            if (!MatchesSmartMaskTarget())
                return true;

            if (resetStroke && candidateStrokeActive)
            {
                CompleteSmartMaskCandidateStroke();
            }

            if (!candidateStrokeActive)
            {
                if (!candidateEditBuffer.BeginStroke())
                {
                    return false;
                }

                candidateStrokeActive = true;
                lastCandidateStrokePoint = null;
                UpdateSmartMaskActionState(targetMatches: true);
            }

            int radius = GetCandidateBrushRadius();
            IReadOnlyList<Point> centers = maskAnnotationService.BuildStrokeCenters(
                resetStroke ? null : lastCandidateStrokePoint,
                e.ImagePoint,
                radius);
            lastCandidateStrokePoint = e.ImagePoint;
            MaskRegionOperation operation = ActiveAnnotationTool == WpfAnnotationTool.Eraser
                ? MaskRegionOperation.Subtract
                : MaskRegionOperation.Add;
            MaskRegionAlgebraResult result = candidateEditBuffer.ApplyBrushStroke(centers, radius, operation);
            if (result.Changed)
            {
                RefreshPolygonOverlays();
                UpdateCandidateEditState();
            }

            return true;
        }

        internal void CompleteSmartMaskCandidateStroke()
        {
            if (!candidateStrokeActive)
            {
                return;
            }

            bool changed = candidateEditBuffer.CompleteStroke();
            candidateStrokeActive = false;
            lastCandidateStrokePoint = null;
            if (changed)
            {
                RefreshPolygonOverlays();
                RefreshSmartMaskCommandState(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.CorrectionBuffered"));
            }
            else
            {
                UpdateCandidateEditState();
            }
        }

        internal bool UndoSmartMaskCandidateEdit()
        {
            if (candidateApplyToSelectedObject && !MatchesSmartMaskTarget())
                return false;

            CompleteSmartMaskCandidateStroke();
            bool changed = candidateEditBuffer.Undo();
            if (changed)
            {
                RefreshPolygonOverlays();
                RefreshSmartMaskCommandState(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.Undone"));
            }
            else
            {
                SetYoloCommandStatus(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.UndoMissing"), false);
            }

            return changed;
        }

        internal bool RedoSmartMaskCandidateEdit()
        {
            if (candidateApplyToSelectedObject && !MatchesSmartMaskTarget())
                return false;

            CompleteSmartMaskCandidateStroke();
            bool changed = candidateEditBuffer.Redo();
            if (changed)
            {
                RefreshPolygonOverlays();
                RefreshSmartMaskCommandState(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.Redone"));
            }
            else
            {
                SetYoloCommandStatus(OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.RedoMissing"), false);
            }

            return changed;
        }

        internal void SetSmartMaskCandidateRegionOperation(MaskRegionOperation operation)
        {
            if (candidateApplyToSelectedObject && !MatchesSmartMaskTarget())
                return;

            candidateRegionOperation = operation == MaskRegionOperation.Subtract
                ? MaskRegionOperation.Subtract
                : MaskRegionOperation.Add;
            if (!IsCandidateEditAvailable() || !TryGetEditableSelectedManualSegmentIndex(out int targetIndex)
                || !MatchesSmartMaskTarget())
            {
                UpdateCandidateEditState();
                SetYoloCommandStatus(
                    "후보를 더하거나 빼려면 잠금 해제된 현재 선택 세그먼트가 필요합니다.",
                    false);
                return;
            }

            var segment = context.ManualSegments[targetIndex];
            selectedObjectPromptTarget = (segment.ObjectId, segment.ComponentIndex);
            candidateApplyToSelectedObject = true;
            RefreshSmartMaskCommandState(
                candidateRegionOperation == MaskRegionOperation.Add
                    ? "현재 선택 객체에 후보를 더합니다. 적용 전까지 원본 라벨은 변경되지 않습니다."
                    : "현재 선택 객체에서 후보 영역을 뺍니다. 적용 전까지 원본 라벨은 변경되지 않습니다.");
        }

        internal bool TryGetCandidateEditSnapshot(out MaskCandidateEditSnapshot snapshot)
        {
            snapshot = null;
            if (!IsCandidateEditAvailable())
            {
                return false;
            }

            return candidateEditBuffer.TryGetSnapshot(out snapshot);
        }

        internal MaskRegionOperation GetSmartMaskCandidateRegionOperation()
            => candidateRegionOperation;

        internal bool IsCandidateEditAvailableForRendering()
            => IsCandidateEditAvailable();

        internal void ResetSmartMaskCandidateEditBuffer()
            => ResetSmartMaskCandidateEditBuffer(clearSelectedObjectOrigin: true);

        internal void ResetSmartMaskCandidateEditBuffer(bool clearSelectedObjectOrigin)
        {
            bool clearedDraft = ClearCandidatePolygonDraft();
            candidateStrokeActive = false;
            lastCandidateStrokePoint = null;
            candidateEditBuffer.CancelStroke();
            candidateEditBuffer.Cancel();
            CanvasPanelViewModel?.SetSmartMaskRedrawEdgeState(false, false);
            difference = null;
            KeptPreviousMask = false;
            if (clearSelectedObjectOrigin)
            {
                candidateApplyToSelectedObject = false;
                candidateReplaceSelectedObject = false;
                selectedObjectPromptTarget = default;
            }

            if (clearedDraft)
                RefreshPolygonOverlays();
        }

        internal void ResetSmartMaskPromptSession()
        {
            hasLatestGenerationPending = false;
            ResetSmartMaskCandidateEditBuffer();
            promptSession.Reset();
            if (MainCanvasViewModel != null)
            {
                MainCanvasViewModel.IsImagePointInputMode = false;
                MainCanvasViewModel.IsTeachingMode =
                    ActiveAnnotationTool == WpfAnnotationTool.Rectangle
                    || ActiveAnnotationTool == WpfAnnotationTool.Ellipse;
                MainCanvasViewModel.ImageViewer.SetViewMode(
                    ActiveAnnotationTool == WpfAnnotationTool.PanZoom
                        ? CanvasInteractionMode.Drag
                        : CanvasInteractionMode.None);
            }

            RefreshPolygonOverlays();
        }

        internal string GetCurrentSmartMaskRecipeName()
            => context.RecipeNameProvider?.Invoke() ?? string.Empty;

        internal int FindSmartMaskPromptIndex()
        {
            context.EnsureManualRoiMetadataCount?.Invoke();
            for (int index = context.ManualRois.Count - 1; index >= 0; index--)
            {
                if (ObjectReviewPresentationService.GetManualRoiShapeKind(context.ManualRoiShapeKinds, index) == CanvasRoiShapeKind.Rectangle
                    && !context.ManualRois[index].IsEmpty)
                {
                    return index;
                }
            }

            return -1;
        }

        internal void RefreshSmartMaskCommandState(string detail = "")
        {
            if (candidatePolygonDraft != null && !IsCandidatePolygonDraftCurrent())
            {
                ClearCandidatePolygonDraft();
                RefreshPolygonOverlays();
            }

            // A rebuilt list can temporarily report no selection. An explicit change invalidates
            // outstanding work even if the original row is selected again before it returns.
            if (promptSession.HasSession && candidateApplyToSelectedObject
                && context.SelectedObjectProvider?.Invoke() != null && !MatchesSmartMaskTarget())
            {
                hasLatestGenerationPending = false;
                promptSession.InvalidatePendingGeneration();
            }

            if (CanvasPanelViewModel == null)
            {
                return;
            }

            bool isVisible = Data.ProjectSettings?.DatasetPurpose == LabelingDatasetPurpose.Segmentation
                && (ActiveAnnotationTool == WpfAnnotationTool.SmartMask || promptSession.HasSession);
            if (promptSession.HasSession
                && !promptSession.MatchesContext(ActiveImagePath, GetCurrentSmartMaskRecipeName()))
            {
                ResetSmartMaskPromptSession();
            }

            bool hasSession = isVisible && promptSession.HasSession;
            if (hasSession
                && CandidateReviewState.PendingCandidates.Count == 1
                && string.Equals(
                    CandidateReviewState.PendingCandidates[0]?.CandidateType,
                    "smart-mask",
                    StringComparison.OrdinalIgnoreCase)
                && !promptSession.IsSelectedCandidate(CandidateReviewState.PendingCandidates[0]))
            {
                promptSession.RestoreSelectedCandidateReference(CandidateReviewState.PendingCandidates[0]);
            }
            YoloWorkerSmokeCandidate selectedCandidate = GetSelectedSmartMaskCandidate();
            if (selectedCandidate != null)
            {
                BeginCandidateEditSession(selectedCandidate);
            }
            else
            {
                ResetSmartMaskCandidateEditBuffer(clearSelectedObjectOrigin: !hasSession);
            }
            UpdateCandidateEditState();
            int promptIndex = isVisible && !hasSession ? FindSmartMaskPromptIndex() : -1;
            string effectiveDetail = detail;
            bool isReady = false;
            bool targetMatches = !hasSession || MatchesSmartMaskTarget();
            if (isVisible && targetMatches && !workflowService.IsRunning && !ActiveImageSize.IsEmpty)
            {
                WpfSmartMaskPromptSnapshot snapshot = hasSession
                    ? promptSession.Capture()
                    : promptIndex >= 0
                        ? new WpfSmartMaskPromptSnapshot
                        {
                            ImagePath = ActiveImagePath,
                            PromptBounds = context.ManualRois[promptIndex],
                            ClassName = GetManualRoiClassName(promptIndex)
                        }
                        : TryGetSmartMaskStartingSegmentIndex(out int selectedSegmentIndex)
                            ? BuildSelectedSegmentPromptSnapshot(selectedSegmentIndex)
                            : null;
                if (snapshot != null)
                {
                    MobileSamBoxPromptRequest request = workflowService.BuildRequest(
                        Data.ProjectSettings?.PythonModel,
                        snapshot.ImagePath,
                        snapshot.PromptBounds,
                        snapshot.ClassId,
                        snapshot.ClassName,
                        snapshot.Points,
                        hasSession ? promptSession.MaximumPolygonPoints : 96);
                    isReady = request.IsValid;
                    if (string.IsNullOrWhiteSpace(effectiveDetail) && !isReady)
                    {
                        effectiveDetail = string.Join(" ", request.Errors);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(effectiveDetail))
            {
                effectiveDetail = hasSession
                    ? "포함점/제외점을 한 점씩 추가하고 다시 생성해 비교하세요. 다시 생성하면 대기 후보 하나를 교체합니다."
                    : promptIndex < 0 && TryGetSmartMaskStartingSegmentIndex(out _)
                        ? OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.PolygonSeed")
                        : promptIndex < 0
                            ? OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.DrawSeed")
                            : OpenVisionLab.OpenVisionLanguageService.T("WpfLabeling.SmartMaskWorkflowAdapter.LastBoxSeed");
            }

            CanvasPanelViewModel.SetSmartMaskState(
                isVisible,
                isReady && candidatePolygonDraft == null,
                workflowService.IsRunning,
                effectiveDetail,
                hasSession);
            CanvasPanelViewModel.SetSmartMaskSessionState(
                hasSession,
                workflowService.IsRunning,
                promptSession.PositivePointCount,
                promptSession.NegativePointCount,
                promptSession.InputMode,
                promptSession.HasProducedCandidate,
                promptSession.HasProducedCandidate && !CandidateReviewState.HasPendingCandidates,
                targetMatches && candidatePolygonDraft == null && promptSession.HasCandidateComparison
                    && CandidateReviewState.PendingCandidates.Count == 1
                    && promptSession.IsSelectedCandidate(CandidateReviewState.PendingCandidates[0]),
                promptSession.SelectedCandidateVersion,
                !IsApplicationCloseApproved && targetMatches && candidatePolygonDraft == null
                    && !ActiveImageSize.IsEmpty && !HasStaleCandidateEditSize
                    && CandidateReviewState.PendingCandidates.Count == 1
                    && promptSession.IsSelectedCandidate(CandidateReviewState.PendingCandidates[0]));
            RefreshCorrectionHistory();
        }

        private string GetManualRoiClassName(int index)
            => context.GetManualRoiClassName?.Invoke(index)
                ?? ObjectReviewPresentationService.GetManualRoiClassName(context.ManualRoiClassNames, index);

        private int? ResolveClassId(string className)
        {
            int classId = Data?.ClassNamedList?.FindIndex(item =>
                string.Equals(item?.Text, className, StringComparison.OrdinalIgnoreCase)) ?? -1;
            return classId >= 0 ? classId : null;
        }

        private WpfSmartMaskPromptSnapshot BuildSelectedSegmentPromptSnapshot(int index)
        {
            LabelingSegmentationObject selectedSegment = index >= 0 && index < context.ManualSegments.Count
                ? context.ManualSegments[index]
                : null;
            if (selectedSegment == null || selectedSegment.Bounds.IsEmpty)
            {
                return null;
            }

            string className = string.IsNullOrWhiteSpace(selectedSegment.ClassName)
                ? selectedSegment.ClassItem?.Text ?? "Defect"
                : selectedSegment.ClassName;
            return new WpfSmartMaskPromptSnapshot
            {
                ImagePath = ActiveImagePath,
                PromptBounds = selectedSegment.Bounds,
                ClassId = ResolveClassId(className),
                ClassName = className
            };
        }

        private void RegisterAnnotationHistoryBeforeChange(string actionName, bool markDirty)
            => context.RegisterAnnotationHistoryBeforeChange?.Invoke(actionName, markDirty);

        private YoloWorkerSmokeCandidate GetSelectedSmartMaskCandidate()
            => promptSession.HasSession
                && CandidateReviewState.PendingCandidates.Count == 1
                && string.Equals(
                    CandidateReviewState.PendingCandidates[0]?.CandidateType,
                    "smart-mask",
                    StringComparison.OrdinalIgnoreCase)
                && promptSession.IsSelectedCandidate(CandidateReviewState.PendingCandidates[0])
                ? CandidateReviewState.PendingCandidates[0]
                : null;

        private bool HasStaleCandidateEditSize
            => candidateEditBuffer.HasSession && candidateEditBuffer.ImageSize != ActiveImageSize;

        private bool IsCandidateEditAvailable()
            => GetSelectedSmartMaskCandidate() != null
                && candidateEditBuffer.HasSession && !HasStaleCandidateEditSize;

        private bool MatchesSmartMaskTarget()
            => promptSession.MatchesContext(ActiveImagePath, GetCurrentSmartMaskRecipeName())
                && (!candidateApplyToSelectedObject
                    || (TryGetEditableSelectedManualSegmentIndex(out int index)
                        && MatchesSelectedObjectPromptTarget(context.ManualSegments[index])
                        && (!candidateReplaceSelectedObject || context.ManualSegments[index].Bounds == promptSession.PromptBounds)));

        private bool MatchesSelectedObjectPromptTarget(LabelingSegmentationObject segment)
            => segment != null && !string.IsNullOrWhiteSpace(selectedObjectPromptTarget.ObjectId)
                && string.Equals(segment.ObjectId, selectedObjectPromptTarget.ObjectId, StringComparison.Ordinal)
                && segment.ComponentIndex == selectedObjectPromptTarget.ComponentIndex;

        private bool HasEditableSelectedManualSegment()
            => TryGetEditableSelectedManualSegmentIndex(out _);

        private bool TryGetSmartMaskStartingSegmentIndex(out int index)
        {
            if (TryGetEditableSelectedManualSegmentIndex(out index))
            {
                return true;
            }

            // Polygon completion selects the newly created segment in the object
            // review list, but WPF can briefly publish a null selection while that
            // list is rebuilt. In that narrow polygon-tool state, use the newest
            // editable segment as the same direct Smart Mask starting region the
            // reference workflow exposes after polygon confirmation.
            if (context.ActiveAnnotationToolProvider?.Invoke() != WpfAnnotationTool.Polygon)
            {
                index = -1;
                return false;
            }

            for (int candidate = context.ManualSegments.Count - 1; candidate >= 0; candidate--)
            {
                LabelingSegmentationObject segment = context.ManualSegments[candidate];
                if (segment == null || context.CanEditManualSegment?.Invoke(segment) == false)
                {
                    continue;
                }

                index = candidate;
                return true;
            }

            index = -1;
            return false;
        }

        private bool TryGetEditableSelectedManualSegmentIndex(out int index)
        {
            index = -1;
            WpfObjectReviewItemRef selectedObject = context.SelectedObjectProvider?.Invoke();
            if (selectedObject?.Source != WpfObjectReviewSource.ManualSegment
                || selectedObject.Index < 0
                || selectedObject.Index >= context.ManualSegments.Count)
            {
                return false;
            }

            LabelingSegmentationObject segment = context.ManualSegments[selectedObject.Index];
            if (segment == null || context.CanEditManualSegment?.Invoke(segment) == false)
            {
                return false;
            }

            index = selectedObject.Index;
            return true;
        }

        private void UpdateCandidateEditState()
        {
            bool targetMatches = MatchesSmartMaskTarget();
            bool available = IsCandidateEditAvailable() && targetMatches;
            CanvasPanelViewModel?.SetSmartMaskCandidateEditState(
                available,
                candidateEditBuffer.CanUndo,
                candidateEditBuffer.CanRedo,
                candidateRegionOperation);
            CanvasPanelViewModel?.SetSmartMaskCandidateRegionTargetState(
                available && HasEditableSelectedManualSegment());
            UpdateSmartMaskActionState(targetMatches);
            RefreshCorrectionHistory();
        }

        private void UpdateSmartMaskActionState(bool targetMatches)
        {
            WpfCanvasPanelViewModel.SmartMaskApplyAction applyAction = !candidateApplyToSelectedObject
                ? WpfCanvasPanelViewModel.SmartMaskApplyAction.ConfirmLabel
                : candidateReplaceSelectedObject
                    ? WpfCanvasPanelViewModel.SmartMaskApplyAction.ReplaceLabel
                    : candidateRegionOperation == MaskRegionOperation.Subtract
                        ? WpfCanvasPanelViewModel.SmartMaskApplyAction.SubtractFromLabel
                        : WpfCanvasPanelViewModel.SmartMaskApplyAction.AddToLabel;

            bool sessionOpen = !IsApplicationCloseApproved && promptSession.HasSession;
            CanvasPanelViewModel?.SetSmartMaskActionState(
                applyAction,
                canCancelDraft: sessionOpen && candidatePolygonDraft != null,
                canCancelGeneration: sessionOpen && CanCancelSmartMaskGeneration,
                canResetPoints: sessionOpen && targetMatches && candidatePolygonDraft == null
                    && !workflowService.IsRunning && !candidateStrokeActive
                    && (promptSession.PositivePointCount > 0 || promptSession.NegativePointCount > 0));
        }

        private int GetCandidateBrushRadius()
            => Math.Max(1, context.CandidateBrushRadiusProvider?.Invoke() ?? MaskAnnotationService.DefaultBrushRadius);

        private bool TryRasterizePreview(
            YoloWorkerSmokeCandidate candidate,
            out LabelingSegmentationObject source,
            out byte[] sourceMask)
        {
            source = null;
            sourceMask = null;
            IReadOnlyList<PointF> contour = CandidateReviewPresentationService.GetCandidateContourPoints(candidate, ActiveImageSize);
            if (candidate == null || contour.Count < 3)
            {
                return false;
            }

            source = BuildCandidateSource(candidate, contour, null, ActiveImageSize);
            return SegmentationMaskGeometryService.TryRasterize(source, ActiveImageSize, out sourceMask, out _);
        }

        private bool BeginCandidateEditSession(YoloWorkerSmokeCandidate candidate)
            => TryRasterizePreview(candidate, out var source, out byte[] mask)
                && EnsureCandidateEditSession(candidate, source, mask);

        private bool EnsureCandidateEditSession(
            YoloWorkerSmokeCandidate candidate,
            LabelingSegmentationObject source,
            byte[] sourceMask)
        {
            if (HasStaleCandidateEditSize) return false;

            string recipeName = GetCurrentSmartMaskRecipeName();
            if (candidateEditBuffer.HasSession
                && candidateEditBuffer.Matches(
                    candidateEditBuffer.CaptureToken(),
                    ActiveImagePath,
                    recipeName,
                    source.ObjectId))
            {
                return true;
            }

            return OpenCandidateEditSession(source, sourceMask, promptSession.CorrectionIndex);
        }

        private bool OpenCandidateEditSession(LabelingSegmentationObject source, byte[] mask, int index, bool? alternative = null)
        {
            var inherited = index >= 0 ? promptSession.InheritedEditsAt(index) : null;
            BitArray edit = null;
            BitArray localBaseline = null;
            Size size = ActiveImageSize;
            if ((inherited != null && inherited.Size != size)
                || (index >= 0 && (!promptSession.TryGetSavedEdit(index, alternative, size, out edit)
                    || !promptSession.TryGetLocalBaseline(index, alternative, size, out localBaseline)))
                || (edit != null && edit.Length != mask.Length)
                || (localBaseline != null && localBaseline.Length != mask.Length))
                return false;

            ResetSmartMaskCandidateEditBuffer(clearSelectedObjectOrigin: false);
            if (candidateEditBuffer.Begin(ActiveImagePath, GetCurrentSmartMaskRecipeName(), source.ObjectId,
                mask, size, targetIsEditable: true) == null)
                return false;

            candidateEditBuffer.RestoreCorrection(inherited, edit, localBaseline);
            return true;
        }

        private static LabelingSegmentationObject BuildCandidateSource(
            YoloWorkerSmokeCandidate candidate,
            IReadOnlyList<PointF> contour,
            LabelClass classItem,
            Size imageSize)
        {
            List<Point> points = SegmentationGeometry.NormalizePolygon(
                contour.Select(point => new Point((int)Math.Round(point.X), (int)Math.Round(point.Y))),
                imageSize,
                minimumDistance: 1,
                simplificationTolerance: 0D);
            return new LabelingSegmentationObject(points, classItem)
            {
                ClassName = classItem?.Text ?? "Defect",
                ObjectId = GetCandidateEditObjectId(candidate, points)
            };
        }

        private static string GetCandidateEditObjectId(YoloWorkerSmokeCandidate candidate, IReadOnlyList<Point> points)
        {
            int hash = 17;
            foreach (Point point in points ?? Array.Empty<Point>())
            {
                hash = unchecked((hash * 31) + point.X);
                hash = unchecked((hash * 31) + point.Y);
            }

            return $"smart-mask:{candidate?.Index ?? -1}:{hash}";
        }

        private void ApplyCanvasDisplayMode(WpfCanvasDisplayMode mode, bool redraw, bool logChange)
            => context.ApplyCanvasDisplayMode?.Invoke(mode, redraw, logChange);

        private void SelectAnnotationTool(WpfAnnotationTool tool)
            => context.SelectAnnotationTool?.Invoke(tool, false);

        private void RefreshPolygonOverlays()
            => context.RefreshPolygonOverlays?.Invoke();

        private void SetYoloCommandStatus(string text, bool isBusy)
            => context.SetYoloCommandStatus?.Invoke(text, isBusy);

        private void AppendLog(string message)
            => context.AppendLog?.Invoke(message);

        private static void RemoveAtIfPresent<T>(IList<T> items, int index)
        {
            if (items != null && index >= 0 && index < items.Count)
            {
                items.RemoveAt(index);
            }
        }
    }

    internal sealed class SmartMaskWorkflowAdapterContext
    {
        internal Func<LabelingProjectData> DataProvider { get; init; }
        internal Func<string> RecipeNameProvider { get; init; }
        internal CandidateReviewStateService CandidateReviewState { get; init; }
        internal WpfCanvasPanelViewModel CanvasPanelViewModel { get; init; }
        internal RoiImageCanvasViewModel MainCanvasViewModel { get; init; }
        internal Func<bool> IsApplicationCloseApproved { get; init; }
        internal Func<Bitmap> ActiveImageBitmapProvider { get; init; }
        internal Func<Size> ActiveImageSizeProvider { get; init; }
        internal Func<string> ActiveImagePathProvider { get; init; }
        internal Func<WpfAnnotationTool> ActiveAnnotationToolProvider { get; init; }
        internal Func<int> CandidateBrushRadiusProvider { get; init; }
        internal Func<WpfObjectReviewItemRef> SelectedObjectProvider { get; init; }
        internal Func<LabelingSegmentationObject, bool> CanEditManualSegment { get; init; }
        internal List<Rectangle> ManualRois { get; init; }
        internal List<string> ManualRoiClassNames { get; init; }
        internal List<CanvasRoiShapeKind> ManualRoiShapeKinds { get; init; }
        internal List<string> ManualRoiOverlayIds { get; init; }
        internal List<LabelingSegmentationObject> ManualSegments { get; init; }
        internal Func<string, LabelClass> EnsureClassItem { get; init; }
        internal Func<int, string> GetManualRoiClassName { get; init; }
        internal Action EnsureManualRoiMetadataCount { get; init; }
        internal Action<IReadOnlyList<YoloWorkerSmokeCandidate>, bool> ApplyDetectionCandidatesPreservingConfirmed { get; init; }
        internal Action<IReadOnlyList<YoloWorkerSmokeCandidate>, bool> ApplyDetectionCandidatesPreservingConfirmedInCurrentWorkflow { get; init; }
        internal Action<string, bool> RegisterAnnotationHistoryBeforeChange { get; init; }
        internal Action<WpfAnnotationTool, bool> SelectAnnotationTool { get; init; }
        internal Action<WpfCanvasDisplayMode, bool, bool> ApplyCanvasDisplayMode { get; init; }
        internal Action<YoloWorkerSmokeCandidate> RefreshCandidateListWithPreferred { get; init; }
        internal Action RefreshObjectList { get; init; }
        internal Action RefreshPolygonOverlays { get; init; }
        internal Action RefreshCanvasWorkflowContext { get; init; }
        internal Action<bool> QueueActiveImageQueueStatusRefresh { get; init; }
        internal Action<string> AddCandidateReviewHistory { get; init; }
        internal Action<string, bool> SetYoloCommandStatus { get; init; }
        internal Action<string> AppendLog { get; init; }
    }
}
