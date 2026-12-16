using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace MvcVisionSystem
{
    /// <summary>Display in source-grid coordinates. Derivatives use raw Z per grid sample, without physical calibration.</summary>
    public sealed class C3DProfileViewModel : WpfObservableViewModel
    {
        private enum Map { Height, Shading, Slope, Curvature, InvalidPercent }

        private readonly C3DHeightGridInput source;
        private readonly double heightMinimum;
        private readonly double heightMaximum;
        private Map map;
        private bool isX = true;
        private bool auto = true;
        private double minimum;
        private double maximum;
        private string minText;
        private string maxText;
        private bool editingMinimum;
        private bool editingMaximum;
        private CancellationTokenSource scan;

        private readonly bool wideBounds;

        internal C3DProfileViewModel(C3DHeightGridInput source, double minimumHeight, double maximumHeight, Action liveRangeChanged = null)
        {
            LiveRangeChanged = liveRangeChanged;
            wideBounds = liveRangeChanged != null;
            this.source = source;
            heightMinimum = minimumHeight;
            heightMaximum = maximumHeight;
            SetRange(heightMinimum, heightMaximum);
        }

        internal Action LiveRangeChanged { get; set; }
        public int Row { get; private set; }
        public int Column { get; private set; }
        public int CursorIndex => IsX ? Column : Row;
        public int Length => IsX ? source.Width : source.Height;
        public int MapRevision { get; private set; }
        public bool CanEditRange => !Auto && scan == null;
        internal Task RangeUpdate { get; private set; } = Task.CompletedTask;
        internal (double? Minimum, double? Maximum) ManualHeightRange =>
            map == Map.Height && !Auto && IsValidRange(minimum, maximum) ? (minimum, maximum) : (null, null);

        public string CoordinateText
        {
            get
            {
                double z = Raw(Row, Column);
                string value = double.IsFinite(z) ? ShortNumber(z) : "—";
                return $"X {Column}   Y {Row}   Z {value}";
            }
        }

        public bool IsX
        {
            get => isX;
            set { if (value) SelectAxis(true); }
        }

        public bool IsY
        {
            get => !isX;
            set { if (value) SelectAxis(false); }
        }

        public int MapIndex
        {
            get => (int)map;
            set
            {
                if ((uint)value > (int)Map.InvalidPercent || value == (int)map)
                    return;
                map = (Map)value;
                auto = true;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Auto));
                RangeUpdate = ResetRangeAsync();
                LiveRangeChanged?.Invoke();
            }
        }

        public bool Auto
        {
            get => auto;
            set
            {
                if (!SetProperty(ref auto, value))
                    return;
                if (auto)
                    RangeUpdate = ResetRangeAsync();
                else
                    OnPropertyChanged(nameof(CanEditRange));
                LiveRangeChanged?.Invoke();
            }
        }

        public string MinText
        {
            get => minText;
            set
            {
                if (CanEditRange && SetProperty(ref minText, value))
                {
                    editingMinimum = true;
                    if (LiveRangeChanged != null)
                        ApplyEditedBounds();
                }
            }
        }

        public string MaxText
        {
            get => maxText;
            set
            {
                if (CanEditRange && SetProperty(ref maxText, value))
                {
                    editingMaximum = true;
                    if (LiveRangeChanged != null)
                        ApplyEditedBounds();
                }
            }
        }

        internal void PointAt(int row, int column)
        {
            if ((uint)row >= source.Height || (uint)column >= source.Width || row == Row && column == Column)
                return;
            Row = row;
            Column = column;
            OnPropertyChanged(nameof(Row));
            OnPropertyChanged(nameof(Column));
            OnPropertyChanged(nameof(CursorIndex));
            OnPropertyChanged(nameof(CoordinateText));
        }

        internal double ReadZ(int index) => IsX ? Raw(Row, index) : Raw(index, Column);

        internal byte? Tone(int row, int column)
        {
            if (scan != null)
                return null;
            double value = Sample(map, row, column);
            if (!double.IsFinite(value))
                return null;
            if (value <= minimum) return 0;
            if (value >= maximum) return 255;
            return (byte)Math.Round(255 * ((value - minimum) / (maximum - minimum)), MidpointRounding.AwayFromZero);
        }

        internal void BeginRangeEdit(bool minimumField)
        {
            if (!CanEditRange)
                return;
            if (minimumField)
                MinText = minimum.ToString("R", CultureInfo.InvariantCulture);
            else
                MaxText = maximum.ToString("R", CultureInfo.InvariantCulture);
        }

        internal void ApplyHeightRange((double? Minimum, double? Maximum) range)
        {
            auto = !range.Minimum.HasValue;
            SetRange(range.Minimum ?? heightMinimum, range.Maximum ?? heightMaximum);
            OnPropertyChanged(nameof(Auto));
        }

        internal void RestoreRangeText()
        {
            if (!CanEditRange)
                return;
            ApplyEditedBounds();
            DisplayBounds();
        }

        private void ApplyEditedBounds()
        {
            // The unfocused endpoint displays a rounded value. Keep its original precision.
            double low = editingMinimum ? ParseBound(minText) : minimum;
            double high = editingMaximum ? ParseBound(maxText) : maximum;
            if (!IsValidRange(low, high) || (low == minimum && high == maximum))
                return;
            minimum = low;
            maximum = high;
            RefreshMap();
            LiveRangeChanged?.Invoke();
        }

        private static bool IsValidRange(double low, double high) => high > low && double.IsFinite(high - low);

        private static double ParseBound(string text) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : double.NaN;

        private static string ShortNumber(double value)
        {
            // Match the six significant digits and exponent thresholds of the HTML coordinate readout.
            string text = value.ToString("g6", CultureInfo.InvariantCulture);
            int e = text.IndexOf('e');
            if (e < 0)
                return text;
            int exponent = int.Parse(text.AsSpan(e + 1), CultureInfo.InvariantCulture);
            if (exponent is >= -6 and < 0)
                return ParseBound(text).ToString("0.###########", CultureInfo.InvariantCulture);
            return text[..e] + "e" + exponent.ToString("+0;-0;0", CultureInfo.InvariantCulture);
        }

        private static string FormatBound(double value)
        {
            string text = ShortNumber(value);
            return text.Length <= 7 ? text : value.ToString("0.00e-0", CultureInfo.InvariantCulture);
        }

        private void DisplayBounds()
        {
            editingMinimum = editingMaximum = false;
            minText = wideBounds ? ShortNumber(minimum) : FormatBound(minimum);
            maxText = wideBounds ? ShortNumber(maximum) : FormatBound(maximum);
            OnPropertyChanged(nameof(MinText));
            OnPropertyChanged(nameof(MaxText));
        }

        internal void Cancel()
        {
            scan?.Cancel();
            scan = null;
        }

        private void SelectAxis(bool horizontal)
        {
            if (isX == horizontal)
                return;
            isX = horizontal;
            OnPropertyChanged(nameof(IsX));
            OnPropertyChanged(nameof(IsY));
            OnPropertyChanged(nameof(Length));
            OnPropertyChanged(nameof(CursorIndex));
        }

        private void SetRange(double low, double high)
        {
            minimum = low;
            maximum = high > low ? high : Math.Max(low + 1, Math.BitIncrement(low));
            DisplayBounds();
            OnPropertyChanged(nameof(CanEditRange));
            RefreshMap();
        }

        private void RefreshMap()
        {
            MapRevision++;
            OnPropertyChanged(nameof(MapRevision));
        }

        private async Task ResetRangeAsync()
        {
            Cancel();
            Map mode = map;
            switch (mode)
            {
                case Map.Height:
                    SetRange(heightMinimum, heightMaximum);
                    return;
                case Map.Shading:
                    SetRange(0, 1);
                    return;
                case Map.InvalidPercent:
                    SetRange(0, 100);
                    return;
            }

            // Only slope and curvature need a full scan. Never scan a large grid on the input thread.
            if (source.SampleCount < 65536)
            {
                var range = FindRange(mode, CancellationToken.None);
                SetRange(range.Low, range.High);
                return;
            }
            using var request = new CancellationTokenSource();
            scan = request;
            minText = maxText = "";
            OnPropertyChanged(nameof(MinText));
            OnPropertyChanged(nameof(MaxText));
            OnPropertyChanged(nameof(CanEditRange));
            RefreshMap();
            try
            {
                var range = await Task.Run(() => FindRange(mode, request.Token), request.Token);
                if (scan == request)
                {
                    scan = null;
                    SetRange(range.Low, range.High);
                }
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                // A newer display mode or a closed profile owns the viewport.
            }
        }

        private (double Low, double High) FindRange(Map mode, CancellationToken token)
        {
            double low = double.PositiveInfinity, high = double.NegativeInfinity;
            if (source.Width < 3 || source.Height < 3)
                return (0, 1);
            for (int y = 1; y < source.Height - 1; y++)
            {
                for (int x = 1; x < source.Width - 1; x++)
                {
                    if ((x & 4095) == 1)
                        token.ThrowIfCancellationRequested();
                    double value = Sample(mode, y, x);
                    if (!double.IsFinite(value))
                        continue;
                    low = Math.Min(low, value);
                    high = Math.Max(high, value);
                }
            }
            return double.IsFinite(low) ? (low, high) : (0, 1);
        }

        private double Raw(int y, int x) => source.IsSampleValid(y, x) ? source.GetSample(y, x) : double.NaN;

        private double Sample(Map mode, int y, int x)
        {
            if (mode == Map.InvalidPercent)
            {
                int total = 0, invalid = 0;
                for (int row = Math.Max(0, y - 1); row <= Math.Min(source.Height - 1, y + 1); row++)
                {
                    for (int col = Math.Max(0, x - 1); col <= Math.Min(source.Width - 1, x + 1); col++)
                    {
                        total++;
                        if (!source.IsSampleValid(row, col))
                            invalid++;
                    }
                }
                return 100.0 * invalid / total;
            }

            double z = Raw(y, x);
            if (mode == Map.Height || !double.IsFinite(z))
                return z;
            if (x == 0 || y == 0 || x == source.Width - 1 || y == source.Height - 1)
                return double.NaN;
            double left = Raw(y, x - 1), right = Raw(y, x + 1);
            double top = Raw(y - 1, x), bottom = Raw(y + 1, x);
            double dx = (right - left) / 2, dy = (bottom - top) / 2;
            double norm = dx * dx + dy * dy;
            if (mode == Map.Slope)
                return Math.Sqrt(norm);
            if (mode == Map.Shading)
                return Math.Max(0, (dx + dy + 2) / Math.Sqrt(6 * (1 + norm)));

            // Signed mean curvature of Z(X,Y). Missing neighbors propagate as gaps.
            double dxx = left - 2 * z + right, dyy = top - 2 * z + bottom;
            double dxy = (Raw(y + 1, x + 1) - Raw(y + 1, x - 1) - Raw(y - 1, x + 1) + Raw(y - 1, x - 1)) / 4;
            return ((1 + dy * dy) * dxx - 2 * dx * dy * dxy + (1 + dx * dx) * dyy) / (2 * (1 + norm) * Math.Sqrt(1 + norm));
        }
    }
}
