using MvcVisionSystem._3._Communication.Integration;
using OpenVisionLab;
using OpenVisionLab.Mvvm;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Cursor = System.Windows.Input.Cursor;
using Cursors = System.Windows.Input.Cursors;

namespace MvcVisionSystem
{
    public sealed class PointCloudSession : WpfObservableViewModel, IDisposable
    {
        internal const double BrushRadius = 8;
        private const double MaxZoom = 1000;
        private readonly int[] spatialKeys;
        private const int MotionIntervalMs = 33;
        private const int SettleDelayMs = MotionIntervalMs;
        private readonly int[] heightColors;
        private readonly int[] motionRows;
        private PointCloudLabelRows cachedLabelRows;
        private Action<int[], CancellationToken> queuedMotion;
        private WriteableBitmap motionFront, motionBack;
        private TaskCompletionSource motionWake;
        private long lastMotion;
        private readonly PointCloudInput source;
        private readonly string sourcePath;
        private PointCloudLabelHistory history;
        private CancellationTokenSource batch;
        private readonly Dictionary<string, int> colors;
        private bool listOpen, toolsOpen, showChanges;
        private string defect;
        private Dictionary<string, int> selectedLabels = new();
        private PointCloudAddImpact? pendingAdd;
        private bool saveFailed;
        private readonly CloudVector center;
        private readonly double spanX, spanY, distance, zMin, zSpan;
        private Size extent;
        private readonly List<Point> path = new();
        private readonly SemaphoreSlim worker = new(1, 1);
        private CancellationTokenSource pending;
        private PointCloudSelection selection;
        private PointCloudViewFrame frame;
        private int width, height;
        private double dpi = 1, zoom = 1, yaw, pitch;
        private Vector pan;
        private Point last;
        private MouseButton? button;
        private bool lasso, through, disposed;
        private bool growOpen, positive = true;
        private bool usePointSam;
        private const double LocalDragThreshold = 4;
        private const double LocalHandleHitRadius = 5;
        private bool isLocalComparisonEnabled;
        private bool isLocalRegionLocked;
        private bool isGridSnapEnabled;
        private string gridMoveError;
        private readonly CancellationTokenSource gridLifetime = new();
        private PointCloudGrid gridTopology;
        private bool gridTopologyExamined;
        private GridFilter gridFilter;
        private GridView gridView;
        private PointCloudViewFrame gridFrame;
        private int localComparisonModeIndex;
        private LocalRegion localRegion, previousLocalRegion, localRegionDraft;
        private LocalRegionGesture localRegionGesture;
        private bool localRegionDragged;
        private double projectionPixelsPerUnit;
        private PointSamClient pointSam;
        private string radiusText = "28", hopsText = "10";
        private readonly List<(int Row, bool Positive)> growClicks = new();
        private GrowResult growth = GrowResult.Empty;
        private GrowResult pointSamCache = GrowResult.Empty;
        private Point? rejectedGrowPoint;
        private BitmapSource baseImage;
        // Keep at most one unmarked, frozen precision image for the current projection.
        private BitmapSource unmarkedImage;
        private IReadOnlyDictionary<uint, string> plainImageLabels;

        internal PointCloudSession(string path, PointCloudInput source, C3DReviewRecipe recipe)
            : this(path, source, recipe, CancellationToken.None) { }

        internal PointCloudSession(string path, PointCloudInput source, C3DReviewRecipe recipe, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            this.source = source;
            sourcePath = System.IO.Path.GetFullPath(path);
            Recipe = recipe;
            var names = recipe?.Classes.Where(c => !c.IsArchived).Select(c => c.Name).ToArray() ?? Array.Empty<string>();
            if (string.IsNullOrWhiteSpace(recipe?.Name) || names.Any(string.IsNullOrWhiteSpace)
                || names.Distinct(StringComparer.Ordinal).Count() != names.Length || !source.HasStablePointIds)
                names = Array.Empty<string>();
            Defects = Array.AsReadOnly(names);
            defect = names.FirstOrDefault();
            history = new PointCloudLabelHistory(PointCloudLabelStore.Load(sourcePath, source, recipe?.Name, Defects), source, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            int[] palette = { 0x4c8dff, 0xe781b8, 0x62ce9f, 0xb598fa, 0xf49558, 0x56c6d7 };
            ClassItems = names.Select((name, index) => new PointCloudClassItem(name,
                unchecked((int)0xff000000) | palette[index % palette.Length], HideSelection, SelectClass)).ToArray();
            colors = ClassItems.ToDictionary(item => item.Name, item => item.Argb);
            UpdateClassCounts();
            AddCommand = new RelayCommand(() => Assign(false), () => CanAssign && MatchingCount < SelectedCount);
            AddUnlabeledCommand = new RelayCommand(() => ConfirmAdd(true), () => CanConfirmAdd && PendingAddedCount > 0);
            ReclassifyCommand = new RelayCommand(() => ConfirmAdd(false), () => CanConfirmAdd);
            CancelAddCommand = new RelayCommand(CancelAdd, () => IsAddPending);
            CancelBatchCommand = new RelayCommand(() => batch?.Cancel());
            RemoveCommand = new RelayCommand(() => Assign(true), () => CanAssign && MatchingCount > 0);
            UndoCommand = new RelayCommand(() => Replay(false), () => CanEdit && history.CanUndo);
            RedoCommand = new RelayCommand(() => Replay(true), () => CanEdit && history.CanRedo);
            var (x0, y0, z0) = source.GetPosition(0);
            double x1 = x0, y1 = y0, z1 = z0;
            for (int i = 1; i < source.PointCount; i++)
            {
                if ((i & 4095) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                var (x, y, z) = source.GetPosition(i);
                x0 = Math.Min(x0, x);
                x1 = Math.Max(x1, x);
                y0 = Math.Min(y0, y);
                y1 = Math.Max(y1, y);
                z0 = Math.Min(z0, z);
                z1 = Math.Max(z1, z);
            }
            zMin = z0;
            zSpan = z1 - z0;
            cancellationToken.ThrowIfCancellationRequested();
            spanX = x1 - x0;
            spanY = y1 - y0;
            center = new CloudVector(x0 + spanX / 2, y0 + spanY / 2, z0 + (z1 - z0) / 2);
            distance = Math.Max(1, spanX + spanY + (z1 - z0));
            if (!double.IsFinite(distance * 2) || Math.Max(Math.Abs(center.X), Math.Max(Math.Abs(center.Y), Math.Abs(center.Z))) > double.MaxValue - distance)
                throw new System.IO.InvalidDataException("Point cloud extent is outside the projection range.");
            if (source.PointCount >= PointCloudSelection.MotionThreshold)
            {
                spatialKeys = new int[source.PointCount];
                motionRows = PointCloudSelection.BuildMotionRows(source, new CloudVector(x0, y0, z0),
                    new CloudVector(spanX, spanY, zSpan), cancellationToken, spatialKeys);
                if (zSpan > 0) heightColors = new int[source.PointCount];
            }
            ApplyCommand = new RelayCommand(ApplyGrow, () => CanApplyGrow);
            UndoGrowCommand = new RelayCommand(UndoGrow, () => growOpen && growClicks.Count > 0);
            RestoreLocalRegionCommand = new RelayCommand(RestoreLocalRegion, () => CanRestoreLocalRegion);
            GridFrontCommand = new RelayCommand(ReturnToGridFront, () => CanReturnToGridFront);
            ZoomGrowCommand = new RelayCommand(ZoomGrow, () => CanZoomGrow);
            CancelCommand = new RelayCommand(() => IsGrowOpen = false);
            FitCommand = new RelayCommand(Fit);
            Tools = new PointCloudToolsViewModel(this, source);
            Tools.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(Tools.ValidRange)) return;
                CancelAdd();
                if (growOpen) Recalculate();
            };
        }

        private sealed record GrowResult(HashSet<uint> Ids, IReadOnlyList<(Point Position, bool Positive)> Markers,
            int PositiveCount, int NegativeCount, bool Failed, bool Retried = false, bool Conflict = false)
        {
            internal static readonly GrowResult Empty = new(new(), Array.Empty<(Point, bool)>(), 0, 0, false);
            internal PointSamCandidate Full { get; init; }
            internal LocalPreview Local { get; init; }
        }

        private sealed record LocalPreview(LocalRegion Region, PointSamCandidate Candidate, string Status,
            int BoundaryCount = 0, int CommonCount = 0);

        [Flags]
        private enum LocalRegionEdit { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8, Move = 16, Draw = 32 }

        private sealed record LocalRegionGesture(Point Start, LocalRegionEdit Edit, LocalRegion Region,
            Vector PlaneX, Vector PlaneY, bool Snap = false);

        private sealed record GridView(PointCloudGrid Topology, PointCloudGrid.Coverage Coverage);

        private sealed record GridFilter(double Near, double Far, IReadOnlyDictionary<uint, string> Labels,
            IReadOnlyDictionary<uint, string> Baseline, bool ShowChanges, HashSet<string> Hidden, GridView View);

        private sealed record LocalRegion(CloudVector Right, CloudVector Down, Rect Bounds, double PixelWidth)
        {
            internal Point Project(CloudVector origin, (double X, double Y, double Z) value)
            {
                double x = value.X - origin.X, y = value.Y - origin.Y, z = value.Z - origin.Z;
                return new Point(x * Right.X + y * Right.Y + z * Right.Z, x * Down.X + y * Down.Y + z * Down.Z);
            }

            internal CloudVector Corner(CloudVector origin, Point p) => new(
                origin.X + p.X * Right.X + p.Y * Down.X,
                origin.Y + p.X * Right.Y + p.Y * Down.Y,
                origin.Z + p.X * Right.Z + p.Y * Down.Z);
        }

        public PointCloudSession Grow => this;

        public bool IsLocalComparisonEnabled
        {
            get => isLocalComparisonEnabled;
            set
            {
                if (disposed || !growOpen || !usePointSam || !SetProperty(ref isLocalComparisonEnabled, value)) return;
                CancelDrag();
                if (!value) ClearLocalComparison();
                Recalculate();
            }
        }

        public bool IsLocalRegionLocked
        {
            get => isLocalRegionLocked;
            set
            {
                if (disposed || !LocalCanCompare || !SetProperty(ref isLocalRegionLocked, value)) return;
                CancelLocalRegionDrag();
                CommandManager.InvalidateRequerySuggested();
                NotifyGridSnap();
                FrameChanged?.Invoke();
            }
        }

        public bool IsGridSnapEnabled
        {
            get => isGridSnapEnabled;
            set
            {
                if (disposed || IsLocalRegionLocked || (value && !CanGridSnap)
                    || !SetProperty(ref isGridSnapEnabled, value)) return;
                CancelLocalRegionDrag();
                SetGridMoveError(null);
                NotifyGridSnap();
            }
        }

