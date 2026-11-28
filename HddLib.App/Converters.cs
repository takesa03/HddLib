using System.Globalization;
using System.Windows.Data;
using HddLib.Data;

namespace HddLib.App;

/// <summary>バイト数を「1.2 GB」のように表示する。</summary>
public sealed class SizeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is long l ? VolumeRepository.FormatSize(l) : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>DB の UTC 日時文字列を日本時間（PC の時刻）で表示する。</summary>
public sealed class UtcTextToLocalConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => Format(value as string);

    public static string Format(string? utc)
        => utc != null && DateTime.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
            ? t.ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture)
            : "-";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>FILETIME（UTC）を日本時間（PC の時刻）で表示する。</summary>
public sealed class FileTimeToLocalConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is long ft && ft > 0 ? DateTime.FromFileTimeUtc(ft).ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture) : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
