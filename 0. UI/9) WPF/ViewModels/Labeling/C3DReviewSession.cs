using MvcVisionSystem._3._Communication.Integration;
using OpenVisionLab;
using OpenVisionLab.Mvvm;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;

namespace MvcVisionSystem
{
    public sealed class C3DDefectChoice : WpfObservableViewModel
    {
        private readonly string promptKey;

        internal C3DDefectChoice(IndustrialLabelBookClass item, string promptKey = null)
        {
            BookClass = item;
            this.promptKey = promptKey;
        }

        public IndustrialLabelBookClass BookClass { get; }
        public string Name => BookClass?.Name ?? OpenVisionLanguageService.T(promptKey);

        internal void RefreshLanguage() => OnPropertyChanged(nameof(Name));
    }

    public sealed class C3DReviewSession : WpfObservableViewModel
    {
        private enum Tool { Brush, Eraser, Pan }

        private HashSet<int> baseline;
        private C3DDefectChoice selectedDefect;
        private readonly HashSet<int> cells;
        private readonly C3DReviewComparison comparison;
        private readonly Stack<HashSet<int>> undo = new();
        private readonly Stack<HashSet<int>> redo = new();
        private readonly double minimumHeight;
        private readonly double maximumHeight;
        private Size viewport;
        private bool autoFit = true;
        private bool showHeight = true;
        private bool showInvalid = true;
        private bool showCandidate = true;
        private bool showChanges;
        private bool singleCell = true;
        private int? lastSurfaceCell;
        private bool surfaceGray;
        private bool surfaceEdges = true;
        private (double? Minimum, double? Maximum) linkedProfileRange;
        private bool panning;
        private Tool tool;
        private Point lastPoint;
        private int lastCell = -1;
        private HashSet<int> stroke;
        private int changedCount;
        private bool requiresCorrection;

        internal C3DReviewSession(C3DReviewCandidate candidate, C3DReviewSourceIdentity identity,
            IndustrialLabelBookRevision book, C3DReviewRevisionFile saved, bool requiresCorrection = false)
        {
            Identity = identity;
            var capture = candidate.IndustrialIdentity;
            ReviewIdentityText = capture == null ? identity.TransactionId.ToString("D")
                : $"{capture.LotId} · {capture.SpecimenId} · {capture.PartId} · {capture.CaptureId}";
            Source = candidate.Source;
            BookSha256 = book?.RevisionSha256;
            Saved = saved;
            this.requiresCorrection = requiresCorrection;
            comparison = saved == null ? null : new C3DReviewComparison(candidate);
            var choices = book?.Classes.Where(item => item.Kind == "defect" && !item.IsArchived)
                .Select(item => new C3DDefectChoice(item)).ToList() ?? new List<C3DDefectChoice>();
            string prompt = book == null ? "WpfC3D.NoBook" : choices.Count == 0 ? "WpfC3D.NoActiveDefect" : "WpfC3D.Select";
            choices.Insert(0, new C3DDefectChoice(null, prompt));
            Defects = choices.AsReadOnly();
            selectedDefect = choices.Single(choice => choice.BookClass?.Code == saved?.Review.Defect.Code);
            baseline = saved != null ? saved.Review.Cells.ToHashSet()
                : candidate.Region.Cells.Select(cell => cell.Row * Source.Width + cell.Column).ToHashSet();
            cells = new HashSet<int>(baseline);
            (minimumHeight, maximumHeight) = ReadHeightRange(Source);
            Analysis = new C3DAnalysisViewModel(this);
            AnalysisCommand = new RelayCommand(ToggleAnalysis, () => IsHeightMap && CanSwitchView && !ShowChanges);
            SurfaceProfile = new C3DProfileViewModel(Source, minimumHeight, maximumHeight, () => UpdateSurface(null));
            SurfaceTopCommand = new RelayCommand(() => UpdateSurface("Top"), () => IsThreeD);
            SurfaceIsoCommand = new RelayCommand(() => UpdateSurface("ISO"), () => IsThreeD);
            SurfaceFitCommand = new RelayCommand(() => UpdateSurface("Fit"), () => IsThreeD);

            HeightMapCommand = new RelayCommand(() => SetViewMode(threeD: false), () => CanSwitchView);
            ThreeDCommand = new RelayCommand(() => SetViewMode(threeD: true), () => CanSwitchView);
            SplitCommand = new RelayCommand(() => SetViewMode(threeD: false, split: true), () => CanSwitchView);
            ConfirmCommand = new RelayCommand(Confirm, () => CanStage && !IsConfirmed);
            ProfileCommand = new RelayCommand(ToggleProfile, () => CanToggleProfile);
            UndoCommand = new RelayCommand(() => Replay(undo, redo), () => CanReplay && undo.Count > 0);
            RedoCommand = new RelayCommand(() => Replay(redo, undo), () => CanReplay && redo.Count > 0);
            BrushCommand = new RelayCommand(() => PickTool(Tool.Brush), () => CanPickTool);
            EraserCommand = new RelayCommand(() => PickTool(Tool.Eraser), () => CanPickTool);
            PanCommand = new RelayCommand(() => PickTool(Tool.Pan), () => CanPickTool);
            SingleCellCommand = new RelayCommand(ToggleSingleCell, () => CanPickTool);
            FitCommand = new RelayCommand(() => Center(fit: true), () => CanNavigateHeightMap);
            ActualSizeCommand = new RelayCommand(() => Center(fit: false), () => CanNavigateHeightMap);
            ZoomInCommand = new RelayCommand(() => ZoomAtCenter(1.25), () => CanNavigateHeightMap);
            ZoomOutCommand = new RelayCommand(() => ZoomAtCenter(0.8), () => CanNavigateHeightMap);
        }

