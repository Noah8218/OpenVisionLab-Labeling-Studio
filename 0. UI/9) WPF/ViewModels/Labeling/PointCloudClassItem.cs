using OpenVisionLab.Mvvm;
using System;
using System.Windows.Media;

namespace MvcVisionSystem
{
    public sealed class PointCloudClassItem : WpfObservableViewModel
    {
        private readonly Action visibilityChanged;
        private int count;
        private bool visible = true;
        private bool active;

        internal PointCloudClassItem(string name, int argb, Action visibilityChanged, Action<PointCloudClassItem> select)
        {
            Name = name;
            Argb = argb;
            var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
            brush.Freeze();
            Color = brush;
            this.visibilityChanged = visibilityChanged;
            SelectCommand = new RelayCommand(() => select(this));
        }

        public string Name { get; }
        public Brush Color { get; }
        internal int Argb { get; }
        public int Count { get => count; internal set => SetProperty(ref count, value); }
        public bool IsActive { get => active; internal set => SetProperty(ref active, value); }
        public bool IsVisible
        {
            get => visible;
            set
            {
                if (SetProperty(ref visible, value))
                    visibilityChanged();
            }
        }
        // The batch already rendered this class as visible. Do not enqueue another refresh.
        internal void RevealAfterAssignment() => SetProperty(ref visible, true, nameof(IsVisible));

        public RelayCommand SelectCommand { get; }
    }
}
