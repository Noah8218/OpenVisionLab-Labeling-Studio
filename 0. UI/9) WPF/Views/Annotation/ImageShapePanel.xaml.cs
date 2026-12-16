using OpenVisionLab.Mvvm;
using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace MvcVisionSystem
{
    public partial class ImageShapePanel : UserControl
    {
        public ImageShapePanel()
        {
            InitializeComponent();
        }

        public WpfLocalizationViewModel LanguageViewModel => WpfLocalizationViewModel.Instance;

        internal void FocusClose() => ShapeClose.Focus();

        internal bool RoutesToEditorInput(KeyInputCommandArgs input)
        {
            if (input.OriginalSource == ShapeClass || ShapeClass.IsKeyboardFocusWithin || ShapeClass.IsDropDownOpen)
                return C3DReviewPanel.IsDefectNavigationKey(input, ShapeClass.IsDropDownOpen);
            if (input.OriginalSource == ShapePoint || ShapePoint.IsKeyboardFocusWithin || ShapePoint.IsDropDownOpen)
                return C3DReviewPanel.IsDefectNavigationKey(input, ShapePoint.IsDropDownOpen);
            if (input.OriginalSource == ShapeVisibility || ShapeVisibility.IsKeyboardFocusWithin || ShapeVisibility.IsDropDownOpen)
                return C3DReviewPanel.IsDefectNavigationKey(input, ShapeVisibility.IsDropDownOpen);

            if (IsNumericInput(ShapeX) || IsNumericInput(ShapeY) || IsNumericInput(ShapeWidth)
                || IsNumericInput(ShapeHeight) || IsNumericInput(ShapeAngle))
            {
                return input.Modifiers is ModifierKeys.None or ModifierKeys.Shift
                    || (input.Modifiers == ModifierKeys.Control || input.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
                        && input.Key is Key.A or Key.C or Key.X or Key.V or Key.Z or Key.Y or Key.Left or Key.Right
                            or Key.Home or Key.End or Key.Back or Key.Delete;
            }

            return input.Modifiers == ModifierKeys.None
                && (ShapeRail.IsKeyboardFocusWithin || ShapeObjects.IsKeyboardFocusWithin || input.OriginalSource == ShapeObjects)
                && input.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown;

            bool IsNumericInput(TextBox field) => input.OriginalSource == field || field.IsKeyboardFocusWithin;
        }

        private void OnCoordinateKeyDown(object sender, KeyEventArgs e)
        {
            if (DataContext is not ImageShapeSession session || Keyboard.Modifiers != ModifierKeys.None)
                return;
            if (e.Key == Key.Enter)
                session.CommitProperties();
            else if (e.Key == Key.Escape)
                session.Cancel();
            else
                return;
            e.Handled = true;
        }
    }

    public sealed class ImageShapeToolIndexConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is int index && index == int.Parse((string)parameter, CultureInfo.InvariantCulture);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is true ? int.Parse((string)parameter, CultureInfo.InvariantCulture) : Binding.DoNothing;
    }
}