        internal event Action<string> SurfaceDisplayChanged;
        internal event Action<int> SurfaceMarkerChanged;

        internal C3DReviewSourceIdentity Identity { get; }
        internal string ReviewIdentityText { get; }
        internal string BookSha256 { get; }
        internal C3DReviewRevisionFile Saved { get; private set; }
        internal bool IsSaving { get; private set; }
        internal bool CanSave => CanStage && IsConfirmed;
        private bool CanStage => IsHeightMap && CanSwitchView && selectedDefect.BookClass != null && cells.Count != 0
            && (!requiresCorrection || HasChanges);

        public Guid TransactionId => Identity.TransactionId;
        public int Revision => Saved?.Review.Revision ?? 0;
        public bool IsConfirmed { get; private set; }
        public bool SaveFailed { get; private set; }
        public bool CanSelectDefect => IsHeightMap && CanSwitchView && Defects.Count > 1;
        public IReadOnlyList<C3DDefectChoice> Defects { get; }
        public C3DDefectChoice SelectedDefect
        {
            get => selectedDefect;
            set
            {
                if (!CanSelectDefect || value == null || selectedDefect == value || !Defects.Contains(value))
                    return;
                selectedDefect = value;
                IsConfirmed = SaveFailed = false;
                OnPropertyChanged(nameof(SelectedDefect));
                NotifyReview();
            }
        }

        public string StatusText => IsSaving ? OpenVisionLanguageService.T("WpfC3D.Saving")
            : SaveFailed ? OpenVisionLanguageService.T("WpfC3D.SaveFailed")
            : IsConfirmed ? OpenVisionLanguageService.T("WpfC3D.Confirmed")
            : IsDirty ? OpenVisionLanguageService.T("WpfC3D.Unsaved")
            : Saved != null ? string.Format(OpenVisionLanguageService.T("WpfC3D.Saved"), Revision)
            : string.Empty;

        public C3DHeightGridInput Source { get; }
        public double Scale { get; private set; } = 1;
        public Point Offset { get; private set; }
        public string ZoomText => $"{Math.Round(Scale * 100):0}%";
        public C3DProfileViewModel Profile { get; private set; }
        public bool IsProfile { get; private set; }
        public bool IsSplit { get; private set; }
        public bool IsHeightMapOnly => !IsThreeD && !IsSplit;
        public bool CanProbeProfile => IsHeightMapOnly && !IsAnalysis;
        public bool HasSurface => IsThreeD || IsSplit;
        public bool ShowProfile => !IsThreeD && (IsSplit || IsProfile);
        public bool IsThreeD { get; private set; }
        public C3DProfileViewModel SurfaceProfile { get; }
        public string SurfaceCoordinates => SurfaceCell.HasValue ? SurfaceProfile.CoordinateText : "X —   Y —   Z —";
        public bool SurfaceHeight
        {
            get => !surfaceGray;
            set { if (value) SurfaceGray = false; }
        }