        public bool CanGridSnap => GetGridReason(localRegion, out _) == null;
        public bool CanToggleGridSnap => !IsLocalRegionLocked && (CanGridSnap || IsGridSnapEnabled);
        public bool ShowGridFront => LocalCanCompare && !IsLocalRegionLocked && !IsCanonicalGridCamera;
        public RelayCommand GridFrontCommand { get; }
        private bool CanReturnToGridFront => !disposed && ShowGridFront && button == null && !IsSaving && !IsBatchRunning;

        public string GridSizeText
        {
            get
            {
                if (!IsCanonicalLocalRegion(localRegion) || gridView?.Topology == null) return string.Empty;
                var range = GetGridRange(localRegion);
                return range.Width > 0 && range.Height > 0 ? $"{range.Width} × {range.Height}" : string.Empty;
            }
        }

        public string GridSnapStatus
        {
            get
            {
                if (!LocalCanCompare || IsLocalRegionLocked
                    || (IsCanonicalLocalRegion(localRegion) && IsCanonicalGridCamera && (gridView == null || frame == null)))
                    return string.Empty;
                string key = GetGridReason(localRegion, out _) ?? gridMoveError;
                return key == null ? string.Empty : OpenVisionLanguageService.T(key);
            }
        }

        private static bool IsCanonicalLocalRegion(LocalRegion region) =>
            region?.Right == new CloudVector(1, 0, 0) && region.Down == new CloudVector(0, -1, 0);

        private bool IsCanonicalGridCamera => yaw == 0 && pitch == 0;

        private PointCloudGrid.Range GetGridRange(LocalRegion region) => gridView.Topology.GetRange(
            region.Bounds.Left, region.Bounds.Top, region.Bounds.Right, region.Bounds.Bottom);

        private string GetGridReason(LocalRegion region, out PointCloudGrid.Range range)
        {
            range = default;
            if (!IsCanonicalGridCamera) return "WpfPointCloud.GridFrontRequired";
            if (!IsCanonicalLocalRegion(region)) return "WpfPointCloud.GridIrregular";
            if (gridView?.Topology == null) return "WpfPointCloud.GridIrregular";
            range = GetGridRange(region);
            if (!GridCoversHalo(range)) return "WpfPointCloud.GridMissing";
            if (Math.Min(gridView.Topology.PitchX, gridView.Topology.PitchY) * projectionPixelsPerUnit <= 6)
                return "WpfPointCloud.GridZoom";
            return null;
        }

        private bool GridCoversHalo(PointCloudGrid.Range range) => Tools.ValidRange && frame != null && frame == gridFrame
            && gridView.Coverage != null && gridView.Topology.TryGetHalo(range, out var halo) && gridView.Coverage.Covers(halo);

        private void NotifyGridSnap()
        {
            OnPropertyChanged(nameof(CanGridSnap));
            OnPropertyChanged(nameof(CanToggleGridSnap));
            OnPropertyChanged(nameof(ShowGridFront));
            OnPropertyChanged(nameof(GridSizeText));
            OnPropertyChanged(nameof(GridSnapStatus));
        }

        private void SetGridMoveError(string value)
        {
            if (gridMoveError == value) return;
            gridMoveError = value;
            OnPropertyChanged(nameof(GridSnapStatus));
        }

        internal bool MoveGrid(int dx, int dy)
        {
            if (disposed || !LocalCanCompare || !IsGridSnapEnabled
                || !((dx is -1 or 1 && dy == 0) || (dy is -1 or 1 && dx == 0))) return false;
            if (!IsLocalRegionLocked && localRegionGesture == null)
                CommitLocalRegion(SnapLocalRegion(localRegion, dx, dy));
            return true;
        }

        private LocalRegion SnapLocalRegion(LocalRegion region, double dx, double dy)
        {
            string reason = GetGridReason(region, out var start);
            if (reason != null)
            {
                SetGridMoveError(reason);
                return null;
            }
            if (dx == 0 && dy == 0)
            {
                SetGridMoveError(null);
                return region;
            }
            // Reject out-of-range doubles before narrowing the indices.
            if (Math.Abs(dx) > int.MaxValue / 2 || Math.Abs(dy) > int.MaxValue / 2)
            {
                SetGridMoveError("WpfPointCloud.GridMissing");
                return null;
            }
            var target = new PointCloudGrid.Range(start.Left + (int)dx, start.Top + (int)dy,
                start.Right + (int)dx, start.Bottom + (int)dy);
            if (!GridCoversHalo(target))
            {
                SetGridMoveError("WpfPointCloud.GridMissing");
                return null;
            }
            var topology = gridView.Topology;
            var (left, top, right, bottom) = topology.Bounds(target);
            SetGridMoveError(null);
            var bounds = new Rect(new Point(left - topology.PitchX / 2, top - topology.PitchY / 2),
                new Point(right + topology.PitchX / 2, bottom + topology.PitchY / 2));
            return region with { Bounds = bounds };
        }

        public RelayCommand RestoreLocalRegionCommand { get; }
        private bool CanRestoreLocalRegion => !disposed && LocalCanCompare && !IsLocalRegionLocked
            && localRegionGesture == null && previousLocalRegion != null;

        public int LocalComparisonModeIndex
        {
            get => localComparisonModeIndex;
            set
            {
                if (!isLocalComparisonEnabled || value is < 0 or > 2
                    || (value == 1 && !LocalCanCompare) || (value == 2 && !LocalComparisonReady)
                    || !SetProperty(ref localComparisonModeIndex, value)) return;
                Recalculate();
            }
        }

        public bool LocalShowFull { get => localComparisonModeIndex == 0; set { if (value) LocalComparisonModeIndex = 0; } }
        public bool LocalShowRegion { get => localComparisonModeIndex == 1; set { if (value) LocalComparisonModeIndex = 1; } }
        public bool LocalShowDiff { get => localComparisonModeIndex == 2; set { if (value) LocalComparisonModeIndex = 2; } }
        public bool LocalCanCompare => isLocalComparisonEnabled && localRegion != null;
        public bool LocalComparisonReady => LocalCanCompare && growth.Ids.Count > 0 && LocalIds.Count > 0;
        public int LocalBoundaryCount => growth.Local?.BoundaryCount ?? 0;
        public int LocalCommonCount => growth.Local?.CommonCount ?? 0;
        public int LocalFullOnlyCount => LocalComparisonReady ? growth.Ids.Count - LocalCommonCount : 0;
        public int LocalOnlyCount => LocalComparisonReady ? LocalIds.Count - LocalCommonCount : 0;
        public string LocalCommonText => LocalText("LocalPoints", LocalCommonCount);
        public string LocalFullOnlyText => LocalText("LocalPoints", LocalFullOnlyCount);
        public string LocalOnlyText => LocalText("LocalPoints", LocalOnlyCount);

        private static string LocalText(string key, int count) =>
            string.Format(OpenVisionLanguageService.T("WpfPointCloud." + key), count);

        public string LocalComparisonStatus
        {
            get
            {
                if (!isLocalComparisonEnabled) return string.Empty;
                if (localRegion == null) return OpenVisionLanguageService.T("WpfPointCloud.LocalNeedsRegion");
                if (IsBusy) return OpenVisionLanguageService.T("WpfPointCloud.Computing");
                if (PositiveCount == 0) return OpenVisionLanguageService.T("WpfPointCloud.LocalNeedsPrompt");
                if (growth.Local?.Status is string status) return OpenVisionLanguageService.T(status);
                if (LocalIds.Count != 0) return LocalText("LocalBoundary", LocalBoundaryCount);
                return string.Empty;
            }
        }

        internal IReadOnlyList<Point> LocalRegionOutline
        {
            get
            {
                var region = localRegionDraft ?? localRegion;
                return frame != null && region != null ? ProjectLocalRegion(region) : Array.Empty<Point>();
            }
        }

        private static Point[] Corners(Rect rect) => [rect.TopLeft, rect.TopRight, rect.BottomRight, rect.BottomLeft];

        private Point[] ProjectLocalRegion(LocalRegion region) => Corners(region.Bounds).Select(corner =>
        {
            var (x, y) = frame.ProjectOverlay(region.Corner(center, corner));
            return new Point(x / dpi, y / dpi);
        }).ToArray();

        private (CloudVector Right, CloudVector Down) LocalCameraAxes()
        {
            var (sy, cy) = Math.SinCos(yaw);
            var (sp, cp) = Math.SinCos(pitch);
            return (new CloudVector(cy, 0, -sy), new CloudVector(-sy * sp, -cp, -cy * sp));
        }

        private LocalRegion DrawLocalRegion(Point start, Point end)
        {
            if (Math.Abs(end.X - start.X) < LocalDragThreshold || Math.Abs(end.Y - start.Y) < LocalDragThreshold)
                return null;
            var (x, y) = frame.ProjectOverlay(center);
            var origin = new Point(x / dpi, y / dpi);
            double unitsPerDip = dpi / projectionPixelsPerUnit;
            Point ToPlane(Point p) => (Point)((p - origin) * unitsPerDip);
            var (right, down) = LocalCameraAxes();
            return new LocalRegion(right, down, new Rect(ToPlane(start), ToPlane(end)), 1 / projectionPixelsPerUnit);
        }

