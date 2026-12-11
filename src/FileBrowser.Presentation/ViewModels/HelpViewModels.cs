using FileBrowser.Presentation.Localization;

namespace FileBrowser.Presentation.ViewModels;

public sealed record ShortcutRow(string Keys, string Action);

/// <summary>Ajuda → Atalhos de teclado (F1).</summary>
public sealed class ShortcutsViewModel : DialogViewModel
{
    public override string Title => Localizer.T("Atalhos de teclado");

    public override string? ConfirmText => null;

    public IReadOnlyList<ShortcutRow> Shortcuts { get; } =
    [
        new("F1", "Esta lista de atalhos"),
        new("Ctrl+Alt+N", "Adicionar conta"),
        new("Enter", "Abrir a pasta selecionada"),
        new("Backspace", "Pasta acima"),
        new("F5", "Atualizar a pasta"),
        new("Ctrl+Shift+N", "Nova pasta"),
        new("F2", "Renomear"),
        new("Delete", "Excluir a seleção (pede confirmação)"),
        new("Ctrl+U", "Enviar arquivos para a pasta atual"),
        new("Ctrl+D", "Baixar a seleção"),
        new("Ctrl+C / Ctrl+X", "Copiar / recortar a seleção (para outro bucket ou conta)"),
        new("Ctrl+V", "Colar na pasta atual"),
        new("Ctrl+F", "Busca recursiva na pasta atual"),
        new("Ctrl+L", "Gerar URLs de compartilhamento"),
        new("Arrastar e soltar", "Enviar arquivos e pastas do Windows para a lista (ou para uma pasta da lista)"),
    ];
}

/// <summary>Mensagem simples só de leitura (Sobre, avisos).</summary>
public sealed class MessageViewModel(string title, string message) : DialogViewModel
{
    public override string Title => title;

    public override string? ConfirmText => null;

    public string Message => message;
}

/// <summary>Atualização automática (Velopack no app instalado).</summary>
public interface IUpdateService
{
    string CurrentVersion { get; }

    /// <summary>Versão nova disponível, ou null se já está atualizado. InvalidOperationException = não é possível verificar (motivo na mensagem).</summary>
    Task<string?> FindUpdateAsync(CancellationToken cancellationToken = default);

    /// <summary>Baixa a versão encontrada e reinicia o aplicativo nela.</summary>
    Task DownloadAndRestartAsync(CancellationToken cancellationToken = default);
}