        public bool SurfaceGray
        {
            get => surfaceGray;
            set
            {
                if (!IsThreeD || !SetProperty(ref surfaceGray, value))
                    return;
                OnPropertyChanged(nameof(SurfaceHeight));
                UpdateSurface(null);
            }
        }

        public bool SurfaceEdges
        {
            get => surfaceEdges;
            set
            {
                if (IsThreeD && SetProperty(ref surfaceEdges, value))
                    UpdateSurface(null);
            }
        }

        internal (double? Minimum, double? Maximum) SurfaceRange =>
            IsThreeD ? SurfaceProfile.ManualHeightRange : Profile?.ManualHeightRange ?? (null, null);
        internal C3DStudioCamera SurfaceCamera { get; set; }
        internal bool SurfaceCameraFromSplit { get; set; }
        internal int? SurfaceCell
        {
            get
            {
                int? index = Profile != null ? Profile.Row * Source.Width + Profile.Column : lastSurfaceCell;
                return index is int cell && Source.IsValidAtIndex(cell) ? cell : null;
            }
        }
        public bool IsAnalysis { get; private set; }
        public C3DAnalysisViewModel Analysis { get; }
        public RelayCommand AnalysisCommand { get; }
        public bool IsHeightMap => !IsThreeD;
        public bool ViewerUnavailable { get; private set; }
        public bool CanSwitchView => !HasGesture && !IsSaving;
        private bool CanNavigateHeightMap => IsHeightMap && !HasGesture;
        private bool CanToggleProfile => IsHeightMap && CanSwitchView;
        private bool CanPickTool => CanNavigateHeightMap && !IsProfile && !IsAnalysis;
        private bool CanReplay => CanNavigateHeightMap && !IsProfile && !IsSaving;
        public bool IsSingleCell => !IsAnalysis && !IsProfile && singleCell;
        public bool IsBrush => !IsAnalysis && !IsProfile && !singleCell && tool == Tool.Brush;
        public bool IsEraser => !IsAnalysis && !IsProfile && !singleCell && tool == Tool.Eraser;
        public bool IsPan => !IsAnalysis && !IsProfile && !singleCell && tool == Tool.Pan;
        public bool IsPanning => panning;
        private bool HasChanges => changedCount != 0 || selectedDefect.BookClass?.Code != Saved?.Review.Defect.Code;
        public bool IsDirty => IsConfirmed || HasChanges;
        public int CandidateCount => cells.Count;
        public string CandidateCountText => string.Format(
            OpenVisionLanguageService.T(CandidateCount == 1 ? "WpfC3D.CandidateCountOne" : "WpfC3D.CandidateCount"), CandidateCount);

        public RelayCommand HeightMapCommand { get; }
        public RelayCommand ThreeDCommand { get; }
        public RelayCommand SplitCommand { get; }
        public RelayCommand SurfaceTopCommand { get; }
        public RelayCommand SurfaceIsoCommand { get; }
        public RelayCommand SurfaceFitCommand { get; }
        public RelayCommand ProfileCommand { get; }
        public RelayCommand ConfirmCommand { get; }
        public RelayCommand UndoCommand { get; }
        public RelayCommand RedoCommand { get; }
        public RelayCommand BrushCommand { get; }
        public RelayCommand EraserCommand { get; }
        public RelayCommand PanCommand { get; }
        public RelayCommand SingleCellCommand { get; }
        public RelayCommand FitCommand { get; }
        public RelayCommand ActualSizeCommand { get; }
        public RelayCommand ZoomInCommand { get; }
        public RelayCommand ZoomOutCommand { get; }

        public bool ShowHeight
        {
            get => showHeight;
            set
            {
                if (IsHeightMap)
                    SetProperty(ref showHeight, value);
            }
        }

        public bool ShowInvalid
        {
            get => showInvalid;
            set
            {
                if (IsHeightMap)
                    SetProperty(ref showInvalid, value);
            }
        }