        private LocalRegionGesture GetLocalRegionGesture(Point p)
        {
            if (!isLocalComparisonEnabled || frame == null || IsLocalRegionLocked)
                return new(p, LocalRegionEdit.None, null, default, default);
            if (localRegion == null) return new(p, LocalRegionEdit.Draw, null, default, default);

            static double Dot(CloudVector a, CloudVector b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
            var (right, down) = LocalCameraAxes();
            var planeX = new Vector(Dot(localRegion.Right, right), Dot(localRegion.Right, down));
            var planeY = new Vector(Dot(localRegion.Down, right), Dot(localRegion.Down, down));
            if (Math.Abs(Vector.CrossProduct(planeX, planeY)) < 1e-6)
                return new(p, LocalRegionEdit.None, null, default, default);
            return new(p, FindLocalRegionEdit(p, ProjectLocalRegion(localRegion)), localRegion, planeX, planeY, IsGridSnapEnabled);
        }

        private static LocalRegionEdit FindLocalRegionEdit(Point p, Point[] corners)
        {
            ReadOnlySpan<LocalRegionEdit> edges =
                [LocalRegionEdit.Top, LocalRegionEdit.Right, LocalRegionEdit.Bottom, LocalRegionEdit.Left];
            double limit = LocalHandleHitRadius * LocalHandleHitRadius;
            var edit = LocalRegionEdit.None;
            for (int i = 0; i < corners.Length; i++)
            {
                double distance = (p - corners[i]).LengthSquared;
                if (distance > limit) continue;
                edit = edges[(i + 3) % 4] | edges[i];
                limit = distance;
            }
            if (edit != LocalRegionEdit.None) return edit;
            bool positive = false, negative = false;
            for (int i = 0; i < corners.Length; i++)
            {
                var edge = corners[(i + 1) % 4] - corners[i];
                var offset = p - corners[i];
                double fraction = Math.Clamp(Vector.Multiply(edge, offset) / edge.LengthSquared, 0, 1);
                double distance = (offset - edge * fraction).LengthSquared;
                if (distance <= limit)
                {
                    edit = edges[i];
                    limit = distance;
                }
                double side = Vector.CrossProduct(edge, offset);
                positive |= side > 0;
                negative |= side < 0;
            }
            if (edit != LocalRegionEdit.None) return edit;
            return positive && negative ? LocalRegionEdit.Draw : LocalRegionEdit.Move;
        }

        internal Cursor LocalRegionCursor(Point p)
        {
            var gesture = localRegionGesture ?? GetLocalRegionGesture(p);
            var edit = gesture.Edit;
            if (edit == LocalRegionEdit.Move) return Cursors.SizeAll;
            if (edit is LocalRegionEdit.None or LocalRegionEdit.Draw) return null;
            int horizontal = (edit & LocalRegionEdit.Left) != 0 ? -1 : (edit & LocalRegionEdit.Right) != 0 ? 1 : 0;
            int vertical = (edit & LocalRegionEdit.Top) != 0 ? -1 : (edit & LocalRegionEdit.Bottom) != 0 ? 1 : 0;
            Vector direction = horizontal != 0 && vertical != 0
                ? gesture.PlaneX / gesture.PlaneX.Length * horizontal + gesture.PlaneY / gesture.PlaneY.Length * vertical
                : horizontal != 0 ? new Vector(-gesture.PlaneY.Y, gesture.PlaneY.X)
                    : new Vector(-gesture.PlaneX.Y, gesture.PlaneX.X);
            return ((int)Math.Round(Math.Atan2(direction.Y, direction.X) / (Math.PI / 4)) & 3) switch
            {
                0 => Cursors.SizeWE,
                1 => Cursors.SizeNWSE,
                2 => Cursors.SizeNS,
                _ => Cursors.SizeNESW
            };
        }

        private LocalRegion EditLocalRegion(LocalRegionGesture gesture, Point p)
        {
            if (gesture.Edit == LocalRegionEdit.Draw) return DrawLocalRegion(gesture.Start, p);
            if (gesture.Edit == LocalRegionEdit.None) return null;
            if (p == gesture.Start)
            {
                if (gesture.Snap && gesture.Edit == LocalRegionEdit.Move) SetGridMoveError(null);
                return gesture.Region;
            }
            double unitsPerDip = dpi / projectionPixelsPerUnit;
            var delta = (p - gesture.Start) * unitsPerDip;
            var (xAxis, yAxis) = (gesture.PlaneX, gesture.PlaneY);
            double determinant = Vector.CrossProduct(xAxis, yAxis);
            double x = Vector.CrossProduct(delta, yAxis) / determinant;
            double y = Vector.CrossProduct(xAxis, delta) / determinant;
            var bounds = gesture.Region.Bounds;
            if (gesture.Edit == LocalRegionEdit.Move)
            {
                if (gesture.Snap)
                {
                    if (gridView?.Topology == null) return SnapLocalRegion(gesture.Region, 0, 0);
                    double columns = Math.Round(x / gridView.Topology.PitchX, MidpointRounding.AwayFromZero);
                    double rows = Math.Round(y / gridView.Topology.PitchY, MidpointRounding.AwayFromZero);
                    return SnapLocalRegion(gesture.Region, columns, rows);
                }
                bounds.Offset(x, y);
            }
            else
            {
                double minWidth = LocalDragThreshold * unitsPerDip / xAxis.Length;
                double minHeight = LocalDragThreshold * unitsPerDip / yAxis.Length;
                double left = bounds.Left, right = bounds.Right, top = bounds.Top, bottom = bounds.Bottom;
                if ((gesture.Edit & LocalRegionEdit.Left) != 0) left = Math.Min(left + x, right - minWidth);
                if ((gesture.Edit & LocalRegionEdit.Right) != 0) right = Math.Max(right + x, left + minWidth);
                if ((gesture.Edit & LocalRegionEdit.Top) != 0) top = Math.Min(top + y, bottom - minHeight);
                if ((gesture.Edit & LocalRegionEdit.Bottom) != 0) bottom = Math.Max(bottom + y, top + minHeight);
                bounds = new Rect(new Point(left, top), new Point(right, bottom));
            }
            return gesture.Region with { Bounds = bounds };
        }

        private void CommitLocalRegion(LocalRegion region)
        {
            if (region == null || region == localRegion) return;
            SetGridMoveError(null);
            (localRegion, previousLocalRegion) = (region, localRegion);
            SetProperty(ref localComparisonModeIndex, 1, nameof(LocalComparisonModeIndex));
            Recalculate();
        }

        private void RestoreLocalRegion()
        {
            if (CanRestoreLocalRegion) CommitLocalRegion(previousLocalRegion);
        }

        private void ClearLocalComparison()
        {
            SetProperty(ref isLocalComparisonEnabled, false, nameof(IsLocalComparisonEnabled));
            SetProperty(ref isLocalRegionLocked, false, nameof(IsLocalRegionLocked));
            SetProperty(ref isGridSnapEnabled, false, nameof(IsGridSnapEnabled));
            SetGridMoveError(null);
            SetProperty(ref localComparisonModeIndex, 0, nameof(LocalComparisonModeIndex));
            localRegion = previousLocalRegion = localRegionDraft = null;
            gridView = null;
            gridFrame = null;
            localRegionGesture = null;
            localRegionDragged = false;
            pointSamCache = pointSamCache with { Local = null };
        }

        public int GrowMethodIndex
        {
            get => UsePointSam ? 1 : 0;
            set
            {
                if (value is 0 or 1) UsePointSam = value == 1;
            }
        }

        public string ModelStatus
        {
            get
            {
                if (!growOpen || !usePointSam) return string.Empty;
                string key = IsBusy && growClicks.Count != 0 ? "WpfPointCloud.Computing"
                    : GrowFailed ? "WpfPointCloud.RunFailed"
                    : PointSamConflict ? "WpfPointCloud.Conflict"
                    : PointSamRetried ? "WpfPointCloud.Retried" : null;
                if (key == null) return string.Empty;
                string status = OpenVisionLanguageService.T(key);
                return status == LocalComparisonStatus ? string.Empty : status;
            }
        }

        public bool UsePointSam
        {
            get => usePointSam;
            set
            {
                if (disposed || !growOpen || !SetProperty(ref usePointSam, value)) return;
                OnPropertyChanged(nameof(GrowMethodIndex));
                if (!value)
                {
                    pending?.Cancel();
                    ReleasePointSam();
                }
                Recalculate();
            }
        }

        private void ReleasePointSam()
        {
            CancelLocalRegionDrag();
            ClearLocalComparison();
            pointSamCache = GrowResult.Empty;
            pointSam?.Dispose();
            pointSam = null;
        }

        public bool IsGrowOpen
        {
            get => growOpen;
            set
            {
                if (disposed || IsBatchRunning || value == growOpen || (value && (!CanSelect || IsSaving))) return;
                CancelAdd();
                CancelDrag();
                SetProperty(ref growOpen, value);
                if (value)
                {
                    IsListOpen = false;
                    Tools.ClearBox();
                }
                else
                {
                    growClicks.Clear();
                    Positive = true;
                    if (SetProperty(ref usePointSam, false, nameof(UsePointSam)))
                        OnPropertyChanged(nameof(GrowMethodIndex));
                    pending?.Cancel();
                    ReleasePointSam();
                }
                OnPropertyChanged(nameof(HasDefects));
                Recalculate();
            }
        }

        public string RadiusText
        {
            get => radiusText;
            set
            {
                if (SetProperty(ref radiusText, value)) Recalculate();
            }
        }

        public string HopsText
        {
            get => hopsText;
            set
            {
                if (SetProperty(ref hopsText, value)) Recalculate();
            }
        }

        public bool Positive
        {
            get => positive;
            set
            {
                if (SetProperty(ref positive, value)) OnPropertyChanged(nameof(Negative));
            }
        }

        public bool Negative { get => !positive; set { if (value) Positive = false; } }
        public bool ValidRadius => ParseRadius(out _);
        public bool ValidHops => ParseHops(out _);
        public int PositiveCount => growth.PositiveCount;
        public int NegativeCount => growth.NegativeCount;
        public int PreviewCount => ActiveIds.Count;
        public bool IsBusy => growOpen && pending != null;
        public bool GrowFailed => localComparisonModeIndex == 1
            ? growth.Local?.Status == "WpfPointCloud.RunFailed" : growth.Failed;
        public bool PointSamRetried => localComparisonModeIndex == 1
            ? growth.Local?.Candidate?.Result.Retried == true : growth.Retried;
        public bool PointSamConflict => localComparisonModeIndex == 1
            ? growth.Local?.Candidate?.Result.Conflict == true : growth.Conflict;
        public bool IsGrowAmbiguous { get; private set; }
        public bool IsGrowEmpty => rejectedGrowPoint.HasValue && !IsGrowAmbiguous;
        public string GrowCountsText => string.Format(OpenVisionLanguageService.T(
            LocalShowDiff || (!UsePointSam && (IsBusy || GrowFailed || !ValidGrowSettings))
                ? "WpfPointCloud.GrowPending" : "WpfPointCloud.GrowCounts"), SelectedCount, PreviewCount);
        public RelayCommand ApplyCommand { get; }
        public RelayCommand CancelCommand { get; }
        public RelayCommand UndoGrowCommand { get; }
        public RelayCommand ZoomGrowCommand { get; }
        internal int GrowClickCount => growClicks.Count;
        private HashSet<uint> LocalIds => growth.Local?.Candidate?.Result.Ids ?? GrowResult.Empty.Ids;
        private HashSet<uint> ActiveIds => localComparisonModeIndex switch
        {
            1 => LocalIds,
            2 => GrowResult.Empty.Ids,
            _ => growth.Ids
        };
        internal IReadOnlyCollection<uint> PreviewIds => ActiveIds;
        internal IReadOnlyList<(Point Position, bool Positive)> GrowMarkers => growth.Markers;
        private bool ValidGrowSettings => Tools.ValidRange && (UsePointSam || (ValidRadius && ValidHops));
        private bool CanApplyGrow => IsFrameReady && growOpen && ValidGrowSettings
            && !GrowFailed && !PointSamConflict && PreviewCount > 0;
        private bool CanZoomGrow => IsFrameReady && growOpen && IsGrowAmbiguous && zoom < MaxZoom;

        private bool ParseRadius(out double radius) =>
            double.TryParse(radiusText, NumberStyles.Float, CultureInfo.InvariantCulture, out radius)
            && radius > 0 && double.IsFinite(radius * radius) && radius * radius > 0;

        private bool ParseHops(out int hops) =>
            int.TryParse(hopsText, NumberStyles.None, CultureInfo.InvariantCulture, out hops) && hops <= 1000;

        private void GrowNotify()
        {
            OnPropertyChanged(nameof(PositiveCount));
            OnPropertyChanged(nameof(NegativeCount));
            OnPropertyChanged(nameof(PreviewCount));
            OnPropertyChanged(nameof(GrowCountsText));
            OnPropertyChanged(nameof(GrowFailed));
            OnPropertyChanged(nameof(PointSamRetried));
            OnPropertyChanged(nameof(PointSamConflict));
            OnPropertyChanged(nameof(ModelStatus));
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(IsFrameReady));
            OnPropertyChanged(nameof(ValidRadius));
            OnPropertyChanged(nameof(ValidHops));
            OnPropertyChanged(nameof(LocalShowFull));
            OnPropertyChanged(nameof(LocalShowRegion));
            OnPropertyChanged(nameof(LocalShowDiff));
            OnPropertyChanged(nameof(LocalCanCompare));
            OnPropertyChanged(nameof(LocalComparisonReady));
            OnPropertyChanged(nameof(LocalComparisonStatus));
            OnPropertyChanged(nameof(LocalBoundaryCount));
            OnPropertyChanged(nameof(LocalCommonCount));
            OnPropertyChanged(nameof(LocalFullOnlyCount));
            OnPropertyChanged(nameof(LocalOnlyCount));
            OnPropertyChanged(nameof(LocalCommonText));
            OnPropertyChanged(nameof(LocalFullOnlyText));
            OnPropertyChanged(nameof(LocalOnlyText));
            NotifyGridSnap();
            CommandManager.InvalidateRequerySuggested();
            FrameChanged?.Invoke();
        }

