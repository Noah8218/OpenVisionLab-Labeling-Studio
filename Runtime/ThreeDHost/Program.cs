using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MvcVisionSystem;
using OpenVisionLab.ThreeD.Presentation.Behaviors;
using OpenVisionLab.ThreeD.Viewer;
using OpenVisionLab.ThreeD.Viewer.Hosting;
using OpenVisionLab.ThreeD.Viewer.Models;
using OpenVisionLab.ThreeD.Viewer.Rendering;
using SharpGL.WPF;

namespace OpenVisionLab.LabelingStudio.ThreeDHost;

internal static class Program
{
    private sealed record Request(
        long Parent, int Width, int Height, string Path, string Sha256, int Columns, int Rows, int? Cell,
        JsonElement? Camera, double? HeightMinimum, double? HeightMaximum, bool Gray = false, bool Edges = true);

    private sealed record ViewerCommand(
        string Command, bool Gray, bool Edges, double? HeightMinimum, double? HeightMaximum, string? View, int? Cell);

    [STAThread]
    private static int Main()
    {
        try
        {
            Console.InputEncoding = new UTF8Encoding(false, true);
            var request = JsonSerializer.Deserialize<Request>(Console.ReadLine() ?? throw new EndOfStreamException());
            if (request is not { Width: > 0, Height: > 0 } || !IsWindow((nint)request.Parent)
                || !Path.IsPathFullyQualified(request.Path))
                throw new InvalidDataException("Invalid 3D viewer request.");

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            using var viewer = new OpenVisionThreeDViewerControl(false) { SidePanelsVisible = false };
            var viewport = ConfigureReadOnlyViewport(viewer);
            var grid = LoadPinnedSource(request, viewer);

            const int child = 0x40000000, visible = 0x10000000, clipSiblings = 0x04000000;
            using var source = new HwndSource(new HwndSourceParameters("C3D", request.Width, request.Height)
            {
                ParentWindow = (nint)request.Parent,
                WindowStyle = child | visible | clipSiblings,
                PositionX = 0,
                PositionY = 0
            });
            var loop = new DispatcherFrame();
            source.Disposed += (_, _) => loop.Continue = false;
            // The viewer's deferred camera fit needs a visual parent after Loaded.
            source.RootVisual = new Border { Child = viewer };
            var dispatcher = app.Dispatcher;
#if OVL_VIEWER_CAPTURE
            var capturePath = Environment.GetEnvironmentVariable("OVL_VIEWER_CAPTURE");
            int captureIndex = 0;
            int markerIndex = 0;
#endif
            // Pump the Loaded, layout and render operations before inspecting the live child.
            dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            if (!loop.Continue) return 0;
            var camera = viewer.CaptureCameraState();
            SetAppearance(viewer, request.Gray, request.Edges);
            if (!viewer.TryApplyCameraState(camera with
            {
                ProjectionMode = ViewerProjectionMode.Orthographic,
                YawDegrees = -0.72 * 180 / Math.PI,
                PitchDegrees = 35
            }))
                throw new InvalidOperationException("Cannot initialize the 3D camera.");
            viewer.FitAll();
            var fittedCamera = viewer.CaptureCameraState();
            bool restoring = ReadRequestedCamera(request.Camera) is ViewerCameraState requested
                && viewer.TryApplyCameraState(requested);
            string renderer;
            RenderTargetBitmap? frame;
            try
            {
                renderer = VerifyFrame(source, viewer, viewport);
                frame = TryReadPresentedGeometry(viewport, loop);
            }
            catch (InvalidOperationException) when (restoring)
            {
                renderer = string.Empty;
                frame = null;
            }
            if (frame is null && restoring && loop.Continue)
            {
                if (!viewer.TryApplyCameraState(fittedCamera))
                    throw new InvalidOperationException("Cannot restore the fitted 3D camera.");
                renderer = VerifyFrame(source, viewer, viewport);
                frame = TryReadPresentedGeometry(viewport, loop);
            }
            if (!loop.Continue) return 0;
            if (frame is null)
                throw new InvalidOperationException("The OpenGL viewport did not present C3D geometry.");

            // A valid manual range can saturate the surface. Check the camera with the default colors first.
            bool rangeApplied = SetHeightRange(viewer, request.HeightMinimum, request.HeightMaximum);
            if (rangeApplied)
                renderer = VerifyFrame(source, viewer, viewport);
#if OVL_VIEWER_CAPTURE
            if (!string.IsNullOrEmpty(capturePath))
            {
                var capture = rangeApplied ? ReadPresentedFrame(viewport, loop) : frame;
                if (capture is null) return 0;
                CaptureFrame(capture, capturePath);
            }
#endif
            if (!loop.Continue) return 0;
            var presentation = viewer.HostState.Presentation;
            var lastCamera = viewer.CaptureCameraState();
            Reply(new
            {
                Ready = true,
                request.Sha256,
                request.Columns,
                request.Rows,
                Marker = viewer.LinkedHeightCursor,
                Renderer = renderer,
                Projection = lastCamera.ProjectionMode.ToString(),
                Camera = lastCamera,
                Gray = presentation.SelectedColorMap == "Grayscale",
                Edges = presentation.SelectedGeometryStyle == "Surface + Edges",
                Auto = presentation.C3DHeightColorRangeAuto,
                HeightMinimum = FiniteOrNull(presentation.C3DHeightColorMinimumRaw),
                HeightMaximum = FiniteOrNull(presentation.C3DHeightColorMaximumRaw)
            });

            // Keep a slow or legacy parent pipe from blocking the render dispatcher.
            var cameraChanges = Channel.CreateBounded<ViewerCameraState>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true
            });
            _ = Task.Run(() => WriteCameraChangesAsync(cameraChanges.Reader, request.Sha256));
            void OnCameraChanged(object? sender, EventArgs args)
            {
                var next = viewer.CaptureCameraState();
                if (!loop.Continue || !next.IsValid || next == lastCamera) return;
                lastCamera = next;
                cameraChanges.Writer.TryWrite(next);
            }