        public bool ShowCandidate
        {
            get => showCandidate;
            set
            {
                if (IsThreeD || !SetProperty(ref showCandidate, value))
                    return;
                if (!value && stroke != null)
                    CancelPointer();
                RefreshComparison();
            }
        }

        public bool HasSavedReviewAtOpen => comparison != null;
        public bool CanShowChanges => IsHeightMap && !IsAnalysis && HasSavedReviewAtOpen && ShowCandidate && !IsDirty && !HasGesture;
        public bool ShowChanges
        {
            get => showChanges;
            set
            {
                if (IsHeightMap && (!value || CanShowChanges))
                    SetProperty(ref showChanges, value);
            }
        }

        internal C3DCellChange ChangeAt(int row, int column)
        {
            if (!ShowChanges || (uint)row >= (uint)Source.Height || (uint)column >= (uint)Source.Width)
                return C3DCellChange.None;
            int index = row * Source.Width + column;
            return comparison.At(index, baseline.Contains(index));
        }

        internal bool HasGesture => panning || stroke != null;

        public bool ContainsCell(int row, int column) => (uint)row < (uint)Source.Height
            && (uint)column < (uint)Source.Width && cells.Contains(row * Source.Width + column);

        public void FitViewport(Size size)
        {
            if (IsThreeD)
                return;
            viewport = size;
            if (autoFit)
                Center(fit: true);
        }

        public void ZoomAt(Point point, double factor)
        {
            if (!CanNavigateHeightMap || !HasViewport)
                return;
            double fit = FitScale;
            double next = Math.Clamp(Scale * factor, Math.Min(0.25, fit / 10), Math.Max(512, fit));
            double ratio = next / Scale;
            autoFit = false;
            ApplyTransform(next, point - (point - Offset) * ratio);
        }

        public bool BeginPointer(Point point, bool panButton)
        {
            if (IsThreeD || !CanSwitchView)
                return false;
            if (IsAnalysis && !panButton)
            {
                if (Hit(point) is int indexAtPointer && Source.IsValidAtIndex(indexAtPointer))
                {
                    lastSurfaceCell = indexAtPointer;
                    Profile?.PointAt(indexAtPointer / Source.Width, indexAtPointer % Source.Width);
                    if (IsSplit) SurfaceMarkerChanged?.Invoke(indexAtPointer);
                    Analysis.SetSeed(Analysis.Seed == indexAtPointer ? null : indexAtPointer);
                }
                return false;
            }
            if (IsSplit && !panButton && Hit(point) is int selected && Source.IsValidAtIndex(selected))
            {
                lastSurfaceCell = selected;
                Profile.PointAt(selected / Source.Width, selected % Source.Width);
                SurfaceMarkerChanged?.Invoke(selected);
            }
            if (IsProfile)
            {
                if (!IsSplit)
                    MoveProbe(point);
                if (!panButton)
                    return false;
            }
            if (panButton || IsPan)
            {
                panning = true;
                lastPoint = point;
                autoFit = false;
                NotifyGesture();
                return true;
            }
            if (ShowChanges || !ShowCandidate || Hit(point) is not int index)
                return false;
            if (Source.IsValidAtIndex(index))
                lastSurfaceCell = index;
            if (singleCell)
            {
                if (EditCell(index, !cells.Contains(index)))
                {
                    Record(new HashSet<int> { index });
                    NotifyCells();
                }
                return false;
            }

            stroke = new HashSet<int>();
            lastCell = index;
            Paint(index);
            NotifyGesture();
            NotifyCells();
            return true;
        }

        public void MovePointer(Point point)
        {
            if (IsThreeD)
                return;
            if (panning)
            {
                ApplyTransform(Scale, Offset + (point - lastPoint));
                lastPoint = point;
                return;
            }
            if (IsProfile)
            {
                if (!IsSplit && !IsAnalysis)
                    MoveProbe(point);
                return;
            }
            if (stroke == null)
                return;

            int hit = Hit(point) ?? -1;
            if (hit == lastCell)
                return;
            if (hit >= 0)
            {
                int start = lastCell < 0 ? hit : lastCell;
                int x = start % Source.Width;
                int y = start / Source.Width;
                int dx = hit % Source.Width - x;
                int dy = hit / Source.Width - y;
                int steps = Math.Max(1, Math.Max(Math.Abs(dx), Math.Abs(dy)));
                for (int step = 1; step <= steps; step++)
                {
                    int column = (int)Math.Round(x + (double)dx * step / steps, MidpointRounding.AwayFromZero);
                    int row = (int)Math.Round(y + (double)dy * step / steps, MidpointRounding.AwayFromZero);
                    Paint(row * Source.Width + column);
                }
                NotifyCells();
            }
            lastCell = hit;
        }

