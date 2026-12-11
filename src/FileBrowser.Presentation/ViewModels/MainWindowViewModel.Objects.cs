using System.ComponentModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Transfers;

namespace FileBrowser.Presentation.ViewModels;

/// <summary>Fases 3 e 4: abas de detalhe, URLs, classe, criptografia, Glacier, busca, CSV, sincronização e configuração do bucket.</summary>
public sealed partial class MainWindowViewModel
{
    public const int TabTransfers = 0;
    public const int TabProperties = 1;
    public const int TabMetadata = 2;
    public const int TabTags = 3;
    public const int TabAccess = 4;
    public const int TabPreview = 5;
    public const int TabVersions = 6;

    /// <summary>Limite de arquivos para operações em lote sobre pastas (classe, criptografia, Glacier, URLs).</summary>
    public const int MaxBulkFiles = 10_000;

    private IClipboardService _clipboard = null!;

    public MetadataEditorViewModel Metadata { get; private set; } = null!;

    public TagsEditorViewModel Tags { get; private set; } = null!;

    public AccessViewModel Access { get; private set; } = null!;

    public PreviewViewModel Preview { get; private set; } = null!;

    public VersionsViewModel Versions { get; private set; } = null!;

    [ObservableProperty]
    public partial bool IsWorking { get; private set; }

    private IEnumerable<DetailPaneViewModel> Panes => [Metadata, Tags, Access, Preview, Versions];

    private void InitializeDetails(IClipboardService clipboard)
    {
        _clipboard = clipboard;
        Metadata = new MetadataEditorViewModel(_dialogs, Log);
        Tags = new TagsEditorViewModel(_dialogs, Log);
        Access = new AccessViewModel(_dialogs, Log);
        Preview = new PreviewViewModel(_dialogs, Log);
        Versions = new VersionsViewModel(_dialogs, Log);
        Versions.Changed += async (_, _) => await RefreshKeepingSelectionAsync();
        PropertyChanged += OnDetailsPropertyChanged;
    }

