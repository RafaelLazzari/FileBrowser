using System.Globalization;

namespace FileBrowser.Presentation;

public static class Format
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Bytes(long? bytes, CultureInfo? culture = null)
    {
        if (bytes is null)
        {
            return string.Empty;
        }

        culture ??= CultureInfo.CurrentCulture;
        double value = bytes.Value;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? string.Create(culture, $"{bytes.Value} B")
            : string.Create(culture, $"{value:0.#} {Units[unit]}");
    }

    public static string Date(DateTimeOffset? value, CultureInfo? culture = null) =>
        value?.ToLocalTime().ToString("g", culture ?? CultureInfo.CurrentCulture) ?? string.Empty;

    public static string Count(long value, CultureInfo? culture = null) =>
        value.ToString("N0", culture ?? CultureInfo.CurrentCulture);
}