        public void EndPointer() => FinishPointer(commit: true);

        public void CancelPointer() => FinishPointer(commit: false);

        public void ViewerFailed() => SetViewMode(threeD: false, viewerUnavailable: true);

        internal static (double Minimum, double Maximum) ReadHeightRange(C3DHeightGridInput source)
        {
            double minimum = double.PositiveInfinity;
            double maximum = double.NegativeInfinity;
            for (int row = 0; row < source.Height; row++)
            {
                for (int column = 0; column < source.Width; column++)
                {
                    if (!source.IsSampleValid(row, column))
                        continue;
                    float value = source.GetSample(row, column);
                    minimum = Math.Min(minimum, value);
                    maximum = Math.Max(maximum, value);
                }
            }
            if (!double.IsFinite(minimum))
                return (0, 1);
            return (minimum, maximum > minimum ? maximum : Math.Max(minimum + 1, Math.BitIncrement(minimum)));
        }

        internal byte HeightTone(float value) => (byte)Math.Round(255 * (value - minimumHeight) / (maximumHeight - minimumHeight));

        internal void RefreshLanguage()
        {
            Defects[0].RefreshLanguage();
            Analysis.RefreshLanguage();
            OnPropertyChanged(nameof(CandidateCountText));
            OnPropertyChanged(nameof(StatusText));
        }

        private void ToggleAnalysis()
        {
            if (IsAnalysis)
            {
                CloseAnalysis();
                return;
            }
            if (!IsHeightMap || !CanSwitchView || ShowChanges) return;
            IsAnalysis = true;
            OnPropertyChanged(nameof(CanProbeProfile));
            OnPropertyChanged(nameof(IsAnalysis));
            OnPropertyChanged(nameof(CanShowChanges));
            NotifyTool();
            CommandManager.InvalidateRequerySuggested();
        }

        internal void CloseAnalysis()
        {
            if (!IsAnalysis) return;
            IsAnalysis = false;
            OnPropertyChanged(nameof(CanProbeProfile));
            Analysis.SetSeed(null);
            OnPropertyChanged(nameof(IsAnalysis));
            OnPropertyChanged(nameof(CanShowChanges));
            NotifyTool();
        }

        internal void NotifyAnalysis() => OnPropertyChanged(nameof(Analysis));
        internal int[] CopyAnalysisMask() => cells.ToArray();

        internal void ApplyAnalysis(IReadOnlyList<int> preview, bool add)
        {
            if (!IsAnalysis || !CanSwitchView || ShowChanges || !ShowCandidate
                || !ReferenceEquals(preview, Analysis.Cells)) return;
            var changed = new HashSet<int>();
            foreach (int index in preview)
                if (EditCell(index, add)) changed.Add(index);
            if (changed.Count == 0) return;
            Record(changed);
            NotifyCells();
        }

        private void Confirm()
        {
            if (!CanStage || IsConfirmed)
                return;
            IsConfirmed = true;
            NotifyReview();
        }

        // The save worker reads a frozen selection. All cell and class changes stay gated until it returns.
        internal int[] OrderedCells() => cells.Order().ToArray();

        internal void BeginSave()
        {
            IsSaving = true;
            SaveFailed = false;
            NotifyReview();
        }

        internal void FinishSave(C3DReviewRevisionFile saved, HashSet<int> savedCells)
        {
            if (saved != null)
            {
                Saved = saved;
                baseline = savedCells;
                changedCount = 0;
                requiresCorrection = false;
                IsConfirmed = false;
                OnPropertyChanged(nameof(Revision));
            }
            SaveFailed = saved == null;
            IsSaving = false;
            NotifyReview();
        }

