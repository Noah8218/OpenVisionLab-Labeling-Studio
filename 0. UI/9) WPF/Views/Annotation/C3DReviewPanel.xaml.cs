using OpenVisionLab.Mvvm;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MvcVisionSystem
{
    public partial class C3DReviewPanel : UserControl
    {
        public C3DReviewPanel()
        {
            InitializeComponent();
        }

        // Catalog tokens shared with translated commands must bypass the shell's reverse text lookup.
        public WpfLocalizationViewModel LanguageViewModel => WpfLocalizationViewModel.Instance;

        internal void FocusClose() => (PointCloudPanel.Visibility == Visibility.Visible ? PointCloudClose : C3DClose).Focus();

        private void OnGrowCountsLayout(object sender, RoutedEventArgs e)
        {
            var label = (TextBlock)sender;
            string counts = label.Tag as string ?? string.Empty;
            int split = counts.IndexOf(" →", System.StringComparison.Ordinal);
            if (split > 0 && label.ActualWidth > 0)
            {
                // Korean may wrap between syllables. Keep each count with its caption.
                var line = new System.Windows.Media.FormattedText(counts,
                    System.Globalization.CultureInfo.CurrentUICulture, label.FlowDirection,
                    new System.Windows.Media.Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch),
                    label.FontSize, label.Foreground, System.Windows.Media.VisualTreeHelper.GetDpi(label).PixelsPerDip);
                if (line.Width > label.ActualWidth)
                    counts = counts[..split] + "\n" + counts[(split + 1)..];
            }
            if (label.Text != counts) label.Text = counts;
        }

        private void OnReassignVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is true)
            {
                // RequerySuggested enables Cancel at Background priority, after Input.
                Dispatcher.InvokeAsync(() =>
                {
                    if (PointCloudReassign.IsVisible && !PointCloudReassign.IsKeyboardFocusWithin
                        && !PointCloudDefect.IsKeyboardFocusWithin && !PointCloudDefect.IsDropDownOpen)
                        PointCloudReassignCancel.Focus();
                }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            }
            else if (PointCloudPanel.IsVisible && PointCloudReassign.IsKeyboardFocusWithin)
                PointCloudCanvas.Focus();
        }

        private void OnGrowViewportActionClick(object sender, RoutedEventArgs e)
        {
            // Return focus before the camera action hides its button.
            PointCloudCanvas.Focus();
        }

        private void OnGrowExitClick(object sender, RoutedEventArgs e)
        {
            // Both commands collapse the focused button's panel.
            if (PointCloudGrowPanel.IsKeyboardFocusWithin) PointCloudGrowToggle.Focus();
        }

        private void OnToolbarSizeChanged(object sender, SizeChangedEventArgs e) => UpdateToolbarSpacing();

        private void OnToolbarDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is FrameworkElement { IsLoaded: true })
                UpdateToolbarSpacing();
        }

        private void UpdateToolbarSpacing()
        {
            bool compact = C3DToolbar.ActualWidth <= 688;
            bool saved = compact && C3DToolbar.DataContext is C3DReviewSession { HasSavedReviewAtOpen: true };
            double gap = saved ? 3 : compact ? 4 : 10;
            double padding = saved ? 4 : compact ? 7 : 12;
            double buttonPadding = saved ? 3 : compact ? 5 : 8;
            double controlGap = compact ? 4 : 8;
            var groupMargin = new Thickness(0, 0, gap, 0);
            C3DToolbar.Padding = new Thickness(padding, 0, padding, 0);
            C3DToolbarControls.Margin = new Thickness(0, 4, gap, 4);
            C3DTitle.Margin = ViewModes.Margin = groupMargin;
            C3DShowHeight.Margin = C3DShowInvalid.Margin = C3DShowCandidate.Margin = C3DShowChanges.Margin = groupMargin;
            C3DShowHeight.Padding = C3DShowInvalid.Padding = C3DShowCandidate.Padding = C3DShowChanges.Padding = new Thickness(controlGap, 0, 0, 0);
            ThreeD.Margin = Split.Margin = new Thickness(controlGap, 0, 0, 0);
            HeightMap.Padding = ThreeD.Padding = Split.Padding = C3DClose.Padding = C3DSingleCell.Padding =
                new Thickness(buttonPadding, 2, buttonPadding, 2);
            C3DCandidateCount.Margin = new Thickness(0, 0, compact ? 4 : 6, 0);
        }

        private void OnProfileSizeChanged(object sender, SizeChangedEventArgs e)
        {
            bool compact = e.NewSize.Width <= 688;
            double gap = compact ? 6 : 8;
            C3DProfileView.Margin = C3DProfileAuto.Margin = new Thickness(gap, 0, 0, 0);
            C3DProfileMinLabel.Margin = C3DProfileMaxLabel.Margin = new Thickness(gap, 0, 4, 0);
            C3DProfileMin.Width = C3DProfileMax.Width = compact ? 62 : 76;
            C3DProfileMin.Padding = C3DProfileMax.Padding = new Thickness(compact ? 3 : 6, 1, compact ? 3 : 6, 1);
        }

        private void OnRangeGotFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (((TextBox)sender).DataContext is C3DProfileViewModel profile)
                profile.BeginRangeEdit(sender == C3DProfileMin || sender == C3DSurfaceMin);
        }

        private void OnRangeLostFocus(object sender, KeyboardFocusChangedEventArgs e)
            => (((TextBox)sender).DataContext as C3DProfileViewModel)?.RestoreRangeText();

        private void OnRangeKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && ((TextBox)sender).DataContext is C3DProfileViewModel profile)
            {
                profile.RestoreRangeText();
                e.Handled = true;
            }
        }

        internal bool BlocksReviewShortcut(KeyInputCommandArgs input)
        {
            if (PointCloudPanel.Visibility == Visibility.Visible || input.Modifiers != ModifierKeys.Control
                || input.Key is not (Key.R or Key.Enter or Key.S or Key.Left or Key.Right))
                return false;

            return !ReviewEditor.IsEnabled || input.OriginalSource is TextBox or ComboBox or ComboBoxItem
                || Keyboard.FocusedElement is TextBox or ComboBox or ComboBoxItem
                || C3DDefect.IsKeyboardFocusWithin || C3DDefect.IsDropDownOpen
                || C3DProfileView.IsKeyboardFocusWithin || C3DProfileView.IsDropDownOpen
                || C3DAnalysisReference.IsKeyboardFocusWithin || C3DAnalysisReference.IsDropDownOpen
                || IsRangeInput(input, C3DProfileMin, C3DProfileMax) || IsRangeInput(input, C3DSurfaceMin, C3DSurfaceMax)
                || IsRangeInput(input, C3DAnalysisThreshold, C3DAnalysisMinimum);
        }

        private bool IsGridMoveKey(Key key, ModifierKeys modifiers) =>
            modifiers == ModifierKeys.None && key is (Key.Left or Key.Right or Key.Up or Key.Down)
            && (PointCloudCanvas.IsKeyboardFocused || PointCloudGridSnap.IsKeyboardFocused)
            && PointCloudCanvas.Session?.IsGridSnapEnabled == true;

        private void OnGridMoveKeyDown(object sender, KeyEventArgs e)
        {
            if (!IsGridMoveKey(e.Key, Keyboard.Modifiers))
                return;

            e.Handled = true;
            if (e.IsRepeat)
                return;

            var (dx, dy) = e.Key switch
            {
                Key.Left => (-1, 0),
                Key.Right => (1, 0),
                Key.Up => (0, -1),
                _ => (0, 1)
            };
            PointCloudCanvas.Session.MoveGrid(dx, dy);
        }

        internal bool RoutesToEditorInput(KeyInputCommandArgs input)
        {
            if (IsGridMoveKey(input.Key, input.Modifiers))
                return true;
            if (BlocksReviewShortcut(input))
            {
                // Preserve native Ctrl+Left/Right word navigation inside editable text.
                if (!ReviewEditor.IsEnabled || input.Key is not (Key.Left or Key.Right))
                    input.Handled = true;
                return true;
            }
            if (PointCloudPanel.IsVisible && (input.OriginalSource == PointCloudDefect
                || PointCloudDefect.IsKeyboardFocusWithin || PointCloudDefect.IsDropDownOpen))
                return IsDefectNavigationKey(input, PointCloudDefect.IsDropDownOpen);
            if (input.OriginalSource == PointCloudBrush || input.OriginalSource == PointCloudLasso
                || input.OriginalSource == PointCloudFront || input.OriginalSource == PointCloudThrough
                || input.OriginalSource == PointCloudGrowPositive || input.OriginalSource == PointCloudGrowNegative
                || input.OriginalSource == HeightMap || input.OriginalSource == ThreeD || input.OriginalSource == Split
                || input.OriginalSource == C3DSurfaceHeight || input.OriginalSource == C3DSurfaceGray)
                return input.Modifiers == ModifierKeys.None && input.Key is Key.Left or Key.Right or Key.Up or Key.Down;
            if (PointCloudTools.Visibility == Visibility.Visible)
            {
                if (input.OriginalSource == PointCloudGrowMethod || PointCloudGrowMethod.IsKeyboardFocusWithin || PointCloudGrowMethod.IsDropDownOpen)
                    return IsDefectNavigationKey(input, PointCloudGrowMethod.IsDropDownOpen);
                if (input.OriginalSource == PointCloudUp || PointCloudUp.IsKeyboardFocusWithin || PointCloudUp.IsDropDownOpen)
                    return IsDefectNavigationKey(input, PointCloudUp.IsDropDownOpen);
                if (input.OriginalSource == PointCloudFrontAxis || PointCloudFrontAxis.IsKeyboardFocusWithin || PointCloudFrontAxis.IsDropDownOpen)
                    return IsDefectNavigationKey(input, PointCloudFrontAxis.IsDropDownOpen);
            }
            if (C3DAnalysisPanel.Visibility == Visibility.Visible)
            {
                if (input.OriginalSource == C3DAnalysisRaised || input.OriginalSource == C3DAnalysisDepressed
                    || input.OriginalSource == C3DAnalysisFour || input.OriginalSource == C3DAnalysisEight)
                    return input.Modifiers == ModifierKeys.None && input.Key is Key.Left or Key.Right or Key.Up or Key.Down;
                if (input.OriginalSource == C3DAnalysisReference || C3DAnalysisReference.IsKeyboardFocusWithin || C3DAnalysisReference.IsDropDownOpen)
                    return IsDefectNavigationKey(input, C3DAnalysisReference.IsDropDownOpen);
            }
            if (C3DProfilePanel.Visibility == Visibility.Visible)
            {
                if (input.OriginalSource == C3DProfileX || input.OriginalSource == C3DProfileY)
                    return input.Modifiers == ModifierKeys.None && input.Key is Key.Left or Key.Right or Key.Up or Key.Down;
                if (input.OriginalSource == C3DProfileView || C3DProfileView.IsKeyboardFocusWithin || C3DProfileView.IsDropDownOpen)
                    return IsDefectNavigationKey(input, C3DProfileView.IsDropDownOpen);
            }
            if (C3DProfilePanel.Visibility == Visibility.Visible && IsRangeInput(input, C3DProfileMin, C3DProfileMax)
                || C3DSurfaceBar.Visibility == Visibility.Visible && IsRangeInput(input, C3DSurfaceMin, C3DSurfaceMax)
                || C3DAnalysisPanel.Visibility == Visibility.Visible && IsRangeInput(input, C3DAnalysisThreshold, C3DAnalysisMinimum)
                || PointCloudTools.Visibility == Visibility.Visible && IsRangeInput(input, PointCloudMin, PointCloudMax)
                || PointCloudGrowPanel.IsVisible && IsRangeInput(input, PointCloudGrowRadius, PointCloudGrowHops))
            {
                return input.Key != Key.Escape && (input.Modifiers is ModifierKeys.None or ModifierKeys.Shift
                    || (input.Modifiers == ModifierKeys.Control || input.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
                        && input.Key is Key.A or Key.C or Key.X or Key.V or Key.Z or Key.Y or Key.Left or Key.Right
                            or Key.Home or Key.End or Key.Back or Key.Delete);
            }
            if (input.OriginalSource != C3DDefect && !C3DDefect.IsKeyboardFocusWithin && !C3DDefect.IsDropDownOpen)
                return false;
            return IsDefectNavigationKey(input, C3DDefect.IsDropDownOpen);
        }

        private static bool IsRangeInput(KeyInputCommandArgs input, TextBox minimum, TextBox maximum) =>
            input.OriginalSource == minimum || input.OriginalSource == maximum || minimum.IsKeyboardFocusWithin || maximum.IsKeyboardFocusWithin;

        internal static bool IsDefectNavigationKey(KeyInputCommandArgs input, bool popupOpen)
        {
            if (input.Key == Key.Escape)
                return popupOpen;
            return input.Modifiers is ModifierKeys.None or ModifierKeys.Shift
                || input.Modifiers == ModifierKeys.Alt && input.Key is Key.Up or Key.Down;
        }
    }
}
