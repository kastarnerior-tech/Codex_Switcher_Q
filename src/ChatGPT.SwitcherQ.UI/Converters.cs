using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using ChatGPT.SwitcherQ.Core;

namespace ChatGPT.SwitcherQ.UI;

public sealed class HexToBrushConverter : IValueConverter
{
    private static readonly ConcurrentDictionary<(string Hex, byte Alpha), SolidColorBrush> Cache = new();
    private static readonly SolidColorBrush FallbackBrush = CreateFrozen(Color.FromRgb(0xFF, 0x8A, 0x5B));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string hex || string.IsNullOrWhiteSpace(hex))
            return FallbackBrush;

        byte alpha = 255;
        if (parameter is string alphaStr && byte.TryParse(alphaStr, out var parsedAlpha))
            alpha = parsedAlpha;

        var key = (hex.Trim().ToUpperInvariant(), alpha);
        return Cache.GetOrAdd(key, static k =>
        {
            try
            {
                if (ColorConverter.ConvertFromString(k.Hex) is Color c)
                {
                    if (k.Alpha < 255)
                        c = Color.FromArgb(k.Alpha, c.R, c.G, c.B);
                    return CreateFrozen(c);
                }
            }
            catch { }
            return k.Alpha < 255
                ? CreateFrozen(Color.FromArgb(k.Alpha, 0xFF, 0x8A, 0x5B))
                : FallbackBrush;
        });
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(Color c)
    {
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (parameter is string s && s == "Invert") flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var present = value is string str ? !string.IsNullOrWhiteSpace(str) : value is not null;
        if (parameter is string s && s == "Invert") present = !present;
        return present ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class StatusToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush RunningFg = Freeze(Color.FromRgb(0x5E, 0xEA, 0xD4));
    private static readonly SolidColorBrush RunningBg = Freeze(Color.FromArgb(0x36, 0x13, 0x4E, 0x4A));
    private static readonly SolidColorBrush StartingFg = Freeze(Color.FromRgb(0xFF, 0xC2, 0x6B));
    private static readonly SolidColorBrush StartingBg = Freeze(Color.FromArgb(0x36, 0x5E, 0x3A, 0x12));
    private static readonly SolidColorBrush AuthFg = Freeze(Color.FromRgb(0xB5, 0x9B, 0xFF));
    private static readonly SolidColorBrush AuthBg = Freeze(Color.FromArgb(0x36, 0x46, 0x2E, 0x75));
    private static readonly SolidColorBrush ErrorFg = Freeze(Color.FromRgb(0xFF, 0x64, 0x78));
    private static readonly SolidColorBrush ErrorBg = Freeze(Color.FromArgb(0x3F, 0x69, 0x1E, 0x2B));
    private static readonly SolidColorBrush IdleFg = Freeze(Color.FromRgb(0xA7, 0xA1, 0xB3));
    private static readonly SolidColorBrush IdleBg = Freeze(Color.FromArgb(0x30, 0x2B, 0x27, 0x38));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var isBg = parameter is string p && p == "Bg";
        var s = value is ProfileRuntimeStatus st ? st : ProfileRuntimeStatus.NotRunning;
        return (s, isBg) switch
        {
            (ProfileRuntimeStatus.Running, false) => RunningFg,
            (ProfileRuntimeStatus.Running, true) => RunningBg,
            (ProfileRuntimeStatus.Starting, false) => StartingFg,
            (ProfileRuntimeStatus.Starting, true) => StartingBg,
            (ProfileRuntimeStatus.AuthRequired, false) => AuthFg,
            (ProfileRuntimeStatus.AuthRequired, true) => AuthBg,
            (ProfileRuntimeStatus.LaunchError, false) => ErrorFg,
            (ProfileRuntimeStatus.LaunchError, true) => ErrorBg,
            (_, false) => IdleFg,
            (_, true) => IdleBg,
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

public sealed class IconKeyToGeometryConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = (value as string)?.ToLowerInvariant() switch
        {
            "briefcase" => "GeoBriefcase",
            "user" => "GeoUser",
            "code" => "GeoCode",
            "rocket" => "GeoRocket",
            "shield" => "GeoShield",
            "globe" => "GeoGlobe",
            "layers" => "GeoLayers",
            "flame" => "GeoFlame",
            "star" => "GeoStar",
            "terminal" => "GeoTerminal",
            "bot" => "GeoBot",
            "plus" => "GeoPlus",
            _ => "GeoSparkles"
        };
        return Application.Current?.TryFindResource(key) as Geometry ?? Geometry.Empty;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
