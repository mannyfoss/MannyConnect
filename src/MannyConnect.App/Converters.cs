using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace MannyConnect.App;

/// <summary>Maps a protocol badge ("RDP", "SSH", ...) to its colour.</summary>
public sealed class BadgeBrushConverter : IValueConverter
{
    public static readonly BadgeBrushConverter Instance = new();

    private static readonly Dictionary<string, IBrush> Brushes = new()
    {
        ["RDP"] = new SolidColorBrush(Color.Parse("#2F6FEB")),
        ["SSH"] = new SolidColorBrush(Color.Parse("#1F9D55")),
        ["VNC"] = new SolidColorBrush(Color.Parse("#C2410C")),
        ["TEL"] = new SolidColorBrush(Color.Parse("#7C3AED")),
        ["RLG"] = new SolidColorBrush(Color.Parse("#6D28D9")),
        ["RAW"] = new SolidColorBrush(Color.Parse("#64748B")),
        ["WEB"] = new SolidColorBrush(Color.Parse("#0891B2")),
        ["ICA"] = new SolidColorBrush(Color.Parse("#B91C1C")),
        ["APP"] = new SolidColorBrush(Color.Parse("#A16207")),
        ["PS"] = new SolidColorBrush(Color.Parse("#1D4ED8")),
        ["FTP"] = new SolidColorBrush(Color.Parse("#0F766E")),
        ["SMB"] = new SolidColorBrush(Color.Parse("#9333EA")),
    };

    private static readonly IBrush Fallback = new SolidColorBrush(Color.Parse("#64748B"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string s && Brushes.TryGetValue(s, out var b) ? b : Fallback;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StatusBrushConverter : IValueConverter
{
    public static readonly StatusBrushConverter Instance = new();
    private static readonly IBrush Running = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush Stopped = new SolidColorBrush(Color.Parse("#94A3B8"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Running : Stopped;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class LogLevelBrushConverter : IValueConverter
{
    public static readonly LogLevelBrushConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        "Error" => new SolidColorBrush(Color.Parse("#EF4444")),
        "Warning" => new SolidColorBrush(Color.Parse("#F59E0B")),
        _ => new SolidColorBrush(Color.Parse("#3B82F6")),
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Hides count pills when the count is zero, without changing layout size.</summary>
public sealed class CountOpacityConverter : IValueConverter
{
    public static readonly CountOpacityConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int i && i > 0 ? 1.0 : 0.0;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
