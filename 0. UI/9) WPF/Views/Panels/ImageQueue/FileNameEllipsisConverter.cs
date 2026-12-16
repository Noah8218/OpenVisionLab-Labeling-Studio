using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace MvcVisionSystem
{
    public sealed class FileNameEllipsisConverter : IMultiValueConverter
    {
        private const string Ellipsis = "\u2026";
        private const int DefaultTailElements = 12;

        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values[0] is not string fileName)
                return string.Empty;

            if (values[1] is not TextBlock text || values[2] is not double width
                || width <= 0 || !double.IsFinite(width) || text.TextWrapping != TextWrapping.NoWrap)
                return fileName;

            var typeface = new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch);
            double pixelsPerDip = VisualTreeHelper.GetDpi(text).PixelsPerDip;
            double Measure(string value) => new FormattedText(value, culture, text.FlowDirection, typeface, text.FontSize,
                Brushes.Black, null, TextOptions.GetTextFormattingMode(text), pixelsPerDip).WidthIncludingTrailingWhitespace;

            if (Measure(fileName) <= width)
                return fileName;

            int[] elements = StringInfo.ParseCombiningCharacters(fileName);
            int tailStart = FindTailStart(fileName, elements);
            string tail = fileName[elements[tailStart]..];
            // A suffix with the sequence number takes priority over the prefix.
            if (Measure(Ellipsis + tail) > width)
            {
                int first = tailStart;
                int last = elements.Length;
                while (first < last)
                {
                    int middle = first + (last - first) / 2;
                    if (Measure(Ellipsis + fileName[elements[middle]..]) > width)
                        first = middle + 1;
                    else
                        last = middle;
                }

                return first == elements.Length ? Ellipsis : Ellipsis + fileName[elements[first]..];
            }

            int included = 0;
            int limit = tailStart;
            while (included < limit)
            {
                int middle = included + (limit - included + 1) / 2;
                if (Measure(fileName[..elements[middle]] + Ellipsis + tail) <= width)
                    included = middle;
                else
                    limit = middle - 1;
            }

            return fileName[..elements[included]] + Ellipsis + tail;
        }

        private static int FindTailStart(string fileName, int[] elements)
        {
            int defaultStart = Math.Max(0, elements.Length - DefaultTailElements);
            int separator = Math.Max(fileName.LastIndexOf('/'), fileName.LastIndexOf('\\'));
            int extension = fileName.LastIndexOf('.');
            if (extension <= separator + 1)
                extension = fileName.Length;

            int lastDigit = extension - 1;
            while (lastDigit > separator && !char.IsAsciiDigit(fileName[lastDigit]))
                lastDigit--;

            if (lastDigit <= separator)
                return defaultStart;

            int firstDigit = lastDigit;
            while (firstDigit > separator + 1 && char.IsAsciiDigit(fileName[firstDigit - 1]))
                firstDigit--;

            int serialStart = Array.BinarySearch(elements, firstDigit);
            if (serialStart < 0)
                serialStart = Math.Max(0, ~serialStart - 1);
            return Math.Min(defaultStart, serialStart);
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
