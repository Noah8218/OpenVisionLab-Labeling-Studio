using MvcVisionSystem._1._Core;
using OpenVisionLab;
using OpenVisionLab.Mvvm;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using DrawingSize = System.Drawing.Size;
using Point2d = OpenCvSharp.Point2d;

namespace MvcVisionSystem
{
    public sealed record ImageShapeClass(int Index, string Name);

    public sealed class ImageShapeItem
    {
        internal ImageShapeItem(int number, string className, OrientedBoxAnnotation box, LandmarkAnnotation landmark)
        {
            Number = number;
            ClassName = className;
            Box = box;
            Landmark = landmark;
        }

        internal int Number { get; }
        public OrientedBoxAnnotation Box { get; }
        public LandmarkAnnotation Landmark { get; }
        public string Id => Box?.Id ?? Landmark.Id;
        public int ClassIndex => Box?.ClassIndex ?? Landmark.ClassIndex;
        public int ToolIndex => Box != null ? 1 : (int)Landmark.Kind + 1;
        public string ClassName { get; }
        public string KindText => OpenVisionLanguageService.T(ToolIndex switch
        {
            1 => "WpfImageShape.OBB",
            2 => "WpfImageShape.Keypoints",
            3 => "WpfImageShape.Diameter",
            4 => "WpfImageShape.Direction",
            _ => "WpfImageShape.Polyline"
        });
        public string Name => $"#{Number} {KindText} · {ClassName}";

        internal bool SameAs(ImageShapeItem other) => ReferenceEquals(this, other)
            || (other != null && Id == other.Id && ClassIndex == other.ClassIndex && ToolIndex == other.ToolIndex
                && (Box != null ? Box == other.Box : Landmark.Points.SequenceEqual(other.Landmark.Points)));
    }

    /// <summary>One image and its sidecar. All edit snapshots are in unscaled source pixels.</summary>
    public sealed class ImageShapeSession : WpfObservableViewModel, IDisposable
    {
        private enum Gesture { None, Pan, DrawBox, MoveBox, ResizeBox, RotateBox, MovePoint }
        private sealed record State(IReadOnlyList<ImageShapeItem> Items, int Index, int Point, int ClassIndex);

        private readonly Stack<State> undo = new();
        private readonly Stack<State> redo = new();
        private readonly List<Point> draft = new();
        private readonly CancellationTokenSource lifetime = new();
        private IReadOnlyList<ImageShapeItem> baseline;
        private ImageShapeItem selected, propertyPreview;
        private Size viewport;
        private Point start, panOrigin;
        private Gesture gesture;
        private int corner, tool, classIndex, pointIndex = -1, visibility;
        private bool fit = true, refreshing, saveFailed, disposed;
        private string x = "", y = "", width = "", height = "", angle = "";

        private ImageShapeSession(ImageShapeSnapshot snapshot, BitmapSource image)
        {
            Snapshot = snapshot;
            Image = image;
            Classes = Array.AsReadOnly(snapshot.Classes.Select((c, i) => (c, i)).Where(pair => !pair.c.IsArchived)
                .Select(pair => new ImageShapeClass(pair.i, pair.c.Name)).ToArray());
            classIndex = Classes.FirstOrDefault()?.Index ?? -1;
            var rows = new List<ImageShapeItem>();
            foreach (var box in snapshot.Boxes)
                rows.Add(Item(rows.Count + 1, box, null));
            foreach (var mark in snapshot.Landmarks)
                rows.Add(Item(rows.Count + 1, null, mark));
            Items = baseline = rows.AsReadOnly();
            DraftPoints = draft.AsReadOnly();
            FitCommand = new RelayCommand(Fit, () => CanEdit && !IsDragging);
            UndoCommand = new RelayCommand(() => Replay(undo, redo), () => CanChangeObject && undo.Count > 0);
            RedoCommand = new RelayCommand(() => Replay(redo, undo), () => CanChangeObject && redo.Count > 0);
            DeleteCommand = new RelayCommand(Delete, () => CanChangeObject && HasSelection);
            FinishCommand = new RelayCommand(() => Finish(), () => CanFinish);
            ApplyCommand = new RelayCommand(() => CommitProperties(), () => CanEdit && IsPropertyDraft && ValidProperties);
        }

        public event Action FrameChanged;