        private bool HasViewport => !viewport.IsEmpty && viewport.Width > 0 && viewport.Height > 0;

        private double FitScale => 0.94 * Math.Min(viewport.Width / Source.Width, viewport.Height / Source.Height);

        private int? Hit(Point point)
        {
            double x = (point.X - Offset.X) / Scale;
            double y = (point.Y - Offset.Y) / Scale;
            if (!(x >= 0 && x < Source.Width && y >= 0 && y < Source.Height))
                return null;
            return (int)y * Source.Width + (int)x;
        }

        private void Center(bool fit)
        {
            if (!CanNavigateHeightMap || !HasViewport)
                return;
            autoFit = fit;
            double next = fit ? FitScale : 1;
            ApplyTransform(next, new Point((viewport.Width - Source.Width * next) / 2, (viewport.Height - Source.Height * next) / 2));
        }

        private void ZoomAtCenter(double factor) => ZoomAt(new Point(viewport.Width / 2, viewport.Height / 2), factor);

        private void ApplyTransform(double scale, Point offset)
        {
            Scale = scale;
            Offset = offset;
            OnPropertyChanged(nameof(Scale));
            OnPropertyChanged(nameof(Offset));
            OnPropertyChanged(nameof(ZoomText));
        }

        private void MoveProbe(Point point)
        {
            if (Hit(point) is int index)
                Profile.PointAt(index / Source.Width, index % Source.Width);
        }

        private int? CenterSample()
        {
            int x = Source.Width / 2;
            int y = Source.Height / 2;
            int center = y * Source.Width + x;
            if (Source.IsValidAtIndex(center))
                return center;

            int? nearest = null;
            long distance = long.MaxValue;
            for (int i = 0; i < Source.SampleCount; i++)
            {
                if (!Source.IsValidAtIndex(i))
                    continue;
                long dx = i % Source.Width - x;
                long dy = i / Source.Width - y;
                long squared = dx * dx + dy * dy;
                if (squared < distance)
                {
                    nearest = i;
                    distance = squared;
                }
            }
            return nearest;
        }

        private void UpdateSurface(string view)
        {
            if (HasSurface)
                SurfaceDisplayChanged?.Invoke(view);
        }

        private void SetViewMode(bool threeD, bool split = false, bool viewerUnavailable = false)
        {
            if ((!CanSwitchView && !viewerUnavailable) || (IsThreeD == threeD && IsSplit == split))
                return;
            if (viewerUnavailable && HasGesture)
                EndPointer();
            if (threeD) CloseAnalysis();

            if (IsSplit)
                Profile.LiveRangeChanged = null;
            if (split)
            {
                int? anchor = SurfaceCell ?? lastSurfaceCell ?? CenterSample();
                Profile ??= new C3DProfileViewModel(Source, minimumHeight, maximumHeight);
                if (anchor is int index)
                {
                    lastSurfaceCell = index;
                    Profile.PointAt(index / Source.Width, index % Source.Width);
                }
                Profile.LiveRangeChanged = () => UpdateSurface(null);
            }

            if (threeD)
            {
                // Keep independent 3D adjustments until the committed Profile range changes.
                var range = SurfaceRange;
                if (range != linkedProfileRange)
                {
                    SurfaceProfile.ApplyHeightRange(range);
                    linkedProfileRange = range;
                }
                if (SurfaceCell is int cell)
                    SurfaceProfile.PointAt(cell / Source.Width, cell % Source.Width);
                OnPropertyChanged(nameof(SurfaceCoordinates));
            }
            else
                SurfaceProfile.RestoreRangeText();

            IsThreeD = threeD;
            IsSplit = split;
            ViewerUnavailable = viewerUnavailable;
            if (IsHeightMapOnly && !IsProfile && Profile != null)
                CloseProfile();
            else
                NotifyProfile();
            OnPropertyChanged(nameof(IsThreeD));
            OnPropertyChanged(nameof(IsSplit));
            OnPropertyChanged(nameof(IsHeightMapOnly));
            OnPropertyChanged(nameof(CanProbeProfile));
            OnPropertyChanged(nameof(HasSurface));
            OnPropertyChanged(nameof(IsHeightMap));
            OnPropertyChanged(nameof(ViewerUnavailable));
            OnPropertyChanged(nameof(CanSelectDefect));
            OnPropertyChanged(nameof(CanShowChanges));
            CommandManager.InvalidateRequerySuggested();
        }