    private void OnDetailsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectedDetailTab))
        {
            Metadata.SetActive(SelectedDetailTab == TabMetadata);
            Tags.SetActive(SelectedDetailTab == TabTags);
            Access.SetActive(SelectedDetailTab == TabAccess);
            Preview.SetActive(SelectedDetailTab == TabPreview);
            Versions.SetActive(SelectedDetailTab == TabVersions);
        }
    }

    private void UpdateDetailPanes()
    {
        var item = Explorer.SelectedRow is { IsLoadMore: false } row && Explorer.SelectedRows.Count <= 1 ? row.Item : null;
        foreach (var pane in Panes)
        {
            pane.SetItem(Explorer.Provider, item);
        }
    }

    private TFeature? Feature<TFeature>()
        where TFeature : class => HasOpenContainer() ? Explorer.Provider!.GetFeature<TFeature>() : null;

    private bool CanShare() => HasSelectedItems();

    private bool CanChangeTier() => HasSelectedItems() && Feature<IStorageTierFeature>() is not null;

    private bool CanChangeEncryption() => HasSelectedItems() && Feature<IEncryptionFeature>() is not null;

    private bool CanShowContainerConfiguration() => Feature<IContainerConfigurationFeature>() is not null;

    private void NotifyObjectCommands()
    {
        ShareUrlsCommand.NotifyCanExecuteChanged();
        ChangeStorageClassCommand.NotifyCanExecuteChanged();
        ChangeEncryptionCommand.NotifyCanExecuteChanged();
        RestoreArchivedCommand.NotifyCanExecuteChanged();
        ContainerConfigurationCommand.NotifyCanExecuteChanged();
        SearchCommand.NotifyCanExecuteChanged();
        ExportCsvCommand.NotifyCanExecuteChanged();
        FolderSyncCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Arquivos da seleção; pastas são expandidas recursivamente (até <see cref="MaxBulkFiles"/>). Null se cancelado/erro.</summary>
    private async Task<List<StorageItem>?> CollectSelectedFilesAsync(string title)
    {
        var provider = Explorer.Provider!;
        var files = new List<StorageItem>();
        IsWorking = true;
        try
        {
            foreach (var row in Explorer.SelectedRows.ToList())
            {
                if (!row.IsFolder)
                {
                    files.Add(row.Item);
                    continue;
                }

                await foreach (var page in provider.ListAsync(row.Item.Container, row.Item.Key, new ListOptions { Recursive = true }))
                {
                    files.AddRange(page.Where(i => !i.IsFolder));
                    if (files.Count > MaxBulkFiles)
                    {
                        await _dialogs.ShowErrorAsync(title, $"A seleção tem mais de {Format.Count(MaxBulkFiles)} arquivos. Selecione menos itens.");
                        return null;
                    }
                }
            }
        }
        catch (StorageException ex)
        {
            await _dialogs.ShowErrorAsync(title, ex.Message);
            return null;
        }
        finally
        {
            IsWorking = false;
        }

        if (files.Count == 0)
        {
            await _dialogs.ShowErrorAsync(title, "Nenhum arquivo na seleção.");
            return null;
        }

        return files;
    }

    /// <summary>Aplica uma operação a cada arquivo, registra falhas no log e atualiza a árvore.</summary>
    private async Task ApplyToFilesAsync(string title, List<StorageItem> files, Func<StorageItem, Task> action)
    {
        IsWorking = true;
        var failures = new List<string>();
        try
        {
            foreach (var file in files)
            {
                try
                {
                    await action(file);
                }
                catch (Exception ex) when (ex is StorageException or ArgumentException or NotSupportedException)
                {
                    failures.Add($"{file.Key}: {ex.Message}");
                }
            }
        }
        finally
        {
            IsWorking = false;
        }

        var ok = files.Count - failures.Count;
        Log.Info($"{title}: {ok} de {files.Count} arquivos.");
        foreach (var failure in failures.Take(20))
        {
            Log.Error($"{title}: {failure}");
        }

        if (failures.Count > 0)
        {
            await _dialogs.ShowErrorAsync(title, $"{failures.Count} de {files.Count} arquivos falharam. Primeira falha: {failures[0]}");
        }

        await Explorer.RefreshCommand.ExecuteAsync(null);
    }

    [RelayCommand(CanExecute = nameof(CanShare))]
    private async Task ShareUrlsAsync()
    {
        if (await CollectSelectedFilesAsync("URLs de compartilhamento") is not { } files)
        {
            return;
        }

        var dialog = new ShareUrlsViewModel(Explorer.Provider!, files, _dialogs, _clipboard);
        await _dialogs.ShowDialogAsync(dialog);
    }

    [RelayCommand(CanExecute = nameof(CanChangeTier))]
    private async Task ChangeStorageClassAsync()
    {
        var tiers = Feature<IStorageTierFeature>()!;
        if (await CollectSelectedFilesAsync("Alterar classe") is not { } files)
        {
            return;
        }

        var dialog = new StorageClassDialogViewModel(tiers.AvailableTiers, files[0].StorageClass, files.Count);
        if (await _dialogs.ShowDialogAsync(dialog) && dialog.SelectedTier is { } tier)
        {
            await ApplyToFilesAsync($"Classe → {tier}", files, f => tiers.SetTierAsync(f.Ref, tier));
        }
    }

    [RelayCommand(CanExecute = nameof(CanChangeEncryption))]
    private async Task ChangeEncryptionAsync()
    {
        var encryption = Feature<IEncryptionFeature>()!;
        if (await CollectSelectedFilesAsync("Alterar criptografia") is not { } files)
        {
            return;
        }

        var dialog = new EncryptionDialogViewModel(encryption.EncryptionOptions, files.Count);
        if (await _dialogs.ShowDialogAsync(dialog) && dialog.Algorithm is { } algorithm)
        {
            var key = dialog.NeedsKey && !string.IsNullOrWhiteSpace(dialog.KeyId) ? dialog.KeyId.Trim() : null;
            await ApplyToFilesAsync($"Criptografia → {algorithm}", files, f => encryption.SetEncryptionAsync(f.Ref, algorithm, key));
        }
    }

    [RelayCommand(CanExecute = nameof(CanChangeTier))]
    private async Task RestoreArchivedAsync()
    {
        var tiers = Feature<IStorageTierFeature>()!;
        if (await CollectSelectedFilesAsync("Restaurar do Glacier") is not { } files)
        {
            return;
        }

        var archived = files.Where(f => f.StorageClass is "GLACIER" or "DEEP_ARCHIVE" or "Archive").ToList();
        if (archived.Count == 0)
        {
            await _dialogs.ShowErrorAsync("Restaurar do Glacier", "Nenhum arquivo da seleção está arquivado (GLACIER, DEEP_ARCHIVE ou Archive do Azure).");
            return;
        }

        var dialog = new RestoreDialogViewModel(archived.Count);
        if (await _dialogs.ShowDialogAsync(dialog))
        {
            var days = (int)(dialog.Days ?? 7);
            await ApplyToFilesAsync("Pedido de restauração", archived, f => tiers.RequestRestoreAsync(f.Ref, days, dialog.Priority));
        }
    }

    [RelayCommand(CanExecute = nameof(CanShowContainerConfiguration))]
    private async Task ContainerConfigurationAsync()
    {
        var dialog = new ContainerConfigurationViewModel(Feature<IContainerConfigurationFeature>()!, Explorer.Container!);
        await dialog.LoadAsync();
        await _dialogs.ShowDialogAsync(dialog);
    }

    [RelayCommand(CanExecute = nameof(HasOpenContainer))]
    private async Task SearchAsync()
    {
        var dialog = new SearchViewModel(Explorer.Provider!, Explorer.Container!, Explorer.Prefix, _dialogs);
        dialog.GoTo += async (_, item) => await GoToItemAsync(item);
        await _dialogs.ShowDialogAsync(dialog);
    }

    /// <summary>Recarrega a pasta e volta a selecionar o mesmo item (as abas de detalhe recarregam com ele).</summary>
    private async Task RefreshKeepingSelectionAsync()
    {
        var key = Explorer.SelectedRow?.Item.Key;
        await Explorer.RefreshCommand.ExecuteAsync(null);
        if (key is not null && Explorer.Rows.FirstOrDefault(r => r.Item.Key == key && !r.IsLoadMore) is { } row)
        {
            Explorer.SelectedRow = row;
            Explorer.SetSelection([row]);
        }
    }

    /// <summary>Abre a pasta do item e o seleciona.</summary>
    public async Task GoToItemAsync(StorageItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        await Explorer.NavigateCommand.ExecuteAsync(Core.Models.StoragePath.GetParent(item.Key));
        if (Explorer.Rows.FirstOrDefault(r => r.Item.Key == item.Key) is { } row)
        {
            Explorer.SelectedRow = row;
            Explorer.SetSelection([row]);
        }
    }

    /// <summary>Exporta a lista exibida (com o filtro e as pastas expandidas) para CSV.</summary>
    [RelayCommand(CanExecute = nameof(HasOpenContainer))]
    private async Task ExportCsvAsync()
    {
        var items = Explorer.Rows.Where(r => !r.IsLoadMore).Select(r => r.Item).ToList();
        if (items.Count == 0 || await _dialogs.PickSaveFileAsync("Exportar lista para CSV", $"{Explorer.Container}.csv") is not { } path)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(path, CsvExport.Build(items), new UTF8Encoding(true));
            Log.Info($"{Format.Count(items.Count)} itens exportados para {path}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await _dialogs.ShowErrorAsync("Exportar CSV", ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(HasOpenContainer))]
    private async Task FolderSyncAsync()
    {
        var provider = Explorer.Provider!;
        var dialog = new FolderSyncViewModel(provider, new TransferLocation(Explorer.AccountId, Explorer.Container!, Explorer.Prefix), _dialogs);
        if (!await _dialogs.ShowDialogAsync(dialog) || dialog.Plan is not { } plan)
        {
            return;
        }

        var deletes = plan.RemoteDeletes.Count + plan.LocalDeletes.Count;
        if (deletes > 0)
        {
            var where = plan.RemoteDeletes.Count > 0 ? $"do bucket ({dialog.RemoteText})" : $"da pasta local ({dialog.LocalFolder})";
            if (!await _dialogs.ConfirmAsync("Espelhar", $"Apagar {Format.Count(deletes)} arquivos {where} que não existem na origem?", "Apagar e sincronizar"))
            {
                return;
            }
        }

        if (plan.Jobs.Count > 0)
        {
            Transfers.Engine.Enqueue(plan.Jobs);
            SelectedDetailTab = TabTransfers;
        }

        try
        {
            foreach (var chunk in plan.RemoteDeletes.Chunk(1000))
            {
                await provider.DeleteAsync(dialog.RemoteFolder.Container, chunk);
            }

            foreach (var file in plan.LocalDeletes)
            {
                File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException)
        {
            Log.Error($"Sincronizar: {ex.Message}");
            await _dialogs.ShowErrorAsync("Sincronizar", ex.Message);
        }

        Log.Info($"Sincronização: {Format.Count(plan.Jobs.Count)} transferências na fila ({Format.Bytes(plan.TransferBytes)}){(deletes > 0 ? $", {Format.Count(deletes)} arquivos apagados" : string.Empty)}.");
        if (plan.RemoteDeletes.Count > 0)
        {
            await Explorer.RefreshCommand.ExecuteAsync(null);
        }
    }
}
