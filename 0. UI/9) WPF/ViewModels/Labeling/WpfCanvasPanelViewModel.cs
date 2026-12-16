using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using MvcVisionSystem.Yolo;
using OpenVisionLab;
using OpenVisionLab.Mvvm;
using DrawingColor = System.Drawing.Color;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using MediaSolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace MvcVisionSystem
{
    public enum WpfCanvasDisplayMode
    {
        LabelsOnly,
        InferenceOnly,
        Both
    }

    public sealed class WpfSmartMaskDetailItem
    {
        public WpfSmartMaskDetailItem(WpfSmartMaskPolygonDetail detail, string text)
        {
            Detail = detail;
            Text = text ?? string.Empty;
        }

        public WpfSmartMaskPolygonDetail Detail { get; }
        public string Text { get; }
    }

    public sealed class WpfBoxDrawingMethodItem : WpfObservableViewModel
    {
        public WpfBoxDrawingMethodItem(LabelingBoxDrawingMethod method, string text, string toolTip)
        {
            Method = method;
            Text = text ?? string.Empty;
            ToolTip = toolTip ?? string.Empty;
        }

        public LabelingBoxDrawingMethod Method { get; }
        public string Text { get; }
        public string ToolTip { get; }
        public string DisplayText => LocalizationTextRuntimeService.Translate(Text);
        internal void RefreshLocalizedPresentation() => OnPropertyChanged(nameof(DisplayText));
    }

    public sealed class WpfMaskEraserScopeItem : WpfObservableViewModel
    {
        public WpfMaskEraserScopeItem(MaskEraserScope scope, string text, string toolTip)
        {
            Scope = scope;
            Text = text ?? string.Empty;
            ToolTip = toolTip ?? string.Empty;
        }

        public MaskEraserScope Scope { get; }
        public string Text { get; }
        public string ToolTip { get; }
        public string DisplayText => Scope switch
        {
            MaskEraserScope.VisibleEditable => OpenVisionLanguageService.T("WpfCanvas.ToolContext.VisibleEditable"),
            MaskEraserScope.CurrentClass => OpenVisionLanguageService.T("WpfCanvas.ToolContext.CurrentClass"),
            MaskEraserScope.SelectedObject => OpenVisionLanguageService.T("WpfCanvas.ToolContext.SelectedObject"),
            _ => Text
        };
        internal void RefreshLocalizedPresentation() => OnPropertyChanged(nameof(DisplayText));
    }

    public sealed class WpfCanvasPanelViewModel : WpfObservableViewModel, IDisposable
    {
        private static readonly Action NoOpCommand = () => { };
        private static readonly Action<int> NoOpBrushSizeChanged = _ => { };
        private static readonly Action<object> NoOpSelectionCommand = _ => { };
        private bool isFitEnabled;
        private bool isActualSizeEnabled;
        private bool isPanEnabled;
        private bool isFocusCandidateEnabled;
        private bool isResetAiOverlayEnabled;
        private bool areOverlaysVisible = true;
        private bool showViewerStatusDetails;
        private double overlayOpacity = CanvasLayerPresentationWorkflowService.DefaultLabelOverlayOpacity;
        private readonly CanvasDisplayAdjustmentWorkflowService displayAdjustmentWorkflow =
            new CanvasDisplayAdjustmentWorkflowService();
        private readonly CanvasLayerPresentationWorkflowService layerPresentationWorkflow =
            new CanvasLayerPresentationWorkflowService();
        private readonly SmartMaskPresentationWorkflowService smartMaskPresentationWorkflow =
            new SmartMaskPresentationWorkflowService();
        private readonly BoxDrawingPresentationWorkflowService boxDrawingPresentationWorkflow =
            new BoxDrawingPresentationWorkflowService();
        private readonly CanvasLabelClassPresentationWorkflowService labelClassPresentationWorkflow =
            new CanvasLabelClassPresentationWorkflowService();
        private readonly CanvasLabelClassCatalogPresentationService labelClassCatalogPresentationWorkflow =
            new CanvasLabelClassCatalogPresentationService();
        private readonly CanvasAnnotationToolSelectionWorkflowService annotationToolSelectionWorkflow =
            new CanvasAnnotationToolSelectionWorkflowService();
        private readonly CanvasNoObjectCompletionPresentationService noObjectCompletionPresentationWorkflow =
            new CanvasNoObjectCompletionPresentationService();
        private readonly CanvasCommandAvailabilityService commandAvailabilityWorkflow =
            new CanvasCommandAvailabilityService();
        private readonly CanvasDetectionOverlayPresentationService detectionOverlayPresentationWorkflow =
            new CanvasDetectionOverlayPresentationService();
        private readonly CanvasAnomalyReviewPresentationService anomalyReviewPresentation =
            new CanvasAnomalyReviewPresentationService();
        private readonly CanvasAnnotationToolbarPresentationService annotationToolbarPresentation =
            new CanvasAnnotationToolbarPresentationService();
        private Action displayAdjustmentChanged = NoOpCommand;
        private Action<WpfCanvasDisplayMode> displayModeChanged = _ => { };
        private Action<bool> temporaryOriginalViewChanged = _ => { };
        private bool isPreviousCandidateEnabled;
        private bool isNextCandidateEnabled;
        private bool isFocusCurrentLabelEnabled;
        private bool isConfirmSelectedEnabled;
        private bool isSkipSelectedEnabled;
        private System.Windows.Visibility detectionOverlayVisibility = System.Windows.Visibility.Collapsed;
        private System.Windows.Visibility detectionOverlayActionsVisibility = System.Windows.Visibility.Collapsed;
        private string detectionOverlayTitleText = "\uAC80\uCD9C \uACB0\uACFC";
        private string detectionOverlaySummaryText = string.Empty;
        private string detectionOverlaySelectedText = string.Empty;
        private string detectionOverlayDetailText = string.Empty;
        private string detectionOverlayStatusKey = WpfDetectionOverlayStatus.Confirmable.ToString();
        private string currentWorkflowStepText = "샘플";
        private string currentWorkflowToolText = "선택";
        private string currentWorkflowActionText = OpenVisionLanguageService.T("WpfCanvas.Workflow.NoImageAction");
        private string canvasLayerModeTitleText = "\uC791\uC5C5: \uC800\uC7A5 \uB77C\uBCA8 \uD3B8\uC9D1";
        private string canvasLayerModeDetailText = "AI \uD6C4\uBCF4\uB294 \uC228\uAE40. \uC800\uC7A5\uB41C \uB77C\uBCA8\uB9CC \uC120\uD0DD/\uC218\uC815/\uC800\uC7A5\uD569\uB2C8\uB2E4.";
        private string canvasLayerModeToolTip = "현재 캔버스가 저장 라벨 편집인지 AI 후보 확인인지 표시합니다.";
        private string canvasLabelLayerText = "\uB77C\uBCA8 0\uAC1C \uD45C\uC2DC";
        private string canvasInferenceLayerText = "AI \uD6C4\uBCF4 0\uAC1C \uC228\uAE40";
        private bool isLabelLayerVisible = true;
        private bool isInferenceLayerVisible;
        private bool isSavedGroundTruthAvailable;
        private bool isInferenceHeatmapAvailable;
        private bool isSavedGroundTruthApplicable;
        private bool isInferenceHeatmapApplicable;
        private string groundTruthOverlayStatusKey = "WpfCanvas.Reference.GT.Empty";
        private string heatmapOverlayStatusKey = "WpfCanvas.Reference.HM.NoResult";
        private bool isTemporaryOriginalView;
        private bool isAnomalyImageReviewMode;
        private System.Windows.Visibility annotationWorkspaceVisibility = System.Windows.Visibility.Visible;
        private System.Windows.GridLength annotationToolRailWidth = new System.Windows.GridLength(46);
        private WpfAnnotationToolItem selectedAnnotationTool;
        private bool isConfiguringAnnotationTools;
        private WpfCanvasLabelClassItem selectedLabelClass;
        private WpfCanvasDisplayModeItem selectedDisplayMode;
        private WpfAnnotationToolItem undoAnnotationTool;
        private WpfAnnotationToolItem redoAnnotationTool;
        private WpfAnnotationToolItem deleteAnnotationTool;
        private bool isExecutingDeleteAnnotation;
        private bool isAnnotationSaveEnabled;
        private (string Text, string LocalizationKey, string FileName) saveAndNextGuidance = (string.Empty, null, null);
        private bool isNoObjectCompletionEnabled;
        private bool isNoObjectSelected;
        private Action<bool> noObjectSelectionChanged = _ => { };
        private string annotationSaveActionText = "\uC800\uC7A5 \uB300\uAE30";
        private string annotationSaveToolTip = "\uC774\uBBF8\uC9C0\uB97C \uBD88\uB7EC\uC624\uBA74 \uB77C\uBCA8 \uC800\uC7A5 \uC0C1\uD0DC\uB97C \uD45C\uC2DC\uD569\uB2C8\uB2E4.";
        private string noObjectCompletionActionText = "\uAC1D\uCCB4 \uC5C6\uC74C";
        private string noObjectCompletionToolTip = "\uC774\uBBF8\uC9C0\uB97C \uBD88\uB7EC\uC624\uBA74 \uBC15\uC2A4 \uC5C6\uC774 \uAC1D\uCCB4 \uC5C6\uC74C\uC73C\uB85C \uC644\uB8CC\uD560 \uC218 \uC788\uC2B5\uB2C8\uB2E4.";
        private string annotationSaveStatusTitleText = "\uC800\uC7A5 \uB300\uAE30";
        private string annotationSaveStatusDetailText = "\uC774\uBBF8\uC9C0\uB97C \uC5F4\uBA74 \uD604\uC7AC \uB77C\uBCA8\uC758 \uD30C\uC77C \uC800\uC7A5 \uC0C1\uD0DC\uB97C \uD45C\uC2DC\uD569\uB2C8\uB2E4.";
        private string annotationSaveStatusKey = "Waiting";
        private CanvasWorkflowContext currentWorkflowContext;
        private int brushSizeValue = CanvasBrushSizePresentationService.DefaultSize;
        private string brushSizeText = CanvasBrushSizePresentationService.Format(CanvasBrushSizePresentationService.DefaultSize);
        private int polygonProgressPointCount;
        private double polygonProgressHorizontalOffset = 54;
        private Action<int> brushSizeChanged = NoOpBrushSizeChanged;
        private System.Windows.Visibility maskBrushControlVisibility = System.Windows.Visibility.Collapsed;
        private System.Windows.Visibility maskEraserScopeVisibility = System.Windows.Visibility.Collapsed;
        private ICommand fitCommand = new RelayCommand(NoOpCommand);
        private ICommand actualSizeCommand = new RelayCommand(NoOpCommand);
        private ICommand panCommand = new RelayCommand(NoOpCommand);
        private ICommand focusCandidateCommand = new RelayCommand(NoOpCommand);
        private ICommand resetAiOverlayCommand = new RelayCommand(NoOpCommand);
        private ICommand toggleDisplayAdjustmentCommand;
        private ICommand resetDisplayAdjustmentCommand;
        private ICommand previousLabelingImageCommand = new RelayCommand(NoOpCommand, () => false);
        private ICommand nextLabelingImageCommand = new RelayCommand(NoOpCommand, () => false);
        private ICommand previousInferenceImageCommand = new RelayCommand(NoOpCommand, () => false);
        private ICommand nextInferenceImageCommand = new RelayCommand(NoOpCommand, () => false);
        private ICommand previousCandidateCommand = new RelayCommand(NoOpCommand);
        private ICommand nextCandidateCommand = new RelayCommand(NoOpCommand);
        private ICommand focusCurrentLabelCommand = new RelayCommand(NoOpCommand);
        private ICommand confirmSelectedCommand = new RelayCommand(NoOpCommand);
        private ICommand skipSelectedCommand = new RelayCommand(NoOpCommand);
        private ICommand annotationToolSelectionChangedCommand = new RelayCommand<object>(NoOpSelectionCommand);
        private ICommand labelClassSelectionChangedCommand = new RelayCommand<object>(NoOpSelectionCommand);
        private ICommand openClassCatalogCommand = new RelayCommand(NoOpCommand);
        private ICommand displayModeSelectionChangedCommand = new RelayCommand<object>(NoOpSelectionCommand);
        private ICommand beginTemporaryOriginalViewCommand;
        private ICommand endTemporaryOriginalViewCommand;
        private ICommand undoAnnotationCommand = new RelayCommand(NoOpCommand);
        private ICommand redoAnnotationCommand = new RelayCommand(NoOpCommand);
        private ICommand deleteAnnotationCommand = new RelayCommand(NoOpCommand, () => false);
        private ICommand importPreviousLabelsCommand = new RelayCommand(NoOpCommand);
        private (bool Visible, bool Allowed) previousBoxAvailability;
        private (bool Searching, bool HasPreview) previousBoxState;
        private ICommand saveAnnotationCommand = new RelayCommand(NoOpCommand);
        private ICommand saveAndNextAnnotationCommand = new RelayCommand(NoOpCommand);
        private ICommand completeNoObjectCommand = new RelayCommand(NoOpCommand);
        private ICommand toggleNoObjectSelectionCommand = new RelayCommand(NoOpCommand);
        private ICommand decreaseBrushSizeCommand = new RelayCommand(NoOpCommand);
        private ICommand increaseBrushSizeCommand = new RelayCommand(NoOpCommand);
        private ICommand createSmartMaskCommand = new RelayCommand(NoOpCommand);
        private ICommand openSmartMaskSetupCommand = new RelayCommand(NoOpCommand);
        private ICommand completePolygonDraftCommand = new RelayCommand(NoOpCommand);
        private ICommand cancelPolygonDraftCommand = new RelayCommand(NoOpCommand);
        private ICommand addPositiveSmartMaskPointCommand = new RelayCommand(NoOpCommand);
        private ICommand addNegativeSmartMaskPointCommand = new RelayCommand(NoOpCommand);
        private ICommand undoSmartMaskPointCommand = new RelayCommand(NoOpCommand);
        private ICommand clearSmartMaskPointsCommand = new RelayCommand(NoOpCommand, () => false);
        private SmartMaskApplyAction smartMaskApplyAction;
        private SmartMaskResetAction? smartMaskResetAction;
        private ICommand cancelSmartMaskGenerationCommand = new RelayCommand(NoOpCommand);
        private ICommand applySmartMaskCandidateCommand = new RelayCommand(NoOpCommand, () => false);
        private ICommand nextSmartMaskInstanceCommand = new RelayCommand(NoOpCommand);
        private ICommand showInitialSmartMaskCandidateCommand = new RelayCommand(NoOpCommand);
        private ICommand showLatestSmartMaskCandidateCommand = new RelayCommand(NoOpCommand);
        private (int Index, int Count, int Added, int Removed, bool KeptPrevious, bool CanNavigate, bool HasPair, bool Alternative) correctionHistory;
        private (bool Available, bool Local, bool Enabled) correctionScope;
        private (bool Available, bool Enabled) redrawEdge;
        private bool isSmartMaskRedrawEdge;
        private ICommand undoSmartMaskCandidateEditCommand = new RelayCommand(NoOpCommand);
        private ICommand redoSmartMaskCandidateEditCommand = new RelayCommand(NoOpCommand);
        private ICommand addSmartMaskCandidateRegionCommand = new RelayCommand(NoOpCommand);
        private ICommand subtractSmartMaskCandidateRegionCommand = new RelayCommand(NoOpCommand);
        private ICommand toggleSmartMaskAutoContourCommand;
        private ICommand boxDrawingMethodSelectionChangedCommand = new RelayCommand<object>(NoOpSelectionCommand);
        private ICommand resetBoxDrawingMethodCommand;
        private ICommand toggleSmartMaskCorrectionOptionsCommand;
        private ICommand toggleShortcutHelpCommand;
        private System.Windows.Visibility shortcutHelpVisibility = System.Windows.Visibility.Collapsed;
        private bool isSmartMaskAutoContourEnabled;
        private Action<LabelingBoxDrawingMethod> boxDrawingMethodChanged = _ => { };
        private bool isRestoringBoxDrawingMethod;
        private WpfSmartMaskDetailItem selectedSmartMaskDetail;
        private Action<bool> smartMaskAutoContourChanged = _ => { };
        private Action<WpfSmartMaskPolygonDetail> smartMaskDetailChanged = _ => { };
        private bool hasSmartMaskCandidateEditSession;
        private bool hasSmartMaskCandidateRegionTarget;
        private bool canUndoSmartMaskCandidateEdit;
        private bool canRedoSmartMaskCandidateEdit;
        private MaskRegionOperation smartMaskCandidateRegionOperation = MaskRegionOperation.Add;
        private WpfMaskEraserScopeItem selectedMaskEraserScope;
        private Action<MaskEraserScope> maskEraserScopeChanged = _ => { };
        private Action cancelPendingLabelClassDraft = NoOpCommand;
        private Action<string> selectClassCatalog = _ => { };
        private Action<string> refreshObjectClassOptions = _ => { };
        private bool disposed;

        public WpfCanvasPanelViewModel()
        {
            beginTemporaryOriginalViewCommand = new RelayCommand(() => BeginTemporaryOriginalView());
            endTemporaryOriginalViewCommand = new RelayCommand(() => EndTemporaryOriginalView());
            selectedMaskEraserScope = MaskEraserScopes.First();
            OpenVisionLanguageService.LanguageChanged += OpenVisionLanguageService_LanguageChanged;
        }

        public string ViewName => nameof(WpfCanvasPanel);

        public string FirstLabelLoopText => T("WpfCanvas.FirstLabelLoop");

        public string ShortcutSummaryText => T("WpfCanvas.ShortcutSummary");

        public string ShortcutHelpText => T("WpfCanvas.ShortcutHelp");

        public ObservableCollection<WpfAnnotationToolItem> AnnotationTools { get; } = new ObservableCollection<WpfAnnotationToolItem>();

        public ObservableCollection<WpfCanvasLabelClassItem> LabelClasses { get; } = new ObservableCollection<WpfCanvasLabelClassItem>();

        public ObservableCollection<WpfCanvasDisplayModeItem> DisplayModes { get; } = new ObservableCollection<WpfCanvasDisplayModeItem>
        {
            new WpfCanvasDisplayModeItem(
                WpfCanvasDisplayMode.LabelsOnly,
                "\uB77C\uBCA8 \uD3B8\uC9D1",
                "\uC800\uC7A5\uB41C \uB77C\uBCA8\uB9CC \uBCF4\uBA70 \uBC15\uC2A4/\uB9C8\uC2A4\uD06C\uB97C \uC218\uC815\uD569\uB2C8\uB2E4."),
            new WpfCanvasDisplayModeItem(
                WpfCanvasDisplayMode.InferenceOnly,
                "AI 후보 확인",
                "AI \uD6C4\uBCF4\uB9CC \uBCF4\uBA70 \uD655\uC815/\uAC74\uB108\uB6F0\uAE30\uB97C \uACB0\uC815\uD569\uB2C8\uB2E4."),
            new WpfCanvasDisplayModeItem(
                WpfCanvasDisplayMode.Both,
                "\uBE44\uAD50",
                "\uC800\uC7A5 \uB77C\uBCA8\uACFC AI \uD6C4\uBCF4\uB97C \uACB9\uCCD0 \uBE44\uAD50\uD569\uB2C8\uB2E4.")
        };

        public ObservableCollection<WpfSmartMaskDetailItem> SmartMaskDetails { get; } = new ObservableCollection<WpfSmartMaskDetailItem>
        {
            new WpfSmartMaskDetailItem(WpfSmartMaskPolygonDetail.Fast, "빠름 · 48점"),
            new WpfSmartMaskDetailItem(WpfSmartMaskPolygonDetail.Balanced, "균형 · 96점"),
            new WpfSmartMaskDetailItem(WpfSmartMaskPolygonDetail.Detailed, "정밀 · 256점")
        };

        public ObservableCollection<WpfMaskEraserScopeItem> MaskEraserScopes { get; } =
            new ObservableCollection<WpfMaskEraserScopeItem>
            {
                new WpfMaskEraserScopeItem(MaskEraserScope.VisibleEditable, "표시된 편집 가능", "현재 화면에서 편집 가능한 모든 마스크를 지웁니다."),
                new WpfMaskEraserScopeItem(MaskEraserScope.CurrentClass, "현재 클래스", "현재 선택한 클래스의 마스크만 지웁니다."),
                new WpfMaskEraserScopeItem(MaskEraserScope.SelectedObject, "선택 객체", "현재 선택한 하나의 객체만 지웁니다.")
            };

        public ObservableCollection<WpfBoxDrawingMethodItem> BoxDrawingMethods { get; } =
            new ObservableCollection<WpfBoxDrawingMethodItem>
            {
                new WpfBoxDrawingMethodItem(
                    LabelingBoxDrawingMethod.TwoPointDrag,
                    "2\uC810 \uB4DC\uB798\uADF8",
                    "\uC2DC\uC791\uC810\uC5D0\uC11C \uB05D\uC810\uAE4C\uC9C0 \uB4DC\uB798\uADF8\uD574 \uBC15\uC2A4\uB97C \uB9CC\uB4ED\uB2C8\uB2E4."),
                new WpfBoxDrawingMethodItem(
                    LabelingBoxDrawingMethod.FourPointExtreme,
                    "4\uC810 \uADF9\uC810",
                    "\uC704, \uC544\uB798, \uC67C\uCABD, \uC624\uB978\uCABD \uADF9\uC810\uC744 \uC21C\uC11C\uB300\uB85C \uB20C\uB7EC \uBC15\uC2A4\uB97C \uB9CC\uB4ED\uB2C8\uB2E4.")
            };

        public ICommand FitCommand
        {
            get => fitCommand;
            private set => SetProperty(ref fitCommand, value);
        }

        public ICommand ActualSizeCommand
        {
            get => actualSizeCommand;
            private set => SetProperty(ref actualSizeCommand, value);
        }

        public ICommand PanCommand
        {
            get => panCommand;
            private set => SetProperty(ref panCommand, value);
        }

        public ICommand FocusCandidateCommand
        {
            get => focusCandidateCommand;
            private set => SetProperty(ref focusCandidateCommand, value);
        }

        public ICommand ResetAiOverlayCommand
        {
            get => resetAiOverlayCommand;
            private set => SetProperty(ref resetAiOverlayCommand, value);
        }

        public ICommand ToggleDisplayAdjustmentCommand
            => toggleDisplayAdjustmentCommand ??= new RelayCommand(
                () => IsDisplayAdjustmentOpen = IsDisplayAdjustmentEnabled && !IsDisplayAdjustmentOpen);

        public ICommand ResetDisplayAdjustmentCommand
            => resetDisplayAdjustmentCommand ??= new RelayCommand(ResetDisplayAdjustment);

        public bool IsDisplayAdjustmentOpen
        {
            get => displayAdjustmentWorkflow.IsOpen;
            set
            {
                if (displayAdjustmentWorkflow.SetOpen(value))
                {
                    OnPropertyChanged(nameof(IsDisplayAdjustmentOpen));
                }
            }
        }

        public int DisplayBrightness
        {
            get => displayAdjustmentWorkflow.Brightness;
            set
            {
                if (displayAdjustmentWorkflow.SetBrightness(value))
                {
                    OnPropertyChanged(nameof(DisplayBrightness));
                    OnPropertyChanged(nameof(DisplayBrightnessText));
                    NotifyDisplayAdjustmentChanged();
                }
            }
        }

        public string DisplayBrightnessText => $"{DisplayBrightness:+0;-0;0}";

        public double DisplayContrastPercent
        {
            get => displayAdjustmentWorkflow.ContrastPercent;
            set
            {
                if (displayAdjustmentWorkflow.SetContrastPercent(value))
                {
                    OnPropertyChanged(nameof(DisplayContrastPercent));
                    OnPropertyChanged(nameof(DisplayContrastText));
                    NotifyDisplayAdjustmentChanged();
                }
            }
        }

        public string DisplayContrastText => $"{DisplayContrastPercent:0}%";

        public double DisplayGamma
        {
            get => displayAdjustmentWorkflow.Gamma;
            set
            {
                if (displayAdjustmentWorkflow.SetGamma(value))
                {
                    OnPropertyChanged(nameof(DisplayGamma));
                    OnPropertyChanged(nameof(DisplayGammaText));
                    NotifyDisplayAdjustmentChanged();
                }
            }
        }

        public string DisplayGammaText => $"{DisplayGamma:0.00}";

        public bool IsDisplayInverted
        {
            get => displayAdjustmentWorkflow.IsInverted;
            set
            {
                if (displayAdjustmentWorkflow.SetInverted(value))
                {
                    OnPropertyChanged(nameof(IsDisplayInverted));
                    NotifyDisplayAdjustmentChanged();
                }
            }
        }

        public bool IsDisplayHistogramEqualized
        {
            get => displayAdjustmentWorkflow.IsHistogramEqualized;
            set
            {
                if (displayAdjustmentWorkflow.SetHistogramEqualized(value))
                {
                    OnPropertyChanged(nameof(IsDisplayHistogramEqualized));
                    NotifyDisplayAdjustmentChanged();
                }
            }
        }

        public bool IsDisplayAdjustmentActive
            => displayAdjustmentWorkflow.IsActive;

        public ICommand PreviousLabelingImageCommand => previousLabelingImageCommand;
        public ICommand NextLabelingImageCommand => nextLabelingImageCommand;
        public ICommand PreviousInferenceImageCommand => previousInferenceImageCommand;
        public ICommand NextInferenceImageCommand => nextInferenceImageCommand;

        public ICommand PreviousCandidateCommand
        {
            get => previousCandidateCommand;
            private set => SetProperty(ref previousCandidateCommand, value);
        }

        public ICommand NextCandidateCommand
        {
            get => nextCandidateCommand;
            private set => SetProperty(ref nextCandidateCommand, value);
        }

        public ICommand FocusCurrentLabelCommand
        {
            get => focusCurrentLabelCommand;
            private set => SetProperty(ref focusCurrentLabelCommand, value);
        }

        public ICommand ConfirmSelectedCommand
        {
            get => confirmSelectedCommand;
            private set => SetProperty(ref confirmSelectedCommand, value);
        }

        public ICommand SkipSelectedCommand
        {
            get => skipSelectedCommand;
            private set => SetProperty(ref skipSelectedCommand, value);
        }

        public ICommand AnnotationToolSelectionChangedCommand
        {
            get => annotationToolSelectionChangedCommand;
            private set => SetProperty(ref annotationToolSelectionChangedCommand, value);
        }

        internal bool IsConfiguringAnnotationTools => isConfiguringAnnotationTools;

        public ICommand LabelClassSelectionChangedCommand
        {
            get => labelClassSelectionChangedCommand;
            private set => SetProperty(ref labelClassSelectionChangedCommand, value);
        }

        public ICommand OpenClassCatalogCommand
        {
            get => openClassCatalogCommand;
            private set => SetProperty(ref openClassCatalogCommand, value);
        }

        public ICommand DisplayModeSelectionChangedCommand
        {
            get => displayModeSelectionChangedCommand;
            private set => SetProperty(ref displayModeSelectionChangedCommand, value);
        }

        public ICommand BeginTemporaryOriginalViewCommand => beginTemporaryOriginalViewCommand;

        public ICommand EndTemporaryOriginalViewCommand => endTemporaryOriginalViewCommand;

        public string TemporaryOriginalViewActionText => OpenVisionLanguageService.T("WpfCanvas.OriginalView.Action");

        public string TemporaryOriginalViewToolTip => OpenVisionLanguageService.T("WpfCanvas.OriginalView.ToolTip");

        public WpfAnnotationToolItem SelectedAnnotationTool
        {
            get => selectedAnnotationTool;
            set
            {
                if (!SetProperty(ref selectedAnnotationTool, value))
                {
                    return;
                }

                OnPropertyChanged(nameof(CurrentWorkflowToolText));
                CanvasAnnotationToolSelectionSnapshot snapshot = value == null
                    ? annotationToolSelectionWorkflow.ClearSelectedTool()
                    : annotationToolSelectionWorkflow.SetSelectedTool(value.Tool);
                ApplyAnnotationToolSelectionState(snapshot);
                NotifySmartMaskRedrawEdgeState();
            }
        }

        public WpfCanvasLabelClassItem SelectedLabelClass
        {
            get => selectedLabelClass;
            set
            {
                if (SetProperty(ref selectedLabelClass, value))
                {
                    if (value != null)
                    {
                        labelClassCatalogPresentationWorkflow.SelectByName(value.Text);
                        annotationToolSelectionWorkflow.SetSelectedLabelClass(value.Text);
                    }
                    RefreshActiveLabelClassPresentation();
                }
            }
        }

        public ICommand ToggleShortcutHelpCommand
            => toggleShortcutHelpCommand ??= new RelayCommand(ToggleShortcutHelp);

        public System.Windows.Visibility ShortcutHelpVisibility
        {
            get => shortcutHelpVisibility;
            private set => SetProperty(ref shortcutHelpVisibility, value);
        }

        public WpfCanvasDisplayModeItem SelectedDisplayMode
        {
            get => selectedDisplayMode;
            set
            {
                if (SetProperty(ref selectedDisplayMode, value) && value != null)
                {
                    ApplyLayerPresentation(layerPresentationWorkflow.SetDisplayMode(value.Mode));
                }
            }
        }

        public WpfCanvasDisplayMode CurrentDisplayMode
            => layerPresentationWorkflow.CurrentMode;

        public WpfAnnotationToolItem UndoAnnotationTool
        {
            get => undoAnnotationTool;
            private set => SetProperty(ref undoAnnotationTool, value);
        }

        public WpfAnnotationToolItem RedoAnnotationTool
        {
            get => redoAnnotationTool;
            private set => SetProperty(ref redoAnnotationTool, value);
        }

        public WpfAnnotationToolItem DeleteAnnotationTool
        {
            get => deleteAnnotationTool;
            private set => SetProperty(ref deleteAnnotationTool, value);
        }

        public ICommand UndoAnnotationCommand
        {
            get => undoAnnotationCommand;
            private set => SetProperty(ref undoAnnotationCommand, value);
        }

        public ICommand RedoAnnotationCommand
        {
            get => redoAnnotationCommand;
            private set => SetProperty(ref redoAnnotationCommand, value);
        }

        public ICommand DeleteAnnotationCommand
        {
            get => deleteAnnotationCommand;
            private set => SetProperty(ref deleteAnnotationCommand, value);
        }

        public ICommand SaveAnnotationCommand
        {
            get => saveAnnotationCommand;
            private set => SetProperty(ref saveAnnotationCommand, value);
        }

        public ICommand ImportPreviousLabelsCommand
        {
            get => importPreviousLabelsCommand;
            private set => SetProperty(ref importPreviousLabelsCommand, value);
        }

        public ICommand CompleteNoObjectCommand
        {
            get => completeNoObjectCommand;
            private set => SetProperty(ref completeNoObjectCommand, value);
        }

        public ICommand SaveAndNextAnnotationCommand
        {
            get => saveAndNextAnnotationCommand;
            private set => SetProperty(ref saveAndNextAnnotationCommand, value);
        }

        public ICommand ToggleNoObjectSelectionCommand
        {
            get => toggleNoObjectSelectionCommand;
            private set => SetProperty(ref toggleNoObjectSelectionCommand, value);
        }

        public ICommand DecreaseBrushSizeCommand
        {
            get => decreaseBrushSizeCommand;
            private set => SetProperty(ref decreaseBrushSizeCommand, value);
        }

        public ICommand IncreaseBrushSizeCommand
        {
            get => increaseBrushSizeCommand;
            private set => SetProperty(ref increaseBrushSizeCommand, value);
        }

        public ICommand CreateSmartMaskCommand
        {
            get => createSmartMaskCommand;
            private set => SetProperty(ref createSmartMaskCommand, value);
        }

        public ICommand AddPositiveSmartMaskPointCommand => addPositiveSmartMaskPointCommand;
        public ICommand AddNegativeSmartMaskPointCommand => addNegativeSmartMaskPointCommand;
        public ICommand UndoSmartMaskPointCommand => undoSmartMaskPointCommand;
        public ICommand ClearSmartMaskPointsCommand => clearSmartMaskPointsCommand;
        public ICommand CancelSmartMaskGenerationCommand => cancelSmartMaskGenerationCommand;
        public ICommand ApplySmartMaskCandidateCommand => applySmartMaskCandidateCommand;
        public ICommand NextSmartMaskInstanceCommand => nextSmartMaskInstanceCommand;
        public ICommand ShowInitialSmartMaskCandidateCommand => showInitialSmartMaskCandidateCommand;
        public ICommand ShowLatestSmartMaskCandidateCommand => showLatestSmartMaskCandidateCommand;
        public ICommand StandardSmartMaskCommand { get; private set; } = new RelayCommand(NoOpCommand, () => false);
        public ICommand AlternativeSmartMaskCommand { get; private set; } = new RelayCommand(NoOpCommand, () => false);
        public ICommand PreviousSmartMaskCorrectionCommand { get; private set; } = new RelayCommand(NoOpCommand, () => false);
        public ICommand NextSmartMaskCorrectionCommand { get; private set; } = new RelayCommand(NoOpCommand, () => false);
        public ICommand FullSmartMaskCorrectionCommand { get; private set; } = new RelayCommand(NoOpCommand, () => false);
        public ICommand LocalSmartMaskCorrectionCommand { get; private set; } = new RelayCommand(NoOpCommand, () => false);
        public ICommand UndoSmartMaskCandidateEditCommand => undoSmartMaskCandidateEditCommand;
        public ICommand RedoSmartMaskCandidateEditCommand => redoSmartMaskCandidateEditCommand;
        public ICommand AddSmartMaskCandidateRegionCommand => addSmartMaskCandidateRegionCommand;
        public ICommand SubtractSmartMaskCandidateRegionCommand => subtractSmartMaskCandidateRegionCommand;

        public bool IsSmartMaskCandidateEditAvailable => hasSmartMaskCandidateEditSession;

        public bool IsSmartMaskCandidateRegionTargetAvailable
            => hasSmartMaskCandidateEditSession && hasSmartMaskCandidateRegionTarget;

        public bool IsUndoSmartMaskCandidateEditEnabled
            => hasSmartMaskCandidateEditSession && canUndoSmartMaskCandidateEdit;

        public bool IsRedoSmartMaskCandidateEditEnabled
            => hasSmartMaskCandidateEditSession && canRedoSmartMaskCandidateEdit;

        public bool IsSmartMaskCandidateAddMode
            => smartMaskCandidateRegionOperation == MaskRegionOperation.Add;

        public bool IsSmartMaskCandidateSubtractMode
            => smartMaskCandidateRegionOperation == MaskRegionOperation.Subtract;

        public string SmartMaskCandidateEditOperationText
            => !hasSmartMaskCandidateEditSession
                ? "후보 없음"
                : !hasSmartMaskCandidateRegionTarget
                    ? "편집 대상 선택 필요"
                    : IsSmartMaskCandidateSubtractMode
                        ? "후보에서 빼기"
                        : "후보에 더하기";

        public void ConfigureSmartMaskEditCommands(
            Action undo,
            Action redo,
            Action add,
            Action subtract)
        {
            undoSmartMaskCandidateEditCommand = new RelayCommand(undo ?? NoOpCommand);
            redoSmartMaskCandidateEditCommand = new RelayCommand(redo ?? NoOpCommand);
            addSmartMaskCandidateRegionCommand = new RelayCommand(add ?? NoOpCommand);
            subtractSmartMaskCandidateRegionCommand = new RelayCommand(subtract ?? NoOpCommand);
            OnPropertyChanged(nameof(UndoSmartMaskCandidateEditCommand));
            OnPropertyChanged(nameof(RedoSmartMaskCandidateEditCommand));
            OnPropertyChanged(nameof(AddSmartMaskCandidateRegionCommand));
            OnPropertyChanged(nameof(SubtractSmartMaskCandidateRegionCommand));
        }

        public ICommand OpenSmartMaskSetupCommand => openSmartMaskSetupCommand;

        public ICommand CompletePolygonDraftCommand => completePolygonDraftCommand;

        public ICommand CancelPolygonDraftCommand => cancelPolygonDraftCommand;

        public void SetSmartMaskCandidateEditState(
            bool hasSession,
            bool canUndo,
            bool canRedo,
            MaskRegionOperation operation)
        {
            hasSmartMaskCandidateEditSession = hasSession;
            hasSmartMaskCandidateRegionTarget = false;
            canUndoSmartMaskCandidateEdit = canUndo;
            canRedoSmartMaskCandidateEdit = canRedo;
            smartMaskCandidateRegionOperation = operation;
            OnPropertyChanged(nameof(IsSmartMaskCandidateEditAvailable));
            OnPropertyChanged(nameof(IsSmartMaskCandidateRegionTargetAvailable));
            OnPropertyChanged(nameof(IsUndoSmartMaskCandidateEditEnabled));
            OnPropertyChanged(nameof(IsRedoSmartMaskCandidateEditEnabled));
            OnPropertyChanged(nameof(IsSmartMaskCandidateAddMode));
            OnPropertyChanged(nameof(IsSmartMaskCandidateSubtractMode));
            OnPropertyChanged(nameof(SmartMaskCandidateEditOperationText));
        }

        public void SetSmartMaskCandidateRegionTargetState(bool available)
        {
            hasSmartMaskCandidateRegionTarget = available;
            OnPropertyChanged(nameof(IsSmartMaskCandidateRegionTargetAvailable));
            OnPropertyChanged(nameof(SmartMaskCandidateEditOperationText));
        }
        public ICommand ToggleSmartMaskAutoContourCommand
            => toggleSmartMaskAutoContourCommand ??= new RelayCommand(
                () =>
                {
                    IsSmartMaskAutoContourEnabled = !IsSmartMaskAutoContourEnabled;
                    smartMaskAutoContourChanged(IsSmartMaskAutoContourEnabled);
                });

        public ICommand BoxDrawingMethodSelectionChangedCommand
        {
            get => boxDrawingMethodSelectionChangedCommand;
            private set => SetProperty(ref boxDrawingMethodSelectionChangedCommand, value);
        }

        public ICommand ResetBoxDrawingMethodCommand
            => resetBoxDrawingMethodCommand ??= new RelayCommand(
                () =>
                {
                    if (SelectedBoxDrawingMethod?.Method == LabelingBoxDrawingMethod.TwoPointDrag)
                    {
                        return;
                    }

                    RestoreBoxDrawingMethod(LabelingBoxDrawingMethod.TwoPointDrag);
                    boxDrawingMethodChanged(LabelingBoxDrawingMethod.TwoPointDrag);
                });

        public WpfBoxDrawingMethodItem SelectedBoxDrawingMethod
        {
            get => BoxDrawingMethods.FirstOrDefault(
                item => item.Method == boxDrawingPresentationWorkflow.SelectedMethod);
            set
            {
                if (value == null || !BoxDrawingMethods.Contains(value))
                {
                    return;
                }

                if (value.Method != boxDrawingPresentationWorkflow.SelectedMethod)
                {
                    ApplyBoxDrawingPresentation(
                        boxDrawingPresentationWorkflow.SetSelectedMethod(value.Method));
                }
            }
        }

        public System.Windows.Visibility BoxDrawingMethodVisibility
            => boxDrawingPresentationWorkflow.GetSnapshot().IsMethodSelectorVisible
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility FourPointBoxProgressVisibility
            => boxDrawingPresentationWorkflow.GetSnapshot().IsProgressVisible
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string FourPointBoxProgressText
            => TranslateExact(boxDrawingPresentationWorkflow.GetSnapshot().ProgressText);

        public System.Windows.Visibility PolygonProgressVisibility
            => polygonProgressPointCount > 0
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string PolygonProgressText
            => $"점 {polygonProgressPointCount}개   Enter 완료   Esc 취소";

        public string PolygonProgressCountText
            => $"점 {polygonProgressPointCount}개";

        public double PolygonProgressHorizontalOffset
            => polygonProgressHorizontalOffset;

        public string BoxDrawingMethodToolTip
            => SelectedBoxDrawingMethod?.ToolTip
                ?? "\uBC15\uC2A4\uB97C \uB9CC\uB4DC\uB294 \uC785\uB825 \uBC29\uC2DD\uC744 \uC120\uD0DD\uD569\uB2C8\uB2E4.";

        public ICommand ToggleSmartMaskCorrectionOptionsCommand
            => toggleSmartMaskCorrectionOptionsCommand ??= new RelayCommand(
                () => ApplySmartMaskPresentation(
                    smartMaskPresentationWorkflow.SetCorrectionOptionsExpanded(
                        !IsSmartMaskCorrectionOptionsExpanded)));

        public System.Windows.Visibility SmartMaskVisibility
            => smartMaskPresentationWorkflow.GetSnapshot().IsVisible
                && !IsMaskEditingToolSelected
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility SmartMaskSessionActionVisibility
            => SmartMaskVisibility;

        public System.Windows.Visibility SmartMaskSessionVisibility
            => smartMaskPresentationWorkflow.GetSnapshot().IsSessionVisible
                && !IsMaskEditingToolSelected
                && MaskBrushControlVisibility != System.Windows.Visibility.Visible
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        private bool IsMaskEditingToolSelected
            => SelectedAnnotationTool?.Tool == WpfAnnotationTool.Brush
                || SelectedAnnotationTool?.Tool == WpfAnnotationTool.Eraser;

        public System.Windows.Visibility SmartMaskCorrectionOptionsVisibility
            => IsSmartMaskCorrectionOptionsExpanded
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility SmartMaskCandidateComparisonVisibility
            => smartMaskPresentationWorkflow.GetSnapshot().IsCandidateComparisonVisible
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public bool IsSmartMaskCorrectionOptionsExpanded
            => smartMaskPresentationWorkflow.IsCorrectionOptionsExpanded;

        public string SmartMaskCorrectionOptionsText
            => IsSmartMaskCorrectionOptionsExpanded ? "보정 닫기" : "보정 옵션";

        public string SmartMaskCorrectionOptionsGlyph
            => IsSmartMaskCorrectionOptionsExpanded ? "⌃" : "⌄";

        public string SmartMaskPromptSummaryText
            => smartMaskPresentationWorkflow.GetSnapshot().PromptSummaryText;

        public string SmartMaskStatusText
            => smartMaskPresentationWorkflow.GetSnapshot().ToolTip;

        public string SmartMaskCandidateComparisonText
            => smartMaskPresentationWorkflow.GetSnapshot().CandidateComparisonText;

        public System.Windows.Visibility SmartMaskInstructionVisibility
            => correctionHistory.Count == 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility SmartMaskHistoryVisibility
            => correctionHistory.Count > 1 || correctionHistory.HasPair ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility SmartMaskVariantsVisibility
            => correctionHistory.HasPair ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public bool IsStandardSmartMask => correctionHistory.HasPair && !correctionHistory.Alternative;
        public bool IsAlternativeSmartMask => correctionHistory.HasPair && correctionHistory.Alternative;

        private bool CanShowSmartMaskRedrawEdge
            => redrawEdge.Available && SelectedAnnotationTool?.Tool == WpfAnnotationTool.Polygon;

        public System.Windows.Visibility SmartMaskRedrawEdgeVisibility
            => CanShowSmartMaskRedrawEdge ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public bool IsSmartMaskRedrawEdgeEnabled => CanShowSmartMaskRedrawEdge && redrawEdge.Enabled;

        public bool IsSmartMaskRedrawEdge
        {
            get => isSmartMaskRedrawEdge;
            set
            {
                if (IsSmartMaskRedrawEdgeEnabled)
                    SetProperty(ref isSmartMaskRedrawEdge, value);
            }
        }

        public System.Windows.Visibility SmartMaskCorrectionScopeVisibility
            => correctionScope.Available && !CanShowSmartMaskRedrawEdge
                ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public bool IsFullSmartMaskCorrection => correctionScope.Available && !correctionScope.Local;
        public bool IsLocalSmartMaskCorrection => correctionScope.Available && correctionScope.Local;

        public System.Windows.Visibility SmartMaskDifferenceVisibility
            => correctionHistory.Index > 0 && correctionHistory.Added >= 0 && correctionHistory.Removed >= 0
                ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility SmartMaskKeptPreviousVisibility
            => correctionHistory.KeptPrevious ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public string SmartMaskCorrectionPositionText
            => correctionHistory.Count == 0 ? string.Empty : $"{correctionHistory.Index + 1} · {correctionHistory.Count}";

        public string SmartMaskAddedPixelsText
            => correctionHistory.Added < 0 ? string.Empty : string.Format(T("WpfCanvas.SmartMask.History.Added"), correctionHistory.Added);

        public string SmartMaskRemovedPixelsText
            => correctionHistory.Removed < 0 ? string.Empty : string.Format(T("WpfCanvas.SmartMask.History.Removed"), correctionHistory.Removed);

        public string SmartMaskConfidenceText
        {
            get
            {
                if (IsSmartMaskCancelEnabled) return T("WpfCanvas.SmartMask.Candidate.Calculating");
                if (correctionHistory.HasPair) return correctionHistory.Alternative ? "2 / 2" : "1 / 2";

                return string.Empty;
            }
        }

        public string SmartMaskPointInstructionText
            => T("WpfCanvas.SmartMask.Candidate.Instruction");

        public string SmartMaskApplyActionText => T(smartMaskApplyAction switch
        {
            SmartMaskApplyAction.ReplaceLabel => "WpfCanvas.SmartMask.Candidate.ReplaceLabel",
            SmartMaskApplyAction.AddToLabel => "WpfCanvas.SmartMask.Candidate.AddToLabel",
            SmartMaskApplyAction.SubtractFromLabel => "WpfCanvas.SmartMask.Candidate.SubtractFromLabel",
            _ => "WpfCanvas.SmartMask.Candidate.ConfirmLabel"
        });

        public string SmartMaskResetActionText => T(CurrentSmartMaskResetAction switch
        {
            SmartMaskResetAction.CancelDraft => "WpfCanvas.SmartMask.Candidate.CancelDraft",
            SmartMaskResetAction.CancelGeneration => "WpfCanvas.SmartMask.Candidate.CancelGeneration",
            _ => "WpfCanvas.SmartMask.Candidate.ResetPoints"
        });

        public bool IsSmartMaskResetEnabled => CurrentSmartMaskResetAction != SmartMaskResetAction.None;

        public bool IsSmartMaskPointActionEnabled
            => smartMaskPresentationWorkflow.GetSnapshot().IsPointActionEnabled;

        public bool IsSmartMaskPointUndoEnabled
            => smartMaskPresentationWorkflow.GetSnapshot().IsPointUndoEnabled;

        public bool IsSmartMaskCancelEnabled
            => smartMaskPresentationWorkflow.GetSnapshot().IsCancelEnabled;

        public bool IsApplySmartMaskCandidateEnabled
            => smartMaskPresentationWorkflow.GetSnapshot().IsApplyCandidateEnabled;

        public bool IsSmartMaskNextInstanceEnabled
            => smartMaskPresentationWorkflow.GetSnapshot().IsNextInstanceEnabled;

        public bool IsShowInitialSmartMaskCandidateEnabled
            => smartMaskPresentationWorkflow.GetSnapshot().IsShowInitialCandidateEnabled;

        public bool IsShowLatestSmartMaskCandidateEnabled
            => smartMaskPresentationWorkflow.GetSnapshot().IsShowLatestCandidateEnabled;

        public bool IsPositiveSmartMaskPointMode
            => smartMaskPresentationWorkflow.GetSnapshot().IsPositivePointMode;

        public bool IsNegativeSmartMaskPointMode
            => smartMaskPresentationWorkflow.GetSnapshot().IsNegativePointMode;

        public WpfSmartMaskDetailItem SelectedSmartMaskDetail
        {
            get => selectedSmartMaskDetail;
            set
            {
                if (SetProperty(ref selectedSmartMaskDetail, value) && value != null)
                {
                    smartMaskDetailChanged(value.Detail);
                }
            }
        }

        public bool IsSmartMaskEnabled
            => smartMaskPresentationWorkflow.GetSnapshot().IsEnabled;

        public bool IsSmartMaskAutoContourEnabled
        {
            get => isSmartMaskAutoContourEnabled;
            private set
            {
                if (SetProperty(ref isSmartMaskAutoContourEnabled, value))
                {
                    OnPropertyChanged(nameof(SmartMaskAutoContourText));
                    OnPropertyChanged(nameof(SmartMaskAutoContourToolTip));
                }
            }
        }

        public bool IsSmartMaskAutoContourToggleEnabled
            => smartMaskPresentationWorkflow.GetSnapshot().IsAutoContourToggleEnabled;

        public string SmartMaskAutoContourText
            => T(IsSmartMaskAutoContourEnabled ? "WpfCanvas.ToolContext.AutoContourOn" : "WpfCanvas.ToolContext.AutoContourOff");

        public string SmartMaskAutoContourToolTip
            => IsSmartMaskAutoContourEnabled
                ? "새 박스를 완성하면 스마트 마스크 후보를 만듭니다."
                : "켜 두면 새 박스를 완성할 때마다 스마트 마스크 후보를 만듭니다.";

        public void RestoreSmartMaskAutoContourMode(bool enabled)
        {
            IsSmartMaskAutoContourEnabled = enabled;
        }

        public void ConfigureBoxDrawingMethod(Action<LabelingBoxDrawingMethod> drawingMethodChanged)
        {
            boxDrawingMethodChanged = drawingMethodChanged ?? (_ => { });
            BoxDrawingMethodSelectionChangedCommand = new RelayCommand<object>(
                selected =>
                {
                    WpfBoxDrawingMethodItem item = selected as WpfBoxDrawingMethodItem
                        ?? SelectedBoxDrawingMethod;
                    if (item != null && !isRestoringBoxDrawingMethod)
                    {
                        boxDrawingMethodChanged(item.Method);
                    }
                });
            RestoreBoxDrawingMethod(
                SelectedBoxDrawingMethod?.Method ?? LabelingBoxDrawingMethod.TwoPointDrag);
        }

        public void RestoreBoxDrawingMethod(LabelingBoxDrawingMethod method)
        {
            LabelingBoxDrawingMethod normalized = Enum.IsDefined(typeof(LabelingBoxDrawingMethod), method)
                ? method
                : LabelingBoxDrawingMethod.TwoPointDrag;
            isRestoringBoxDrawingMethod = true;
            try
            {
                ApplyBoxDrawingPresentation(
                    boxDrawingPresentationWorkflow.SetSelectedMethod(normalized));
            }
            finally
            {
                isRestoringBoxDrawingMethod = false;
            }
        }

        public void SetFourPointBoxProgress(int acceptedPointCount)
        {
            ApplyBoxDrawingPresentation(
                boxDrawingPresentationWorkflow.SetAcceptedPointCount(acceptedPointCount));
        }

        public void SetPolygonProgress(int acceptedPointCount)
        {
            int normalized = Math.Max(0, acceptedPointCount);
            if (polygonProgressPointCount == normalized)
            {
                return;
            }

            polygonProgressPointCount = normalized;
            OnPropertyChanged(nameof(PolygonProgressVisibility));
            OnPropertyChanged(nameof(PolygonProgressText));
            OnPropertyChanged(nameof(PolygonProgressCountText));
        }

        public void SetPolygonProgressCanvasWidth(double canvasWidth)
        {
            double normalizedWidth = Math.Max(0, canvasWidth);
            double normalizedOffset = Math.Max(12, normalizedWidth - 202);
            if (Math.Abs(polygonProgressHorizontalOffset - normalizedOffset) < 0.5)
            {
                return;
            }

            polygonProgressHorizontalOffset = normalizedOffset;
            OnPropertyChanged(nameof(PolygonProgressHorizontalOffset));
        }

        private void ApplyBoxDrawingPresentation(BoxDrawingPresentationSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            OnPropertyChanged(nameof(SelectedBoxDrawingMethod));
            OnPropertyChanged(nameof(BoxDrawingMethodVisibility));
            OnPropertyChanged(nameof(FourPointBoxProgressVisibility));
            OnPropertyChanged(nameof(FourPointBoxProgressText));
            OnPropertyChanged(nameof(BoxDrawingMethodToolTip));
        }

        public string SmartMaskActionText
            => TranslateExact(smartMaskPresentationWorkflow.GetSnapshot().ActionText);

        public string SmartMaskToolTip
            => smartMaskPresentationWorkflow.GetSnapshot().ToolTip;

        public string BrushSizeText
        {
            get => brushSizeText;
            private set => SetProperty(ref brushSizeText, value ?? string.Empty);
        }

        public string BrushSizePercentText
            => CanvasBrushSizePresentationService.FormatReferencePercent(brushSizeValue);

        public int BrushSizeValue
        {
            get => brushSizeValue;
            set
            {
                int normalized = CanvasBrushSizePresentationService.Normalize(value);
                if (brushSizeValue == normalized)
                {
                    return;
                }

                brushSizeValue = normalized;
                brushSizeChanged(normalized);
                OnPropertyChanged(nameof(BrushSizeValue));
                BrushSizeText = CanvasBrushSizePresentationService.Format(normalized);
                OnPropertyChanged(nameof(BrushSizePercentText));
            }
        }

        public System.Windows.Visibility MaskBrushControlVisibility
        {
            get => maskBrushControlVisibility;
            private set => SetProperty(ref maskBrushControlVisibility, value);
        }

        public System.Windows.Visibility MaskEraserScopeVisibility
        {
            get => maskEraserScopeVisibility;
            private set => SetProperty(ref maskEraserScopeVisibility, value);
        }

        public WpfMaskEraserScopeItem SelectedMaskEraserScope
        {
            get => selectedMaskEraserScope;
            set
            {
                if (value == null || !MaskEraserScopes.Contains(value))
                {
                    return;
                }

                if (SetProperty(ref selectedMaskEraserScope, value))
                {
                    maskEraserScopeChanged(value.Scope);
                }
            }
        }

        public void ConfigureMaskEraserScopeWorkflow(Action<MaskEraserScope> scopeChanged)
        {
            maskEraserScopeChanged = scopeChanged ?? (_ => { });
        }

        public bool IsAnnotationSaveEnabled
        {
            get => isAnnotationSaveEnabled;
            private set => SetProperty(ref isAnnotationSaveEnabled, value);
        }

        public bool IsNoObjectCompletionEnabled
        {
            get => isNoObjectCompletionEnabled;
            private set => SetProperty(ref isNoObjectCompletionEnabled, value);
        }

        public bool IsSaveAndNextEnabled => IsDisplayAdjustmentEnabled && AnnotationSaveStatusKey != "LoadError";

        public bool IsPreviousLabelsImportEnabled => !isAnomalyImageReviewMode && IsDisplayAdjustmentEnabled && AnnotationSaveStatusKey != "LoadError";

        public ICommand FindPreviousBoxCommand { get; private set; }
        public ICommand ApplyPreviousBoxCommand { get; private set; }
        public ICommand CancelPreviousBoxCommand { get; private set; }

        public System.Windows.Visibility PreviousBoxVisibility => VisibilityOf(previousBoxAvailability.Visible);
        public System.Windows.Visibility FindPreviousBoxVisibility => VisibilityOf(!previousBoxState.Searching && !previousBoxState.HasPreview);
        public string FindPreviousBoxToolTip => OpenVisionLab.OpenVisionLanguageService.T(previousBoxAvailability.Allowed
            ? "WpfCanvas.PreviousBox.Hint"
            : "WpfCanvas.PreviousBox.FindUnavailable");
        public System.Windows.Visibility ApplyPreviousBoxVisibility => VisibilityOf(previousBoxState.HasPreview);
        public System.Windows.Visibility CancelPreviousBoxVisibility => VisibilityOf(previousBoxState.Searching || previousBoxState.HasPreview);
        public System.Windows.Visibility PreviousBoxSearchingVisibility => VisibilityOf(previousBoxState.Searching);

        public bool IsNoObjectSelectionEnabled => IsNoObjectCompletionEnabled && AnnotationSaveStatusKey != "LoadError";

        public bool IsNoObjectSelected
        {
            get => isNoObjectSelected;
            set
            {
                if (!IsNoObjectSelectionEnabled || isNoObjectSelected == value) return;
                ApplyNoObjectCompletionPresentation(noObjectCompletionPresentationWorkflow.SetSelected(value));
                noObjectSelectionChanged(isNoObjectSelected);
            }
        }

        public string NoObjectSelectionToolTip => AnnotationSaveStatusKey == "LoadError"
            ? AnnotationSaveToolTip
            : IsNoObjectSelectionEnabled ? OpenVisionLanguageService.T("WpfCanvas.NoObject.Selection.ToolTip") : NoObjectCompletionToolTip;

        public string SaveAndNextGuidanceText => saveAndNextGuidance.LocalizationKey == null
            ? TranslateExact(saveAndNextGuidance.Text)
            : string.Empty;

        public string SaveAndNextStatusText => saveAndNextGuidance.LocalizationKey == null
            ? null
            : string.Format(T(saveAndNextGuidance.LocalizationKey), WpfImageQueueItem.FormatCompactFileName(saveAndNextGuidance.FileName, maximumLength: 22));

        public string AnnotationSaveActionText
        {
            get => TranslateExact(annotationSaveActionText);
            private set => SetProperty(ref annotationSaveActionText, value ?? string.Empty);
        }

        public string AnnotationSaveToolTip
        {
            get => TranslateExact(annotationSaveToolTip);
            private set => SetProperty(ref annotationSaveToolTip, value ?? string.Empty);
        }

        public string NoObjectCompletionActionText
        {
            get => noObjectCompletionActionText;
            private set => SetProperty(ref noObjectCompletionActionText, value ?? string.Empty);
        }

        public string NoObjectCompletionToolTip
        {
            get => noObjectCompletionToolTip;
            private set => SetProperty(ref noObjectCompletionToolTip, value ?? string.Empty);
        }

        public string AnnotationSaveStatusTitleText
        {
            get => annotationSaveStatusTitleText;
            private set => SetProperty(ref annotationSaveStatusTitleText, value ?? string.Empty);
        }

        public string AnnotationSaveStatusDetailText
        {
            get => annotationSaveStatusDetailText;
            private set => SetProperty(ref annotationSaveStatusDetailText, value ?? string.Empty);
        }

        public string AnnotationSaveStatusKey
        {
            get => annotationSaveStatusKey;
            private set => SetProperty(ref annotationSaveStatusKey, value ?? "Waiting");
        }

        public string ActiveLabelClassTitleText
            => labelClassPresentationWorkflow.GetSnapshot().TitleText;

        public string ActiveLabelClassDetailText
            => labelClassPresentationWorkflow.GetSnapshot().DetailText;

        public string ActiveLabelClassActionText
            => labelClassPresentationWorkflow.GetSnapshot().ActionText;

        public string ActiveLabelClassActionToolTip
            => labelClassPresentationWorkflow.GetSnapshot().ActionToolTip;

        public bool IsLabelClassSetupMissing
            => labelClassPresentationWorkflow.GetSnapshot().IsSetupMissing;

        public bool IsFitEnabled
        {
            get => isFitEnabled;
            private set => SetProperty(ref isFitEnabled, value);
        }

        public bool IsActualSizeEnabled
        {
            get => isActualSizeEnabled;
            private set => SetProperty(ref isActualSizeEnabled, value);
        }

        public bool IsPanEnabled
        {
            get => isPanEnabled;
            private set => SetProperty(ref isPanEnabled, value);
        }

        public bool IsFocusCandidateEnabled
        {
            get => isFocusCandidateEnabled;
            private set => SetProperty(ref isFocusCandidateEnabled, value);
        }

        public bool IsResetAiOverlayEnabled
        {
            get => isResetAiOverlayEnabled;
            private set => SetProperty(ref isResetAiOverlayEnabled, value);
        }

        public bool IsDisplayAdjustmentEnabled
        {
            get => displayAdjustmentWorkflow.IsEnabled;
            private set
            {
                if (displayAdjustmentWorkflow.SetEnabled(value))
                {
                    OnPropertyChanged(nameof(IsDisplayAdjustmentEnabled));
                    OnPropertyChanged(nameof(IsDisplayAdjustmentOpen));
                }
            }
        }

        public bool IsPreviousCandidateEnabled
        {
            get => isPreviousCandidateEnabled;
            private set => SetProperty(ref isPreviousCandidateEnabled, value);
        }

        public bool IsNextCandidateEnabled
        {
            get => isNextCandidateEnabled;
            private set => SetProperty(ref isNextCandidateEnabled, value);
        }

        public bool IsFocusCurrentLabelEnabled
        {
            get => isFocusCurrentLabelEnabled;
            private set => SetProperty(ref isFocusCurrentLabelEnabled, value);
        }

        public bool IsConfirmSelectedEnabled
        {
            get => isConfirmSelectedEnabled;
            private set => SetProperty(ref isConfirmSelectedEnabled, value);
        }

        public bool IsSkipSelectedEnabled
        {
            get => isSkipSelectedEnabled;
            private set => SetProperty(ref isSkipSelectedEnabled, value);
        }

        public System.Windows.Visibility DetectionOverlayVisibility
        {
            get => detectionOverlayVisibility;
            private set => SetProperty(ref detectionOverlayVisibility, value);
        }

        public System.Windows.Visibility DetectionOverlayActionsVisibility
        {
            get => detectionOverlayActionsVisibility;
            private set => SetProperty(ref detectionOverlayActionsVisibility, value);
        }

        public string DetectionOverlayTitleText
        {
            get => detectionOverlayTitleText;
            private set => SetProperty(ref detectionOverlayTitleText, value ?? string.Empty);
        }

        public string DetectionOverlaySummaryText
        {
            get => detectionOverlaySummaryText;
            private set => SetProperty(ref detectionOverlaySummaryText, value ?? string.Empty);
        }

        public string DetectionOverlaySelectedText
        {
            get => detectionOverlaySelectedText;
            private set => SetProperty(ref detectionOverlaySelectedText, value ?? string.Empty);
        }

        public string DetectionOverlayDetailText
        {
            get => detectionOverlayDetailText;
            private set => SetProperty(ref detectionOverlayDetailText, value ?? string.Empty);
        }

        public string DetectionOverlayStatusKey
        {
            get => detectionOverlayStatusKey;
            private set => SetProperty(ref detectionOverlayStatusKey, value ?? WpfDetectionOverlayStatus.Confirmable.ToString());
        }

        public string CurrentWorkflowStepText
        {
            get => currentWorkflowStepText;
            private set => SetProperty(ref currentWorkflowStepText, value ?? string.Empty);
        }

        public string CurrentWorkflowToolText
        {
            get => currentWorkflowContext?.EffectiveStep is not WpfLearningStep.Infer and not WpfLearningStep.Review
                && selectedAnnotationTool?.Tool != WpfAnnotationTool.Select
                && !string.IsNullOrWhiteSpace(selectedAnnotationTool?.Text)
                ? selectedAnnotationTool.DisplayText
                : currentWorkflowToolText;
            private set => SetProperty(ref currentWorkflowToolText, value ?? string.Empty);
        }

        public string CurrentWorkflowActionText
        {
            get => currentWorkflowActionText;
            private set => SetProperty(ref currentWorkflowActionText, value ?? string.Empty);
        }

        public string CanvasLayerModeTitleText
        {
            get => canvasLayerModeTitleText;
            private set => SetProperty(ref canvasLayerModeTitleText, value ?? string.Empty);
        }

        public string CanvasLayerModeDetailText
        {
            get => canvasLayerModeDetailText;
            private set => SetProperty(ref canvasLayerModeDetailText, value ?? string.Empty);
        }

        public string CanvasLayerModeToolTip
        {
            get => canvasLayerModeToolTip;
            private set => SetProperty(ref canvasLayerModeToolTip, value ?? string.Empty);
        }

        public string CanvasLabelLayerText
        {
            get => canvasLabelLayerText;
            private set => SetProperty(ref canvasLabelLayerText, value ?? string.Empty);
        }

        public string CanvasInferenceLayerText
        {
            get => canvasInferenceLayerText;
            private set => SetProperty(ref canvasInferenceLayerText, value ?? string.Empty);
        }

        public bool IsLabelLayerVisible
        {
            get => isLabelLayerVisible;
            private set => SetProperty(ref isLabelLayerVisible, value);
        }

        public bool IsInferenceLayerVisible
        {
            get => isInferenceLayerVisible;
            private set => SetProperty(ref isInferenceLayerVisible, value);
        }

        public bool ShowSavedGroundTruth
        {
            get => layerPresentationWorkflow.ShowSavedGroundTruth;
            set
            {
                if (!layerPresentationWorkflow.SetSavedGroundTruth(value)) return;
                OnPropertyChanged(nameof(ShowSavedGroundTruth));
                displayModeChanged?.Invoke(CurrentDisplayMode);
            }
        }

        public bool ShowInferenceHeatmap
        {
            get => layerPresentationWorkflow.ShowInferenceHeatmap;
            set
            {
                if (!layerPresentationWorkflow.SetInferenceHeatmap(value)) return;
                OnPropertyChanged(nameof(ShowInferenceHeatmap));
                displayModeChanged?.Invoke(CurrentDisplayMode);
            }
        }

        public bool IsSavedGroundTruthAvailable { get => isSavedGroundTruthAvailable; private set => SetProperty(ref isSavedGroundTruthAvailable, value); }
        public bool IsInferenceHeatmapAvailable { get => isInferenceHeatmapAvailable; private set => SetProperty(ref isInferenceHeatmapAvailable, value); }
        public bool IsSavedGroundTruthApplicable { get => isSavedGroundTruthApplicable; private set => SetProperty(ref isSavedGroundTruthApplicable, value); }
        public bool IsInferenceHeatmapApplicable { get => isInferenceHeatmapApplicable; private set => SetProperty(ref isInferenceHeatmapApplicable, value); }
        public string GroundTruthOverlayStatusText => OpenVisionLanguageService.T(groundTruthOverlayStatusKey);
        public string HeatmapOverlayStatusText => OpenVisionLanguageService.T(heatmapOverlayStatusKey);

        public bool AreOverlaysVisible
        {
            get => areOverlaysVisible;
            set
            {
                if (areOverlaysVisible == value)
                {
                    return;
                }

                areOverlaysVisible = value;
                ApplyLayerPresentation(layerPresentationWorkflow.SetOverlaysVisible(value));
                OnPropertyChanged(nameof(AreOverlaysVisible));
                displayModeChanged?.Invoke(CurrentDisplayMode);
            }
        }

        public bool ShowViewerStatusDetails
        {
            get => showViewerStatusDetails;
            set => SetProperty(ref showViewerStatusDetails, value);
        }

        public double OverlayOpacity
        {
            get => overlayOpacity;
            set
            {
                double normalized = Math.Clamp(value, 0D, 1D);
                if (overlayOpacity != normalized)
                {
                    overlayOpacity = normalized;
                    OnPropertyChanged(nameof(OverlayOpacityMaximum));
                    OnPropertyChanged(nameof(OverlayOpacity));
                    OnPropertyChanged(nameof(OverlayOpacityText));
                    layerPresentationWorkflow.SetOverlayOpacity(normalized);
                    displayModeChanged?.Invoke(CurrentDisplayMode);
                }
            }
        }

        public double OverlayOpacityMaximum => Math.Max(0.8D, OverlayOpacity);

        public string OverlayOpacityText => $"{OverlayOpacity:P0}";

        public bool IsTemporaryOriginalView
        {
            get => isTemporaryOriginalView;
            private set => SetProperty(ref isTemporaryOriginalView, value);
        }

        public System.Windows.Visibility AnnotationWorkspaceVisibility
        {
            get => annotationWorkspaceVisibility;
            private set => SetProperty(ref annotationWorkspaceVisibility, value);
        }

        public System.Windows.GridLength AnnotationToolRailWidth
        {
            get => annotationToolRailWidth;
            private set => SetProperty(ref annotationToolRailWidth, value);
        }

        public void SetAnomalyImageReviewMode(bool enabled)
        {
            isAnomalyImageReviewMode = enabled;
            CanvasAnomalyReviewPresentationSnapshot presentation = anomalyReviewPresentation.Build(enabled);
            AnnotationWorkspaceVisibility = presentation.IsWorkspaceVisible
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;
            AnnotationToolRailWidth = new System.Windows.GridLength(presentation.AnnotationToolRailWidth);
            OnPropertyChanged(nameof(IsPreviousLabelsImportEnabled));
            (ImportPreviousLabelsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        public void ConfigureCommands(
            Action fit,
            Action actualSize,
            Action pan,
            Action focusCandidate,
            Action resetAiOverlay)
        {
            // Shell actions stay injected at the ViewModel boundary so the panel view only declares bindings.
            FitCommand = new RelayCommand(fit ?? NoOpCommand);
            ActualSizeCommand = new RelayCommand(actualSize ?? NoOpCommand);
            PanCommand = new RelayCommand(pan ?? NoOpCommand);
            FocusCandidateCommand = new RelayCommand(focusCandidate ?? NoOpCommand);
            ResetAiOverlayCommand = new RelayCommand(resetAiOverlay ?? NoOpCommand);
        }

        public void ConfigureDisplayAdjustment(Action adjustmentChanged)
        {
            displayAdjustmentChanged = adjustmentChanged ?? NoOpCommand;
        }

        public ImageDisplayAdjustmentOptions GetDisplayAdjustmentOptions()
            => displayAdjustmentWorkflow.GetOptions();

        public void ResetDisplayAdjustment()
        {
            displayAdjustmentWorkflow.Reset();
            OnPropertyChanged(nameof(DisplayBrightness));
            OnPropertyChanged(nameof(DisplayBrightnessText));
            OnPropertyChanged(nameof(DisplayContrastPercent));
            OnPropertyChanged(nameof(DisplayContrastText));
            OnPropertyChanged(nameof(DisplayGamma));
            OnPropertyChanged(nameof(DisplayGammaText));
            OnPropertyChanged(nameof(IsDisplayInverted));
            OnPropertyChanged(nameof(IsDisplayHistogramEqualized));
            NotifyDisplayAdjustmentChanged();
        }

        private void NotifyDisplayAdjustmentChanged()
        {
            OnPropertyChanged(nameof(IsDisplayAdjustmentActive));
            displayAdjustmentChanged();
        }

        public void ConfigureBrushSizeCommands(Action decreaseBrushSize, Action increaseBrushSize)
        {
            DecreaseBrushSizeCommand = new RelayCommand(decreaseBrushSize ?? NoOpCommand);
            IncreaseBrushSizeCommand = new RelayCommand(increaseBrushSize ?? NoOpCommand);
        }

        public void ConfigureBrushSizeValue(Action<int> applyBrushSize)
        {
            brushSizeChanged = applyBrushSize ?? NoOpBrushSizeChanged;
        }

        public void ConfigureSmartMaskCommand(Action createSmartMask)
        {
            CreateSmartMaskCommand = new RelayCommand(createSmartMask ?? NoOpCommand);
        }

        public void ConfigureSmartMaskSetupCommand(Action openSetup)
        {
            openSmartMaskSetupCommand = new RelayCommand(openSetup ?? NoOpCommand);
            OnPropertyChanged(nameof(OpenSmartMaskSetupCommand));
        }

        public void ConfigurePolygonProgressCommands(Action completeDraft, Action cancelDraft)
        {
            completePolygonDraftCommand = new RelayCommand(completeDraft ?? NoOpCommand);
            cancelPolygonDraftCommand = new RelayCommand(cancelDraft ?? NoOpCommand);
            OnPropertyChanged(nameof(CompletePolygonDraftCommand));
            OnPropertyChanged(nameof(CancelPolygonDraftCommand));
        }

        public void ConfigureSmartMaskCommands(
            Action createSmartMask,
            Action addPositivePoint,
            Action addNegativePoint,
            Action undoPoint,
            Action clearPoints,
            Action cancelGeneration,
            Action applyCandidate,
            Action nextInstance,
            Action showInitialCandidate,
            Action showLatestCandidate,
            Action<bool> autoContourChanged,
            Action<WpfSmartMaskPolygonDetail> detailChanged)
        {
            ConfigureSmartMaskCommand(createSmartMask);
            addPositiveSmartMaskPointCommand = new RelayCommand(addPositivePoint ?? NoOpCommand);
            addNegativeSmartMaskPointCommand = new RelayCommand(addNegativePoint ?? NoOpCommand);
            undoSmartMaskPointCommand = new RelayCommand(undoPoint ?? NoOpCommand);
            clearSmartMaskPointsCommand = new RelayCommand(() =>
            {
                switch (CurrentSmartMaskResetAction)
                {
                    case SmartMaskResetAction.CancelDraft:
                        CancelPolygonDraftCommand.Execute(null);
                        break;
                    case SmartMaskResetAction.CancelGeneration:
                        cancelGeneration?.Invoke();
                        break;
                    case SmartMaskResetAction.ResetPoints:
                        clearPoints?.Invoke();
                        break;
                }
            }, () => IsSmartMaskResetEnabled);
            cancelSmartMaskGenerationCommand = new RelayCommand(cancelGeneration ?? NoOpCommand);
            applySmartMaskCandidateCommand = new RelayCommand(() =>
            {
                if (IsApplySmartMaskCandidateEnabled)
                    applyCandidate?.Invoke();
            }, () => IsApplySmartMaskCandidateEnabled);
            nextSmartMaskInstanceCommand = new RelayCommand(nextInstance ?? NoOpCommand);
            showInitialSmartMaskCandidateCommand = new RelayCommand(showInitialCandidate ?? NoOpCommand);
            showLatestSmartMaskCandidateCommand = new RelayCommand(showLatestCandidate ?? NoOpCommand);
            smartMaskAutoContourChanged = autoContourChanged ?? (_ => { });
            smartMaskDetailChanged = detailChanged ?? (_ => { });
            SelectedSmartMaskDetail = SmartMaskDetails.First(item => item.Detail == WpfSmartMaskPolygonDetail.Balanced);
            OnPropertyChanged(nameof(AddPositiveSmartMaskPointCommand));
            OnPropertyChanged(nameof(AddNegativeSmartMaskPointCommand));
            OnPropertyChanged(nameof(UndoSmartMaskPointCommand));
            OnPropertyChanged(nameof(ClearSmartMaskPointsCommand));
            OnPropertyChanged(nameof(CancelSmartMaskGenerationCommand));
            OnPropertyChanged(nameof(ApplySmartMaskCandidateCommand));
            OnPropertyChanged(nameof(NextSmartMaskInstanceCommand));
            OnPropertyChanged(nameof(ShowInitialSmartMaskCandidateCommand));
            OnPropertyChanged(nameof(ShowLatestSmartMaskCandidateCommand));
        }

        internal void ConfigureSmartMaskHistoryCommand(Action<int> navigate, Action<bool> selectVariant = null,
            Action<bool> selectScope = null)
        {
            bool CanMove(int delta) => navigate != null && correctionHistory.CanNavigate && IsSmartMaskPointActionEnabled
                && correctionHistory.Index + delta >= 0 && correctionHistory.Index + delta < correctionHistory.Count;
            void Move(int delta)
            {
                if (CanMove(delta)) navigate(delta);
            }

            bool CanSelect() => selectVariant != null && correctionHistory.HasPair && correctionHistory.CanNavigate && IsSmartMaskPointActionEnabled;
            void Select(bool alternative)
            {
                if (CanSelect()) selectVariant(alternative);
                OnPropertyChanged(nameof(IsStandardSmartMask));
                OnPropertyChanged(nameof(IsAlternativeSmartMask));
            }

            bool CanSelectScope() => selectScope != null && correctionScope.Available && correctionScope.Enabled;
            void SelectScope(bool local)
            {
                if (CanSelectScope() && correctionScope.Local != local)
                    selectScope(local);
                OnPropertyChanged(nameof(IsFullSmartMaskCorrection));
                OnPropertyChanged(nameof(IsLocalSmartMaskCorrection));
            }

            FullSmartMaskCorrectionCommand = new RelayCommand(() => SelectScope(false), CanSelectScope);
            LocalSmartMaskCorrectionCommand = new RelayCommand(() => SelectScope(true), CanSelectScope);
            OnPropertyChanged(nameof(FullSmartMaskCorrectionCommand));
            OnPropertyChanged(nameof(LocalSmartMaskCorrectionCommand));
            StandardSmartMaskCommand = new RelayCommand(() => Select(false), CanSelect);
            AlternativeSmartMaskCommand = new RelayCommand(() => Select(true), CanSelect);
            OnPropertyChanged(nameof(StandardSmartMaskCommand));
            OnPropertyChanged(nameof(AlternativeSmartMaskCommand));
            PreviousSmartMaskCorrectionCommand = new RelayCommand(() => Move(-1), () => CanMove(-1));
            NextSmartMaskCorrectionCommand = new RelayCommand(() => Move(1), () => CanMove(1));
            OnPropertyChanged(nameof(PreviousSmartMaskCorrectionCommand));
            OnPropertyChanged(nameof(NextSmartMaskCorrectionCommand));
        }

        internal void SetSmartMaskRedrawEdgeState(bool available, bool enabled)
        {
            var next = (available, enabled);
            if (redrawEdge == next)
                return;

            redrawEdge = next;
            NotifySmartMaskRedrawEdgeState();
        }

        private void NotifySmartMaskRedrawEdgeState()
        {
            if (!CanShowSmartMaskRedrawEdge)
                SetProperty(ref isSmartMaskRedrawEdge, false, nameof(IsSmartMaskRedrawEdge));

            OnPropertyChanged(nameof(SmartMaskRedrawEdgeVisibility));
            OnPropertyChanged(nameof(IsSmartMaskRedrawEdgeEnabled));
            OnPropertyChanged(nameof(SmartMaskCorrectionScopeVisibility));
        }

        internal void SetSmartMaskCorrectionScope(bool available, bool local, bool enabled)
        {
            var next = (available, local, enabled);
            if (correctionScope == next) return;
            correctionScope = next;
            OnPropertyChanged(nameof(SmartMaskCorrectionScopeVisibility));
            OnPropertyChanged(nameof(IsFullSmartMaskCorrection));
            OnPropertyChanged(nameof(IsLocalSmartMaskCorrection));
            (FullSmartMaskCorrectionCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (LocalSmartMaskCorrectionCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        internal void SetSmartMaskCorrectionHistory(int index, int count, int addedPixels, int removedPixels, bool keptPrevious,
            bool canNavigate, bool hasPair = false, bool alternative = false)
        {
            var next = index >= 0 && index < count
                ? (index, count, addedPixels, removedPixels, keptPrevious, canNavigate, hasPair, alternative)
                : default;
            if (correctionHistory == next) return;
            correctionHistory = next;
            OnPropertyChanged(nameof(SmartMaskConfidenceText));
            OnPropertyChanged(nameof(SmartMaskInstructionVisibility));
            OnPropertyChanged(nameof(SmartMaskHistoryVisibility));
            OnPropertyChanged(nameof(SmartMaskVariantsVisibility));
            OnPropertyChanged(nameof(IsStandardSmartMask));
            OnPropertyChanged(nameof(IsAlternativeSmartMask));
            OnPropertyChanged(nameof(SmartMaskDifferenceVisibility));
            OnPropertyChanged(nameof(SmartMaskKeptPreviousVisibility));
            OnPropertyChanged(nameof(SmartMaskCorrectionPositionText));
            OnPropertyChanged(nameof(SmartMaskAddedPixelsText));
            OnPropertyChanged(nameof(SmartMaskRemovedPixelsText));
            CommandManager.InvalidateRequerySuggested();
        }

        public void SetSmartMaskState(bool isVisible, bool isEnabled, bool isBusy, string detail, bool hasSession = false)
        {
            ApplySmartMaskPresentation(
                smartMaskPresentationWorkflow.SetState(isVisible, isEnabled, isBusy, detail, hasSession));
        }

        public void SetSmartMaskSessionState(
            bool isVisible,
            bool isBusy,
            int positivePointCount,
            int negativePointCount,
            WpfSmartMaskPointInputMode inputMode,
            bool hasProducedCandidate,
            bool canMoveToNextInstance,
            bool hasCandidateComparison = false,
            WpfSmartMaskCandidateVersion selectedCandidateVersion = WpfSmartMaskCandidateVersion.Latest,
            bool canApplyCandidate = false)
        {
            if (!isVisible)
            {
                SetSmartMaskCorrectionHistory(-1, 0, -1, -1, false, false);
                SetSmartMaskCorrectionScope(false, false, false);
                SetSmartMaskRedrawEdgeState(false, false);
            }
            ApplySmartMaskPresentation(
                smartMaskPresentationWorkflow.SetSessionState(
                    isVisible,
                    isBusy,
                    positivePointCount,
                    negativePointCount,
                    inputMode,
                    hasProducedCandidate,
                    canMoveToNextInstance,
                    hasCandidateComparison,
                    selectedCandidateVersion,
                    canApplyCandidate));
        }

        internal enum SmartMaskApplyAction
        {
            ConfirmLabel,
            ReplaceLabel,
            AddToLabel,
            SubtractFromLabel
        }

        private enum SmartMaskResetAction
        {
            None,
            ResetPoints,
            CancelDraft,
            CancelGeneration
        }

        private SmartMaskResetAction CurrentSmartMaskResetAction
        {
            get
            {
                SmartMaskPresentationSnapshot presentation = smartMaskPresentationWorkflow.GetSnapshot();
                if (!presentation.IsSessionVisible)
                    return SmartMaskResetAction.None;

                SmartMaskResetAction action = smartMaskResetAction ?? (presentation.IsCancelEnabled
                    ? SmartMaskResetAction.CancelGeneration
                    : presentation.IsPointUndoEnabled ? SmartMaskResetAction.ResetPoints : SmartMaskResetAction.None);
                return action == SmartMaskResetAction.ResetPoints && !presentation.IsPointUndoEnabled
                    ? SmartMaskResetAction.None : action;
            }
        }

        internal void SetSmartMaskActionState(
            SmartMaskApplyAction applyAction,
            bool canCancelDraft,
            bool canCancelGeneration,
            bool canResetPoints)
        {
            SmartMaskResetAction resetAction = canCancelDraft ? SmartMaskResetAction.CancelDraft
                : canCancelGeneration ? SmartMaskResetAction.CancelGeneration
                : canResetPoints ? SmartMaskResetAction.ResetPoints : SmartMaskResetAction.None;
            SetProperty(ref smartMaskApplyAction, applyAction, nameof(SmartMaskApplyActionText));

            if (SetProperty(ref smartMaskResetAction, (SmartMaskResetAction?)resetAction, nameof(SmartMaskResetActionText)))
            {
                OnPropertyChanged(nameof(IsSmartMaskResetEnabled));
                ((RelayCommand)clearSmartMaskPointsCommand).RaiseCanExecuteChanged();
            }
        }

        private void ApplySmartMaskPresentation(SmartMaskPresentationSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            OnPropertyChanged(nameof(SmartMaskVisibility));
            OnPropertyChanged(nameof(SmartMaskSessionActionVisibility));
            OnPropertyChanged(nameof(SmartMaskSessionVisibility));
            OnPropertyChanged(nameof(SmartMaskCorrectionOptionsVisibility));
            OnPropertyChanged(nameof(SmartMaskCandidateComparisonVisibility));
            OnPropertyChanged(nameof(IsSmartMaskCorrectionOptionsExpanded));
            OnPropertyChanged(nameof(SmartMaskCorrectionOptionsText));
            OnPropertyChanged(nameof(SmartMaskCorrectionOptionsGlyph));
            OnPropertyChanged(nameof(SmartMaskPromptSummaryText));
            OnPropertyChanged(nameof(SmartMaskStatusText));
            OnPropertyChanged(nameof(SmartMaskCandidateComparisonText));
            OnPropertyChanged(nameof(SmartMaskConfidenceText));
            OnPropertyChanged(nameof(SmartMaskApplyActionText));
            OnPropertyChanged(nameof(IsSmartMaskPointActionEnabled));
            OnPropertyChanged(nameof(IsSmartMaskPointUndoEnabled));
            OnPropertyChanged(nameof(IsSmartMaskCancelEnabled));
            OnPropertyChanged(nameof(IsApplySmartMaskCandidateEnabled));
            OnPropertyChanged(nameof(SmartMaskResetActionText));
            OnPropertyChanged(nameof(IsSmartMaskResetEnabled));
            ((RelayCommand)applySmartMaskCandidateCommand).RaiseCanExecuteChanged();
            ((RelayCommand)clearSmartMaskPointsCommand).RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(IsSmartMaskNextInstanceEnabled));
            OnPropertyChanged(nameof(IsShowInitialSmartMaskCandidateEnabled));
            OnPropertyChanged(nameof(IsShowLatestSmartMaskCandidateEnabled));
            OnPropertyChanged(nameof(IsPositiveSmartMaskPointMode));
            OnPropertyChanged(nameof(IsNegativeSmartMaskPointMode));
            OnPropertyChanged(nameof(IsSmartMaskEnabled));
            OnPropertyChanged(nameof(IsSmartMaskAutoContourToggleEnabled));
            OnPropertyChanged(nameof(SmartMaskActionText));
            OnPropertyChanged(nameof(SmartMaskToolTip));
        }

        public void SetBrushSize(int size)
        {
            int normalized = CanvasBrushSizePresentationService.Normalize(size);
            if (brushSizeValue != normalized)
            {
                brushSizeValue = normalized;
                OnPropertyChanged(nameof(BrushSizeValue));
            }

            BrushSizeText = CanvasBrushSizePresentationService.Format(normalized);
            OnPropertyChanged(nameof(BrushSizePercentText));
        }

        public void ConfigureCandidateReviewCommands(
            Action previousCandidate,
            Action nextCandidate,
            Action focusCurrentLabel,
            Action confirmSelected,
            Action skipSelected)
        {
            // The canvas result card mirrors Candidate Review commands so first-time users
            // can act where the inference result appears instead of hunting the right panel.
            PreviousCandidateCommand = new RelayCommand(previousCandidate ?? NoOpCommand);
            NextCandidateCommand = new RelayCommand(nextCandidate ?? NoOpCommand);
            FocusCurrentLabelCommand = new RelayCommand(focusCurrentLabel ?? NoOpCommand);
            ConfirmSelectedCommand = new RelayCommand(confirmSelected ?? NoOpCommand);
            SkipSelectedCommand = new RelayCommand(skipSelected ?? NoOpCommand);
        }

        public void ConfigureAnnotationTools(
            IEnumerable<WpfAnnotationToolItem> tools,
            WpfAnnotationToolItem selectedTool,
            Action<object> annotationToolSelectionChanged)
        {
            // The canvas toolbar mirrors the guide palette but keeps one-shot commands out of the selected-tool list.
            isConfiguringAnnotationTools = true;
            try
            {
                AnnotationTools.Clear();
                UndoAnnotationTool = null;
                RedoAnnotationTool = null;
                DeleteAnnotationTool = null;
                CanvasAnnotationToolbarPresentationSnapshot snapshot = annotationToolbarPresentation.Build(tools);
                foreach (WpfAnnotationToolItem tool in snapshot.SelectableTools)
                {
                    AnnotationTools.Add(tool);
                }

                UndoAnnotationTool = snapshot.UndoTool;
                RedoAnnotationTool = snapshot.RedoTool;
                DeleteAnnotationTool = snapshot.DeleteTool;
                SetSelectedAnnotationTool(selectedTool ?? AnnotationTools.FirstOrDefault());
                AnnotationToolSelectionChangedCommand = new RelayCommand<object>(annotationToolSelectionChanged ?? NoOpSelectionCommand);
            }
            finally
            {
                isConfiguringAnnotationTools = false;
            }
        }

        public void ConfigureLabelClassSelection(Action<object> labelClassSelectionChanged, Action openClassCatalog = null)
        {
            LabelClassSelectionChangedCommand = new RelayCommand<object>(labelClassSelectionChanged ?? NoOpSelectionCommand);
            OpenClassCatalogCommand = new RelayCommand(openClassCatalog ?? NoOpCommand);
        }

        public void ConfigureLabelClassSelectionWorkflow(
            Action cancelPendingFourPointBoxDraft,
            Action<string> selectClassCatalogAction,
            Action<string> refreshObjectClassOptionsAction)
        {
            cancelPendingLabelClassDraft = cancelPendingFourPointBoxDraft ?? NoOpCommand;
            selectClassCatalog = selectClassCatalogAction ?? (_ => { });
            refreshObjectClassOptions = refreshObjectClassOptionsAction ?? (_ => { });
            LabelClassSelectionChangedCommand = new RelayCommand<object>(ExecuteLabelClassSelectionChanged);
        }

        public void ApplyLabelClassSelection(object selectedItem)
        {
            ExecuteLabelClassSelectionChanged(selectedItem);
        }

        private void ExecuteLabelClassSelectionChanged(object selectedItem)
        {
            cancelPendingLabelClassDraft?.Invoke();
            WpfCanvasLabelClassItem selectedClass = selectedItem as WpfCanvasLabelClassItem ?? SelectedLabelClass;
            string className = selectedClass?.Text;
            if (string.IsNullOrWhiteSpace(className))
            {
                return;
            }

            selectClassCatalog?.Invoke(className);
            SelectLabelClass(className);
            refreshObjectClassOptions?.Invoke(className);
        }

        public void ConfigureDisplayModeSelection(Action<object> displayModeSelectionChanged)
        {
            DisplayModeSelectionChangedCommand = new RelayCommand<object>(displayModeSelectionChanged ?? NoOpSelectionCommand);
            if (SelectedDisplayMode == null)
            {
                SetDisplayMode(WpfCanvasDisplayMode.LabelsOnly);
            }
        }

        public void ConfigureLabelingImageNavigation(Action<int> navigate, Func<bool> canNavigate)
        {
            previousLabelingImageCommand = new RelayCommand(() => navigate?.Invoke(-1), () => IsFitEnabled && canNavigate?.Invoke() == true);
            nextLabelingImageCommand = new RelayCommand(() => navigate?.Invoke(1), () => IsFitEnabled && canNavigate?.Invoke() == true);
            OnPropertyChanged(nameof(PreviousLabelingImageCommand));
            OnPropertyChanged(nameof(NextLabelingImageCommand));
        }

        public void ConfigureInferenceImageNavigation(Action<int> navigate, Func<bool> canNavigate)
        {
            previousInferenceImageCommand = new RelayCommand(() => navigate?.Invoke(-1), () => IsFitEnabled && canNavigate?.Invoke() == true);
            nextInferenceImageCommand = new RelayCommand(() => navigate?.Invoke(1), () => IsFitEnabled && canNavigate?.Invoke() == true);
            OnPropertyChanged(nameof(PreviousInferenceImageCommand));
            OnPropertyChanged(nameof(NextInferenceImageCommand));
        }

        internal void RefreshInferenceImageNavigation()
        {
            (previousLabelingImageCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (nextLabelingImageCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (previousInferenceImageCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (nextInferenceImageCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        public void ConfigureDisplayModeSelectionWorkflow(Action<WpfCanvasDisplayMode> applyDisplayMode)
        {
            displayModeChanged = applyDisplayMode ?? (_ => { });
            DisplayModeSelectionChangedCommand = new RelayCommand<object>(ExecuteDisplayModeSelectionChanged);
        }

        public void ConfigureTemporaryOriginalViewWorkflow(Action<bool> applyTemporaryOriginalView)
        {
            temporaryOriginalViewChanged = applyTemporaryOriginalView ?? (_ => { });
        }

        public bool BeginTemporaryOriginalView()
        {
            if (layerPresentationWorkflow.IsTemporaryOriginalView)
            {
                return false;
            }

            ApplyLayerPresentation(layerPresentationWorkflow.BeginTemporaryOriginalView());
            temporaryOriginalViewChanged(true);
            return true;
        }

        public bool EndTemporaryOriginalView()
        {
            if (!layerPresentationWorkflow.IsTemporaryOriginalView)
            {
                return false;
            }

            ApplyLayerPresentation(layerPresentationWorkflow.EndTemporaryOriginalView());
            temporaryOriginalViewChanged(false);
            return true;
        }

        private void ExecuteDisplayModeSelectionChanged(object selectedItem)
        {
            WpfCanvasDisplayModeItem displayModeItem = selectedItem as WpfCanvasDisplayModeItem
                ?? SelectedDisplayMode;
            if (displayModeItem == null)
            {
                return;
            }

            SetDisplayMode(displayModeItem.Mode);
            displayModeChanged?.Invoke(displayModeItem.Mode);
        }

        internal void SetReferenceOverlayContext(bool groundTruthApplicable, bool heatmapApplicable, bool hasImage = true)
        {
            IsSavedGroundTruthApplicable = groundTruthApplicable;
            IsInferenceHeatmapApplicable = heatmapApplicable;
            IsSavedGroundTruthAvailable = groundTruthApplicable && hasImage;
            IsInferenceHeatmapAvailable = heatmapApplicable && hasImage;
        }

        internal void SetReferenceOverlayStatus(string groundTruthKey, string heatmapKey)
        {
            if (groundTruthOverlayStatusKey != groundTruthKey)
            {
                groundTruthOverlayStatusKey = groundTruthKey;
                OnPropertyChanged(nameof(GroundTruthOverlayStatusText));
            }
            if (heatmapOverlayStatusKey != heatmapKey)
            {
                heatmapOverlayStatusKey = heatmapKey;
                OnPropertyChanged(nameof(HeatmapOverlayStatusText));
            }
        }

        internal void ResetReferenceOverlayChoices()
        {
            layerPresentationWorkflow.ResetReferenceOverlayChoices();
            OnPropertyChanged(nameof(ShowSavedGroundTruth));
            OnPropertyChanged(nameof(ShowInferenceHeatmap));
        }

        public void SetDisplayMode(WpfCanvasDisplayMode mode)
        {
            WpfCanvasDisplayModeItem displayMode = DisplayModes.FirstOrDefault(item => item.Mode == mode)
                ?? DisplayModes.FirstOrDefault();
            if (displayMode != null)
            {
                SelectedDisplayMode = displayMode;
            }
        }

        public void SetLayerVisibilityState(
            WpfCanvasDisplayMode mode,
            int labelCount,
            int inferenceCandidateCount,
            bool hasUnsavedLabelChanges)
        {
            ApplyLayerPresentation(layerPresentationWorkflow.SetState(
                mode,
                labelCount,
                inferenceCandidateCount,
                hasUnsavedLabelChanges));
        }

        public void RefreshLocalizedPresentation()
        {
            OnPropertyChanged(nameof(GroundTruthOverlayStatusText));
            OnPropertyChanged(nameof(HeatmapOverlayStatusText));
            foreach (WpfAnnotationToolItem item in AnnotationTools) item.RefreshLocalizedPresentation();
            foreach (WpfBoxDrawingMethodItem item in BoxDrawingMethods) item.RefreshLocalizedPresentation();
            foreach (WpfMaskEraserScopeItem item in MaskEraserScopes) item.RefreshLocalizedPresentation();
            foreach (WpfCanvasLabelClassItem item in LabelClasses) item.RefreshLocalizedPresentation();
            foreach (WpfCanvasDisplayModeItem item in DisplayModes) item.RefreshLocalizedPresentation();
            OnPropertyChanged(nameof(FourPointBoxProgressText));
            OnPropertyChanged(nameof(FirstLabelLoopText));
            OnPropertyChanged(nameof(ShortcutSummaryText));
            OnPropertyChanged(nameof(ShortcutHelpText));
            OnPropertyChanged(nameof(SmartMaskActionText));
            OnPropertyChanged(nameof(SmartMaskAutoContourText));
            OnPropertyChanged(nameof(SmartMaskPointInstructionText));
            OnPropertyChanged(nameof(SmartMaskApplyActionText));
            OnPropertyChanged(nameof(SmartMaskResetActionText));
            OnPropertyChanged(nameof(SmartMaskConfidenceText));
            OnPropertyChanged(nameof(SmartMaskAddedPixelsText));
            OnPropertyChanged(nameof(SmartMaskRemovedPixelsText));
            OnPropertyChanged(nameof(TemporaryOriginalViewActionText));
            OnPropertyChanged(nameof(TemporaryOriginalViewToolTip));
            OnPropertyChanged(nameof(FindPreviousBoxToolTip));
            RefreshWorkflowContextPresentation();

            ApplyLayerPresentation(layerPresentationWorkflow.GetSnapshot());
            RefreshActiveLabelClassPresentation();
            ApplyNoObjectCompletionPresentation(noObjectCompletionPresentationWorkflow.GetSnapshot());
            OnPropertyChanged(nameof(AnnotationSaveActionText));
            OnPropertyChanged(nameof(AnnotationSaveToolTip));
            OnPropertyChanged(nameof(SaveAndNextGuidanceText));
            OnPropertyChanged(nameof(SaveAndNextStatusText));
            OnPropertyChanged(nameof(NoObjectCompletionActionText));
            OnPropertyChanged(nameof(NoObjectCompletionToolTip));
            OnPropertyChanged(nameof(NoObjectSelectionToolTip));
            OnPropertyChanged(nameof(AnnotationSaveStatusTitleText));
            OnPropertyChanged(nameof(AnnotationSaveStatusDetailText));
        }

        private void ApplyLayerPresentation(CanvasLayerPresentationSnapshot snapshot)
        {
            if (areOverlaysVisible != snapshot.AreOverlaysVisible)
            {
                areOverlaysVisible = snapshot.AreOverlaysVisible;
                OnPropertyChanged(nameof(AreOverlaysVisible));
            }

            if (Math.Abs(overlayOpacity - snapshot.OverlayOpacity) > double.Epsilon)
            {
                overlayOpacity = snapshot.OverlayOpacity;
                OnPropertyChanged(nameof(OverlayOpacityMaximum));
                OnPropertyChanged(nameof(OverlayOpacity));
                OnPropertyChanged(nameof(OverlayOpacityText));
            }

            IsLabelLayerVisible = snapshot.ShowLabels;
            IsInferenceLayerVisible = snapshot.ShowInference;
            IsTemporaryOriginalView = snapshot.IsTemporaryOriginalView;
            CanvasLayerModeTitleText = snapshot.Title;
            CanvasLayerModeDetailText = snapshot.Detail;
            CanvasLabelLayerText = snapshot.LabelText;
            CanvasInferenceLayerText = snapshot.InferenceText;
            CanvasLayerModeToolTip = snapshot.ToolTip;
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            OpenVisionLanguageService.LanguageChanged -= OpenVisionLanguageService_LanguageChanged;
        }

        private void OpenVisionLanguageService_LanguageChanged(object sender, EventArgs e)
        {
            RefreshLocalizedPresentation();
        }

        private static string T(string key)
        {
            return OpenVisionLanguageService.T(key);
        }

        private static string TranslateExact(string value)
        {
            return LocalizationTextRuntimeService.Translate(value);
        }

        public void SetLabelClasses(IEnumerable<LabelClass> classItems, string selectedName = "")
        {
            CanvasLabelClassCatalogSnapshot snapshot = labelClassCatalogPresentationWorkflow.SetClasses(
                classItems,
                selectedName);
            LabelClasses.Clear();
            foreach (CanvasLabelClassCatalogItem item in snapshot.Items)
            {
                LabelClasses.Add(new WpfCanvasLabelClassItem(item));
            }

            SelectedLabelClass = snapshot.SelectedIndex >= 0
                ? LabelClasses[snapshot.SelectedIndex]
                : null;
            RefreshActiveLabelClassPresentation();
        }

        public void SelectLabelClass(string className)
        {
            CanvasLabelClassCatalogSnapshot snapshot = labelClassCatalogPresentationWorkflow.SelectByName(className);
            if (snapshot.SelectedIndex >= 0 && snapshot.SelectedIndex < LabelClasses.Count)
            {
                SelectedLabelClass = LabelClasses[snapshot.SelectedIndex];
            }
        }

        public bool TrySelectLabelClassByShortcut(int zeroBasedIndex)
        {
            if (!labelClassCatalogPresentationWorkflow.TrySelectByShortcut(
                zeroBasedIndex,
                out CanvasLabelClassCatalogSnapshot snapshot))
            {
                return false;
            }

            SelectedLabelClass = LabelClasses[snapshot.SelectedIndex];
            return true;
        }

        public bool TryGetRepeatSelection(out WpfAnnotationTool tool, out string className)
            => annotationToolSelectionWorkflow.TryGetRepeatSelection(out tool, out className);

        public void ShowShortcutHelp() => ShortcutHelpVisibility = System.Windows.Visibility.Visible;

        public void ToggleShortcutHelp()
        {
            ShortcutHelpVisibility = ShortcutHelpVisibility == System.Windows.Visibility.Visible
                ? System.Windows.Visibility.Collapsed
                : System.Windows.Visibility.Visible;
        }

        internal void ConfigurePreviousBoxCommands(Func<Task> find, Action apply, Action cancel)
        {
            FindPreviousBoxCommand = new RelayCommand(async () => await (find?.Invoke() ?? Task.CompletedTask),
                () => find != null && previousBoxAvailability.Allowed && !previousBoxState.Searching && !previousBoxState.HasPreview);
            ApplyPreviousBoxCommand = new RelayCommand(apply ?? NoOpCommand,
                () => apply != null && previousBoxAvailability.Allowed && previousBoxState.HasPreview);
            CancelPreviousBoxCommand = new RelayCommand(cancel ?? NoOpCommand,
                () => cancel != null && (previousBoxState.Searching || previousBoxState.HasPreview));
            OnPropertyChanged(nameof(FindPreviousBoxCommand));
            OnPropertyChanged(nameof(ApplyPreviousBoxCommand));
            OnPropertyChanged(nameof(CancelPreviousBoxCommand));
        }

        internal void SetPreviousBoxAvailability(bool visible, bool allowed)
        {
            if (previousBoxAvailability == (visible, allowed))
                return;

            previousBoxAvailability = (visible, allowed);
            OnPropertyChanged(nameof(PreviousBoxVisibility));
            OnPropertyChanged(nameof(FindPreviousBoxToolTip));
            (FindPreviousBoxCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ApplyPreviousBoxCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        internal void SetPreviousBoxState(bool searching, bool hasPreview)
        {
            if (previousBoxState == (searching, hasPreview))
                return;

            previousBoxState = (searching, hasPreview);
            OnPropertyChanged(nameof(FindPreviousBoxVisibility));
            OnPropertyChanged(nameof(ApplyPreviousBoxVisibility));
            OnPropertyChanged(nameof(CancelPreviousBoxVisibility));
            OnPropertyChanged(nameof(PreviousBoxSearchingVisibility));
            (FindPreviousBoxCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ApplyPreviousBoxCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (CancelPreviousBoxCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        private static System.Windows.Visibility VisibilityOf(bool visible)
            => visible ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public void ConfigureAnnotationCommands(Action undo, Action redo, Action delete, Action importPreviousLabels = null, Func<bool> canDelete = null)
        {
            UndoAnnotationCommand = new RelayCommand(undo ?? NoOpCommand);
            RedoAnnotationCommand = new RelayCommand(redo ?? NoOpCommand);
            DeleteAnnotationCommand = new RelayCommand(() =>
            {
                if (!CanDelete()) return;
                isExecutingDeleteAnnotation = true;
                try { delete(); }
                finally { isExecutingDeleteAnnotation = false; }
            }, CanDelete);
            ImportPreviousLabelsCommand = new RelayCommand(importPreviousLabels ?? NoOpCommand, () => IsPreviousLabelsImportEnabled);

            bool CanDelete() => delete != null && !isExecutingDeleteAnnotation && (canDelete?.Invoke() ?? true);
        }

        public void ConfigureAnnotationSaveCommand(Action save, Action saveAndNext = null)
        {
            // Save is exposed inside the canvas toolbar because operators decide to persist
            // immediately after drawing; the shell still owns the actual persistence command.
            SaveAnnotationCommand = new RelayCommand(save ?? NoOpCommand);
            SaveAndNextAnnotationCommand = new RelayCommand(saveAndNext ?? NoOpCommand, () => IsSaveAndNextEnabled);
        }

        public void ConfigureNoObjectCompletionCommand(Action completeNoObject, Action<bool> selectionChanged = null)
        {
            CompleteNoObjectCommand = new RelayCommand(completeNoObject ?? NoOpCommand);
            noObjectSelectionChanged = selectionChanged ?? (_ => { });
            ToggleNoObjectSelectionCommand = new RelayCommand(() => IsNoObjectSelected = !IsNoObjectSelected, () => IsNoObjectSelectionEnabled);
        }

        internal void SetSaveAndNextGuidance(string text)
            => SetSaveAndNextGuidance((text ?? string.Empty, null, null));

        internal void SetSaveAndNextGuidance(string localizationKey, string fileName)
            => SetSaveAndNextGuidance((null, localizationKey, fileName));

        private void SetSaveAndNextGuidance((string Text, string LocalizationKey, string FileName) guidance)
        {
            if (SetProperty(ref saveAndNextGuidance, guidance, nameof(SaveAndNextGuidanceText)))
                OnPropertyChanged(nameof(SaveAndNextStatusText));
        }

        internal void RestoreNoObjectSelection(bool selected)
            => ApplyNoObjectCompletionPresentation(noObjectCompletionPresentationWorkflow.SetSelected(selected));

        public void SetNoObjectCompletionState(bool hasImage, bool hasLabelObjects, bool hasPendingCandidates, string imageKey = null)
        {
            ApplyNoObjectCompletionPresentation(noObjectCompletionPresentationWorkflow.SetState(
                hasImage,
                hasLabelObjects,
                hasPendingCandidates,
                imageKey,
                AnnotationSaveStatusKey));
        }

        private void ApplyNoObjectCompletionPresentation(CanvasNoObjectCompletionPresentationSnapshot snapshot)
        {
            IsNoObjectCompletionEnabled = snapshot.IsEnabled;
            NoObjectCompletionActionText = snapshot.ActionText;
            NoObjectCompletionToolTip = snapshot.ToolTip;
            SetProperty(ref isNoObjectSelected, snapshot.IsSelected, nameof(IsNoObjectSelected));
            OnPropertyChanged(nameof(IsNoObjectSelectionEnabled));
            OnPropertyChanged(nameof(NoObjectSelectionToolTip));
            (ToggleNoObjectSelectionCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        public void ApplyAnnotationSaveStatePresentation(AnnotationSaveStatePresentation presentation)
        {
            if (presentation == null)
            {
                return;
            }

            IsAnnotationSaveEnabled = presentation.IsDirty;
            AnnotationSaveActionText = presentation.CanvasActionText;
            AnnotationSaveToolTip = presentation.CanvasToolTip;
            AnnotationSaveStatusKey = presentation.CanvasStatusKey;
            OnPropertyChanged(nameof(IsPreviousLabelsImportEnabled));
            (ImportPreviousLabelsCommand as RelayCommand)?.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(IsNoObjectSelectionEnabled));
            OnPropertyChanged(nameof(NoObjectSelectionToolTip));
            (ToggleNoObjectSelectionCommand as RelayCommand)?.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(IsSaveAndNextEnabled));
            (SaveAndNextAnnotationCommand as RelayCommand)?.RaiseCanExecuteChanged();
            AnnotationSaveStatusTitleText = presentation.CanvasStatusTitleText;
            AnnotationSaveStatusDetailText = presentation.CanvasStatusDetailText;
        }

        [Obsolete("Use ApplyAnnotationSaveStatePresentation.", false)]
        public void SetAnnotationSaveState(bool isDirty, string actionText, string toolTip)
        {
            ApplyAnnotationSaveStatePresentation(
                AnnotationSaveStatePresentationService.BuildLegacyCanvasState(isDirty, actionText, toolTip));
        }

        public void SetSelectedAnnotationTool(WpfAnnotationToolItem selectedTool)
        {
            if (selectedTool == null || AnnotationWorkflowService.IsOneShotCommandTool(selectedTool.Tool))
            {
                return;
            }

            WpfAnnotationToolItem resolvedTool = AnnotationTools.FirstOrDefault(item => item.Tool == selectedTool.Tool);
            if (resolvedTool != null)
            {
                SelectedAnnotationTool = resolvedTool;
                RefreshBoxDrawingMethodVisibility();
            }
        }

        private void ApplyAnnotationToolSelectionState(CanvasAnnotationToolSelectionSnapshot snapshot)
        {
            MaskBrushControlVisibility = snapshot != null && snapshot.IsMaskBrushControlVisible
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;
            MaskEraserScopeVisibility = snapshot != null && snapshot.IsEraserScopeControlVisible
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;
            OnPropertyChanged(nameof(SmartMaskVisibility));
            OnPropertyChanged(nameof(SmartMaskSessionActionVisibility));
            OnPropertyChanged(nameof(SmartMaskSessionVisibility));
        }

        private void RefreshBoxDrawingMethodVisibility()
        {
            ApplyBoxDrawingPresentation(
                boxDrawingPresentationWorkflow.SetRectangleToolSelected(
                    SelectedAnnotationTool?.Tool == WpfAnnotationTool.Rectangle));
        }

        public void SetWorkflowContext(CanvasWorkflowContext context)
        {
            // Keep this small status strip as ViewModel state so the canvas view does not
            // need to reach into the guide panel or shell to explain the current workflow.
            currentWorkflowContext = context;
            RefreshWorkflowContextPresentation();
        }

        private void RefreshWorkflowContextPresentation()
        {
            CurrentWorkflowStepText = string.IsNullOrWhiteSpace(currentWorkflowContext?.StepText) ? T("WpfShell.Stage.Label") : TranslateExact(currentWorkflowContext.StepText);
            CurrentWorkflowToolText = string.IsNullOrWhiteSpace(currentWorkflowContext?.ToolText) ? T("WpfAnnotationTool.Select") : TranslateExact(currentWorkflowContext.ToolText);
            CurrentWorkflowActionText = string.IsNullOrWhiteSpace(currentWorkflowContext?.ActionText) ? T("WpfCanvas.Workflow.NextAction") : TranslateExact(currentWorkflowContext.ActionText);
        }

        public void SetWorkflowContext(string stepText, string toolText, string actionText)
        {
            SetWorkflowContext(new CanvasWorkflowContext(
                WpfLearningStep.Label,
                stepText,
                toolText,
                actionText));
        }

        private void RefreshActiveLabelClassPresentation()
        {
            string canonicalDisplayText = SelectedLabelClass?.CanonicalDisplayText ?? string.Empty;
            ApplyLabelClassPresentation(
                labelClassPresentationWorkflow.SetState(
                    !string.IsNullOrWhiteSpace(canonicalDisplayText),
                    canonicalDisplayText));
        }

        private void ApplyLabelClassPresentation(CanvasLabelClassPresentationSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            OnPropertyChanged(nameof(ActiveLabelClassTitleText));
            OnPropertyChanged(nameof(ActiveLabelClassDetailText));
            OnPropertyChanged(nameof(ActiveLabelClassActionText));
            OnPropertyChanged(nameof(ActiveLabelClassActionToolTip));
            OnPropertyChanged(nameof(IsLabelClassSetupMissing));
        }

        public void SetCommandAvailability(bool hasImage, bool hasSelectedCandidate, bool hasPendingCandidates)
        {
            ApplyCommandAvailability(commandAvailabilityWorkflow.SetImageState(
                hasImage,
                hasSelectedCandidate,
                hasPendingCandidates));
            IsDisplayAdjustmentEnabled = hasImage;
            OnPropertyChanged(nameof(IsPreviousLabelsImportEnabled));
            (ImportPreviousLabelsCommand as RelayCommand)?.RaiseCanExecuteChanged();
            SetSaveAndNextGuidance(string.Empty);
            OnPropertyChanged(nameof(IsSaveAndNextEnabled));
            (SaveAndNextAnnotationCommand as RelayCommand)?.RaiseCanExecuteChanged();
            if (!hasImage)
            {
                IsDisplayAdjustmentOpen = false;
            }
        }

        public void SetCandidateReviewState(
            bool canNavigatePrevious,
            bool canNavigateNext,
            bool canFocusCurrentLabel,
            bool canConfirmSelected,
            bool canSkipSelected)
        {
            ApplyCommandAvailability(commandAvailabilityWorkflow.SetCandidateReviewState(
                canNavigatePrevious,
                canNavigateNext,
                canFocusCurrentLabel,
                canConfirmSelected,
                canSkipSelected));
        }

        private void ApplyCommandAvailability(CanvasCommandAvailabilitySnapshot snapshot)
        {
            IsFitEnabled = snapshot.IsFitEnabled;
            IsActualSizeEnabled = snapshot.IsActualSizeEnabled;
            IsPanEnabled = snapshot.IsPanEnabled;
            IsFocusCandidateEnabled = snapshot.IsFocusCandidateEnabled;
            IsResetAiOverlayEnabled = snapshot.IsResetAiOverlayEnabled;
            IsPreviousCandidateEnabled = snapshot.IsPreviousCandidateEnabled;
            IsNextCandidateEnabled = snapshot.IsNextCandidateEnabled;
            IsFocusCurrentLabelEnabled = snapshot.IsFocusCurrentLabelEnabled;
            IsConfirmSelectedEnabled = snapshot.IsConfirmSelectedEnabled;
            IsSkipSelectedEnabled = snapshot.IsSkipSelectedEnabled;
        }

        public void ClearDetectionOverlay()
        {
            ApplyDetectionOverlay(detectionOverlayPresentationWorkflow.Clear());
        }

        public void SetDetectionOverlay(
            string title,
            string summary,
            string selected,
            string detail,
            WpfDetectionOverlayStatus status)
        {
            ApplyDetectionOverlay(detectionOverlayPresentationWorkflow.Set(
                title,
                summary,
                selected,
                detail,
                status));
        }

        private void ApplyDetectionOverlay(CanvasDetectionOverlayPresentationSnapshot snapshot)
        {
            DetectionOverlayVisibility = snapshot.IsVisible
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;
            DetectionOverlayActionsVisibility = snapshot.ShowActions
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;
            if (snapshot.IsVisible)
            {
                DetectionOverlayTitleText = snapshot.Title;
            }

            DetectionOverlaySummaryText = snapshot.Summary;
            DetectionOverlaySelectedText = snapshot.SelectedText;
            DetectionOverlayDetailText = snapshot.Detail;
            DetectionOverlayStatusKey = snapshot.StatusKey;
        }
    }

    public sealed class WpfCanvasLabelClassItem : WpfObservableViewModel
    {
        private int objectCount;

        public WpfCanvasLabelClassItem(CanvasLabelClassCatalogItem item)
        {
            Text = item?.Text ?? string.Empty;
            CanonicalIndex = item?.CanonicalIndex ?? 0;
            ShortcutIndex = item?.ShortcutIndex ?? 0;
            DrawColor = item?.DrawColor ?? DrawingColor.LimeGreen;
            var brush = new MediaSolidColorBrush(MediaColor.FromRgb(DrawColor.R, DrawColor.G, DrawColor.B));
            brush.Freeze();
            DrawBrush = brush;
        }

        public WpfCanvasLabelClassItem(LabelClass classItem, int canonicalIndex = 0, int shortcutIndex = 0)
        {
            Text = ClassCatalogService.NormalizeClassName(classItem?.Text);
            CanonicalIndex = Math.Max(0, canonicalIndex);
            ShortcutIndex = shortcutIndex is >= 1 and <= 9 ? shortcutIndex : 0;
            DrawColor = classItem?.DrawColor ?? DrawingColor.LimeGreen;
            var brush = new MediaSolidColorBrush(MediaColor.FromRgb(DrawColor.R, DrawColor.G, DrawColor.B));
            brush.Freeze();
            DrawBrush = brush;
        }

        public string Text { get; }

        public int CanonicalIndex { get; }

        public int ShortcutIndex { get; }

        public string DisplayText => ShortcutIndex > 0 ? $"{ShortcutIndex} {Text}" : Text;

        public string CanonicalDisplayText => $"{CanonicalIndex} \u00B7 {Text}";

        public string ToolTip => ShortcutIndex > 0
            ? string.Format(OpenVisionLanguageService.T("WpfCanvas.LabelClass.ShortcutToolTip"), ShortcutIndex, CanonicalIndex, Text)
            : string.Format(OpenVisionLanguageService.T("WpfCanvas.LabelClass.DrawToolTip"), CanonicalIndex, Text);

        public void RefreshLocalizedPresentation() => OnPropertyChanged(nameof(ToolTip));

        public DrawingColor DrawColor { get; }

        public MediaBrush DrawBrush { get; }

        public string ObjectCountText => objectCount > 0 ? objectCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;

        public void SetObjectCount(int count)
        {
            SetProperty(ref objectCount, Math.Max(0, count), nameof(ObjectCountText));
        }
    }

    public sealed class WpfCanvasDisplayModeItem : WpfObservableViewModel
    {
        public WpfCanvasDisplayModeItem(WpfCanvasDisplayMode mode, string text, string toolTip)
        {
            Mode = mode;
            Text = text ?? string.Empty;
            ToolTip = toolTip ?? string.Empty;
        }

        public WpfCanvasDisplayMode Mode { get; }

        public string Text { get; }

        public string DisplayText => Mode switch
        {
            WpfCanvasDisplayMode.LabelsOnly => OpenVisionLanguageService.T("WpfCanvas.DisplayMode.Labels"),
            WpfCanvasDisplayMode.InferenceOnly => OpenVisionLanguageService.T("WpfCanvas.DisplayMode.Inference"),
            WpfCanvasDisplayMode.Both => OpenVisionLanguageService.T("WpfCanvas.DisplayMode.Both"),
            _ => Text
        };

        public string ToolTip { get; }

        public string LocalizedToolTip => LocalizationTextRuntimeService.Translate(ToolTip);

        internal void RefreshLocalizedPresentation()
        {
            OnPropertyChanged(nameof(DisplayText));
            OnPropertyChanged(nameof(LocalizedToolTip));
        }
    }
}
