using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using MultiAudioRouter.Models;

namespace MultiAudioRouter.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        bool invert = parameter is string s && s.Equals("Invert", StringComparison.OrdinalIgnoreCase);
        if (invert)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is Visibility v && v == Visibility.Visible;
    }
}

public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is string s && !string.IsNullOrWhiteSpace(s)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class StringEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is not string s || string.IsNullOrEmpty(s)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class EqualityToVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length >= 2 && Equals(values[0], values[1]))
        {
            return Visibility.Visible;
        }

        return Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class DeviceTypeToGeometryConverter : IValueConverter
{
    private static readonly Geometry HeadphonesGeo = Geometry.Parse(
        "M12,3C7.03,3 3,7.03 3,12V19C3,20.1 3.9,21 5,21H8V13H5V12C5,8.13 8.13,5 12,5C15.87,5 19,8.13 19,12V13H16V21H19C20.1,21 21,20.1 21,19V12C21,7.03 16.97,3 12,3Z");

    // Original SoundOS wireless headset / radio-wave emblem (avoids Bluetooth SIG trademark rune).
    private static readonly Geometry BluetoothGeo = Geometry.Parse(
        "M12,4C7.58,4 4,7.58 4,12V17.5C4,18.88 5.12,20 6.5,20H8V13H6V12C6,8.69 8.69,6 12,6C15.31,6 18,8.69 18,12V13H16V20H17.5C18.88,20 20,18.88 20,17.5V12C20,7.58 16.42,4 12,4ZM12,9.2A2.8,2.8 0 0,0 9.2,12H10.7A1.3,1.3 0 0,1 13.3,12H14.8A2.8,2.8 0 0,0 12,9.2ZM12,11.8A1.2,1.2 0 1,0 12,14.2A1.2,1.2 0 1,0 12,11.8Z");

    private static readonly Geometry VirtualGeo = Geometry.Parse(
        "M4,6H20V16H4V6M2,4V18H22V4H2M7,9H9V13H7V9M11,8H13V14H11V8M15,10H17V12H15V10M8,20H16V22H8V20Z");

    private static readonly Geometry MonitorGeo = Geometry.Parse(
        "M21,3H3C1.9,3 1,3.9 1,5V17C1,18.1 1.9,19 3,19H8V21H16V19H21C22.1,19 23,18.1 23,17V5C23,3.9 22.1,3 21,3ZM21,17H3V5H21V17Z");

    private static readonly Geometry SpeakersGeo = Geometry.Parse(
        "M3,9V15H7L12,20V4L7,9H3ZM16.5,12C16.5,10.23 15.48,8.71 14,7.97V16.02C15.48,15.29 16.5,13.77 16.5,12ZM14,3.23V5.29C16.89,6.15 19,8.83 19,12C19,15.17 16.89,17.85 14,18.71V20.77C18.01,19.86 21,16.28 21,12C21,7.72 18.01,4.14 14,3.23Z");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is AudioDeviceType type
            ? type switch
            {
                AudioDeviceType.Headphones => HeadphonesGeo,
                AudioDeviceType.Bluetooth => BluetoothGeo,
                AudioDeviceType.Virtual => VirtualGeo,
                AudioDeviceType.Monitor => MonitorGeo,
                _ => SpeakersGeo
            }
            : SpeakersGeo;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class MuteToGeometryConverter : IValueConverter
{
    private static readonly Geometry UnmutedGeo = Geometry.Parse(
        "M3,9V15H7L12,20V4L7,9H3ZM16.5,12C16.5,10.23 15.48,8.71 14,7.97V16.02C15.48,15.29 16.5,13.77 16.5,12ZM14,3.23V5.29C16.89,6.15 19,8.83 19,12C19,15.17 16.89,17.85 14,18.71V20.77C18.01,19.86 21,16.28 21,12C21,7.72 18.01,4.14 14,3.23Z");

    private static readonly Geometry MutedGeo = Geometry.Parse(
        "M16.5,12C16.5,10.23 15.48,8.71 14,7.97V10.18L16.45,12.63C16.48,12.43 16.5,12.22 16.5,12ZM19,12C19,12.94 18.8,13.82 18.46,14.64L19.97,16.15C20.63,14.91 21,13.5 21,12C21,7.72 18.01,4.14 14,3.23V5.29C16.89,6.15 19,8.83 19,12ZM4.27,3L3,4.27L7.73,9H3V15H7L12,20V13.27L16.25,17.53C15.58,18.04 14.83,18.46 14,18.7V20.77C15.38,20.45 16.63,19.82 17.68,18.96L19.73,21L21,19.73L12,10.73L4.27,3ZM12,4L9.91,6.09L12,8.18V4Z");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is true ? MutedGeo : UnmutedGeo;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class LanAddressesConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => (value as string ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
