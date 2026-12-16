using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace MvcVisionSystem
{
    /// <summary>Native child surface. Keeping this HWND in the shell process lets WPF own layout and clipping.</summary>
    public sealed class C3DStudioViewport : HwndHost
    {
        public static readonly DependencyProperty SessionProperty = DependencyProperty.Register(
            nameof(Session), typeof(C3DReviewSession), typeof(C3DStudioViewport),
            new PropertyMetadata(null, (sender, _) => ((C3DStudioViewport)sender).UpdateSession()));

        private C3DStudioConnection connection;
        private C3DReviewSession active;
        private IntPtr container;
        private DispatcherOperation pending;
        private bool pendingDisplay;
        private string pendingView;
        private int? requestedCell;
        private bool splitLayout;

        public C3DStudioViewport()
        {
            Focusable = false;
            Loaded += (_, _) => UpdateSession();
            Unloaded += (_, _) => Stop();
            IsVisibleChanged += (_, _) => UpdateSession();
        }

        public C3DReviewSession Session
        {
            get => (C3DReviewSession)GetValue(SessionProperty);
            set => SetValue(SessionProperty, value);
        }

        internal string LastReady { get; private set; }
        internal int ViewerProcessId => connection?.ProcessId ?? 0;

        protected override HandleRef BuildWindowCore(HandleRef parent)
        {
            const int style = 0x40000000 | 0x10000000 | 0x02000000 | 0x04000000; // WS_CHILD, VISIBLE and clip siblings/children.
            container = CreateWindowEx(0, "STATIC", "", style, 0, 0, 1, 1,
                parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (container == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return new HandleRef(this, container);
        }

        protected override void OnWindowPositionChanged(Rect bounds)
        {
            base.OnWindowPositionChanged(bounds);
            UpdateSession();
        }

        private void UpdateSession()
        {
            if (!IsVisible || !IsLoaded || Session?.HasSurface != true || !ReferenceEquals(active, Session))
                Stop();
            // The native window can still be hidden or 1x1 during the WPF visibility notification.
            // Reopening at the same layout size does not necessarily raise SizeChanged.
            if (IsLoaded && IsVisible && Session?.HasSurface == true && pending?.Status != DispatcherOperationStatus.Pending)
                pending = Dispatcher.InvokeAsync(Refresh, DispatcherPriority.ContextIdle);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            Stop();
            container = IntPtr.Zero;
            DestroyWindow(hwnd.Handle);
        }

        private void Stop()
        {
            var previous = connection;
            if (active != null && previous?.Camera is C3DStudioCamera pose)
            {
                active.SurfaceCamera = pose;
                active.SurfaceCameraFromSplit = splitLayout;
            }
            if (active != null)
            {
                active.SurfaceDisplayChanged -= OnSurfaceDisplayChanged;
                active.SurfaceMarkerChanged -= OnSurfaceMarkerChanged;
                active.PropertyChanged -= OnSessionChanged;
            }
            pendingDisplay = false;
            pendingView = null;
            connection = null;
            active = null;
            LastReady = null;
            previous?.Close();
        }

        private void Refresh()
        {
            if (!IsLoaded || !IsVisible || Session?.HasSurface != true || container == IntPtr.Zero)
            {
                Stop();
                return;
            }
            if (ActualWidth <= 0 || ActualHeight <= 0)
                return;
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            int width = Math.Max(1, (int)Math.Round(ActualWidth * dpi.DpiScaleX));
            int height = Math.Max(1, (int)Math.Round(ActualHeight * dpi.DpiScaleY));
            if (connection != null && ReferenceEquals(active, Session))
            {
                _ = ResizeAsync(connection, width, height);
                if (splitLayout != active.IsSplit)
                {
                    splitLayout = active.IsSplit;
                    OnSurfaceDisplayChanged("Fit");
                }
                return;
            }
            Stop();
            active = Session;
            splitLayout = active.IsSplit;
            active.SurfaceDisplayChanged += OnSurfaceDisplayChanged;
            active.SurfaceMarkerChanged += OnSurfaceMarkerChanged;
            active.PropertyChanged += OnSessionChanged;
            connection = new C3DStudioConnection();
            _ = ShowAsync(connection, active, container, width, height);
        }

        private async Task ShowAsync(C3DStudioConnection current, C3DReviewSession session, IntPtr handle, int width, int height)
        {
            try
            {
                var source = session.Source;
                int? selected = session.SurfaceCell;
                requestedCell = selected;
                // The narrower split viewport needs its own initial fit.
                var camera = session.SurfaceCameraFromSplit == splitLayout ? session.SurfaceCamera : null;
                var range = session.SurfaceRange;
                bool gray = session.SurfaceGray;
                bool edges = session.SurfaceEdges;
                await Task.Run(() => current.RunAsync(handle, source, selected, width, height, camera, range, gray, edges, reply =>
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (current != connection) return;
                        LastReady = reply;
                        SyncMarker(session.SurfaceCell);
                        if (pendingDisplay)
                            OnSurfaceDisplayChanged(pendingView);
                        Refresh();
                    })));
            }
            catch (Exception error) { Failed(current, error); }
        }

        private void OnSessionChanged(object sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(C3DReviewSession.IsSplit) || active?.HasSurface != true)
                return;
            SyncMarker(active.SurfaceCell);
            UpdateSession();
        }

        private void OnSurfaceMarkerChanged(int cell) => SyncMarker(cell);

        private async void SyncMarker(int? cell)
        {
            var current = connection;
            if (current == null || LastReady == null || requestedCell == cell)
                return;
            requestedCell = cell;
            try { await current.MarkerAsync(cell); }
            catch (Exception error) { Failed(current, error); }
        }

        private async void OnSurfaceDisplayChanged(string view)
        {
            var current = connection;
            if (current == null || active?.HasSurface != true)
                return;
            // A large scan may still be loading. Keep the last camera command across color/range edits.
            if (LastReady == null)
            {
                pendingDisplay = true;
                pendingView = view ?? pendingView;
                return;
            }
            pendingDisplay = false;
            pendingView = null;
            try { await current.DisplayAsync(active.SurfaceGray, active.SurfaceEdges, active.SurfaceRange, view); }
            catch (Exception error) { Failed(current, error); }
        }

        private async Task ResizeAsync(C3DStudioConnection current, int width, int height)
        {
            try { await current.ResizeAsync(width, height); }
            catch (Exception error) { Failed(current, error); }
        }

        private void Failed(C3DStudioConnection current, Exception error)
        {
            if (current != connection)
                return;
            Trace.WriteLine(error);
            var session = active;
            Stop();
            session.SurfaceCamera = null;
            session.ViewerFailed();
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(int exStyle, string className, string title, int style, int x, int y,
            int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr handle);
    }
}