            void ApplyCommand(ViewerCommand command)
            {
                if (command.Command == "marker")
                {
                    SetMarker(viewer, grid, command.Cell);
#if OVL_VIEWER_CAPTURE
                    if (!string.IsNullOrEmpty(capturePath))
                    {
                        VerifyFrame(source, viewer, viewport);
                        var markerFrame = ReadPresentedFrame(viewport, loop);
                        if (markerFrame is null) return;
                        CaptureFrame(markerFrame, Path.ChangeExtension(capturePath, null) + $"-marker{++markerIndex}.png");
                    }
#endif
                    Reply(new
                    {
                        MarkerChanged = true,
                        request.Sha256,
                        Camera = viewer.CaptureCameraState(),
                        Marker = viewer.LinkedHeightCursor
                    });
                    return;
                }
                if (command.Command != "display")
                    throw new InvalidDataException("Invalid 3D viewer command.");

                SetAppearance(viewer, command.Gray, command.Edges);
                SetHeightRange(viewer, command.HeightMinimum, command.HeightMaximum);
                switch (command.View)
                {
                    case "Top":
                        viewer.UseTopView();
                        break;
                    case "ISO":
                        if (!viewer.TryApplyCameraState(viewer.CaptureCameraState() with
                        {
                            ProjectionMode = ViewerProjectionMode.Orthographic,
                            YawDegrees = -45,
                            PitchDegrees = Math.Atan(1 / Math.Sqrt(2)) * 180 / Math.PI
                        }))
                            throw new InvalidOperationException("Cannot set the isometric camera.");
                        viewer.FitAll();
                        break;
                    case "Fit":
                        viewer.FitAll();
                        break;
                    case null:
                        break;
                    default:
                        throw new InvalidDataException("Unknown 3D view.");
                }
#if OVL_VIEWER_CAPTURE
                if (!string.IsNullOrEmpty(capturePath))
                {
                    VerifyFrame(source, viewer, viewport);
                    var nextFrame = ReadPresentedFrame(viewport, loop);
                    if (nextFrame is null) return;
                    CaptureFrame(nextFrame, Path.ChangeExtension(capturePath, null) + $"-display{++captureIndex}.png");
                }
#endif
                var state = viewer.HostState.Presentation;
                Reply(new
                {
                    Display = true,
                    request.Sha256,
                    Camera = viewer.CaptureCameraState(),
                    Marker = viewer.LinkedHeightCursor,
                    Gray = state.SelectedColorMap == "Grayscale",
                    Edges = state.SelectedGeometryStyle == "Surface + Edges",
                    Auto = state.C3DHeightColorRangeAuto,
                    HeightMinimum = FiniteOrNull(state.C3DHeightColorMinimumRaw),
                    HeightMaximum = FiniteOrNull(state.C3DHeightColorMaximumRaw)
                });
            }