        private void GrowClick(Point p)
        {
            if (!(p.X >= 0 && p.X < extent.Width && p.Y >= 0 && p.Y < extent.Height)) return;
            var pixel = PointCloudViewFrame.ToPixel(p.X, p.Y, dpi);
            var baseline = history.IsDirty ? history.Snapshot.Labels : history.Snapshot.PreviousLabels;
            bool IncludeRow(int row)
            {
                uint id = source.GetPointId(row).Value;
                if (!history.Labels.TryGetValue(id, out var name) && ShowChanges)
                    baseline.TryGetValue(id, out name);
                return name == null || !ClassItems.Any(item => item.Name == name && !item.IsVisible);
            }
            var hit = PointCloudPick.NearestFront(frame, pixel, BrushRadius * dpi, IncludeRow);
            if (hit.Row is not int found)
            {
                SetGrowRejection(p, hit.Ambiguous);
                return;
            }
            growClicks.Add((found, positive));
            Recalculate();
        }

        private void SetGrowRejection(Point? point, bool ambiguous = false)
        {
            if (rejectedGrowPoint == point && IsGrowAmbiguous == ambiguous) return;
            rejectedGrowPoint = point;
            IsGrowAmbiguous = ambiguous;
            OnPropertyChanged(nameof(IsGrowAmbiguous));
            OnPropertyChanged(nameof(IsGrowEmpty));
            CommandManager.InvalidateRequerySuggested();
        }

        private void ZoomGrow()
        {
            if (CanZoomGrow && rejectedGrowPoint is Point anchor)
                ZoomAt(anchor, 2);
        }

        private void UndoGrow()
        {
            if (!growOpen || growClicks.Count == 0) return;
            growClicks.RemoveAt(growClicks.Count - 1);
            Recalculate();
        }

        private void Recalculate()
        {
            if (disposed) return;
            if (frame != null)
                Update = RefreshAsync(frame, null, null);
            else if (width > 0)
                Project();
            else
                GrowNotify();
        }

        private GrowResult CalculateGrowth(PointCloudViewFrame view, (int Row, bool Positive)[] clicks,
            double scale, double radius, int hops, bool valid, IReadOnlyDictionary<uint, string> displayed,
            HashSet<string> hidden, PointSamClient model, GrowResult previous, LocalRegion region,
            int comparisonMode, CancellationToken token)
        {
            if (clicks.Length == 0) return GrowResult.Empty;
            bool Include(int row) => view.WithinDepth(row) &&
                (hidden.Count == 0 || !displayed.TryGetValue(source.GetPointId(row).Value, out string name) || !hidden.Contains(name));

            // Keep every click for Undo. Only the most recent sign for each original row is effective.
            var latest = new Dictionary<int, int>();
            for (int i = 0; i < clicks.Length; i++)
                latest[clicks[i].Row] = i;
            var prompts = new List<PointCloudClick>();
            var markers = new List<(Point, bool)>();
            int positives = 0;
            for (int i = 0; i < clicks.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var (row, sign) = clicks[i];
                if (latest[row] != i || !Include(row)) continue;
                prompts.Add(new PointCloudClick(source.GetPointId(row).Value, sign));
                if (sign) positives++;
                if (view.TryGetProjection(row, out double x, out double y, out _))
                    markers.Add((new Point((x + 0.5) / scale, (y + 0.5) / scale), sign));
            }
            var result = new GrowResult(new(), markers, positives, prompts.Count - positives, false);
            if (!valid || positives == 0) return result;
            try
            {
                if (model != null)
                {
                    // A negative click can predate the first positive, e.g. after filtering or Undo.
                    // Keep all signs but start the model's object history with a foreground point.
                    if (!prompts[0].Positive)
                    {
                        int first = prompts.FindIndex(click => click.Positive);
                        var seed = prompts[first];
                        prompts.RemoveAt(first);
                        prompts.Insert(0, seed);
                    }
                    try
                    {
                        var full = model.Predict(source, prompts, Include, previous.Full, token);
                        result = result with { Full = full, Ids = full.Result.Ids, Retried = full.Result.Retried,
                            Conflict = full.Result.Conflict };
                    }
                    catch (InvalidOperationException)
                    {
                        result = result with { Failed = true };
                    }
                    if (region == null) return result;
                    var previousLocal = ReferenceEquals(previous.Local?.Region, region) ? previous.Local : null;
                    if (comparisonMode == 0)
                        return result with { Local = result.Full != null && ReferenceEquals(result.Full, previous.Full)
                            ? previousLocal : null };
                    return result with
                    {
                        Local = CalculateLocalGrowth(region, latest.Keys, prompts, model, Include, result.Ids, previousLocal, token)
                    };
                }
                var ids = PointCloudRegionGrow.Preview(source, prompts, radius, hops, token, Include);
                return result with { Ids = ids.ToHashSet() };
            }
            catch (Exception ex) when (ex is ArgumentException or ArithmeticException or InvalidOperationException)
            {
                return result with { Failed = true };
            }
        }

        private LocalPreview CalculateLocalGrowth(LocalRegion region, IEnumerable<int> clickRows,
            List<PointCloudClick> prompts, PointSamClient model, Func<int, bool> include, HashSet<uint> full,
            LocalPreview previous, CancellationToken token)
        {
            var allowed = new BitArray(source.PointCount);
            int count = 0;
            var insideEdges = new[] { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity };
            var exteriorEdges = new bool[4];
            var bounds = region.Bounds;
            for (int row = 0; row < source.PointCount; row++)
            {
                token.ThrowIfCancellationRequested();
                if (!include(row)) continue;
                Point p = region.Project(center, source.GetPosition(row));
                bool inX = p.X >= bounds.Left && p.X <= bounds.Right;
                bool inY = p.Y >= bounds.Top && p.Y <= bounds.Bottom;
                if (inX && inY)
                {
                    allowed[row] = true;
                    count++;
                    insideEdges[0] = Math.Min(insideEdges[0], p.X - bounds.Left);
                    insideEdges[1] = Math.Min(insideEdges[1], bounds.Right - p.X);
                    insideEdges[2] = Math.Min(insideEdges[2], p.Y - bounds.Top);
                    insideEdges[3] = Math.Min(insideEdges[3], bounds.Bottom - p.Y);
                }
                else
                {
                    exteriorEdges[0] |= inY && p.X < bounds.Left;
                    exteriorEdges[1] |= inY && p.X > bounds.Right;
                    exteriorEdges[2] |= inX && p.Y < bounds.Top;
                    exteriorEdges[3] |= inX && p.Y > bounds.Bottom;
                }
            }
            if (clickRows.Any(row => !allowed[row])) return new(region, null, "WpfPointCloud.LocalClickOutside");
            if (count < PointSamClient.MinimumPointCount) return new(region, null, "WpfPointCloud.LocalTooFew");

            PointSamCandidate candidate;
            try { candidate = model.Predict(source, prompts, row => allowed[row], previous?.Candidate, token); }
            catch (InvalidOperationException) { return new(region, null, "WpfPointCloud.RunFailed"); }
            if (candidate.Result.Conflict) return new(region, candidate, "WpfPointCloud.Conflict");

            // Count the edge-most sample band only where the crop cuts through eligible source points.
            double epsilon = region.PixelWidth * 1e-6;
            for (int side = 0; side < insideEdges.Length; side++)
                insideEdges[side] += epsilon;
            int boundary = 0, common = 0;
            foreach (uint id in candidate.Result.Ids)
            {
                token.ThrowIfCancellationRequested();
                if (full.Contains(id)) common++;
                Point p = region.Project(center, source.GetPosition(source.GetRowById(id)));
                if ((exteriorEdges[0] && p.X - bounds.Left <= insideEdges[0])
                    || (exteriorEdges[1] && bounds.Right - p.X <= insideEdges[1])
                    || (exteriorEdges[2] && p.Y - bounds.Top <= insideEdges[2])
                    || (exteriorEdges[3] && bounds.Bottom - p.Y <= insideEdges[3])) boundary++;
            }
            return new(region, candidate, null, boundary, common);
        }

        private void ApplyGrow()
        {
            if (!CanApplyGrow) return;
            var next = new PointCloudSelection(source);
            var counts = new Dictionary<string, int>();
            int count = 0;
            next.TrySelectArea(row =>
            {
                uint id = source.GetPointId(row).Value;
                if (!ActiveIds.Contains(id)) return false;
                if (history.Labels.TryGetValue(id, out string name))
                    counts[name] = counts.GetValueOrDefault(name) + 1;
                count++;
                return true;
            });
            if (count != PreviewCount) return;
            Tools.ClearBox();
            selection = next;
            selectedLabels = counts;
            SelectedCount = count;
            OnPropertyChanged(nameof(SelectedCount));
            OnPropertyChanged(nameof(CountText));
            IsGrowOpen = false;
        }


