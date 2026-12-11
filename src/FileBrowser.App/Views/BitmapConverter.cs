using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;

namespace FileBrowser.App.Views;

/// <summary>byte[] (conteúdo de uma imagem) → Bitmap para o Preview. Formato não suportado vira imagem vazia.</summary>
public sealed class BitmapConverter : IValueConverter
{
    public static BitmapConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not byte[] { Length: > 0 } bytes)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(bytes);
            return new Bitmap(stream);
        }
#pragma warning disable CA1031 // decodificação de imagem: qualquer falha (formato não suportado, arquivo corrompido) = sem imagem
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
