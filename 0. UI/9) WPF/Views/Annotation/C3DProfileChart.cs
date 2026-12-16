using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace MvcVisionSystem
{
    public sealed class C3DProfileChart : FrameworkElement
    {
        private static readonly Brush CanvasBrush = new SolidColorBrush(Color.FromRgb(11, 14, 18));
        private static readonly Pen Trace = new Pen(new SolidColorBrush(Color.FromRgb(76, 141, 255)), 2);
        private static readonly Pen CursorLine = new Pen(new SolidColorBrush(Color.FromRgb(246, 199, 109)), 1);
        private DrawingGroup trace;
        private (Size Size, bool IsX, int Section) traceKey;
        private double bottom;
        private double top;

        static C3DProfileChart()
        {
            CanvasBrush.Freeze();
            Trace.Freeze();
            CursorLine.Freeze();
        }

        public C3DProfileChart()
        {
            DataContextChanged += OnProfileChanged;
        }

        private void OnProfileChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.OldValue is C3DProfileViewModel previous)
                previous.PropertyChanged -= OnSampleChanged;
            if (e.NewValue is C3DProfileViewModel next)
                next.PropertyChanged += OnSampleChanged;
            trace = null;
            InvalidateVisual();
        }

        private void OnSampleChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(C3DProfileViewModel.IsX))
                trace = null;
            else if (e.PropertyName != nameof(C3DProfileViewModel.CoordinateText))
                return;
            InvalidateVisual();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (DataContext is not C3DProfileViewModel profile || ActualWidth <= 24 || e.LeftButton != MouseButtonState.Released
                || e.MiddleButton != MouseButtonState.Released || e.RightButton != MouseButtonState.Released)
                return;

            double fraction = Math.Clamp((e.GetPosition(this).X - 12) / (ActualWidth - 24), 0, 1);
            int index = (int)Math.Round(fraction * (profile.Length - 1), MidpointRounding.AwayFromZero);
            profile.PointAt(profile.IsX ? profile.Row : index, profile.IsX ? index : profile.Column);
        }

        protected override void OnRender(DrawingContext context)
        {
            base.OnRender(context);
            context.DrawRectangle(CanvasBrush, null, new Rect(RenderSize));
            if (DataContext is not C3DProfileViewModel profile || ActualWidth <= 24 || ActualHeight <= 16)
                return;

            // WPF may render at the new size before raising SizeChanged.
            var key = (RenderSize, profile.IsX, profile.IsX ? profile.Row : profile.Column);
            if (trace == null || key != traceKey)
            {
                traceKey = key;
                trace = BuildTrace(profile);
            }
            context.DrawDrawing(trace);
            double x = X(profile.CursorIndex, profile.Length);
            context.DrawLine(CursorLine, new Point(x, 8), new Point(x, ActualHeight - 8));
            double value = profile.ReadZ(profile.CursorIndex);
            if (double.IsFinite(value))
                context.DrawEllipse(CursorLine.Brush, null, new Point(x, Y(value)), 4, 4);
        }

        private double X(int index, int count) => count == 1 ? ActualWidth / 2 : 12 + (ActualWidth - 24) * index / (count - 1);

        private double Y(double value) => top == bottom ? ActualHeight / 2 : 8 + (ActualHeight - 16) * (top - value) / (top - bottom);

        private DrawingGroup BuildTrace(C3DProfileViewModel profile)
        {
            int count = profile.Length;
            bottom = double.PositiveInfinity;
            top = double.NegativeInfinity;
            for (int i = 0; i < count; i++)
            {
                double z = profile.ReadZ(i);
                if (!double.IsFinite(z))
                    continue;
                bottom = Math.Min(bottom, z);
                top = Math.Max(top, z);
            }

            var drawing = new DrawingGroup();
            using (DrawingContext context = drawing.Open())
            {
                var path = new StreamGeometry();
                bool dots = (count - 1) * 5 <= ActualWidth - 24;
                // Dense sections can place several isolated samples in the same chart pixel.
                var isolatedPixels = count > ActualWidth ? new HashSet<(int X, int Y)>() : null;
                bool connected = false;
                using (StreamGeometryContext line = path.Open())
                {
                    for (int i = 0; i < count; i++)
                    {
                        double z = profile.ReadZ(i);
                        if (!double.IsFinite(z))
                        {
                            connected = false;
                            continue;
                        }
                        var point = new Point(X(i, count), Y(z));
                        if (!connected && (i == count - 1 || !double.IsFinite(profile.ReadZ(i + 1))))
                        {
                            if (isolatedPixels == null || isolatedPixels.Add(((int)point.X, (int)point.Y)))
                                context.DrawEllipse(Trace.Brush, null, point, 2.5, 2.5);
                            continue;
                        }
                        if (connected)
                            line.LineTo(point, true, false);
                        else
                            line.BeginFigure(point, false, false);
                        connected = true;
                        if (dots)
                            context.DrawEllipse(Trace.Brush, null, point, 2.5, 2.5);

                        // Preserve peaks within a single display pixel. Never join across missing samples.
                        if (count <= ActualWidth || i + 1 >= count || Math.Floor(X(i + 1, count)) != Math.Floor(point.X))
                            continue;
                        double low = z, high = z;
                        int first = i;
                        while (i + 1 < count && Math.Floor(X(i + 1, count)) == Math.Floor(point.X))
                        {
                            double next = profile.ReadZ(i + 1);
                            if (!double.IsFinite(next))
                                break;
                            low = Math.Min(low, next);
                            high = Math.Max(high, next);
                            z = next;
                            i++;
                        }
                        if (i == first)
                            continue;
                        line.LineTo(new Point(point.X, Y(low)), true, false);
                        line.LineTo(new Point(point.X, Y(high)), true, false);
                        line.LineTo(new Point(X(i, count), Y(z)), true, false);
                    }
                }
                path.Freeze();
                context.DrawGeometry(null, Trace, path);
            }
            drawing.Freeze();
            return drawing;
        }
    }
}
