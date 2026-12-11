using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.ComponentModel;
using FileBrowser.Core.Abstractions;
using FileBrowser.Presentation.ViewModels;

namespace FileBrowser.Presentation;

/// <summary>Diálogos modais. A implementação real fica no App (Avalonia); os testes usam um falso.</summary>
public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK");

    /// <summary>Pede um texto. Devolve null se o usuário cancelar.</summary>
    Task<string?> PromptAsync(string title, string label, string initialValue = "");

    /// <summary>Abre o editor de conta. Devolve true se o usuário salvar.</summary>
    Task<bool> EditAccountAsync(AccountEditorViewModel editor);

    Task ShowErrorAsync(string title, string message);

    /// <summary>
    /// Abre o diálogo do ViewModel (o App escolhe a janela pelo tipo). Devolve true se o usuário confirmar.
    /// Antes de fechar com confirmação, a janela chama <see cref="DialogViewModel.ValidateAsync"/>.
    /// </summary>
    Task<bool> ShowDialogAsync(DialogViewModel dialog);

    /// <summary>Seletor de arquivos locais (vários). Lista vazia se cancelado.</summary>
    Task<IReadOnlyList<string>> PickFilesAsync(string title);

    /// <summary>Seletor de pasta local. Null se cancelado.</summary>
    Task<string?> PickFolderAsync(string title);

    /// <summary>Escolher onde salvar um arquivo local. Null se cancelado.</summary>
    Task<string?> PickSaveFileAsync(string title, string suggestedName);
}

public interface IClipboardService
{
    Task SetTextAsync(string text);
}

/// <summary>Executa na thread de UI (eventos do motor de transferências chegam de threads de fundo).</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

/// <summary>Executa na hora, na mesma thread (testes).</summary>
public sealed class ImmediateDispatcher : IUiDispatcher
{
    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
    }
}

/// <summary>Base dos diálogos com ViewModel próprio.</summary>
public abstract class DialogViewModel : ObservableObject
{
    public abstract string Title { get; }

    /// <summary>Texto do botão de confirmação (null = diálogo só de leitura, com "Fechar").</summary>
    public virtual string? ConfirmText => "OK";

    /// <summary>Mensagem de erro que impede confirmar, ou null.</summary>
    public virtual Task<string?> ValidateAsync() => Task.FromResult<string?>(null);
}

/// <summary>
/// Contas abertas no app (Id → provedor). O motor de transferências consulta daqui, de qualquer thread, qual provedor
/// usar para cada job.
/// </summary>
public sealed class ConnectedAccounts
{
    private readonly ConcurrentDictionary<Guid, IStorageProvider> _providers = new();

    public IStorageProvider? Get(Guid accountId) => _providers.GetValueOrDefault(accountId);

    public void Set(Guid accountId, IStorageProvider provider) => _providers[accountId] = provider;

    public void Remove(Guid accountId) => _providers.TryRemove(accountId, out _);
}
