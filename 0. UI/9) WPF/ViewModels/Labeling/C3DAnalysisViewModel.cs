using OpenVisionLab;
using OpenVisionLab.Mvvm;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace MvcVisionSystem
{
    public sealed record C3DAnalysisMetric(string Name, string Candidate, string Mask, string Detail);

    /// <summary>Preview a single connected residual region. Only explicit apply calls the mask owner.</summary>
    public sealed class C3DAnalysisViewModel : WpfObservableViewModel
    {
        private readonly C3DReviewSession session;
        private readonly SemaphoreSlim worker = new(1, 1);
        private CancellationTokenSource pending;
        private IReadOnlyList<int> cells = Array.Empty<int>();
        private BitArray preview;
        private C3DDefectMeasurement candidate, mask;
        private bool canAdd, canRemove;
        private string statusKey;
        private string threshold = "1", minimum = "1";
        private int reference;
        private bool depressed, four;

        internal C3DAnalysisViewModel(C3DReviewSession session)
        {
            this.session = session;
            CalculateCommand = new RelayCommand(() => Update = CalculateAsync(), CanCalculate);
            AddCommand = new RelayCommand(() => Apply(true), () => CanApply && canAdd);
            RemoveCommand = new RelayCommand(() => Apply(false), () => CanApply && canRemove);
            RefreshLanguage();
        }

        internal int? Seed { get; private set; }
        internal Task Update { get; private set; } = Task.CompletedTask;
        internal IReadOnlyList<int> Cells => cells;
        internal bool Contains(int index) => preview != null && preview[index];
        private bool CanApply => session.IsAnalysis && session.CanSwitchView && !session.ShowChanges
            && session.ShowCandidate && pending == null;
        public int ReferenceIndex
        {
            get => reference;
            set { if (value is 0 or 1 && SetProperty(ref reference, value)) Invalidate(); }
        }
        public bool IsRaised { get => !depressed; set { if (value) IsDepressed = false; } }
        public bool IsDepressed
        {
            get => depressed;
            set
            {
                if (!SetProperty(ref depressed, value)) return;
                OnPropertyChanged(nameof(IsRaised));
                Invalidate();
            }
        }
        public bool IsEight { get => !four; set { if (value) IsFour = false; } }
        public bool IsFour
        {
            get => four;
            set
            {
                if (!SetProperty(ref four, value)) return;
                OnPropertyChanged(nameof(IsEight));
                Invalidate();
            }
        }
        public string Threshold
        {
            get => threshold;
            set { if (SetProperty(ref threshold, value)) Invalidate(); }
        }
        public string MinimumCells
        {
            get => minimum;
            set { if (SetProperty(ref minimum, value)) Invalidate(); }
        }
        public bool ValidThreshold => double.TryParse(threshold, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            && double.IsFinite(value) && value > 0;
        public bool ValidMinimum => int.TryParse(minimum, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            && value > 0 && value <= session.Source.SampleCount;
        public string Status => statusKey != null ? OpenVisionLanguageService.T(statusKey)
            : Seed is int index ? $"X {index % session.Source.Width}   Y {index / session.Source.Width}" : "";
        public IReadOnlyList<C3DAnalysisMetric> Metrics { get; private set; }
        public RelayCommand CalculateCommand { get; }
        public RelayCommand AddCommand { get; }
        public RelayCommand RemoveCommand { get; }

        internal void SetSeed(int? index)
        {
            Seed = index;
            Invalidate();
        }

        internal void Invalidate()
        {
            pending?.Cancel();
            pending = null;
            ClearPreview();
            NotifyResult();
        }

        private void ClearPreview()
        {
            statusKey = null;
            candidate = mask = null;
            canAdd = canRemove = false;
            cells = Array.Empty<int>();
            preview = null;
        }

        private bool CanCalculate() => session.IsAnalysis && session.CanSwitchView && pending == null
            && ValidThreshold && ValidMinimum;

        private async Task CalculateAsync()
        {
            if (!CanCalculate()) return;
            using var request = pending = new CancellationTokenSource();
            var token = request.Token;
            var source = session.Source;
            var seed = Seed;
            double limit = double.Parse(threshold, CultureInfo.InvariantCulture);
            int minimumCells = int.Parse(minimum, CultureInfo.InvariantCulture);
            bool local = reference == 1, raised = IsRaised;
            int neighbors = four ? 4 : 8;
            int[] current = session.CopyAnalysisMask();
            ClearPreview();
            statusKey = "WpfAnalysis.Busy";
            NotifyResult();
            try
            {
                await worker.WaitAsync(token);
                try
                {
                    var result = await Task.Run(() =>
                    {
                        var run = C3DMaskAnalysis.Analyze(source, seed, local, raised, limit, minimumCells, neighbors, token);
                        var measured = run.Measure(current, token);
                        var bits = new BitArray(source.SampleCount);
                        foreach (int cell in run.Cells)
                        {
                            token.ThrowIfCancellationRequested();
                            bits[cell] = true;
                        }
                        int overlap = current.Count(cell => bits[cell]);
                        return (run, measured, bits, overlap);
                    }, token);
                    if (request != pending || !session.IsAnalysis || token.IsCancellationRequested) return;
                    cells = result.run.Cells;
                    preview = result.bits;
                    candidate = result.run.Measurement;
                    mask = result.measured;
                    canAdd = result.overlap < cells.Count;
                    canRemove = result.overlap > 0;
                    statusKey = result.run.Deferred ? "WpfAnalysis.Deferred" : cells.Count == 0 ? "WpfAnalysis.Empty" : null;
                }
                finally { worker.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException or ArithmeticException)
            {
                if (request == pending) statusKey = "WpfAnalysis.Failed";
            }
            finally
            {
                if (request == pending)
                {
                    pending = null;
                    NotifyResult();
                }
            }
        }

        private void Apply(bool add)
        {
            if (CanApply && (add ? canAdd : canRemove))
                session.ApplyAnalysis(cells, add);
        }

        private void NotifyResult()
        {
            OnPropertyChanged(nameof(ValidThreshold));
            OnPropertyChanged(nameof(ValidMinimum));
            RefreshLanguage();
            session.NotifyAnalysis();
            CommandManager.InvalidateRequerySuggested();
        }

        internal void RefreshLanguage()
        {
            Metrics = new[]
            {
                Row("Area", "px²", m => m.Metrics?.ProjectedArea, true),
                Row("Height", "raw", m => m.Metrics?.MaximumHeight),
                Row("Depth", "raw", m => m.Metrics?.MaximumDepth),
                Row("Volume", "px²·raw", m => m.Metrics?.NetVolume),
                Row("Missing", "%", m => 100d * m.MissingCellCount / m.SelectedSamples.Count)
            };
            OnPropertyChanged(nameof(Metrics));
            OnPropertyChanged(nameof(Status));
        }

        private C3DAnalysisMetric Row(string key, string unit, Func<C3DDefectMeasurement, double?> value, bool length = false)
        {
            string Format(C3DDefectMeasurement m, string spec) =>
                m == null ? "—" : value(m)?.ToString(spec, CultureInfo.InvariantCulture) ?? "—";
            string Explain(C3DDefectMeasurement m)
            {
                if (m == null) return "—";
                string result = Format(m, "G12") + " " + unit;
                if (length && m.Metrics != null)
                    result += " · " + OpenVisionLanguageService.T("WpfAnalysis.Length") + " "
                        + m.Metrics.Length.ToString("G12", CultureInfo.InvariantCulture) + " px";
                return result;
            }
            string detail = OpenVisionLanguageService.T("WpfAnalysis.Candidate") + " " + Explain(candidate)
                + Environment.NewLine + "Mask " + Explain(mask);
            return new(OpenVisionLanguageService.T("WpfAnalysis." + key), Format(candidate, "G4"), Format(mask, "G4"), detail);
        }
    }
}
