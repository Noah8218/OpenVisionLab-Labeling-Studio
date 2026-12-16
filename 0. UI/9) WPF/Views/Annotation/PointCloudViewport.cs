using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace MvcVisionSystem
{
    public sealed class PointCloudViewport : FrameworkElement
    {
        public static readonly DependencyProperty SessionProperty = DependencyProperty.Register(
            nameof(Session), typeof(PointCloudSession), typeof(PointCloudViewport),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSessionChanged));

        private static readonly Brush Canvas = FrozenBrush(11, 14, 18);
        private static readonly Brush Accent = FrozenBrush(76, 141, 255);
        private static readonly Brush IncludeMarker = FrozenBrush(82, 223, 202);
        private static readonly Brush ExcludeMarker = FrozenBrush(255, 153, 112);
        private MouseButton? capturedButton;

        public PointCloudViewport()
        {
            Focusable = true;
            ClipToBounds = true;
            Cursor = Cursors.Cross;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
            Loaded += (_, _) => Attach(Session);
            Unloaded += (_, _) => Detach(Session);
        }

        public PointCloudSession Session
        {
            get => (PointCloudSession)GetValue(SessionProperty);
            set => SetValue(SessionProperty, value);
        }

        private static void OnSessionChanged(DependencyObject owner, DependencyPropertyChangedEventArgs e)
        {
            var viewport = (PointCloudViewport)owner;
            if (!viewport.IsLoaded)
                return;
            viewport.Detach((PointCloudSession)e.OldValue);
            viewport.Attach((PointCloudSession)e.NewValue);
        }

        private void Attach(PointCloudSession session)
        {
            if (session == null)
                return;
            session.FrameChanged += InvalidateVisual;
            ResizeFrame();
            InvalidateVisual();
        }

        private void Detach(PointCloudSession session)
        {
            if (session == null)
                return;
            session.FrameChanged -= InvalidateVisual;
            CancelDrag(session);
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            ResizeFrame();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            ResizeFrame();
        }

        private void ResizeFrame()
        {
            if (!IsLoaded || Session == null)
                return;
            CancelDrag(Session);
            var dpi = VisualTreeHelper.GetDpi(this);
            int width = (int)Math.Round(RenderSize.Width * dpi.DpiScaleX);
            int height = (int)Math.Round(RenderSize.Height * dpi.DpiScaleY);
            if (width > 0 && height > 0)
                Session.Resize(width, height, dpi.DpiScaleX, RenderSize);
        }

        protected override void OnRender(DrawingContext context)
        {
            base.OnRender(context);
            var bounds = new Rect(RenderSize);
            context.DrawRectangle(TryFindResource("CanvasBrush") as Brush ?? Canvas, null, bounds);
            var session = Session;
            if (session == null)
                return;
            if (session.Image != null)
                context.DrawImage(session.Image, bounds);

            if (session.IsGrowOpen)
            {
                if (session.IsLocalComparisonEnabled && session.LocalRegionOutline is { Count: 4 } corners)
                {
                    var outline = new Pen(IncludeMarker, 1.5);
                    if (!session.IsLocalRegionLocked)
                    {
                        outline.DashStyle = new DashStyle(new[] { 5 / outline.Thickness, 3 / outline.Thickness }, 0);
                        outline.DashCap = PenLineCap.Flat;
                    }
                    for (int i = 0; i < corners.Count; i++)
                        context.DrawLine(outline, corners[i], corners[(i + 1) % corners.Count]);
                    if (!session.IsLocalRegionLocked)
                    {
                        var border = new Pen(Canvas, 1);
                        void Handle(Point p) => context.DrawRectangle(IncludeMarker, border, new Rect(p.X - 3, p.Y - 3, 6, 6));
                        for (int i = 0; i < corners.Count; i++)
                        {
                            var a = corners[i];
                            var b = corners[(i + 1) % corners.Count];
                            Handle(a);
                            Handle(a + (b - a) * 0.5);
                        }
                    }
                }
                DrawGrowMarkers(context, session);
                return;
            }
            if (session.Tools.Box is { } box)
                DrawBox(context, session, box);

            var points = session.Path;
            bool showRadius = session.CanSelect && !session.IsLasso && IsMouseOver
                && capturedButton is null or MouseButton.Left;
            if (!showRadius && points is not { Count: > 0 })
                return;
            var accent = TryFindResource("AccentBrush") as Brush ?? Accent;
            var stroke = new Pen(accent, 1.5) { LineJoin = PenLineJoin.Round };
            const double radius = PointCloudSession.BrushRadius;
            if (points is { Count: > 0 })
            {
                var path = new StreamGeometry();
                using (var geometry = path.Open())
                {
                    geometry.BeginFigure(points[0], session.IsLasso, session.IsLasso);
                    for (int i = 1; i < points.Count; i++)
                        geometry.LineTo(points[i], true, false);
                }
                path.Freeze();
                context.PushOpacity(0.15);
                if (session.IsLasso)
                    context.DrawGeometry(accent, null, path);
                else if (points.Count == 1)
                    context.DrawEllipse(accent, null, points[0], radius, radius);
                else
                    context.DrawGeometry(null, new Pen(accent, 2 * radius)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                        LineJoin = PenLineJoin.Round
                    }, path);
                context.Pop();
                context.DrawGeometry(null, stroke, path);
            }
            if (showRadius)
                context.DrawEllipse(null, stroke, Mouse.GetPosition(this), radius, radius);
        }

        private static void DrawGrowMarkers(DrawingContext context, PointCloudSession session)
        {
            var markers = session.GrowMarkers;
            if (markers.Count == 0) return;
            var outline = new Pen(Canvas, 1);
            var sign = new Pen(Canvas, 2);
            var horizontal = new Vector(4, 0);
            var vertical = new Vector(0, 4);
            foreach (var (position, positive) in markers)
            {
                context.DrawEllipse(positive ? IncludeMarker : ExcludeMarker, outline, position, 7, 7);
                context.DrawLine(sign, position - horizontal, position + horizontal);
                if (positive) context.DrawLine(sign, position - vertical, position + vertical);
            }
        }

        private static void DrawBox(DrawingContext context, PointCloudSession session, PointCloudOrientedBox box)
        {
            var corners = box.Corners().Select(session.ProjectCorner).ToArray();
            if (corners.Any(p => !p.HasValue)) return;
            var edge = new Pen(FrozenBrush(246, 199, 109), 1.5);
            var front = new Pen(Brushes.White, 2);
            // Corner bits encode the signs on front, left and up, in that order.
            for (int index = 0; index < 8; index++)
            {
                for (int bit = 1; bit <= 4; bit <<= 1)
                {
                    if ((index & bit) != 0) continue;
                    context.DrawLine((index & 1) != 0 ? front : edge, corners[index].Value, corners[index | bit].Value);
                }
            }
            var tip = box.Center + box.Front * (box.Dimensions.X / 2);
            if (session.ProjectCorner(box.Center) is Point origin && session.ProjectCorner(tip) is Point end)
            {
                context.DrawLine(front, origin, end);
                context.DrawEllipse(Brushes.White, null, end, 3, 3);
            }
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            if (Session == null || capturedButton.HasValue
                || e.ChangedButton is not (MouseButton.Left or MouseButton.Middle or MouseButton.Right))
                return;
            Focus();
            e.Handled = true;
            if (!Session.Begin(e.GetPosition(this), e.ChangedButton))
                return;
            if (!CaptureMouse())
            {
                Session.CancelDrag();
                return;
            }
            capturedButton = e.ChangedButton;
            if (capturedButton != MouseButton.Left)
                Cursor = Cursors.Hand;
            InvalidateVisual();
        }

        protected override void OnQueryCursor(QueryCursorEventArgs e)
        {
            base.OnQueryCursor(e);
            if (capturedButton is null or MouseButton.Left && Session?.IsLocalComparisonEnabled == true
                && Session.LocalRegionCursor(Mouse.GetPosition(this)) is Cursor cursor)
            {
                e.Cursor = cursor;
                e.Handled = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (capturedButton.HasValue && IsMouseCaptured)
            {
                Session?.Move(e.GetPosition(this));
                e.Handled = true;
            }
            if (Session?.CanSelect == true && !Session.IsLasso && !Session.IsGrowOpen)
                InvalidateVisual();
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            InvalidateVisual();
        }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            base.OnMouseUp(e);
            if (capturedButton != e.ChangedButton)
                return;
            capturedButton = null;
            try { Session?.End(e.GetPosition(this)); }
            finally { ReleaseMouseCapture(); }
            e.Handled = true;
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            Cursor = Cursors.Cross;
            CancelDrag(Session);
            InvalidateVisual();
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            CancelDrag(Session);
            Session?.Zoom(e.GetPosition(this), e.Delta);
            e.Handled = true;
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (e.Key != Key.Escape)
                return;
            Session?.Cancel();
            CancelDrag(Session);
            e.Handled = true;
        }

        private void CancelDrag(PointCloudSession session)
        {
            if (!capturedButton.HasValue)
                return;
            capturedButton = null;
            session?.CancelDrag();
            if (IsMouseCaptured)
                ReleaseMouseCapture();
        }

        private static Brush FrozenBrush(byte red, byte green, byte blue)
        {
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }
    }
}
