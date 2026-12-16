using OpenVisionLab;
using OpenVisionLab.Mvvm;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Point3d = OpenCvSharp.Point3d;

namespace MvcVisionSystem
{
    public sealed record PointCloudBoxMetric(string Axis, string Center, string Dimension, string Detail);

    /// <summary>Transient camera clipping and box preview. Neither is a defect label.</summary>
    public sealed class PointCloudToolsViewModel : WpfObservableViewModel
    {
        private readonly PointCloudSession session;
        private readonly PointCloudInput source;
        private readonly SemaphoreSlim worker = new(1, 1);
        private CancellationTokenSource pending;
        private int upIndex, frontIndex;
        private string minimumText = "0", maximumText = "100";
        private bool failed;

        internal PointCloudToolsViewModel(PointCloudSession session, PointCloudInput source)
        {
            this.session = session;
            this.source = source;
            ResetCommand = new RelayCommand(Reset);
            FitCommand = new RelayCommand(() => Update = FitAsync(), CanFit);
            Refresh();
        }

        internal Task Update { get; private set; } = Task.CompletedTask;
        internal PointCloudOrientedBox Box { get; private set; }
        internal double NearFraction { get; private set; }
        internal double FarFraction { get; private set; } = 1;
        public IReadOnlyList<string> Axes { get; } = Array.AsReadOnly(new[] { "Auto", "+X", "-X", "+Y", "-Y", "+Z", "-Z" });
        public IReadOnlyList<PointCloudBoxMetric> Metrics { get; private set; }
        public string MinimumText
        {
            get => minimumText;
            set { if (SetProperty(ref minimumText, value)) ApplyRange(); }
        }
        public string MaximumText
        {
            get => maximumText;
            set { if (SetProperty(ref maximumText, value)) ApplyRange(); }
        }
        public int UpIndex
        {
            get => upIndex;
            set { if ((uint)value < Axes.Count && SetProperty(ref upIndex, value)) ClearBox(); }
        }
        public int FrontIndex
        {
            get => frontIndex;
            set { if ((uint)value < Axes.Count && SetProperty(ref frontIndex, value)) ClearBox(); }
        }
        public bool ValidRange { get; private set; } = true;
        private bool Parallel => upIndex != 0 && frontIndex != 0 && (upIndex - 1) / 2 == (frontIndex - 1) / 2;
        public string Status => Parallel ? OpenVisionLanguageService.T("WpfPointCloud.AxisError")
            : failed ? OpenVisionLanguageService.T("WpfPointCloud.BoxError")
            : pending != null ? OpenVisionLanguageService.T("WpfPointCloud.Fitting") : string.Empty;

        public RelayCommand ResetCommand { get; }
        public RelayCommand FitCommand { get; }

        internal void RestoreRange()
        {
            if (ValidRange) return;
            minimumText = (NearFraction * 100).ToString("G15", CultureInfo.InvariantCulture);
            maximumText = (FarFraction * 100).ToString("G15", CultureInfo.InvariantCulture);
            ValidRange = true;
            OnPropertyChanged(nameof(MinimumText));
            OnPropertyChanged(nameof(MaximumText));
            OnPropertyChanged(nameof(ValidRange));
            CommandManager.InvalidateRequerySuggested();
        }

        private void Reset()
        {
            minimumText = "0";
            maximumText = "100";
            OnPropertyChanged(nameof(MinimumText));
            OnPropertyChanged(nameof(MaximumText));
            ApplyRange();
        }

        private void ApplyRange()
        {
            const NumberStyles style = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign;
            var culture = CultureInfo.InvariantCulture;
            bool lowParsed = double.TryParse(minimumText, style, culture, out double low);
            bool highParsed = double.TryParse(maximumText, style, culture, out double high);
            ValidRange = lowParsed && highParsed && low >= 0 && low < high && high <= 100;
            OnPropertyChanged(nameof(ValidRange));
            ClearBox();
            if (!ValidRange || (low / 100 == NearFraction && high / 100 == FarFraction)) return;
            NearFraction = low / 100;
            FarFraction = high / 100;
            session.ChangeDepth();
        }

        private bool CanFit() => session.CanFitBox && !Parallel && ValidRange && pending == null;

        private static Point3d? Axis(int index)
        {
            if (index == 0) return null;
            double sign = index % 2 == 1 ? 1 : -1;
            return index <= 2 ? new Point3d(sign, 0, 0)
                : index <= 4 ? new Point3d(0, sign, 0) : new Point3d(0, 0, sign);
        }

        private async Task FitAsync()
        {
            if (!CanFit()) return;
            using var request = pending = new CancellationTokenSource();
            var token = request.Token;
            var up = Axis(upIndex);
            var front = Axis(frontIndex);
            var selected = session.BoxSelection;
            Box = null;
            failed = false;
            Refresh();
            try
            {
                await worker.WaitAsync(token);
                try
                {
                    var fit = await Task.Run(() =>
                    {
                        var ids = new List<uint>();
                        for (int row = 0; row < source.PointCount; row++)
                        {
                            if ((row & 1023) == 0) token.ThrowIfCancellationRequested();
                            if (selected.IsSelected(row)) ids.Add(source.GetPointId(row).Value);
                        }
                        return PointCloudOrientedBox.Fit(source, ids, up, front, token);
                    }, token);
                    if (pending == request && !token.IsCancellationRequested) Box = fit;
                }
                finally { worker.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is ArgumentException or ArithmeticException or OpenCvSharp.OpenCVException)
            {
                if (pending == request) failed = true;
            }
            finally
            {
                if (pending == request)
                {
                    pending = null;
                    Refresh();
                }
            }
        }

        internal void ClearBox()
        {
            pending?.Cancel();
            pending = null;
            Box = null;
            failed = false;
            Refresh();
        }

        private void Refresh()
        {
            PointCloudBoxMetric Row(string axis, double? c, double? size)
            {
                string Format(double? value) => value?.ToString("G4", CultureInfo.InvariantCulture) ?? "—";
                return new(axis, Format(c), Format(size), c.HasValue ? FormattableString.Invariant($"{axis}  {c:R} / {size:R}  raw") : null);
            }
            Metrics = new[]
            {
                Row("X", Box?.Center.X, Box?.Dimensions.X),
                Row("Y", Box?.Center.Y, Box?.Dimensions.Y),
                Row("Z", Box?.Center.Z, Box?.Dimensions.Z)
            };
            OnPropertyChanged(nameof(Metrics));
            OnPropertyChanged(nameof(Status));
            session.RefreshOverlay();
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