            Action? changeTestCamera = null;
#if OVL_VIEWER_CAPTURE
            if (!string.IsNullOrEmpty(capturePath))
                changeTestCamera = () => ChangeTestCamera(viewer);
#endif
            viewer.CameraChanged += OnCameraChanged;
            _ = Task.Run(() => ReadCommandsAsync(dispatcher, source, loop, changeTestCamera, ApplyCommand));
            try { Dispatcher.PushFrame(loop); }
            finally
            {
                viewer.CameraChanged -= OnCameraChanged;
                cameraChanges.Writer.TryComplete();
            }
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            Reply(new { Ready = false, Error = exception.GetBaseException().Message });
            return 1;
        }
        finally
        {
            Application.Current?.Shutdown();
        }
    }

    private static void Reply(object payload)
    {
        Console.WriteLine(JsonSerializer.Serialize(payload));
        Console.Out.Flush();
    }

    private static async Task WriteCameraChangesAsync(ChannelReader<ViewerCameraState> reader, string sha256)
    {
        try
        {
            await foreach (var camera in reader.ReadAllAsync())
                Reply(new { Camera = camera, Sha256 = sha256 });
        }
        catch (IOException) { /* Parent output pipe closed. */ }
    }

    private static ViewerCameraState? ReadRequestedCamera(JsonElement? camera)
    {
        if (camera is not { ValueKind: JsonValueKind.Object } value) return null;

        ViewerCameraState state;
        try { state = value.Deserialize<ViewerCameraState>(); }
        catch (JsonException) { return null; }
        if (!state.IsValid || !float.IsFinite((float)state.OrthographicHeight)) return null;

        var target = CameraMath.CameraTarget(state.TargetX, state.TargetY, state.TargetZ);
        var eye = CameraMath.OrbitCameraPosition(target, state.YawDegrees, state.PitchDegrees, state.Distance);
        var distanceSquared = Vector3.DistanceSquared(target, eye);
        return float.IsFinite(distanceSquared) && distanceSquared > 0 ? state : null;
    }

    private static void SetAppearance(OpenVisionThreeDViewerControl viewer, bool gray, bool edges)
    {
        if (!viewer.TrySetSelectedColorMap(gray ? "Grayscale" : "Height")
            || !viewer.TrySetSelectedGeometryStyle(edges ? "Surface + Edges" : "Surface"))
            throw new InvalidOperationException("Cannot set the 3D display mode.");
    }

    private static bool SetHeightRange(OpenVisionThreeDViewerControl viewer, double? low, double? high)
    {
        if (low is null && high is null)
        {
            if (viewer.HostState.Presentation.C3DHeightColorRangeAuto) return false;
            if (!viewer.TryResetC3DHeightColorRange() || !viewer.HostState.Presentation.C3DHeightColorRangeAuto)
                throw new InvalidOperationException("Cannot restore the automatic C3D height color range.");
            return true;
        }
        if (low is not double minimum || high is not double maximum || minimum >= maximum
            || !double.IsFinite(maximum - minimum) || !viewer.TryApplyLinkedC3DHeightColorRange(minimum, maximum))
            throw new InvalidDataException("Invalid C3D height color range.");

        var range = viewer.HostState.Presentation;
        if (!range.C3DHeightColorRangeAuto && range.C3DHeightColorMinimumRaw == minimum && range.C3DHeightColorMaximumRaw == maximum)
            return true;

        throw new InvalidOperationException("The viewer rejected the requested C3D height color range.");
    }

    private static double? FiniteOrNull(double value) => double.IsFinite(value) ? value : null;

    private static OpenGLControl ConfigureReadOnlyViewport(OpenVisionThreeDViewerControl viewer)
    {
        // These named parts belong to the pinned 3D Studio control. Fail closed if the template changes.
        ViewerKeyboardBehavior.SetIsEnabled(viewer, false);
        foreach (string name in new[] { "ViewerAdvancedToolbar", "ViewerBottomStatus", "OrientationCubePanel", "OrientationTriadPanel", "ViewerHeightLegend" })
            ((UIElement)viewer.FindName(name)).Visibility = Visibility.Collapsed;
        var viewport = (OpenGLControl)viewer.FindName("Viewport");
        viewport.ContextMenu = null;
        ContextMenuService.SetIsEnabled(viewport, false);
        viewport.MinHeight = 0;
        return viewport;
    }

    private static C3DHeightGridInput LoadPinnedSource(Request request, OpenVisionThreeDViewerControl viewer)
    {
        var grid = C3DHeightGridInput.Read(request.Path);
        if (!grid.MatchesIdentity(request.Sha256, request.Columns, request.Rows) || grid.ValidSampleCount == 0)
            throw new InvalidDataException("C3D source or grid mismatch.");

        IOpenVisionThreeDViewerHost host = viewer;
        if (!host.LoadC3DSource(request.Path) || !host.TryGetCurrentC3DSourceBinding(request.Path, out var binding)
            || !grid.MatchesIdentity(binding.ContentSha256, binding.GridWidth, binding.GridHeight)
            || !host.TrySetSelectionMode("Point"))
            throw new InvalidDataException("The 3D viewer could not bind the requested C3D grid.");

        host.TrySetHudDetailsVisible(false);
        host.TrySetFloorGridVisible(false);
        SetMarker(viewer, grid, request.Cell);
        return grid;
    }

    private static void SetMarker(OpenVisionThreeDViewerControl viewer, C3DHeightGridInput grid, int? cell)
    {
        if (cell is not int selected)
        {
            viewer.SetLinkedHeightCursor(null);
            return;
        }
        if ((uint)selected >= (uint)grid.SampleCount || !grid.IsValidAtIndex(selected))
            throw new InvalidDataException("Invalid C3D marker cell.");
        int row = selected / grid.Width, column = selected % grid.Width;
        var marker = new C3DGridCursor(C3DGridCursorOrigin.HeightImage, grid.SourceSha256, row, column, grid.GetSample(row, column), true);
        viewer.SetLinkedHeightCursor(marker);
        if (viewer.LinkedHeightCursor != marker)
            throw new InvalidDataException("The 3D viewer rejected the selected cell.");
    }

    private static string VerifyFrame(HwndSource source, OpenVisionThreeDViewerControl viewer, OpenGLControl viewport)
    {
        if (!IsWindowVisible(source.Handle) || !viewer.IsLoaded || !viewport.IsVisible || !viewer.HostState.C3DSampleVisible
            || viewport.OpenGL.RenderContextProvider is not { RenderContextHandle: var context } || context == IntPtr.Zero)
            throw new InvalidOperationException("The 3D viewer has no visible OpenGL context.");

        string? renderer = null;
        void OnDraw(object? sender, OpenGLRoutedEventArgs args)
        {
            renderer = args.OpenGL.GetString(SharpGL.OpenGL.GL_RENDERER);
            if (args.OpenGL.GetError() != SharpGL.OpenGL.GL_NO_ERROR)
                throw new InvalidOperationException("OpenGL could not draw the C3D source.");
        }

        viewport.OpenGLDraw += OnDraw;
        try { viewport.DoRender(); }
        finally { viewport.OpenGLDraw -= OnDraw; }
        if (string.IsNullOrWhiteSpace(renderer))
            throw new InvalidOperationException("No OpenGL renderer confirmed a C3D frame.");
        return renderer;
    }

    private static RenderTargetBitmap? ReadPresentedFrame(OpenGLControl viewport, DispatcherFrame loop)
    {
        // SharpGL's draw event precedes the WPF Image source update and its layout pass.
        var pending = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(350) };
        timer.Tick += (_, _) => pending.Continue = false;
        timer.Start();
        try { Dispatcher.PushFrame(pending); }
        finally { timer.Stop(); }
        if (!loop.Continue) return null;
        viewport.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(viewport);
        int width = (int)Math.Round(viewport.ActualWidth * dpi.DpiScaleX);
        int height = (int)Math.Round(viewport.ActualHeight * dpi.DpiScaleY);
        var frame = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        frame.Render(viewport);
        return frame;
    }

    private static RenderTargetBitmap? TryReadPresentedGeometry(OpenGLControl viewport, DispatcherFrame loop)
    {
        var frame = ReadPresentedFrame(viewport, loop);
        if (frame is null) return null;

        // Only the viewport is sampled. The pinned background gradient peaks at RGB(28,35,43).
        var row = new int[frame.PixelWidth];
        for (int y = 0; y < frame.PixelHeight; y++)
        {
            frame.CopyPixels(new Int32Rect(0, y, row.Length, 1), row, row.Length * sizeof(int), 0);
            if (row.Any(pixel => (pixel & 0x00C0C0C0) != 0)) return frame;
        }
        return null;
    }