        internal ImageShapeSnapshot Snapshot { get; private set; }
        public string ImagePath => Snapshot.ImagePath;
        public string ImageSha256 => Snapshot.ImageSha256;
        public BitmapSource Image { get; }
        public IReadOnlyList<ImageShapeClass> Classes { get; }
        public IReadOnlyList<ImageShapeItem> Items { get; private set; }
        public IReadOnlyList<string> PointNames { get; private set; } = Array.Empty<string>();
        public double Scale { get; private set; } = 1;
        public Point Offset { get; private set; }
        public string ZoomText => $"{Math.Round(Scale * 100):0}%";
        public bool IsDirty { get; private set; }
        public bool IsSaving { get; private set; }
        public bool IsDragging => gesture != Gesture.None;
        public bool IsPropertyDraft { get; private set; }
        public bool ValidProperties { get; private set; } = true;
        public bool HasDraft => IsPropertyDraft || draft.Count != 0 || gesture is not (Gesture.Pan or Gesture.None);
        public bool HasSelection => selected != null;
        public bool IsBox => selected?.Box != null;
        public bool IsLandmark => selected?.Landmark != null;
        public bool CanEdit => !disposed && !IsSaving;
        public bool CanSave => CanChangeObject && IsDirty;
        public bool CanChangeTool => CanEdit && !IsDragging && !IsPropertyDraft;
        public bool CanChangeObject => CanChangeTool && draft.Count == 0;
        public bool CanChangePoint => CanChangeObject && IsLandmark;
        public bool CanSelectClass => CanEdit && !IsDragging && draft.Count == 0 && Classes.Count > 0;
        public bool CanCreate => CanChangeTool && classIndex >= 0;
        public bool CanEditCoordinates => CanEdit && !IsDragging && (IsBox || IsLandmark && visibility != 2);
        public bool CanFinish => CanCreate && (tool == 2 && draft.Count > 0 || tool == 5 && draft.Count >= 2);
        public string RevisionText => IsSaving ? OpenVisionLanguageService.T("WpfC3D.Saving")
            : saveFailed ? OpenVisionLanguageService.T("WpfC3D.SaveFailed")
            : $"Rev. {Snapshot.Revision}{(IsDirty || HasDraft ? " *" : "")}";

        public string MeasurementText => selected?.Landmark?.Kind switch
        {
            LandmarkAnnotationKind.Diameter => Measurement(selected.Landmark.DiameterPixels, " px"),
            LandmarkAnnotationKind.DirectedLine => Measurement(selected.Landmark.DirectionDegrees, "°"),
            _ => string.Empty
        };

        public int ToolIndex
        {
            get => tool;
            set
            {
                if (refreshing || value == tool || value is < 0 or > 5 || !CanChangeTool || value != 0 && !CanCreate) return;
                tool = value;
                ClearGesture();
                BindSelection(null);
            }
        }

        public int ClassIndex
        {
            get => classIndex;
            set
            {
                if (refreshing || !CanSelectClass || !Classes.Any(c => c.Index == value) || !SetProperty(ref classIndex, value)) return;
                if (selected != null) CheckProperties();
            }
        }

        public ImageShapeItem SelectedItem
        {
            get => selected;
            set
            {
                if (refreshing || !CanChangeObject || ReferenceEquals(value, selected) || value != null && !Items.Contains(value)) return;
                if (value != null) tool = 0;
                BindSelection(value);
            }
        }

        public int SelectedPointIndex
        {
            get => pointIndex;
            set
            {
                if (!refreshing && CanChangePoint && pointIndex != value && (uint)value < (uint)PointNames.Count)
                    BindSelection(selected, value);
            }
        }

        public int VisibilityIndex
        {
            get => visibility;
            set
            {
                if (refreshing || !IsLandmark || !CanEdit || IsDragging || value is < 0 or > 2 || value == visibility) return;
                visibility = value;
                if (value == 2)
                    x = y = string.Empty;
                else if (x == "" && y == "" && selected.Landmark.Points[pointIndex].Position is Point2d position)
                {
                    x = Number(position.X);
                    y = Number(position.Y);
                }
                OnPropertyChanged();
                OnPropertyChanged(nameof(XText));
                OnPropertyChanged(nameof(YText));
                CheckProperties();
            }
        }

        public string XText { get => x; set => Edit(ref x, value); }
        public string YText { get => y; set => Edit(ref y, value); }
        public string WidthText { get => width; set => Edit(ref width, value); }
        public string HeightText { get => height; set => Edit(ref height, value); }
        public string AngleText { get => angle; set => Edit(ref angle, value); }

