using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using SafeDriveMover.Core.Models;

namespace SafeDriveMover.App.Converters;

internal static class PaletteBrushes
{
    public static readonly SolidColorBrush SafeBg = Freeze(23, 51, 38);       // #173326
    public static readonly SolidColorBrush SafeFg = Freeze(134, 239, 172);    // #86EFAC
    public static readonly SolidColorBrush CautionBg = Freeze(58, 40, 18);    // #3A2812
    public static readonly SolidColorBrush CautionFg = Freeze(253, 230, 138); // #FDE68A
    public static readonly SolidColorBrush BlockedBg = Freeze(59, 27, 32);    // #3B1B20
    public static readonly SolidColorBrush BlockedFg = Freeze(252, 165, 165); // #FCA5A5
    public static readonly SolidColorBrush NeutralBg = Freeze(39, 44, 56);    // #272C38
    public static readonly SolidColorBrush NeutralFg = Freeze(230, 234, 240); // #E6EAF0

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class SafetyLevelToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            SafetyLevel.Safe => PaletteBrushes.SafeBg,
            SafetyLevel.Caution => PaletteBrushes.CautionBg,
            SafetyLevel.Blocked => PaletteBrushes.BlockedBg,
            _ => PaletteBrushes.NeutralBg
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class SafetyLevelToTextBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            SafetyLevel.Safe => PaletteBrushes.SafeFg,
            SafetyLevel.Caution => PaletteBrushes.CautionFg,
            SafetyLevel.Blocked => PaletteBrushes.BlockedFg,
            _ => PaletteBrushes.NeutralFg
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class HealthStatusToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            HealthStatus.Healthy => PaletteBrushes.SafeBg,
            HealthStatus.LinkMissing => PaletteBrushes.CautionBg,
            _ => PaletteBrushes.BlockedBg
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class HealthStatusToTextBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            HealthStatus.Healthy => PaletteBrushes.SafeFg,
            HealthStatus.LinkMissing => PaletteBrushes.CautionFg,
            _ => PaletteBrushes.BlockedFg
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility.Visible;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is not null && !string.IsNullOrWhiteSpace(value.ToString()) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
