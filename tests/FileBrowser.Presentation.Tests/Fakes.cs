using FileBrowser.Presentation.ViewModels;

namespace FileBrowser.Presentation.Tests;

/// <summary>Diálogos roteirizados: cada teste define as respostas.</summary>
internal sealed class FakeDialogs : IDialogService
{
    public Queue<string?> PromptAnswers { get; } = new();

    public bool ConfirmAnswer { get; set; } = true;

    public List<string> Errors { get; } = [];

    public List<string> Confirmations { get; } = [];

    public Func<AccountEditorViewModel, bool>? OnEditAccount { get; set; }

    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK")
    {
        Confirmations.Add(message);
        return Task.FromResult(ConfirmAnswer);
    }

    public Task<string?> PromptAsync(string title, string label, string initialValue = "") =>
        Task.FromResult(PromptAnswers.Count > 0 ? PromptAnswers.Dequeue() : null);

    public Task<bool> EditAccountAsync(AccountEditorViewModel editor) =>
        Task.FromResult(OnEditAccount?.Invoke(editor) ?? false);

    public Task ShowErrorAsync(string title, string message)
    {
        Errors.Add(message);
        return Task.CompletedTask;
    }

    /// <summary>Resposta aos diálogos com ViewModel (padrão: confirmar sem alterar nada).</summary>
    public Func<DialogViewModel, bool> OnDialog { get; set; } = _ => true;

    public List<DialogViewModel> Dialogs { get; } = [];

    public Queue<IReadOnlyList<string>> PickedFiles { get; } = new();

    public Queue<string?> PickedFolders { get; } = new();

    public async Task<bool> ShowDialogAsync(DialogViewModel dialog)
    {
        Dialogs.Add(dialog);
        if (!OnDialog(dialog))
        {
            return false;
        }

        return await dialog.ValidateAsync() is null;
    }

    public Task<IReadOnlyList<string>> PickFilesAsync(string title) =>
        Task.FromResult(PickedFiles.Count > 0 ? PickedFiles.Dequeue() : []);

    public Task<string?> PickFolderAsync(string title) =>
        Task.FromResult(PickedFolders.Count > 0 ? PickedFolders.Dequeue() : null);

    public Task<string?> PickSaveFileAsync(string title, string suggestedName) => Task.FromResult<string?>(null);
}

internal sealed class FakeClipboard : IClipboardService
{
    public string? Text { get; private set; }

    public Task SetTextAsync(string text)
    {
        Text = text;
        return Task.CompletedTask;
    }
}
