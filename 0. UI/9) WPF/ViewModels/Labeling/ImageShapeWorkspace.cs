using OpenVisionLab.Mvvm;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;

namespace MvcVisionSystem
{
    internal sealed record ImageShapeSource(object Image, string Path, System.Drawing.Size Size, string Recipe,
        IReadOnlyList<(string Name, bool IsArchived)> Classes, int ActiveClass)
    {
        internal bool Matches(ImageShapeSource current) => current != null && ReferenceEquals(Image, current.Image)
            && Path == current.Path && Size == current.Size && Recipe == current.Recipe && Classes.SequenceEqual(current.Classes);
    }

    /// <summary>Owns one image's independent shape session and guards delayed open/save against workspace changes.</summary>
    public sealed class ImageShapeWorkspace : WpfObservableViewModel, IDisposable
    {
        private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        private readonly Func<bool> available;
        private readonly Action changed;
        private readonly Action savingChanged;
        private Func<ImageShapeSource> capture;
        private Action<string> openFailed;
        private CancellationTokenSource opening;
        private ImageShapeSource source;
        private bool disposed;

        internal ImageShapeWorkspace(Func<bool> available, Action changed, Action savingChanged)
        {
            this.available = available;
            this.changed = changed;
            this.savingChanged = savingChanged;
            OpenCommand = new RelayCommand(() => _ = OpenAsync(), CanOpen);
        }

        public ImageShapeSession Session { get; private set; }
        public bool IsActive => Session != null;
        public bool IsOpening => opening != null;
        public RelayCommand OpenCommand { get; }

        internal void Configure(Func<ImageShapeSource> current, Action<string> report)
        {
            capture = current;
            openFailed = report;
        }

        private bool CanOpen() => !disposed && available() && !IsOpening && !IsActive && capture?.Invoke() != null;

        internal async Task OpenAsync()
        {
            if (disposed || !available() || IsOpening || IsActive || capture?.Invoke() is not { } input) return;
            using var request = opening = new CancellationTokenSource();
            var token = request.Token;
            ImageShapeSession prepared = null;
            string errorText = null;
            NotifyState();
            try
            {
                prepared = await Task.Run(() => ImageShapeSession.Load(input.Path, input.Size, input.Classes, token), token);
                if (token.IsCancellationRequested || disposed || !input.Matches(capture())) return;
                if (prepared.Classes.Any(item => item.Index == input.ActiveClass))
                    prepared.ClassIndex = input.ActiveClass;
                source = input;
                Session = prepared;
                prepared = null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsInputFailure(error))
            {
                errorText = error.Message;
            }
            finally
            {
                prepared?.Dispose();
                if (request == opening)
                {
                    opening = null;
                    if (!disposed) NotifyState();
                }
            }
            if (errorText != null && !token.IsCancellationRequested && !disposed)
                openFailed?.Invoke(errorText);
        }

        internal async Task SaveAsync(Action<string> report)
        {
            var active = Session;
            var expected = source;
            if (disposed || active?.CanSave != true) return;
            bool CanCommit() => !dispatcher.HasShutdownStarted && dispatcher.Invoke(() =>
                !disposed && active == Session && expected.Matches(capture()));
            try
            {
                Task saving = active.SaveAsync(CanCommit);
                savingChanged();
                await saving;
            }
            catch (Exception error) when (IsInputFailure(error) || error is OperationCanceledException)
            {
                if (!disposed) report(error.Message);
            }
            finally
            {
                if (!disposed) savingChanged();
            }
        }

        private static bool IsInputFailure(Exception error) => error is IOException or InvalidDataException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Text.Json.JsonException
            or System.Runtime.InteropServices.ExternalException;

        internal void CancelOpen()
        {
            opening?.Cancel();
            opening = null;
            if (!disposed) NotifyState();
        }

        internal void Close()
        {
            Session?.Dispose();
            Session = null;
            source = null;
            if (!disposed) NotifyState();
        }

        private void NotifyState()
        {
            OnPropertyChanged(nameof(Session));
            OnPropertyChanged(nameof(IsOpening));
            OnPropertyChanged(nameof(IsActive));
            changed();
            CommandManager.InvalidateRequerySuggested();
        }

        public void Dispose()
        {
            disposed = true;
            CancelOpen();
            Close();
            capture = null;
            openFailed = null;
        }
    }
}