        internal IReadOnlyList<Point> DraftPoints { get; }
        internal Point? HoverPoint { get; private set; }
        internal ImageShapeItem PreviewItem { get; private set; }
        internal Point? RotationHandle
        {
            get
            {
                var box = (PreviewItem ?? selected)?.Box;
                if (box == null) return null;
                var (sin, cos) = Math.SinCos(box.AngleDegrees * Math.PI / 180);
                double distance = box.ShortSide / 2 + 24 / Scale;
                return new Point(box.Center.X + sin * distance, box.Center.Y - cos * distance);
            }
        }

        public RelayCommand FitCommand { get; }
        public RelayCommand UndoCommand { get; }
        public RelayCommand RedoCommand { get; }
        public RelayCommand DeleteCommand { get; }
        public RelayCommand FinishCommand { get; }
        public RelayCommand ApplyCommand { get; }

        internal static ImageShapeSession Load(string imagePath, DrawingSize imageSize,
            IReadOnlyList<(string Name, bool IsArchived)> classes, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            string path = Path.GetFullPath(imagePath);
            using var file = File.OpenRead(path);
            var options = BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreImageCache;
            try
            {
                // Keep this same source pinned across header, sidecar and full-resolution image reads.
                BitmapDecoder decoder = Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".bmp" => new BmpBitmapDecoder(file, options, BitmapCacheOption.None),
                    ".jpg" or ".jpeg" => new JpegBitmapDecoder(file, options, BitmapCacheOption.None),
                    ".png" => new PngBitmapDecoder(file, options, BitmapCacheOption.None),
                    ".tif" or ".tiff" => new TiffBitmapDecoder(file, options, BitmapCacheOption.None),
                    _ => throw new InvalidDataException("Unsupported shape image type.")
                };
                if (decoder.Frames.Count != 1 || decoder.Frames[0].PixelWidth != imageSize.Width || decoder.Frames[0].PixelHeight != imageSize.Height)
                    throw new InvalidDataException("A single image matching the active pixel dimensions is required.");
                var snapshot = ImageShapeStore.Load(path, imageSize, classes, token);
                BitmapSource image = new CachedBitmap(decoder.Frames[0], options, BitmapCacheOption.OnLoad);
                image.Freeze();
                token.ThrowIfCancellationRequested();
                return new ImageShapeSession(snapshot, image);
            }
            catch (Exception error) when (error is FileFormatException or NotSupportedException or System.Runtime.InteropServices.COMException)
            {
                throw new InvalidDataException("Image shape data could not be decoded.", error);
            }
        }

        internal async Task SaveAsync(Func<bool> canCommit)
        {
            ArgumentNullException.ThrowIfNull(canCommit);
            if (!CanSave) return;
            var previous = Snapshot;
            var items = Items;
            var token = lifetime.Token;
            IsSaving = true;
            NotifyState();
            try
            {
                var saved = await Task.Run(() => ImageShapeStore.Save(previous,
                    items.Where(item => item.Box != null).Select(item => item.Box).ToArray(),
                    items.Where(item => item.Landmark != null).Select(item => item.Landmark).ToArray(), canCommit, token), token);
                Snapshot = saved;
                baseline = items;
                saveFailed = IsDirty = false;
            }
            catch
            {
                saveFailed = true;
                throw;
            }
            finally
            {
                IsSaving = false;
                if (!disposed) NotifyState();
            }
        }

        private ImageShapeItem Item(int number, OrientedBoxAnnotation box, LandmarkAnnotation landmark) =>
            new(number, Snapshot.Classes[box?.ClassIndex ?? landmark.ClassIndex].Name, box, landmark);

        private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
        private static string Measurement(double? value, string unit) =>
            value.HasValue ? value.Value.ToString("0.###", CultureInfo.InvariantCulture) + unit : "—";

