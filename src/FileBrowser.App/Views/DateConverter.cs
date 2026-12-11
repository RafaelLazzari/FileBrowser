using System.Globalization;
using Avalonia.Data.Converters;

namespace FileBrowser.App.Views;

/// <summary>DateTimeOffset? (ViewModel) ↔ DateTime? (CalendarDatePicker), na data local.</summary>
public sealed class DateConverter : IValueConverter
{
    public static DateConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DateTimeOffset date ? date.LocalDateTime.Date : null;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DateTime date ? new DateTimeOffset(DateTime.SpecifyKind(date.Date, DateTimeKind.Local)) : null;
}
