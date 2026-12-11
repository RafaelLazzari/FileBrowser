using Avalonia.Markup.Xaml;
using FileBrowser.Presentation.Localization;

namespace FileBrowser.App.Localization;

/// <summary>Texto traduzido no XAML: <c>{l:Tr 'Texto em português'}</c>. O idioma é fixado antes da janela abrir.</summary>
public sealed class TrExtension(string text) : MarkupExtension
{
    public string Text { get; } = text;

    public override object ProvideValue(IServiceProvider serviceProvider) => Localizer.T(Text);
}