        private void BindSelection(ImageShapeItem item, int point = 0, bool itemsChanged = false)
        {
            refreshing = true;
            try
            {
                selected = item;
                if (item != null) classIndex = item.ClassIndex;
                x = y = width = height = angle = string.Empty;
                visibility = 0;
                pointIndex = -1;
                PointNames = Array.Empty<string>();
                if (item?.Box is { } box)
                {
                    x = Number(box.Center.X);
                    y = Number(box.Center.Y);
                    width = Number(box.LongSide);
                    height = Number(box.ShortSide);
                    angle = Number(box.AngleDegrees);
                }
                else if (item?.Landmark is { } landmark)
                {
                    pointIndex = Math.Clamp(point, 0, landmark.Points.Count - 1);
                    var mark = landmark.Points[pointIndex];
                    visibility = (int)mark.Visibility - 1;
                    if (mark.Position is Point2d position)
                    {
                        x = Number(position.X);
                        y = Number(position.Y);
                    }
                    PointNames = Array.AsReadOnly(Enumerable.Range(1, landmark.Points.Count).Select(i => $"#{i}").ToArray());
                }
                propertyPreview = null;
                ValidProperties = true;
                IsPropertyDraft = false;
                if (itemsChanged) OnPropertyChanged(nameof(Items));
                OnPropertyChanged(nameof(ToolIndex));
                OnPropertyChanged(nameof(SelectedItem));
                OnPropertyChanged(nameof(ClassIndex));
                OnPropertyChanged(nameof(PointNames));
                OnPropertyChanged(nameof(SelectedPointIndex));
                OnPropertyChanged(nameof(VisibilityIndex));
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(IsBox));
                OnPropertyChanged(nameof(IsLandmark));
                OnPropertyChanged(nameof(MeasurementText));
                OnPropertyChanged(nameof(XText));
                OnPropertyChanged(nameof(YText));
                OnPropertyChanged(nameof(WidthText));
                OnPropertyChanged(nameof(HeightText));
                OnPropertyChanged(nameof(AngleText));
            }
            finally { refreshing = false; }
            NotifyState();
        }

        private void Edit(ref string field, string value, [CallerMemberName] string name = null)
        {
            if (!CanEdit || refreshing || IsDragging || !HasSelection) return;
            bool coordinate = name is nameof(XText) or nameof(YText);
            if (coordinate ? !CanEditCoordinates : !IsBox) return;
            if (SetProperty(ref field, value ?? "", name)) CheckProperties();
        }

        private void CheckProperties()
        {
            propertyPreview = null;
            try { propertyPreview = ReadProperties(); }
            catch (ArgumentException) { /* Out-of-frame or invalid geometry remains an uncommitted edit. */ }
            ValidProperties = propertyPreview != null;
            IsPropertyDraft = !selected.SameAs(propertyPreview);
            NotifyState();
        }

        private ImageShapeItem ReadProperties()
        {
            // The panel shows three decimal places. Do not round untouched coordinates on an unrelated edit.
            static bool Read(string text, double? original, out double value)
            {
                if (original.HasValue && text == Number(original.Value))
                {
                    value = original.Value;
                    return true;
                }
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
            }

            var current = selected.Box?.Center ?? selected.Landmark?.Points[pointIndex].Position;
            Point2d? position = null;
            if (!string.IsNullOrWhiteSpace(x) || !string.IsNullOrWhiteSpace(y))
            {
                if (!Read(x, current?.X, out double px) || !Read(y, current?.Y, out double py)) return null;
                position = new Point2d(px, py);
            }
            if (IsBox)
            {
                if (!position.HasValue || !Read(width, selected.Box.LongSide, out double w)
                    || !Read(height, selected.Box.ShortSide, out double h) || !Read(angle, selected.Box.AngleDegrees, out double degrees))
                    return null;
                var box = OrientedBoxAnnotation.Create(selected.Id, classIndex, position.Value, w, h, degrees, Snapshot.ImageSize);
                return Item(selected.Number, box, null);
            }

            var original = selected.Landmark;
            var points = original.Points.ToArray();
            points[pointIndex] = points[pointIndex] with { Visibility = (LandmarkVisibility)(visibility + 1), Position = position };
            if (CoincidentEnds(original.Kind, points)) return null;
            var landmark = LandmarkAnnotation.Create(original.Id, classIndex, original.Kind, original.ImageSize, points);
            return Item(selected.Number, null, landmark);
        }

        private static bool CoincidentEnds(LandmarkAnnotationKind kind, IReadOnlyList<LandmarkPoint> points) =>
            kind is LandmarkAnnotationKind.Diameter or LandmarkAnnotationKind.DirectedLine
            && points[0].Position.HasValue && points[0].Position.Equals(points[1].Position);

        internal bool CommitProperties()
        {
            if (!CanEdit || !HasSelection || IsDragging || !ValidProperties) return false;
            if (IsPropertyDraft)
                Commit(propertyPreview);
            else
                BindSelection(selected, pointIndex);
            return true;
        }

        private State Current() => new(Items, selected?.Number - 1 ?? -1, pointIndex, classIndex);

        private void Commit(ImageShapeItem item, bool create = false)
        {
            if (!create && selected.SameAs(item))
            {
                ClearGesture();
                BindSelection(selected, pointIndex);
                return;
            }

            var rows = Items.ToList();
            int index;
            if (create)
            {
                // Retain the same order as the persisted box and landmark arrays.
                index = item.Box == null ? rows.Count : rows.TakeWhile(r => r.Box != null).Count();
                rows.Insert(index, item);
            }
            else
            {
                index = selected.Number - 1;
                if (item == null) rows.RemoveAt(index);
                else rows[index] = item;
            }
            for (int i = index; i < rows.Count; i++)
                if (rows[i].Number != i + 1) rows[i] = Item(i + 1, rows[i].Box, rows[i].Landmark);

            undo.Push(Current());
            redo.Clear();
            Restore(new State(rows.AsReadOnly(), item == null ? -1 : index, create ? 0 : pointIndex, classIndex));
        }

        private void Delete()
        {
            if (CanChangeObject && HasSelection) Commit(null);
        }

        private void Replay(Stack<State> from, Stack<State> to)
        {
            if (!CanChangeObject || !from.TryPop(out var next)) return;
            to.Push(Current());
            Restore(next);
        }

        private void Restore(State state)
        {
            ClearGesture();
            tool = 0;
            Items = state.Items;
            classIndex = state.ClassIndex;
            IsDirty = Items.Count != baseline.Count || Items.Where((item, i) => !item.SameAs(baseline[i])).Any();
            saveFailed = false;
            BindSelection(state.Index < 0 ? null : Items[state.Index], state.Point, true);
        }

        private void NotifyState()
        {
            OnPropertyChanged(nameof(IsDirty));
            OnPropertyChanged(nameof(IsSaving));
            OnPropertyChanged(nameof(IsDragging));
            OnPropertyChanged(nameof(IsPropertyDraft));
            OnPropertyChanged(nameof(ValidProperties));
            OnPropertyChanged(nameof(HasDraft));
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanSave));
            OnPropertyChanged(nameof(CanChangeTool));
            OnPropertyChanged(nameof(CanChangeObject));
            OnPropertyChanged(nameof(CanChangePoint));
            OnPropertyChanged(nameof(CanSelectClass));
            OnPropertyChanged(nameof(CanCreate));
            OnPropertyChanged(nameof(CanEditCoordinates));
            OnPropertyChanged(nameof(CanFinish));
            OnPropertyChanged(nameof(RevisionText));
            CommandManager.InvalidateRequerySuggested();
            FrameChanged?.Invoke();
        }

        internal Point ToScreen(Point p) => new(Offset.X + p.X * Scale, Offset.Y + p.Y * Scale);
        internal Point ToImage(Point p) => new((p.X - Offset.X) / Scale, (p.Y - Offset.Y) / Scale);

        internal void Resize(double width, double height)
        {
            if (disposed || !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return;
            var next = new Size(width, height);
            if (viewport == next) return;
            if (IsDragging) Cancel();
            var shift = new Vector((width - viewport.Width) / 2, (height - viewport.Height) / 2);
            viewport = next;
            if (fit) Fit();
            else Transform(Scale, Offset + shift);
        }

        private double FitScale() => Math.Min(Math.Max(1, viewport.Width - 16) / Image.PixelWidth,
            Math.Max(1, viewport.Height - 16) / Image.PixelHeight);

        private void Fit()
        {
            if (disposed || IsDragging || viewport.Width <= 0 || viewport.Height <= 0) return;
            fit = true;
            double scale = FitScale();
            Transform(scale, new Point((viewport.Width - Image.PixelWidth * scale) / 2,
                (viewport.Height - Image.PixelHeight * scale) / 2));
        }

        internal void Zoom(Point p, int delta)
        {
            if (!CanEdit || IsDragging || !Finite(p) || delta == 0) return;
            double step = Math.Pow(1.2, delta / 120d);
            double scale = Math.Clamp(Scale * step, FitScale() / 16, Math.Max(64, FitScale() * 16));
            fit = false;
            Transform(scale, p - (p - Offset) * (scale / Scale));
        }

        private void Transform(double scale, Point offset)
        {
            Scale = scale;
            Offset = offset;
            OnPropertyChanged(nameof(Scale));
            OnPropertyChanged(nameof(Offset));
            OnPropertyChanged(nameof(ZoomText));
            FrameChanged?.Invoke();
        }

        private static Point At(Point2d p) => new(p.X, p.Y);
        private static bool Finite(Point p) => double.IsFinite(p.X) && double.IsFinite(p.Y);
        private bool Inside(Point p) => p.X >= 0 && p.X < Image.PixelWidth && p.Y >= 0 && p.Y < Image.PixelHeight;
        private bool InsideEdge(Point p) => p.X >= 0 && p.X <= Image.PixelWidth && p.Y >= 0 && p.Y <= Image.PixelHeight;
        private bool Near(Point p, Point q) => (p - q).Length * Scale <= 6;

        internal bool Begin(Point p, MouseButton button, int clickCount = 1)
        {
            if (!CanEdit || IsDragging || !Finite(p)) return false;
            if (button == MouseButton.Middle)
            {
                start = p;
                panOrigin = Offset;
                gesture = Gesture.Pan;
            }
            else
            {
                if (button != MouseButton.Left || IsPropertyDraft) return false;
                start = ToImage(p);
                if (tool == 0)
                {
                    gesture = BeginSelection(start);
                    if (gesture == Gesture.None) return false;
                }
                else if (tool == 1)
                {
                    if (!CanCreate || !InsideEdge(start)) return false;
                    draft.Add(start);
                    HoverPoint = start;
                    gesture = Gesture.DrawBox;
                }
                else
                {
                    if (CanCreate && Inside(start)) AddPoint(start, clickCount);
                    return false;
                }
            }
            NotifyState();
            return true;
        }

        private void AddPoint(Point p, int clickCount)
        {
            if (draft.Count == 0 || draft[^1] != p) draft.Add(p);
            HoverPoint = p;
            if (((tool is 3 or 4) && draft.Count == 2) || (clickCount >= 2 && CanFinish))
                CreateLandmark();
            else
                NotifyState();
        }

        internal bool Finish()
        {
            if (!CanFinish) return false;
            CreateLandmark();
            return true;
        }

        private void CreateLandmark()
        {
            var kind = (LandmarkAnnotationKind)(tool - 1);
            var points = draft.Select((p, i) => new LandmarkPoint($"p{i + 1}", kind switch
            {
                LandmarkAnnotationKind.Keypoints => "keypoint",
                LandmarkAnnotationKind.Polyline => "vertex",
                _ => i == 0 ? "start" : "end"
            }, LandmarkVisibility.Visible, new Point2d(p.X, p.Y)));
            var mark = LandmarkAnnotation.Create(Guid.NewGuid().ToString("N"), classIndex, kind, Snapshot.ImageSize, points);
            Commit(Item(Items.Count + 1, null, mark), true);
        }

        private Gesture BeginSelection(Point p)
        {
            if (RotationHandle is Point rotate && Near(rotate, p))
                return Gesture.RotateBox;
            if (IsBox)
            {
                var corners = selected.Box.GetCorners();
                for (int i = 0; i < corners.Count; i++)
                    if (Near(At(corners[i]), p))
                    {
                        corner = i;
                        return Gesture.ResizeBox;
                    }
            }

            for (int i = Items.Count - 1; i >= 0; i--)
            {
                var item = Items[i];
                if (item.Box is { } box)
                {
                    var local = ToAxes(p - At(box.Center), box.AngleDegrees);
                    if (Math.Abs(local.X) > box.LongSide / 2 || Math.Abs(local.Y) > box.ShortSide / 2) continue;
                    BindSelection(item);
                    return Gesture.MoveBox;
                }
                var points = item.Landmark.Points;
                for (int j = 0; j < points.Count; j++)
                    if (points[j].Position is Point2d mark && Near(At(mark), p))
                    {
                        BindSelection(item, j);
                        return Gesture.MovePoint;
                    }
                if (item.Landmark.Kind == LandmarkAnnotationKind.Keypoints) continue;
                for (int j = 1; j < points.Count; j++)
                {
                    if (points[j - 1].Position is not Point2d first || points[j].Position is not Point2d second) continue;
                    Point a = At(first), b = At(second);
                    Vector segment = b - a;
                    double t = segment.LengthSquared == 0 ? 0 : Math.Clamp(Vector.Multiply(p - a, segment) / segment.LengthSquared, 0, 1);
                    bool circle = item.Landmark.Kind == LandmarkAnnotationKind.Diameter
                        && Math.Abs((p - (a + segment / 2)).Length - segment.Length / 2) * Scale <= 6;
                    if (!circle && !Near(p, a + segment * t)) continue;
                    BindSelection(item, j - 1);
                    return Gesture.None;
                }
            }
            BindSelection(null);
            return Gesture.None;
        }

        private static Vector ToAxes(Vector delta, double angleDegrees)
        {
            var (sin, cos) = Math.SinCos(angleDegrees * Math.PI / 180);
            return new Vector(delta.X * cos + delta.Y * sin, -delta.X * sin + delta.Y * cos);
        }

        internal void Move(Point p)
        {
            if (!CanEdit || !Finite(p)) return;
            if (gesture == Gesture.Pan)
            {
                fit = false;
                Transform(Scale, panOrigin + (p - start));
                return;
            }
            if (!IsDragging && draft.Count == 0) return;
            var point = ToImage(p);
            if (gesture == Gesture.DrawBox || gesture == Gesture.None)
                HoverPoint = (gesture == Gesture.DrawBox ? InsideEdge(point) : Inside(point)) ? point : null;
            else
                PreviewItem = DragPreview(point);
            FrameChanged?.Invoke();
        }

        private ImageShapeItem DragPreview(Point p)
        {
            if (p == start) return null;
            try
            {
                if (gesture == Gesture.MovePoint)
                {
                    if (!Inside(p)) return null;
                    var mark = selected.Landmark;
                    var target = mark.Points[pointIndex];
                    var next = mark.EditPoint(target.Id, target.Visibility, new Point2d(p.X, p.Y));
                    return CoincidentEnds(next.Kind, next.Points) ? null : Item(selected.Number, null, next);
                }

                var box = selected.Box;
                var size = Snapshot.ImageSize;
                if (gesture == Gesture.RotateBox)
                {
                    var origin = At(box.Center);
                    if (origin == p) return null;
                    box = box.Rotate(Vector.AngleBetween(start - origin, p - origin), size);
                }
                else if (gesture == Gesture.ResizeBox)
                {
                    var opposite = At(box.GetCorners()[(corner + 2) % 4]);
                    var axes = ToAxes(p - opposite, box.AngleDegrees);
                    var center = new Point2d((opposite.X + p.X) / 2, (opposite.Y + p.Y) / 2);
                    box = OrientedBoxAnnotation.Create(box.Id, box.ClassIndex, center, Math.Abs(axes.X), Math.Abs(axes.Y), box.AngleDegrees, size);
                }
                else
                {
                    var delta = p - start;
                    box = box.MoveTo(new Point2d(box.Center.X + delta.X, box.Center.Y + delta.Y), size);
                }
                return Item(selected.Number, box, null);
            }
            catch (ArgumentException) { return null; } // Partial or out-of-frame shapes cannot replace the previous edit.
        }

        internal void End(Point p)
        {
            if (!IsDragging || disposed) return;
            if (!Finite(p))
            {
                Cancel();
                return;
            }
            Move(p);
            var preview = PreviewItem;
            if (gesture == Gesture.DrawBox && HoverPoint is Point end && start.X != end.X && start.Y != end.Y)
            {
                var center = new Point2d((end.X + start.X) / 2, (end.Y + start.Y) / 2);
                OrientedBoxAnnotation box;
                try
                {
                    box = OrientedBoxAnnotation.Create(Guid.NewGuid().ToString("N"), classIndex, center,
                        Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y), 0, Snapshot.ImageSize);
                }
                catch (ArgumentException)
                {
                    Cancel();
                    return;
                }
                Commit(Item(Items.Count + 1, box, null), true);
            }
            else if (preview != null)
                Commit(preview);
            else
            {
                if (gesture == Gesture.DrawBox) draft.Clear();
                gesture = Gesture.None;
                HoverPoint = null;
                NotifyState();
            }
        }

        private void ClearGesture()
        {
            gesture = Gesture.None;
            draft.Clear();
            HoverPoint = null;
            PreviewItem = null;
        }

        internal void Cancel()
        {
            if (disposed) return;
            if (gesture == Gesture.Pan) Transform(Scale, panOrigin);
            ClearGesture();
            if (IsPropertyDraft) BindSelection(selected, pointIndex);
            else NotifyState();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            lifetime.Dispose();
            ClearGesture();
            FrameChanged = null;
        }
    }
}
