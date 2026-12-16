using MvcVisionSystem._1._Core;
using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace MvcVisionSystem
{
    public sealed class ImageShapeViewport : FrameworkElement
    {
        public static readonly DependencyProperty SessionProperty = DependencyProperty.Register(
            nameof(Session), typeof(ImageShapeSession), typeof(ImageShapeViewport),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSessionChanged));

        private static readonly Brush Canvas = Solid(11, 14, 18);
        private static readonly Pen Outline = Stroke(Solid(76, 141, 255));
        private static readonly Pen Selected = Stroke(Solid(246, 199, 109));
        private static readonly Pen Occluded = Stroke(Outline.Brush, true);
        private static readonly Pen Draft = Stroke(Selected.Brush, true);
        private MouseButton? capturedButton;

        public ImageShapeViewport()
        {
            Focusable = true;
            ClipToBounds = true;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
            Loaded += (_, _) => Attach(Session);
            Unloaded += (_, _) => Detach(Session);
        }

        public ImageShapeSession Session
        {
            get => (ImageShapeSession)GetValue(SessionProperty);
            set => SetValue(SessionProperty, value);
        }

        private static void OnSessionChanged(DependencyObject owner, DependencyPropertyChangedEventArgs e)
        {
            var viewport = (ImageShapeViewport)owner;
            if (!viewport.IsLoaded) return;
            viewport.Detach((ImageShapeSession)e.OldValue);
            viewport.Attach((ImageShapeSession)e.NewValue);
        }

        private void Attach(ImageShapeSession session)
        {
            if (session == null) return;
            session.FrameChanged += Refresh;
            session.Resize(ActualWidth, ActualHeight);
            Refresh();
        }

        private void Detach(ImageShapeSession session)
        {
            if (session == null) return;
            session.FrameChanged -= Refresh;
            if (capturedButton.HasValue)
            {
                capturedButton = null;
                if (IsMouseCaptured) ReleaseMouseCapture();
                session.Cancel();
            }
        }

        private void Refresh()
        {
            if (capturedButton.HasValue && Session?.IsDragging != true)
            {
                capturedButton = null;
                if (IsMouseCaptured) ReleaseMouseCapture();
            }
            Cursor = capturedButton == MouseButton.Middle ? Cursors.Hand : Session?.ToolIndex == 0 ? Cursors.Arrow : Cursors.Cross;
            InvalidateVisual();
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            Session?.Resize(sizeInfo.NewSize.Width, sizeInfo.NewSize.Height);
        }

        protected override void OnRender(DrawingContext context)
        {
            base.OnRender(context);
            context.DrawRectangle(TryFindResource("CanvasBrush") as Brush ?? Canvas, null, new Rect(RenderSize));
            var session = Session;
            if (session?.Image == null || session.Scale <= 0) return;
            var size = new Size(session.Image.PixelWidth * session.Scale, session.Image.PixelHeight * session.Scale);
            context.DrawImage(session.Image, new Rect(session.Offset, size));
            foreach (var item in session.Items)
                if (!ReferenceEquals(item, session.SelectedItem))
                    DrawItem(context, session, item, false);
            if (session.SelectedItem != null)
                DrawItem(context, session, session.PreviewItem ?? session.SelectedItem, true);
            if (session.DraftPoints.Count != 0)
                DrawDraft(context, session);
        }

        private static void DrawItem(DrawingContext context, ImageShapeSession session, ImageShapeItem item, bool selected)
        {
            Pen pen = selected ? Selected : Outline;
            Point Screen(OpenCvSharp.Point2d point) => session.ToScreen(new Point(point.X, point.Y));
            if (item.Box != null)
            {
                var corners = item.Box.GetCorners();
                for (int i = 0; i < corners.Count; i++)
                {
                    Point start = Screen(corners[i]);
                    context.DrawLine(pen, start, Screen(corners[(i + 1) % corners.Count]));
                    if (selected) context.DrawEllipse(pen.Brush, null, start, 4, 4);
                }
                if (selected && session.RotationHandle is Point rotation)
                {
                    Point handle = session.ToScreen(rotation);
                    Point top = Screen(corners[0]) + (Screen(corners[1]) - Screen(corners[0])) / 2;
                    context.DrawLine(pen, top, handle);
                    context.DrawEllipse(pen.Brush, null, handle, 5, 5);
                }
                return;
            }

            var landmark = item.Landmark;
            if (landmark == null) return;
            Point? previous = null;
            for (int i = 0; i < landmark.Points.Count; i++)
            {
                LandmarkPoint point = landmark.Points[i];
                if (point.Position is not OpenCvSharp.Point2d position)
                {
                    previous = null;
                    continue;
                }
                Point current = Screen(position);
                if (previous.HasValue) DrawSegment(context, pen, landmark.Kind, previous.Value, current);
                int radius = selected && session.SelectedPointIndex == i ? 5 : 4;
                if (point.Visibility == LandmarkVisibility.Occluded)
                    context.DrawEllipse(null, selected ? Draft : Occluded, current, radius, radius);
                else
                    context.DrawEllipse(pen.Brush, null, current, radius, radius);
                previous = current;
            }
        }

        private void DrawDraft(DrawingContext context, ImageShapeSession session)
        {
            var points = session.DraftPoints;
            Point? hover = (IsMouseOver || IsMouseCaptured) && session.HoverPoint is Point p ? session.ToScreen(p) : null;
            if (session.ToolIndex == 1)
            {
                if (hover.HasValue)
                    context.DrawRectangle(null, Draft, new Rect(session.ToScreen(points[0]), hover.Value));
                return;
            }

            LandmarkAnnotationKind kind = session.ToolIndex switch
            {
                3 => LandmarkAnnotationKind.Diameter,
                4 => LandmarkAnnotationKind.DirectedLine,
                5 => LandmarkAnnotationKind.Polyline,
                _ => LandmarkAnnotationKind.Keypoints
            };
            Point? previous = null;
            foreach (Point point in points)
            {
                Point current = session.ToScreen(point);
                if (previous.HasValue) DrawSegment(context, Draft, kind, previous.Value, current);
                context.DrawEllipse(Draft.Brush, null, current, 4, 4);
                previous = current;
            }
            if (previous.HasValue && hover.HasValue)
                DrawSegment(context, Draft, kind, previous.Value, hover.Value);
        }

        private static void DrawSegment(DrawingContext context, Pen pen, LandmarkAnnotationKind kind, Point start, Point end)
        {
            if (kind == LandmarkAnnotationKind.Keypoints) return;
            context.DrawLine(pen, start, end);
            Vector delta = end - start;
            if (kind == LandmarkAnnotationKind.Diameter)
            {
                double radius = delta.Length / 2;
                context.DrawEllipse(null, pen, start + delta / 2, radius, radius);
            }
            else if (kind == LandmarkAnnotationKind.DirectedLine && delta.LengthSquared > 0)
            {
                delta.Normalize();
                Vector normal = new(-delta.Y, delta.X);
                context.DrawLine(pen, end, end - delta * 8 + normal * 4);
                context.DrawLine(pen, end, end - delta * 8 - normal * 4);
            }
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            if (Session == null || capturedButton.HasValue || e.ChangedButton is not (MouseButton.Left or MouseButton.Middle))
                return;
            Focus();
            e.Handled = true;
            if (!Session.Begin(e.GetPosition(this), e.ChangedButton, e.ClickCount)) return;
            if (!CaptureMouse())
            {
                Session.Cancel();
                return;
            }
            capturedButton = e.ChangedButton;
            Refresh();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Session?.Move(e.GetPosition(this));
            if (capturedButton.HasValue) e.Handled = true;
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            InvalidateVisual();
        }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            base.OnMouseUp(e);
            if (capturedButton != e.ChangedButton) return;
            capturedButton = null;
            try { Session?.End(e.GetPosition(this)); }
            finally { ReleaseMouseCapture(); }
            e.Handled = true;
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            if (!capturedButton.HasValue) return;
            capturedButton = null;
            Session?.Cancel();
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!capturedButton.HasValue)
                Session?.Zoom(e.GetPosition(this), e.Delta);
            e.Handled = true;
        }

        private static Brush Solid(byte red, byte green, byte blue)
        {
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }

        private static Pen Stroke(Brush brush, bool dashed = false)
        {
            var pen = new Pen(brush, 1.5) { LineJoin = PenLineJoin.Round };
            if (dashed) pen.DashStyle = new DashStyle(new double[] { 2, 2 }, 0);
            pen.Freeze();
            return pen;
        }
    }
}