        internal event Action FrameChanged;
        internal BitmapSource Image { get; private set; }
        internal IReadOnlyList<Point> Path => path;
        internal Task Update { get; private set; } = Task.CompletedTask;
        public int SelectedCount { get; private set; }
        public bool CanSelect => source.HasStablePointIds;
        public IReadOnlyList<PointCloudClassItem> ClassItems { get; }
        public int AddedCount => history.Diff.AddedCount;
        public int RemovedCount => history.Diff.RemovedCount;
        public int ReclassifiedCount => history.Diff.ReclassifiedCount;
        public bool CanShowChanges => AddedCount + RemovedCount + ReclassifiedCount > 0;
        public PointCloudToolsViewModel Tools { get; }
        internal PointCloudSelection BoxSelection => selection;
        internal bool CanFitBox => CanSelect && CanEdit && SelectedCount >= 4;
        public bool IsListOpen
        {
            get => listOpen;
            set
            {
                if (listOpen != value) CancelAdd();
                if (value) { IsGrowOpen = false; IsToolsOpen = false; }
                SetProperty(ref listOpen, value);
            }
        }
        public bool IsToolsOpen
        {
            get => toolsOpen;
            set
            {
                if (toolsOpen != value) CancelAdd();
                if (value) IsListOpen = false;
                else { IsGrowOpen = false; Tools.RestoreRange(); }
                SetProperty(ref toolsOpen, value);
            }
        }
        public bool ShowChanges
        {
            get => showChanges;
            set
            {
                if (SetProperty(ref showChanges, value && CanShowChanges))
                    RefreshPresentation();
            }
        }
        public string CountText => CanSelect
            ? string.Format(OpenVisionLab.OpenVisionLanguageService.T(SelectedCount == 1 ? "WpfPointCloud.One" : "WpfPointCloud.Many"), SelectedCount)
            : OpenVisionLab.OpenVisionLanguageService.T("WpfPointCloud.ReadOnly");
        public bool IsBrush { get => !lasso; set { if (value) IsLasso = false; } }
        public bool IsFront { get => !through; set { if (value) IsThrough = false; } }
        public bool IsLasso
        {
            get => lasso;
            set
            {
                if (!SetProperty(ref lasso, value)) return;
                Cancel();
                OnPropertyChanged(nameof(IsBrush));
            }
        }
        public bool IsThrough
        {
            get => through;
            set
            {
                if (!SetProperty(ref through, value)) return;
                Cancel();
                OnPropertyChanged(nameof(IsFront));
            }
        }
        internal C3DReviewRecipe Recipe { get; }
        internal IReadOnlyDictionary<uint, string> Labels => history.Labels;
        internal bool IsDirty => history.IsDirty;
        internal bool CanSave => CanEdit && IsDirty;
        private bool CanEdit => !growOpen && !IsAddPending && IsFrameReady;
        private bool CanConfirmAdd => !growOpen && IsAddPending && IsFrameReady;
        // The WPF command requery is deferred. Disable the edit buttons as soon as a drag
        // or projection starts, even when the first preview arrives before that requery.
        public bool IsFrameReady => !disposed && !IsSaving && button == null && pending == null && frame != null;
        internal PointCloudAddImpact AddImpact => defect == null ? default
            : PointCloudLabelHistory.PreviewAdd(selectedLabels, SelectedCount, defect);
        private int MatchingCount => defect == null ? 0 : selectedLabels.GetValueOrDefault(defect);
        private bool CanAssign => CanEdit && SelectedCount > 0 && defect != null;
        public bool IsAddPending => pendingAdd.HasValue && !IsBatchRunning;
        public bool IsBatchRunning => batch != null;
        public bool ShowEditButtons => !IsBatchRunning;
        public string BatchStatus { get; private set; } = string.Empty;
        public RelayCommand CancelBatchCommand { get; }
        public int PendingAddedCount => pendingAdd?.AddedCount ?? 0;
        public int PendingUnchangedCount => pendingAdd?.UnchangedCount ?? 0;
        public int PendingReclassifiedCount => pendingAdd?.ReclassifiedCount ?? 0;
        public string ReassignCountsText => string.Format(OpenVisionLanguageService.T("WpfPointCloud.ReassignCounts"),
            PendingAddedCount, PendingUnchangedCount, PendingReclassifiedCount);
        public bool IsSaving { get; private set; }
        public bool HasDefects => Defects.Count > 0 && !IsSaving && !IsBatchRunning && !growOpen;
        public IReadOnlyList<string> Defects { get; }
        public string SelectedDefect
        {
            get => defect;
            set
            {
                if (!HasDefects || value == defect || !Defects.Contains(value)) return;
                CancelAdd();
                SetProperty(ref defect, value);
                foreach (var item in ClassItems)
                    item.IsActive = item.Name == defect;
                CommandManager.InvalidateRequerySuggested();
            }
        }
        public string RevisionText => IsSaving ? OpenVisionLanguageService.T("WpfC3D.Saving")
            : saveFailed ? OpenVisionLanguageService.T("WpfC3D.SaveFailed")
            : IsDirty ? OpenVisionLanguageService.T("WpfPointCloud.Unsaved")
            : history.Snapshot.Revision > 0 ? OpenVisionLanguageService.T("WpfC3D.Saved")
            : string.Empty;

        private bool invalidLasso;
        public string LassoNotice => !invalidLasso ? string.Empty
            : OpenVisionLanguageService.T(SelectedCount == 0 ? "WpfPointCloud.NoArea" : "WpfPointCloud.SelectionKept");

        private void SetInvalidLasso(bool value)
        {
            if (invalidLasso == value) return;
            invalidLasso = value;
            OnPropertyChanged(nameof(LassoNotice));
        }

        public RelayCommand AddCommand { get; }
        public RelayCommand AddUnlabeledCommand { get; }
        public RelayCommand ReclassifyCommand { get; }
        public RelayCommand CancelAddCommand { get; }
        public RelayCommand RemoveCommand { get; }
        public RelayCommand UndoCommand { get; }
        public RelayCommand RedoCommand { get; }
        public RelayCommand FitCommand { get; }

        internal void RefreshOverlay() => FrameChanged?.Invoke();

        internal void ChangeDepth()
        {
            if (disposed) return;
            CancelDrag();
            frame = null;
            HideSelection();
        }

        internal Point? ProjectCorner(OpenCvSharp.Point3d point)
        {
            if (frame == null) return null;
            var (x, y) = frame.ProjectOverlay(new CloudVector(point.X, point.Y, point.Z));
            return double.IsFinite(x) && double.IsFinite(y) ? new Point(x / dpi, y / dpi) : null;
        }

        private IEnumerable<uint> SelectedIds(bool unlabeledOnly) =>
            AssignmentIds(selection, history.Labels, unlabeledOnly, CancellationToken.None);

        private IEnumerable<uint> AssignmentIds(PointCloudSelection rows, IReadOnlyDictionary<uint, string> labels,
            bool unlabeledOnly, CancellationToken token)
        {
            foreach (int i in rows.SelectedRows(token))
            {
                uint id = source.GetPointId(i).Value;
                if (!unlabeledOnly || !labels.ContainsKey(id)) yield return id;
            }
        }

        private void Assign(bool remove)
        {
            if (!CanAssign) return;
            SetInvalidLasso(false);
            if (!remove)
            {
                var impact = AddImpact;
                if (impact.UnchangedCount == SelectedCount) return;
                if (impact.ReclassifiedCount > 0)
                {
                    SetPendingAdd(impact);
                    return;
                }
            }
            ApplyAssignment(remove, false);
        }

        private void SetPendingAdd(PointCloudAddImpact? impact)
        {
            if (pendingAdd == impact) return;
            pendingAdd = impact;
            OnPropertyChanged(nameof(IsAddPending));
            OnPropertyChanged(nameof(PendingAddedCount));
            OnPropertyChanged(nameof(PendingUnchangedCount));
            OnPropertyChanged(nameof(PendingReclassifiedCount));
            OnPropertyChanged(nameof(ReassignCountsText));
            CommandManager.InvalidateRequerySuggested();
        }

        private void CancelAdd() => SetPendingAdd(null);

        private void ConfirmAdd(bool unlabeledOnly)
        {
            if (!CanConfirmAdd || (unlabeledOnly && PendingAddedCount == 0)) return;
            ApplyAssignment(false, unlabeledOnly);
        }

        private void ApplyAssignment(bool remove, bool unlabeledOnly)
        {
            if (SelectedCount >= PointCloudLabelHistory.MaximumTrackedChanges)
            {
                var rows = selection;
                var name = defect;
                var reveal = remove ? null : ClassItems.First(item => item.Name == name);
                Update = RunBatchAsync("WpfPointCloud.Applying", (draft, token) =>
                    draft.Apply(AssignmentIds(rows, draft.Labels, unlabeledOnly, token), name, remove, token), reveal);
                return;
            }
            bool changed = history.Apply(SelectedIds(unlabeledOnly), defect, remove);
            CancelAdd();
            if (!changed) return;
            if (!remove)
                ClassItems.First(item => item.Name == defect).IsVisible = true;
            RefreshLabels();
        }

        private void Replay(bool forward)
        {
            if (!CanEdit || !(forward ? history.CanRedo : history.CanUndo)) return;
            SetInvalidLasso(false);
            if (history.IsLargeReplay(forward))
            {
                Update = RunBatchAsync(forward ? "WpfPointCloud.Redoing" : "WpfPointCloud.Undoing", (draft, token) =>
                {
                    draft.Replay(forward, token);
                    return true;
                });
                return;
            }
            history.Replay(forward);
            RefreshLabels();
        }