#if OVL_VIEWER_CAPTURE
    private static void ChangeTestCamera(OpenVisionThreeDViewerControl viewer)
    {
        var camera = viewer.CaptureCameraState();
        viewer.TryApplyCameraState(camera with
        {
            YawDegrees = camera.YawDegrees + 12,
            OrthographicHeight = camera.OrthographicHeight * 0.85,
            Distance = camera.Distance * 0.85
        });
    }

    private static void CaptureFrame(RenderTargetBitmap frame, string path)
    {
        string? root = Environment.GetEnvironmentVariable("OPENVISIONLAB_TEST_STORAGE_ROOT");
        if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(path)
            || !string.Equals(Path.GetPathRoot(path), @"D:\", StringComparison.OrdinalIgnoreCase)
            || !Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected an isolated PNG capture path under the D: test root.");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        encoder.Save(file);
    }
#endif

    private static async Task ReadCommandsAsync(Dispatcher dispatcher, HwndSource source, DispatcherFrame loop,
        Action? changeTestCamera, Action<ViewerCommand> applyCommand)
    {
        try
        {
            while (Console.ReadLine() is string line && line != "close")
            {
                if (line == "test-camera" && changeTestCamera is not null)
                {
                    await dispatcher.InvokeAsync(() => { if (loop.Continue) changeTestCamera(); });
                    continue;
                }
                if (line.StartsWith('{'))
                {
                    var command = JsonSerializer.Deserialize<ViewerCommand>(line)
                        ?? throw new InvalidDataException("Expected a 3D viewer command.");
                    await dispatcher.InvokeAsync(() => { if (loop.Continue) applyCommand(command); });
                    continue;
                }
                if (line.Split(' ') is not ["size", var w, var h] || !int.TryParse(w, out int width)
                    || !int.TryParse(h, out int height) || width <= 0 || height <= 0)
                    break;
                await dispatcher.InvokeAsync(() =>
                {
                    if (loop.Continue && !MoveWindow(source.Handle, 0, 0, width, height, true))
                        loop.Continue = false;
                });
            }
        }
        catch (IOException) { /* Parent pipe closed. */ }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Reply(new { Ready = false, Error = error.GetBaseException().Message });
        }
        finally { loop.Continue = false; }
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool MoveWindow(nint hwnd, int x, int y, int width, int height, bool repaint);
}
