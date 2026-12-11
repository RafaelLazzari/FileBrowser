using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Transfers;

namespace FileBrowser.Presentation.ViewModels;

/// <summary>Itens marcados com Copiar/Recortar, aguardando Colar em outra pasta (pode ser outro bucket ou conta).</summary>
public sealed record TransferClipboard(Guid AccountId, IStorageProvider Provider, IReadOnlyList<StorageItem> Items, bool Cut);

/// <summary>Fase 2: upload, download, copiar/mover, opções e uploads incompletos.</summary>
public sealed partial class MainWindowViewModel
{
    public const string TransferOptionsKey = "transfer.options";

    private CancellationTokenSource? _refreshDebounce;

    /// <summary>Aba de detalhe selecionada (0 = Tarefas, 1 = Propriedades…).</summary>
    [ObservableProperty]
    public partial int SelectedDetailTab { get; set; } = 1;

    [ObservableProperty]
    public partial bool IsPreparingTransfer { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PasteCommand))]
    public partial TransferClipboard? Clipboard { get; private set; }

    /// <summary>
    /// Inicialização do app: opções salvas, contas e depois a fila (que precisa das contas para retomar).
    /// <paramref name="afterAccounts"/> adiciona contas transitórias antes de a fila começar.
    /// </summary>
    public async Task InitializeAsync(Func<Task>? afterAccounts = null)
    {
        await LoadPreferencesAsync();
        try
        {
            if (await _settings.GetAsync<TransferOptions>(TransferOptionsKey) is { } saved)
            {
                Transfers.Engine.Options = saved;
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        {
            Log.Error($"Opções de transferência inválidas, usando o padrão: {ex.Message}");
        }

        await LoadAccountsAsync();
        if (afterAccounts is not null)
        {
            await afterAccounts();
        }

        await Transfers.Engine.StartAsync();
        if (Transfers.Engine.Jobs.Any(j => !j.IsFinished))
        {
            Log.Info($"Fila restaurada: {Transfers.Engine.Jobs.Count(j => !j.IsFinished)} transferências pendentes.");
        }
    }

    private bool HasOpenContainer() => Explorer.Provider is not null && Explorer.Container is not null;

    private bool HasSelectedItems() => HasOpenContainer() && Explorer.SelectedRows.Count > 0;

    private bool CanPaste() => Clipboard is not null && HasOpenContainer();

    private bool HasIncompleteUploads() => HasOpenContainer() && Explorer.Provider!.GetFeature<IIncompleteUploadsFeature>() is not null;

    private void NotifyTransferCommands()
    {
        UploadFilesCommand.NotifyCanExecuteChanged();
        UploadFolderCommand.NotifyCanExecuteChanged();
        DownloadCommand.NotifyCanExecuteChanged();
        CopyItemsCommand.NotifyCanExecuteChanged();
        CutItemsCommand.NotifyCanExecuteChanged();
        PasteCommand.NotifyCanExecuteChanged();
        IncompleteUploadsCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasOpenContainer))]
    private async Task UploadFilesAsync()
    {
        var files = await _dialogs.PickFilesAsync("Enviar arquivos");
        await UploadPathsAsync(files);
    }

    [RelayCommand(CanExecute = nameof(HasOpenContainer))]
    private async Task UploadFolderAsync()
    {
        if (await _dialogs.PickFolderAsync("Enviar pasta") is { } folder)
        {
            await UploadPathsAsync([folder]);
        }
    }

    /// <summary>Envia arquivos/pastas locais para a pasta atual (ou <paramref name="targetPrefix"/>). Usado também pelo arrastar e soltar.</summary>
    public async Task UploadPathsAsync(IReadOnlyList<string> paths, string? targetPrefix = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!HasOpenContainer() || paths.Count == 0)
        {
            return;
        }

        var target = new TransferLocation(Explorer.AccountId, Explorer.Container!, targetPrefix ?? Explorer.Prefix);
        var provider = Explorer.Provider!;
        var conflict = Transfers.Engine.Options.DefaultConflict;
        await PrepareAndEnqueueAsync(
            "Enviar",
            filter => Task.Run(() => TransferPlanner.PlanUploadAsync(paths, target, provider, filter, conflict)),
            plan => $"Enviar {Format.Count(plan.Jobs.Count)} arquivos ({Format.Bytes(plan.TotalBytes)}) para {target.Container}/{target.Key}");
    }

    [RelayCommand(CanExecute = nameof(HasSelectedItems))]
    private async Task DownloadAsync()
    {
        var items = Explorer.SelectedRows.Select(r => r.Item).ToList();
        if (items.Count == 0 || await _dialogs.PickFolderAsync("Baixar para a pasta") is not { } folder)
        {
            return;
        }

        var provider = Explorer.Provider!;
        var accountId = Explorer.AccountId;
        var conflict = Transfers.Engine.Options.DefaultConflict;
        await PrepareAndEnqueueAsync(
            "Baixar",
            filter => Task.Run(() => TransferPlanner.PlanDownloadAsync(provider, accountId, items, folder, filter, conflict)),
            plan => $"Baixar {Format.Count(plan.Jobs.Count)} arquivos ({Format.Bytes(plan.TotalBytes)}) para {folder}");
    }

    [RelayCommand(CanExecute = nameof(HasSelectedItems))]
    private void CopyItems() => MarkForPaste(cut: false);

    [RelayCommand(CanExecute = nameof(HasSelectedItems))]
    private void CutItems() => MarkForPaste(cut: true);

    private void MarkForPaste(bool cut)
    {
        var items = Explorer.SelectedRows.Select(r => r.Item).ToList();
        Clipboard = new TransferClipboard(Explorer.AccountId, Explorer.Provider!, items, cut);
        Log.Info($"{items.Count} itens {(cut ? "recortados" : "copiados")}. Abra a pasta de destino (qualquer bucket ou conta) e use Colar.");
    }

    /// <summary>Cola na pasta atual: cópia no servidor na mesma conta; entre contas/provedores, por streaming.</summary>
    [RelayCommand(CanExecute = nameof(CanPaste))]
    private async Task PasteAsync()
    {
        if (Clipboard is not { } clip || !HasOpenContainer())
        {
            return;
        }

        var target = new TransferLocation(Explorer.AccountId, Explorer.Container!, Explorer.Prefix);
        var targetProvider = Explorer.Provider!;
        var conflict = Transfers.Engine.Options.DefaultConflict;
        var enqueued = await PrepareAndEnqueueAsync(
            clip.Cut ? "Mover" : "Copiar",
            filter => Task.Run(() => TransferPlanner.PlanCopyAsync(clip.Provider, clip.AccountId, clip.Items, target, targetProvider, clip.Cut, filter, conflict)),
            plan => $"{(clip.Cut ? "Mover" : "Copiar")} {Format.Count(plan.Jobs.Count)} arquivos ({Format.Bytes(plan.TotalBytes)}) para {target.Container}/{target.Key}");
        if (enqueued && clip.Cut)
        {
            Clipboard = null; // itens recortados só são colados uma vez
        }
    }

    [RelayCommand]
    private async Task OptionsAsync()
    {
        var options = new OptionsViewModel(Transfers.Engine.Options);
        if (await _dialogs.ShowDialogAsync(options))
        {
            Transfers.Engine.Options = options.Build();
            await _settings.SetAsync(TransferOptionsKey, Transfers.Engine.Options);
            Log.Info("Opções de transferência salvas.");
        }
    }

    [RelayCommand(CanExecute = nameof(HasIncompleteUploads))]
    private async Task IncompleteUploadsAsync()
    {
        if (Explorer.Provider?.GetFeature<IIncompleteUploadsFeature>() is not { } feature || Explorer.Container is not { } container)
        {
            return;
        }

        var dialog = new IncompleteUploadsViewModel(feature, container, _dialogs);
        await dialog.LoadAsync();
        await _dialogs.ShowDialogAsync(dialog);
    }

    /// <summary>Planeja (fora da thread de UI), confirma com o usuário e enfileira. Devolve true se enfileirou.</summary>
    private async Task<bool> PrepareAndEnqueueAsync(string title, Func<TransferFilter, Task<TransferPlan>> planner, Func<TransferPlan, string> describe)
    {
        var plan = await PlanAsync(title, planner, TransferFilter.None);
        if (plan is null)
        {
            return false;
        }

        if (plan.Jobs.Count == 0)
        {
            await _dialogs.ShowErrorAsync(title, "Não há arquivos para transferir (pastas vazias não são transferidas).");
            return false;
        }

        var request = new TransferRequestViewModel($"{title} — confirmar", describe(plan), plan.Conflicts, Transfers.Engine.Options.DefaultConflict);
        if (!await _dialogs.ShowDialogAsync(request))
        {
            return false;
        }

        if (!request.Filter.IsEmpty)
        {
            plan = await PlanAsync(title, planner, request.Filter);
            if (plan is null)
            {
                return false;
            }

            if (plan.Jobs.Count == 0)
            {
                await _dialogs.ShowErrorAsync(title, $"Nenhum arquivo passou pelo filtro ({Format.Count(plan.Filtered)} excluídos).");
                return false;
            }
        }

        plan = plan.WithConflict(request.SelectedConflict.Policy);
        Transfers.Engine.Enqueue(plan.Jobs);
        SelectedDetailTab = 0;
        Log.Info($"{title}: {Format.Count(plan.Jobs.Count)} arquivos ({Format.Bytes(plan.TotalBytes)}) na fila{(plan.Filtered > 0 ? $"; {Format.Count(plan.Filtered)} excluídos pelo filtro" : string.Empty)}.");
        return true;
    }

    private async Task<TransferPlan?> PlanAsync(string title, Func<TransferFilter, Task<TransferPlan>> planner, TransferFilter filter)
    {
        IsPreparingTransfer = true;
        try
        {
            return await planner(filter);
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Error($"{title}: {ex.Message}");
            await _dialogs.ShowErrorAsync(title, ex.Message);
            return null;
        }
        finally
        {
            IsPreparingTransfer = false;
        }
    }

    /// <summary>Upload/cópia concluída na pasta exibida: atualiza a árvore (uma vez a cada rajada de conclusões).</summary>
    private void OnTransferCompleted(object? sender, TransferJob job)
    {
        bool InView(TransferLocation? location) =>
            location is not null && location.AccountId == Explorer.AccountId && location.Container == Explorer.Container
            && location.Key.StartsWith(Explorer.Prefix, StringComparison.Ordinal);

        if ((job.Kind != TransferKind.Download && InView(job.Target)) || (job.Kind == TransferKind.Move && InView(job.Source)))
        {
            _refreshDebounce?.Cancel();
            _refreshDebounce?.Dispose();
            _refreshDebounce = new CancellationTokenSource();
            _ = RefreshLaterAsync(_refreshDebounce.Token);
        }
    }

    private async Task RefreshLaterAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(800, cancellationToken);
            if (!Explorer.IsLoading)
            {
                await Explorer.RefreshCommand.ExecuteAsync(null);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