        private void ToggleProfile()
        {
            if (!CanToggleProfile)
                return;
            IsProfile = !IsProfile;
            if (!IsProfile && !IsSplit)
                CloseProfile();
            else
            {
                Profile ??= new C3DProfileViewModel(Source, minimumHeight, maximumHeight);
                NotifyProfile();
            }
        }

        internal void CloseProfile()
        {
            if (Profile == null)
                return;
            IsProfile = false;
            lastSurfaceCell = SurfaceCell;
            Profile.LiveRangeChanged = null;
            Profile.Cancel();
            Profile = null;
            NotifyProfile();
        }

        private void NotifyProfile()
        {
            OnPropertyChanged(nameof(Profile));
            OnPropertyChanged(nameof(IsProfile));
            OnPropertyChanged(nameof(ShowProfile));
            NotifyTool();
            CommandManager.InvalidateRequerySuggested();
        }

        private void PickTool(Tool next)
        {
            if (!CanPickTool)
                return;
            tool = next;
            singleCell = false;
            NotifyTool();
        }

        private void ToggleSingleCell()
        {
            if (!CanPickTool)
                return;
            singleCell = !singleCell;
            if (tool == Tool.Pan)
                tool = Tool.Brush;
            NotifyTool();
        }

        private void NotifyTool()
        {
            OnPropertyChanged(nameof(IsSingleCell));
            OnPropertyChanged(nameof(IsBrush));
            OnPropertyChanged(nameof(IsEraser));
            OnPropertyChanged(nameof(IsPan));
        }

        private void Paint(int index)
        {
            if (!IsSplit && Source.IsValidAtIndex(index))
                lastSurfaceCell = index;
            if (EditCell(index, tool == Tool.Brush))
                stroke.Add(index);
        }

        private bool EditCell(int index, bool add)
        {
            if (!Source.IsValidAtIndex(index) || !(add ? cells.Add(index) : cells.Remove(index)))
                return false;
            IsConfirmed = SaveFailed = false;
            changedCount += baseline.Contains(index) == add ? -1 : 1;
            return true;
        }

        private void FinishPointer(bool commit)
        {
            if (!HasGesture)
                return;
            if (stroke != null)
            {
                if (commit)
                    Record(stroke);
                else
                    ToggleCells(stroke);
                stroke = null;
                NotifyCells();
            }
            panning = false;
            NotifyGesture();
        }

        private void Record(HashSet<int> changes)
        {
            if (changes.Count == 0)
                return;
            undo.Push(changes);
            redo.Clear();
        }

        private void Replay(Stack<HashSet<int>> from, Stack<HashSet<int>> to)
        {
            if (!CanReplay || !from.TryPop(out HashSet<int> changes))
                return;
            ToggleCells(changes);
            to.Push(changes);
            NotifyCells();
        }

        private void ToggleCells(HashSet<int> changes)
        {
            foreach (int index in changes)
                EditCell(index, !cells.Contains(index));
        }

        private void NotifyCells()
        {
            if (IsAnalysis) Analysis.Invalidate();
            OnPropertyChanged(nameof(CandidateCount));
            OnPropertyChanged(nameof(CandidateCountText));
            NotifyReview();
        }

        private void RefreshComparison()
        {
            if (IsDirty || !ShowCandidate)
                ShowChanges = false;
            OnPropertyChanged(nameof(CanShowChanges));
        }

        private void NotifyReview()
        {
            RefreshComparison();
            OnPropertyChanged(nameof(IsDirty));
            OnPropertyChanged(nameof(IsConfirmed));
            OnPropertyChanged(nameof(SaveFailed));
            OnPropertyChanged(nameof(CanSelectDefect));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(CanSwitchView));
            CommandManager.InvalidateRequerySuggested();
        }

        private void NotifyGesture()
        {
            OnPropertyChanged(nameof(CanSwitchView));
            OnPropertyChanged(nameof(CanShowChanges));
            OnPropertyChanged(nameof(IsPanning));
            OnPropertyChanged(nameof(CanSelectDefect));
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