        // The UI keeps the current frame and history until both the next history and its
        // precision image are ready. The same worker serializes index and bitmap creation.
        private async Task RunBatchAsync(string statusKey, Func<PointCloudLabelHistory, CancellationToken, bool> prepare,
            PointCloudClassItem reveal = null)
        {
            var current = history;
            var draft = current.Fork();
            var view = frame;
            var selected = selection;
            var scale = dpi;
            bool compare = ShowChanges;
            var unmarked = unmarkedImage;
            var hidden = ClassItems.Where(item => !item.IsVisible && item != reveal).Select(item => item.Name).ToHashSet();
            using var request = new CancellationTokenSource();
            var token = request.Token;
            pending = batch = request;
            BatchStatus = OpenVisionLanguageService.T(statusKey);
            NotifyBatch();
            try
            {
                await worker.WaitAsync(token);
                var previousIndex = cachedLabelRows;
                bool committed = false;
                try
                {
                    var result = await Task.Run(() =>
                    {
                        if (!prepare(draft, token)) return default;
                        token.ThrowIfCancellationRequested();
                        var next = new PointCloudSelection(source);
                        next.TrySetFrame(view);
                        var changes = compare ? draft.Diff.Changes : null;
                        var baseline = draft.IsDirty ? draft.Snapshot.Labels : draft.Snapshot.PreviousLabels;
                        var displayed = PointCloudLabelHistory.DisplayedLabels(draft.Labels, changes, baseline, token);
                        if (unmarked != null && !compare && displayed.Count == 0)
                        {
                            cachedLabelRows = null;
                            return (next, image: unmarked);
                        }
                        var image = Render(view, next, scale, displayed, changes, hidden, GrowResult.Empty.Ids, token);
                        return (next, image);
                    }, token);

                    if (disposed || token.IsCancellationRequested || pending != request || frame != view
                        || history != current || selection != selected || result.next == null)
                        return;

                    history = draft;
                    selection = result.next;
                    SelectedCount = 0;
                    selectedLabels.Clear();
                    baseImage = Image = result.image;
                    plainImageLabels = !compare && hidden.Count == 0 ? draft.Labels : null;
                    saveFailed = false;
                    committed = true;
                    CancelAdd();
                    reveal?.RevealAfterAssignment();
                    Tools.ClearBox();
                    UpdateClassCounts();
                    OnPropertyChanged(nameof(RevisionText));
                    OnPropertyChanged(nameof(SelectedCount));
                    OnPropertyChanged(nameof(CountText));
                }
                finally
                {
                    if (!committed) cachedLabelRows = previousIndex;
                    worker.Release();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                if (pending == request) pending = null;
                if (batch == request)
                {
                    batch = null;
                    BatchStatus = string.Empty;
                    if (!disposed) NotifyBatch();
                }
            }
        }

        private void NotifyBatch()
        {
            OnPropertyChanged(nameof(BatchStatus));
            OnPropertyChanged(nameof(IsBatchRunning));
            OnPropertyChanged(nameof(ShowEditButtons));
            OnPropertyChanged(nameof(IsAddPending));
            OnPropertyChanged(nameof(HasDefects));
            OnPropertyChanged(nameof(IsFrameReady));
            CommandManager.InvalidateRequerySuggested();
            FrameChanged?.Invoke();
        }

        private void UpdateClassCounts()
        {
            var counts = history.ClassCounts;
            foreach (var item in ClassItems)
            {
                item.Count = counts.GetValueOrDefault(item.Name);
                item.IsActive = item.Name == defect;
            }
            if (!CanShowChanges) showChanges = false;
            OnPropertyChanged(nameof(AddedCount));
            OnPropertyChanged(nameof(RemovedCount));
            OnPropertyChanged(nameof(ReclassifiedCount));
            OnPropertyChanged(nameof(CanShowChanges));
            OnPropertyChanged(nameof(ShowChanges));
        }

        private void SelectClass(PointCloudClassItem item)
        {
            if (disposed || IsBatchRunning || growOpen || IsSaving || !Tools.ValidRange) return;
            var projection = frame;
            bool sliced = Tools.NearFraction > 0 || Tools.FarFraction < 1;
            if (sliced && projection == null) return;
            CancelAdd();
            Tools.ClearBox();
            SelectedDefect = item.Name;
            item.IsVisible = true;
            var labels = history.Labels;
            var next = new PointCloudSelection(source);
            int count = 0;
            next.TrySelectArea(row =>
            {
                if ((sliced && !projection.WithinDepth(row)) || !labels.TryGetValue(source.GetPointId(row).Value, out string label)
                    || label != item.Name) return false;
                count++;
                return true;
            });
            selection = next;
            selectedLabels = new Dictionary<string, int> { [item.Name] = count };
            SelectedCount = count;
            OnPropertyChanged(nameof(SelectedCount));
            OnPropertyChanged(nameof(CountText));
            RefreshPresentation();
        }

        private void RefreshLabels()
        {
            saveFailed = false;
            UpdateClassCounts();
            OnPropertyChanged(nameof(RevisionText));
            HideSelection();
        }

        private void HideSelection()
        {
            CancelAdd();
            if (growOpen)
            {
                RefreshPresentation();
                return;
            }
            Tools.ClearBox();
            SelectedCount = 0;
            selectedLabels.Clear();
            OnPropertyChanged(nameof(SelectedCount));
            OnPropertyChanged(nameof(CountText));
            RefreshPresentation();
        }

        private void RefreshPresentation()
        {
            if (disposed || width == 0) return;
            CancelDrag();
            if (frame == null)
            {
                Project();
                return;
            }
            var current = frame;
            frame = null;
            Update = RefreshAsync(current, null, null);
        }

        internal async Task SaveLabelsAsync(Func<bool> canCommit)
        {
            if (!CanSave) return;
            SetSaving(true);
            try
            {
                var snapshot = await Task.Run(() => PointCloudLabelStore.Save(sourcePath, source, Recipe.Name,
                    Defects, history.Snapshot, history.Labels, canCommit));
                history.MarkSaved(snapshot);
                saveFailed = false;
            }
            catch
            {
                saveFailed = true;
                throw;
            }
            finally { SetSaving(false); }
        }

        private void SetSaving(bool saving)
        {
            IsSaving = saving;
            OnPropertyChanged(nameof(IsSaving));
            OnPropertyChanged(nameof(IsFrameReady));
            OnPropertyChanged(nameof(HasDefects));
            OnPropertyChanged(nameof(RevisionText));
            CommandManager.InvalidateRequerySuggested();
        }

        internal void Resize(int width, int height, double dpiScale, Size? layoutSize = null)
        {
            Size layout = layoutSize ?? new Size(width / dpiScale, height / dpiScale);
            if (disposed || width < 1 || height < 1 || (extent == layout && this.width == width && this.height == height && dpi == dpiScale))
                return;
            CancelDrag();
            motionFront = motionBack = null;
            this.width = width;
            this.height = height;
            extent = layout;
            dpi = dpiScale;
            Project();
        }

        private void Fit()
        {
            CancelDrag();
            pan = default;
            zoom = 1;
            yaw = pitch = 0;
            Project();
        }

        private void ReturnToGridFront()
        {
            if (!CanReturnToGridFront) return;
            yaw = pitch = 0;
            Project();
        }

        internal bool Begin(Point p, MouseButton mouse)
        {
            if (disposed || IsSaving || IsBatchRunning || button != null || mouse is not (MouseButton.Left or MouseButton.Right or MouseButton.Middle))
                return false;
            if (mouse == MouseButton.Left)
            {
                if (!CanSelect || !Tools.ValidRange || frame == null) return false;
                if (growOpen)
                {
                    if (!isLocalComparisonEnabled) { GrowClick(p); return false; }
                    localRegionGesture = GetLocalRegionGesture(p);
                    localRegionDragged = false;
                }
                if (!growOpen)
                {
                    if (pending != null) return false;
                    CancelAdd();
                    path.Add(p);
                }
            }
            SetInvalidLasso(false);
            button = mouse;
            OnPropertyChanged(nameof(IsFrameReady));
            last = p;
            FrameChanged?.Invoke();
            return true;
        }

        internal void Move(Point p)
        {
            if (button == null || last == p) return;
            var delta = p - last;
            if (button == MouseButton.Left)
            {
                if (localRegionGesture != null)
                {
                    var offset = p - localRegionGesture.Start;
                    localRegionDragged |= Math.Abs(offset.X) >= LocalDragThreshold || Math.Abs(offset.Y) >= LocalDragThreshold;
                    if (localRegionDragged)
                        localRegionDraft = EditLocalRegion(localRegionGesture, p);
                    last = p;
                    FrameChanged?.Invoke();
                    return;
                }
                if (delta.LengthSquared < 1) return;
                path.Add(p);
                FrameChanged?.Invoke();
            }
            else
            {
                if (button == MouseButton.Middle)
                    pan += delta;
                else
                {
                    yaw += delta.X * 0.01;
                    pitch += delta.Y * 0.01;
                }
                Project(moving: true);
            }
            last = p;
        }

        internal void End(Point p)
        {
            if (button == null) return;
            Move(p);
            if (button == MouseButton.Left && localRegionGesture is { } gesture)
            {
                button = null;
                var draft = localRegionDraft;
                localRegionGesture = null;
                localRegionDraft = null;
                if (localRegionDragged) CommitLocalRegion(draft);
                else GrowClick(gesture.Start);
                GrowNotify();
                return;
            }
            if (button == MouseButton.Left && (!lasso || path.Count >= 3))
            {
                var pixels = path.Select(pt => PointCloudViewFrame.ToPixel(pt.X, pt.Y, dpi)).ToArray();
                Update = RefreshAsync(frame, null, pixels);
            }
            else if (button == MouseButton.Left && lasso)
                SetInvalidLasso(true);
            if (motionWake != null) Project();
            button = null;
            OnPropertyChanged(nameof(IsFrameReady));
            CommandManager.InvalidateRequerySuggested();
            path.Clear();
            FrameChanged?.Invoke();
        }

        internal void Cancel()
        {
            if (batch != null)
            {
                batch.Cancel();
                return;
            }
            if (CancelLocalRegionDrag()) return;
            CancelAdd();
            CancelDrag();
            IsGrowOpen = false;
        }

        internal bool CancelLocalRegionDrag()
        {
            if (localRegionGesture == null) return false;
            CancelDrag();
            return true;
        }

        internal void CancelDrag()
        {
            SetInvalidLasso(false);
            if (button != null && motionWake != null) Project();
            if (!growOpen && frame != null) pending?.Cancel();
            if (button != null)
            {
                button = null;
                OnPropertyChanged(nameof(IsFrameReady));
                CommandManager.InvalidateRequerySuggested();
            }
            if (localRegionGesture?.Snap == true) SetGridMoveError(null);
            localRegionGesture = null;
            localRegionDraft = null;
            localRegionDragged = false;
            path.Clear();
            FrameChanged?.Invoke();
        }

        internal void Zoom(Point p, int delta)
        {
            if (disposed || IsBatchRunning || delta == 0) return;
            ZoomAt(p, Math.Pow(1.2, delta / 120d));
        }

        private void ZoomAt(Point p, double factor)
        {
            CancelDrag();
            double next = Math.Clamp(zoom * factor, 0.01, MaxZoom);
            var offset = p - new Point(extent.Width / 2, extent.Height / 2);
            pan = offset + (pan - offset) * (next / zoom);
            zoom = next;
            Project(moving: true);
        }

        // Accessed only under the rendering semaphore. Undo/redo replaces the immutable snapshot.
        private PointCloudLabelRows DisplayRows(IReadOnlyDictionary<uint, string> labels, CancellationToken token)
        {
            if (motionRows == null || labels.Count == 0)
                return cachedLabelRows = null;
            if (!ReferenceEquals(cachedLabelRows?.Labels, labels))
                cachedLabelRows = new PointCloudLabelRows(source, labels, motionRows, token, spatialKeys);
            return cachedLabelRows;
        }

        private void Project(bool moving = false)
        {
            if (disposed || width == 0) return;
            frame = null;
            SetGridMoveError(null);
            unmarkedImage = null;
            int w = width, h = height;
            double logicalWidth = extent.Width * dpi, logicalHeight = extent.Height * dpi;
            double fit = spanX == 0 && spanY == 0 ? Math.Min(logicalWidth, logicalHeight)
                : Math.Min(logicalWidth / spanX, logicalHeight / spanY);
            double scale = Math.Min(0.9 * fit * zoom, double.MaxValue);
            projectionPixelsPerUnit = scale;
            var (sy, cy) = Math.SinCos(yaw);
            var (sp, cp) = Math.SinCos(pitch);
            var right = new CloudVector(cy, 0, -sy);
            var up = new CloudVector(sy * sp, cp, cy * sp);
            var forward = new CloudVector(sy * cp, -sp, cy * cp);
            // The bitmap has integral dimensions, but the pointer and Fit use the unrounded layout.
            var shift = (pan * dpi + new Vector((logicalWidth - w) / 2, (logicalHeight - h) / 2)) / scale;
            double Eye(double c, double r, double u, double f) => c - r * shift.X + u * shift.Y - f * distance;
            var eye = new CloudVector(Eye(center.X, right.X, up.X, forward.X), Eye(center.Y, right.Y, up.Y, forward.Y),
                Eye(center.Z, right.Z, up.Z, forward.Z));
            double near = 2 * distance * Tools.NearFraction, far = 2 * distance * Tools.FarFraction;
            var labels = history.Labels;
            if (moving && motionRows != null && zoom < 4 && !growOpen && Tools.Box == null
                && !ShowChanges && ClassItems.Count <= PointCloudSelection.MaximumMotionRepresentatives)
            {
                var selected = SelectedCount > 0 ? selection : null;
                var hidden = labels.Count == 0 ? null : ClassItems.Where(item => !item.IsVisible)
                    .Select(item => item.Name).ToHashSet();
                double scaleDpi = dpi;
                queuedMotion = (pixels, token) =>
                {
                    var labelRows = DisplayRows(labels, token);
                    var representatives = labelRows?.MotionRows ?? motionRows;
                    var rows = selected?.IncludeSelectedRows(representatives, token, spatialKeys) ?? representatives;
                    var points = PointCloudViewFrame.ProjectMotion(source, w, h, eye, right, up, forward,
                        scale, near, far, rows, selected, token, labelRows);
                    Array.Clear(pixels, 0, checked(w * h));
                    DrawPixels(pixels, w, h, points, scaleDpi, labels, null, hidden, GrowResult.Empty.Ids, token);
                };
                lastMotion = Environment.TickCount64;
                if (motionWake != null)
                    motionWake.TrySetResult();
                else
                    Update = RunMotionAsync();
                return;
            }

            Update = RefreshAsync(null, token => new PointCloudViewFrame(source, w, h, eye, right, up, forward, scale, near, far, token), null);
        }

        // One worker drains the latest camera. Motion images never become pickable frames.
        private async Task RunMotionAsync()
        {
            pending?.Cancel();
            using var request = pending = new CancellationTokenSource();
            var token = request.Token;
            OnPropertyChanged(nameof(IsFrameReady));
            try
            {
                long nextFrame = 0;
                while (queuedMotion != null)
                {
                    // Bound transient WPF bitmap allocation without delaying the first response.
                    long delay = nextFrame - Environment.TickCount64;
                    if (delay > 0) await Task.Delay((int)delay, token);
                    if (pending != request || disposed) return;
                    nextFrame = Environment.TickCount64 + MotionIntervalMs;
                    var render = queuedMotion;
                    queuedMotion = null;
                    motionWake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    await worker.WaitAsync(token);
                    try
                    {
                        int w = width, h = height;
                        int[] pixels = System.Buffers.ArrayPool<int>.Shared.Rent(checked(w * h));
                        try
                        {
                            await Task.Run(() => render(pixels, token), token);
                            if (pending != request || disposed) return;
                            // Only the dispatcher writes the off-screen surface. Never overwrite
                            // the currently visible preview or a frozen precision image.
                            motionBack ??= new WriteableBitmap(w, h, 96 * dpi, 96 * dpi, PixelFormats.Bgra32, null);
                            motionBack.WritePixels(new Int32Rect(0, 0, w, h), pixels, w * 4, 0);
                            (motionFront, motionBack) = (motionBack, motionFront);
                            Image = motionFront;
                        }
                        finally { System.Buffers.ArrayPool<int>.Shared.Return(pixels); }
                    }
                    finally { worker.Release(); }
                    FrameChanged?.Invoke();
                    if (pending != request || disposed) return;
                    if (queuedMotion != null) continue;
                    long remaining = SettleDelayMs - (Environment.TickCount64 - lastMotion);
                    if (remaining > 0)
                        await Task.WhenAny(motionWake.Task, Task.Delay((int)remaining, token));
                    if (pending != request || disposed) return;
                }

                // Rebuild from the current pose, including the last delta of a wheel burst.
                Project();
                await Update;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                if (pending == request)
                {
                    pending = null;
                    motionWake = null;
                    queuedMotion = null;
                }
            }
        }

        private async Task RefreshAsync(PointCloudViewFrame existing, Func<CancellationToken, PointCloudViewFrame> project,
            (double X, double Y)[] stroke)
        {
            motionWake = null;
            queuedMotion = null;
            pending?.Cancel();
            using var request = pending = new CancellationTokenSource();
            SetGrowRejection(null);
            var token = request.Token;
            bool growing = growOpen;
            var clicks = growing ? growClicks.ToArray() : Array.Empty<(int Row, bool Positive)>();
            bool radiusValid = ParseRadius(out double radius);
            bool hopsValid = ParseHops(out int hops);
            var model = growing && usePointSam ? (pointSam ??= new PointSamClient()) : null;
            bool valid = Tools.ValidRange && (model != null || (radiusValid && hopsValid));
            if (growing && baseImage != null) Image = baseImage;
            growth = GrowResult.Empty;
            GrowNotify();
            var previousGrowth = pointSamCache;
            var regionInput = model != null && isLocalComparisonEnabled ? localRegion : null;
            int comparisonMode = localComparisonModeIndex;
            var previous = selection;
            var labels = history.Labels;
            var hidden = ClassItems.Where(item => !item.IsVisible).Select(item => item.Name).ToHashSet();
            var diff = ShowChanges ? history.Diff : null;
            var priorLabels = history.PreviousLabels;
            var changedIds = history.ChangedIds;
            bool plainView = !growing && diff == null && hidden.Count == 0;
            var previousImage = plainView && existing != null && stroke == null && SelectedCount == 0
                && changedIds is { Length: > 0 } && ReferenceEquals(plainImageLabels, priorLabels)
                && !ReferenceEquals(labels, priorLabels) && labels.Count >= PointCloudSelection.MotionThreshold
                ? baseImage : null;
            var baseline = history.IsDirty ? history.Snapshot.Labels : history.Snapshot.PreviousLabels;
            bool prepareGrid = IsCanonicalLocalRegion(regionInput) && IsCanonicalGridCamera;
            double gridNear = Tools.NearFraction, gridFar = Tools.FarFraction;
            var gridToken = gridLifetime.Token;
            var matches = selectedLabels;
            var mode = through ? PointCloudDepthMode.Through : PointCloudDepthMode.Front;
            bool polygon = lasso;
            double scale = dpi;
            int count = SelectedCount;
            try
            {
                await worker.WaitAsync(token);
                try
                {
                    // Build privately. Cancellation must not publish a selection without its matching image.
                    var result = await Task.Run(() =>
                    {
                        var view = existing ?? project(token);
                        var next = new PointCloudSelection(source);
                        next.TrySetFrame(view);
                        var changes = diff?.Changes;
                        var displayed = PointCloudLabelHistory.DisplayedLabels(labels, changes, baseline, token);
                        var preparedGrid = prepareGrid ? PrepareGridView(view, gridNear, gridFar, labels, baseline,
                            changes != null, displayed, hidden, gridToken, token) : null;
                        if (changes == null && changedIds is { Length: > 0 }
                            && cachedLabelRows != null && ReferenceEquals(cachedLabelRows.Labels, priorLabels)
                            && !ReferenceEquals(labels, priorLabels))
                            cachedLabelRows = cachedLabelRows.WithChanges(labels, changedIds, token);
                        if (stroke != null)
                        {
                            var pick = polygon ? PointCloudPick.Lasso(view, stroke, mode, token)
                                : PointCloudPick.Brush(view, stroke, BrushRadius * scale, mode, token);
                            count = 0;
                            bool Include(int row)
                            {
                                if (hidden.Count > 0 && displayed.TryGetValue(source.GetPointId(row).Value, out string name)
                                    && hidden.Contains(name)) return false;
                                count++;
                                return true;
                            }
                            if (!next.TryApply(pick, next.Revision, Include)) throw new InvalidOperationException();
                            matches = new Dictionary<string, int>();
                            if (labels.Count > 0)
                            {
                                foreach (int row in pick.Rows)
                                {
                                    token.ThrowIfCancellationRequested();
                                    if (next.IsSelected(row) && labels.TryGetValue(source.GetPointId(row).Value, out string label))
                                        matches[label] = matches.GetValueOrDefault(label) + 1;
                                }
                            }
                        }
                        else if (count > 0 && !next.TryCopySelection(previous))
                            throw new InvalidOperationException();
                        // Prepare large selections once on the worker, not on the first camera movement.
                        if (motionRows != null && count >= PointCloudSelection.MotionThreshold && changes == null && !growing)
                            next.IncludeSelectedRows(DisplayRows(displayed, token)?.MotionRows ?? motionRows, token, spatialKeys);
                        var preview = CalculateGrowth(view, clicks, scale, radius, hops, valid, displayed, hidden, model,
                            previousGrowth, regionInput, comparisonMode, token);
                        var region = previousImage == null ? Int32Rect.Empty : EditBounds(view, previous, changedIds, scale, token);
                        var plain = Render(view, next, scale, displayed, changes, hidden, GrowResult.Empty.Ids, token,
                            previousImage, region);
                        var localIds = preview.Local?.Candidate?.Result.Ids ?? GrowResult.Empty.Ids;
                        int effectiveMode = comparisonMode == 2 && (preview.Ids.Count == 0 || localIds.Count == 0)
                            ? 0 : comparisonMode;
                        var ids = effectiveMode == 1 ? localIds : preview.Ids;
                        var image = ids.Count == 0 ? plain : Render(view, next, scale, displayed, changes, hidden,
                            ids, token, difference: effectiveMode == 2 ? localIds : null);
                        return (view, next, plain, image, preview, effectiveMode, preparedGrid);
                    }, token);
                    if (token.IsCancellationRequested || request != pending || disposed) return;
                    if (stroke != null) Tools.ClearBox();
                    frame = result.view;
                    if (result.preparedGrid != null)
                    {
                        gridView = result.preparedGrid;
                        gridFrame = frame;
                    }
                    selection = result.next;
                    growth = result.preview;
                    if (model != null) pointSamCache = growth;
                    SetProperty(ref localComparisonModeIndex, result.effectiveMode, nameof(LocalComparisonModeIndex));
                    baseImage = result.plain;
                    if (motionRows != null && plainView && count == 0 && labels.Count == 0
                        && (long)frame.Width * frame.Height <= 2 * 1024 * 1024)
                        unmarkedImage = result.plain;
                    plainImageLabels = plainView ? labels : null;
                    Image = result.image;
                    selectedLabels = matches;
                    SelectedCount = count;
                    OnPropertyChanged(nameof(SelectedCount));
                    OnPropertyChanged(nameof(CountText));
                    FrameChanged?.Invoke();
                }
                finally { worker.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (ArgumentException error) when (polygon && stroke != null && error.ParamName == "vertices")
            {
                if (!disposed && pending == request && !token.IsCancellationRequested)
                    SetInvalidLasso(true);
            }
            finally
            {
                if (pending == request)
                {
                    pending = null;
                    GrowNotify();
                }
            }
        }

        private GridView PrepareGridView(PointCloudViewFrame view, double near, double far,
            IReadOnlyDictionary<uint, string> labels, IReadOnlyDictionary<uint, string> baseline, bool showChanges,
            IReadOnlyDictionary<uint, string> displayed, HashSet<string> hidden, CancellationToken lifetime, CancellationToken token)
        {
            // Immutable source topology outlives a superseded camera or inference request.
            if (!gridTopologyExamined)
            {
                gridTopology = PointCloudGrid.Create(source, center, lifetime);
                gridTopologyExamined = true;
            }
            if (gridTopology == null || (hidden.Count == 0 && near == 0 && far == 1))
                return new GridView(gridTopology, gridTopology?.All);
            if (gridFilter != null && gridFilter.Near == near && gridFilter.Far == far
                && ReferenceEquals(gridFilter.Labels, labels) && ReferenceEquals(gridFilter.Baseline, baseline)
                && gridFilter.ShowChanges == showChanges && gridFilter.Hidden.SetEquals(hidden))
                return gridFilter.View;
            var coverage = gridTopology.Filter(row => view.WithinDepth(row) &&
                (!displayed.TryGetValue(source.GetPointId(row).Value, out string name) || !hidden.Contains(name)), token);
            var result = new GridView(gridTopology, coverage);
            gridFilter = new GridFilter(near, far, labels, baseline, showChanges, hidden, result);
            return result;
        }

        private int HeightColor(int row)
        {
            if (zSpan == 0) return unchecked((int)0xff9aa6b6);
            // Only the serialized rendering worker writes this cache. All height colors are opaque.
            if (heightColors != null && heightColors[row] != 0) return heightColors[row];
            double t = (source.GetPosition(row).Z - zMin) / zSpan * 2;
            int Channel(int low, int mid, int high) => (int)Math.Round(t <= 1 ? low + t * (mid - low)
                : mid + (t - 1) * (high - mid), MidpointRounding.AwayFromZero);
            int color = unchecked((int)0xff000000) | (Channel(23, 37, 169) << 16) | (Channel(91, 188, 228) << 8) | Channel(189, 177, 248);
            if (heightColors != null) heightColors[row] = color;
            return color;
        }

        // Include the former highlight footprint as well as the edited labels. A removal
        // can expose an ordinary point or another class behind it, so replay all layers.
        private Int32Rect EditBounds(PointCloudViewFrame view, PointCloudSelection oldSelection,
            uint[] changedIds, double dpiScale, CancellationToken token)
        {
            int left = view.Width, top = view.Height, right = -1, bottom = -1;
            void Include(int row)
            {
                if (!view.TryGetDisplayPixel(row, out int x, out int y, out _)) return;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = Math.Max(bottom, y);
            }

            foreach (uint id in changedIds) Include(source.GetRowById(id));
            foreach (int row in oldSelection.SelectedRows(token)) Include(row);
            if (right < left) return Int32Rect.Empty;
            int pad = (int)Math.Round(2.5 * dpiScale, MidpointRounding.AwayFromZero);
            left = Math.Max(0, left - pad);
            top = Math.Max(0, top - pad);
            right = Math.Min(view.Width - 1, right + pad);
            bottom = Math.Min(view.Height - 1, bottom + pad);
            return new Int32Rect(left, top, right - left + 1, bottom - top + 1);
        }

        private BitmapSource Render(PointCloudViewFrame view, PointCloudSelection state, double dpiScale,
            IReadOnlyDictionary<uint, string> labels, IReadOnlyDictionary<uint, PointCloudLabelChange> changes,
            HashSet<string> hidden, HashSet<uint> preview, CancellationToken token,
            BitmapSource previousImage = null, Int32Rect region = default, HashSet<uint> difference = null)
        {
            int w = view.Width, h = view.Height;
            var pixels = new int[checked(w * h)];
            (int, int, int, int)? bounds = null;
            if (previousImage != null && !region.IsEmpty && (long)region.Width * region.Height < pixels.Length / 2)
            {
                previousImage.CopyPixels(pixels, w * 4, 0);
                for (int y = region.Y; y < region.Y + region.Height; y++)
                    Array.Clear(pixels, y * w + region.X, region.Width);
                int pad = (int)Math.Round(1.5 * dpiScale, MidpointRounding.AwayFromZero);
                bounds = (region.X - pad, region.Y - pad, region.X + region.Width + pad, region.Y + region.Height + pad);
            }
            else region = Int32Rect.Empty;
            var points = state.GetDisplayPoints(token, labels, DisplayRows(labels, token), bounds);
            DrawPixels(pixels, w, h, points, dpiScale, labels, changes, hidden, preview, token, region, difference);
            var bitmap = BitmapSource.Create(w, h, 96 * dpiScale, 96 * dpiScale, PixelFormats.Bgra32, null, pixels, w * 4);
            bitmap.Freeze();
            return bitmap;
        }

        private void DrawPixels(int[] pixels, int w, int h, IEnumerable<PointCloudDisplayPoint> points,
            double dpiScale, IReadOnlyDictionary<uint, string> labels, IReadOnlyDictionary<uint, PointCloudLabelChange> changes,
            HashSet<string> hidden, HashSet<uint> preview, CancellationToken token, Int32Rect region = default,
            HashSet<uint> difference = null)
        {
            int left = region.X, top = region.Y;
            int right = region.IsEmpty ? w : left + region.Width;
            int bottom = region.IsEmpty ? h : top + region.Height;
            int ordinaryRadius = (int)Math.Round(1.5 * dpiScale, MidpointRounding.AwayFromZero);
            int selectedRadius = (int)Math.Round(2.5 * dpiScale, MidpointRounding.AwayFromZero);

            var index = cachedLabelRows;
            foreach (var point in points)
            {
                string name = null;
                if (point.Labeled || (point.Selected && hidden is { Count: > 0 }))
                {
                    if (index != null) name = index.LabelAt(point.OriginalRow);
                    else labels.TryGetValue(source.GetPointId(point.OriginalRow).Value, out name);
                    if (name != null && hidden is { Count: > 0 } && hidden.Contains(name)) continue;
                }
                int radius = point.Selected ? selectedRadius : ordinaryRadius;
                int color;
                if (point.Selected)
                    color = unchecked((int)0xfff6c76d);
                else if (point.Labeled)
                {
                    color = changes != null && changes.TryGetValue(source.GetPointId(point.OriginalRow).Value, out var change) ? change switch
                    {
                        PointCloudLabelChange.Added => unchecked((int)0xff41d486),
                        PointCloudLabelChange.Removed => unchecked((int)0xffff9054),
                        PointCloudLabelChange.Reclassified => unchecked((int)0xffb997ff),
                        _ => colors[name]
                    } : colors[name];
                }
                else
                    color = HeightColor(point.OriginalRow);
                if (difference != null)
                {
                    uint id = source.GetPointId(point.OriginalRow).Value;
                    bool full = preview.Contains(id), local = difference.Contains(id);
                    if (full) color = local ? unchecked((int)0xff41d486) : unchecked((int)0xffff9054);
                    else if (local) color = unchecked((int)0xffb997ff);
                }
                else if (preview.Count > 0 && preview.Contains(source.GetPointId(point.OriginalRow).Value))
                    color = unchecked((int)0xff52dfca);
                // Radius 2 covers every pixel of the 3x3 footprint. Preserve row order and edge clipping.
                if (radius == 2 && point.X > left && point.X < right - 1 && point.Y > top && point.Y < bottom - 1)
                {
                    int i = point.Y * w + point.X;
                    pixels[i - w - 1] = pixels[i - w] = pixels[i - w + 1] = color;
                    pixels[i - 1] = pixels[i] = pixels[i + 1] = color;
                    pixels[i + w - 1] = pixels[i + w] = pixels[i + w + 1] = color;
                    continue;
                }
                for (int dy = 1 - radius; dy < radius; dy++)
                {
                    int y = point.Y + dy;
                    if (y < top || y >= bottom) continue;
                    for (int dx = 1 - radius; dx < radius; dx++)
                    {
                        int x = point.X + dx;
                        if (x >= left && x < right && dx * dx + dy * dy < radius * radius)
                            pixels[y * w + x] = color;
                    }
                }
            }
            token.ThrowIfCancellationRequested();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            gridLifetime.Cancel();
            gridLifetime.Dispose();
            CancelAdd();
            growth = GrowResult.Empty;
            growClicks.Clear();
            baseImage = null;
            unmarkedImage = null;
            plainImageLabels = null;
            motionFront = motionBack = null;
            Tools.ClearBox();
            motionWake = null;
            queuedMotion = null;
            pending?.Cancel();
            ReleasePointSam();
            button = null;
            path.Clear();
            Image = null;
            selection = null;
            frame = null;
        }
    }
}
