using MvcVisionSystem._3._Communication.Integration;
using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MvcVisionSystem
{
    public sealed class C3DReviewViewport : FrameworkElement
    {
        public static readonly DependencyProperty SessionProperty = DependencyProperty.Register(
            nameof(Session), typeof(C3DReviewSession), typeof(C3DReviewViewport),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSessionChanged));

        private static readonly Color CanvasColor = Color.FromRgb(11, 14, 18);
        private static readonly Color CellColor = Color.FromRgb(27, 33, 42);
        private static readonly Color InvalidColor = Color.FromRgb(23, 27, 34);
        private static readonly Color CandidateColor = Color.FromRgb(76, 141, 255);
        private static readonly Color AddedColor = Color.FromRgb(139, 239, 195);
        private static readonly Color RemovedColor = Color.FromRgb(255, 173, 115);
        private static readonly Brush AddedFill = CreateBrush(AddedColor);
        private static readonly Brush RemovedFill = CreateBrush(RemovedColor);
        private static readonly Brush AddedMark = CreateBrush(Color.FromRgb(3, 41, 27));
        private static readonly Brush RemovedMark = CreateBrush(Color.FromRgb(60, 24, 0));
        private static readonly Brush CanvasBrush = CreateBrush(CanvasColor);
        private static readonly SolidColorBrush CellBrush = CreateBrush(CellColor);
        private static readonly SolidColorBrush InvalidBrush = CreateBrush(InvalidColor);
        private static readonly Brush PreviewFill = CreateBrush(Color.FromArgb(97, 255, 173, 64));
        private static readonly Pen PreviewBorder = CreatePen(Color.FromRgb(255, 173, 64), 1.5);
        private static readonly Brush CandidateFill = CreateBrush(Color.FromArgb(92, 76, 141, 255));
        private static readonly Pen CellBorder = CreatePen(Color.FromRgb(80, 90, 104), 1);
        private static readonly Pen CandidateBorder = CreatePen(CandidateColor, 2);
        private static readonly Pen InvalidMark = CreatePen(Color.FromRgb(246, 199, 109), 1.5);
        private static readonly SolidColorBrush[] Greys = CreateGreys();

        private static readonly Pen ProbeLine = CreatePen(Color.FromRgb(246, 199, 109), 1);
        private static readonly Pen ProbeBorder = CreatePen(Color.FromRgb(246, 199, 109), 2);

        private MouseButton? capturedButton;
        private C3DProfileViewModel profile;
        private DrawingGroup profileMap;
        private Size mapSize;

        public C3DReviewSession Session
        {
            get => (C3DReviewSession)GetValue(SessionProperty);
            set => SetValue(SessionProperty, value);
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            Session?.FitViewport(RenderSize);
        }

        protected override void OnRender(DrawingContext context)
        {
            base.OnRender(context);
            var viewport = new Rect(RenderSize);
            context.DrawRectangle(CanvasBrush, null, viewport);
            C3DReviewSession session = Session;
            if (session == null || viewport.IsEmpty || viewport.Width <= 0 || viewport.Height <= 0)
                return;

            context.PushClip(new RectangleGeometry(viewport));
            if (profile == null)
                DrawMap(context, session, viewport);
            else
            {
                // Cursor movement changes only the overlay. Retain the visible map at this transform and range.
                if (profileMap == null || mapSize != RenderSize)
                {
                    mapSize = RenderSize;
                    profileMap = new DrawingGroup();
                    using (DrawingContext map = profileMap.Open())
                        DrawMap(map, session, viewport);
                    profileMap.Freeze();
                }
                context.DrawDrawing(profileMap);
                double scale = session.Scale;
                Point origin = session.Offset;
                var cell = new Rect(origin.X + profile.Column * scale, origin.Y + profile.Row * scale, scale, scale);
                double x = cell.X + scale / 2;
                double y = cell.Y + scale / 2;
                if (profile.IsX)
                    context.DrawLine(ProbeLine, new Point(origin.X, y), new Point(origin.X + session.Source.Width * scale, y));
                else
                    context.DrawLine(ProbeLine, new Point(x, origin.Y), new Point(x, origin.Y + session.Source.Height * scale));
                context.DrawRectangle(null, ProbeBorder, cell);
            }
            if (session.IsAnalysis && session.Analysis.Seed is int seed)
            {
                double scale = session.Scale;
                double x = session.Offset.X + (seed % session.Source.Width + 0.5) * scale;
                double y = session.Offset.Y + (seed / session.Source.Width + 0.5) * scale;
                context.DrawEllipse(null, PreviewBorder, new Point(x, y), 5, 5);
            }
            context.Pop();
        }

        private static void DrawMap(DrawingContext context, C3DReviewSession session, Rect viewport)
        {
            if (session.Scale < 4)
                DrawRaster(context, session, viewport);
            else
                DrawCells(context, session, viewport);
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            if (Session == null || e.ChangedButton is not (MouseButton.Left or MouseButton.Middle))
                return;

            Focus();
            if (Session.BeginPointer(e.GetPosition(this), e.ChangedButton == MouseButton.Middle))
            {
                capturedButton = e.ChangedButton;
                if (!CaptureMouse())
                    Session.CancelPointer();
            }
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (IsMouseCaptured || Session?.IsProfile == true && e.LeftButton == MouseButtonState.Released
                && e.MiddleButton == MouseButtonState.Released && e.RightButton == MouseButtonState.Released)
                Session?.MovePointer(e.GetPosition(this));
        }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            base.OnMouseUp(e);
            if (capturedButton != e.ChangedButton)
                return;

            Session?.EndPointer();
            ReleaseMouseCapture();
            e.Handled = true;
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            capturedButton = null;
            Session?.CancelPointer();
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            Session?.ZoomAt(e.GetPosition(this), Math.Pow(1.25, e.Delta / 120d));
            e.Handled = true;
        }

        private static void OnSessionChanged(DependencyObject owner, DependencyPropertyChangedEventArgs e)
        {
            var viewport = (C3DReviewViewport)owner;
            if (e.OldValue is C3DReviewSession previous)
            {
                previous.PropertyChanged -= viewport.OnSessionPropertyChanged;
                previous.CancelPointer();
            }
            viewport.ReleaseMouseCapture();
            if (e.NewValue is C3DReviewSession next)
            {
                next.PropertyChanged += viewport.OnSessionPropertyChanged;
                next.FitViewport(viewport.RenderSize);
            }
            viewport.BindProfile();
            viewport.UpdateCursor();
        }

        private void OnSessionPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            profileMap = null;
            if (e.PropertyName == nameof(C3DReviewSession.Profile))
                BindProfile();
            if (!Session.HasGesture && IsMouseCaptured)
                ReleaseMouseCapture();
            UpdateCursor();
            InvalidateVisual();
        }

        private void BindProfile()
        {
            if (profile != null)
                profile.PropertyChanged -= OnProfileChanged;
            profileMap = null;
            profile = Session?.Profile;
            if (profile != null)
                profile.PropertyChanged += OnProfileChanged;
        }

        private void OnProfileChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(C3DProfileViewModel.MapRevision))
                profileMap = null;
            else if (e.PropertyName is not (nameof(C3DProfileViewModel.IsX) or nameof(C3DProfileViewModel.CoordinateText)))
                return;
            InvalidateVisual();
        }

        private void UpdateCursor()
        {
            Cursor = Session?.IsPanning == true ? Cursors.SizeAll
                : Session?.IsProfile == true || Session?.IsAnalysis == true ? Cursors.Cross
                : Session?.IsPan == true ? Cursors.Hand
                : Session is { ShowCandidate: true, ShowChanges: false } ? Cursors.Cross
                : Cursors.Arrow;
        }

        private static SolidColorBrush CellFill(C3DReviewSession session, int row, int column, bool valid)
        {
            if (session.ShowHeight)
            {
                if (session.Profile != null)
                {
                    if (session.Profile.Tone(row, column) is byte tone)
                        return Greys[tone];
                }
                else if (valid)
                    return Greys[session.HeightTone(session.Source.GetSample(row, column))];
            }
            return !valid && session.ShowInvalid ? InvalidBrush : CellBrush;
        }

        private static void DrawRaster(DrawingContext context, C3DReviewSession session, Rect viewport)
        {
            C3DHeightGridInput source = session.Source;
            double scale = session.Scale;
            Point origin = session.Offset;
            Rect area = Rect.Intersect(viewport, new Rect(origin, new Size(source.Width * scale, source.Height * scale)));
            if (area.IsEmpty || area.Width <= 0 || area.Height <= 0)
                return;

            // Sample the visible viewport at screen resolution. A long source grid never allocates a bitmap of its full extent.
            int width = Math.Max(1, (int)Math.Ceiling(area.Width));
            int height = Math.Max(1, (int)Math.Ceiling(area.Height));
            var pixels = new uint[checked(width * height)];
            for (int y = 0; y < height; y++)
            {
                int row = Math.Clamp((int)((area.Y + (y + 0.5) * area.Height / height - origin.Y) / scale), 0, source.Height - 1);
                for (int x = 0; x < width; x++)
                {
                    int column = Math.Clamp((int)((area.X + (x + 0.5) * area.Width / width - origin.X) / scale), 0, source.Width - 1);
                    Color tone = CellFill(session, row, column, source.IsSampleValid(row, column)).Color;
                    C3DCellChange change = session.ChangeAt(row, column);
                    if (change != C3DCellChange.None)
                        tone = change == C3DCellChange.Added ? AddedColor : RemovedColor;
                    else if (session.ShowCandidate && session.ContainsCell(row, column))
                        tone = BlendCandidate(tone);
                    pixels[y * width + x] = session.IsAnalysis && scale >= 1 && session.Analysis.Contains(row * source.Width + column)
                        ? 0xffffad40u : 0xff000000u | (uint)tone.R << 16 | (uint)tone.G << 8 | tone.B;
                }
            }

            // A small component may fall between screen samples when zoomed out.
            if (session.IsAnalysis && scale < 1)
            {
                foreach (int cell in session.Analysis.Cells)
                {
                    int x = (int)Math.Floor((origin.X + (cell % source.Width + 0.5) * scale - area.X) * width / area.Width);
                    int y = (int)Math.Floor((origin.Y + (cell / source.Width + 0.5) * scale - area.Y) * height / area.Height);
                    if ((uint)x < (uint)width && (uint)y < (uint)height)
                        pixels[y * width + x] = 0xffffad40u;
                }
            }
            BitmapSource raster = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            raster.Freeze();
            context.DrawImage(raster, area);
        }

        private static void DrawCells(DrawingContext context, C3DReviewSession session, Rect viewport)
        {
            C3DHeightGridInput source = session.Source;
            Point origin = session.Offset;
            double scale = session.Scale;
            int startRow = Math.Clamp((int)Math.Floor((viewport.Top - origin.Y) / scale), 0, source.Height);
            int endRow = Math.Clamp((int)Math.Ceiling((viewport.Bottom - origin.Y) / scale), 0, source.Height);
            int startColumn = Math.Clamp((int)Math.Floor((viewport.Left - origin.X) / scale), 0, source.Width);
            int endColumn = Math.Clamp((int)Math.Ceiling((viewport.Right - origin.X) / scale), 0, source.Width);

            var marks = new StreamGeometry();
            var edges = new StreamGeometry();
            using (StreamGeometryContext mark = marks.Open())
            using (StreamGeometryContext edge = edges.Open())
            {
                for (int row = startRow; row < endRow; row++)
                {
                    for (int column = startColumn; column < endColumn; column++)
                    {
                        double x = origin.X + column * scale;
                        double y = origin.Y + row * scale;
                        var rect = new Rect(x, y, scale, scale);
                        bool valid = source.IsSampleValid(row, column);
                        Brush fill = CellFill(session, row, column, valid);
                        context.DrawRectangle(fill, CellBorder, rect);

                        if (!valid && session.ShowInvalid)
                        {
                            double low = scale / 4;
                            double high = 3 * low;
                            DrawLine(mark, new Point(x + low, y + low), new Point(x + high, y + high));
                            DrawLine(mark, new Point(x + high, y + low), new Point(x + low, y + high));
                        }
                        C3DCellChange change = session.ChangeAt(row, column);
                        if (change != C3DCellChange.None)
                        {
                            DrawChange(context, rect, change == C3DCellChange.Added);
                            continue;
                        }
                        bool selected = session.ShowCandidate && session.ContainsCell(row, column);
                        if (selected) context.DrawRectangle(CandidateFill, null, rect);
                        if (session.IsAnalysis && session.Analysis.Contains(row * source.Width + column))
                            context.DrawRectangle(PreviewFill, PreviewBorder, rect);
                        if (!selected) continue;

                        if (!session.ContainsCell(row, column - 1))
                            DrawLine(edge, rect.TopLeft, rect.BottomLeft);
                        if (!session.ContainsCell(row, column + 1))
                            DrawLine(edge, rect.TopRight, rect.BottomRight);
                        if (!session.ContainsCell(row - 1, column))
                            DrawLine(edge, rect.TopLeft, rect.TopRight);
                        if (!session.ContainsCell(row + 1, column))
                            DrawLine(edge, rect.BottomLeft, rect.BottomRight);
                    }
                }
            }
            marks.Freeze();
            edges.Freeze();
            context.DrawGeometry(null, InvalidMark, marks);
            context.DrawGeometry(null, CandidateBorder, edges);
        }

        private static void DrawChange(DrawingContext context, Rect cell, bool added)
        {
            double length = cell.Width * 0.35;
            double thickness = cell.Width * 0.075;
            double cx = cell.X + cell.Width / 2;
            double cy = cell.Y + cell.Height / 2;
            context.DrawRectangle(added ? AddedFill : RemovedFill, null, cell);
            context.DrawRectangle(added ? AddedMark : RemovedMark, null, new Rect(cx - length / 2, cy - thickness / 2, length, thickness));
            if (added)
                context.DrawRectangle(AddedMark, null, new Rect(cx - thickness / 2, cy - length / 2, thickness, length));
        }

        private static void DrawLine(StreamGeometryContext geometry, Point start, Point end)
        {
            geometry.BeginFigure(start, isFilled: false, isClosed: false);
            geometry.LineTo(end, isStroked: true, isSmoothJoin: false);
        }

        private static Color BlendCandidate(Color tone) => Color.FromRgb(
            (byte)((tone.R * 163 + CandidateColor.R * 92) / 255),
            (byte)((tone.G * 163 + CandidateColor.G * 92) / 255),
            (byte)((tone.B * 163 + CandidateColor.B * 92) / 255));

        private static SolidColorBrush[] CreateGreys()
        {
            var brushes = new SolidColorBrush[256];
            for (int i = 0; i < brushes.Length; i++)
                brushes[i] = CreateBrush(Color.FromRgb((byte)i, (byte)i, (byte)i));
            return brushes;
        }

        private static SolidColorBrush CreateBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static Pen CreatePen(Color color, double thickness)
        {
            var pen = new Pen(CreateBrush(color), thickness);
            pen.Freeze();
            return pen;
        }
    }
}
