using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace MvcVisionSystem
{
    public partial class C3DRejectionDialog : Window
    {
        public C3DRejectionDialog(C3DRejectionDraft draft)
        {
            ArgumentNullException.ThrowIfNull(draft);
            InitializeComponent();
            DataContext = draft;
        }

        protected override void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);
            FocusField(RejectionDetail.IsVisible ? RejectionDetail : RejectionReason);
        }

        private void FocusField(UIElement field)
        {
            FocusManager.SetFocusedElement(this, field);
            field.Focus();
        }

        private void OnDialogSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (IsLoaded && e.HeightChanged && e.PreviousSize.Height > 0 && double.IsFinite(Top))
                Top += (e.PreviousSize.Height - e.NewSize.Height) / 2;
        }

        private void OnDetailVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is true && !RejectionReason.IsDropDownOpen)
                FocusDetailAfterSelection();
        }

        private void OnReasonClosed(object sender, EventArgs e) => FocusDetailAfterSelection();

        private void FocusDetailAfterSelection()
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (IsVisible && RejectionDetail.IsVisible && !RejectionReason.IsDropDownOpen)
                    FocusField(RejectionDetail);
            }, DispatcherPriority.Input);
        }

        private void OnSubmitClick(object sender, RoutedEventArgs e)
        {
            if (RejectionSubmit.IsEnabled)
                DialogResult = true;
        }

        private void OnCloseClick(object sender, RoutedEventArgs e) => DialogResult = false;
    }
}
