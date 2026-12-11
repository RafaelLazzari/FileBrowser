using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Transfers;

namespace FileBrowser.Presentation.ViewModels;

public sealed record PropertyLine(string Name, string Value);

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly IAccountStore _accountStore;
    private readonly StorageProviderRegistry _registry;
    private readonly IDialogService _dialogs;
    private readonly ISettingsStore _settings;
    private readonly bool _ownsEngine;
    private CancellationTokenSource? _propertiesLoad;

    /// <param name="engine">Motor de transferências; sem ele, um motor em memória é criado (testes).</param>
    /// <param name="accounts">Registro de contas consultado pelo motor; precisa ser o mesmo usado para criar o motor.</param>
    public MainWindowViewModel(
        IAccountStore accountStore,
        StorageProviderRegistry registry,
        IDialogService dialogs,
        IClipboardService clipboard,
        TransferEngine? engine = null,
        ConnectedAccounts? accounts = null,
        ISettingsStore? settings = null,
        IUiDispatcher? ui = null)
    {
        _accountStore = accountStore;
        _registry = registry;
        _dialogs = dialogs;
        _settings = settings ?? new InMemorySettingsStore();
        Connected = accounts ?? new ConnectedAccounts();
        _ownsEngine = engine is null;
        engine ??= new TransferEngine(new InMemoryTransferStore(), Connected.Get);
        Transfers = new TransfersViewModel(engine, ui ?? new ImmediateDispatcher());
        Transfers.JobCompleted += OnTransferCompleted;
        Explorer = new ExplorerViewModel(Log, dialogs, clipboard);
        Explorer.PropertyChanged += OnExplorerPropertyChanged;
        InitializeDetails(clipboard);
    }

    /// <summary>Contas abertas, por Id (consultado pelo motor de transferências).</summary>
    public ConnectedAccounts Connected { get; }

    public TransfersViewModel Transfers { get; }

    public LogViewModel Log { get; } = new();

    public ExplorerViewModel Explorer { get; }

    /// <summary>Painel esquerdo: contas e seus containers.</summary>
    public ObservableCollection<AccountNodeViewModel> Accounts { get; } = [];

    /// <summary>Aba "Propriedades" do item selecionado na árvore.</summary>
    public ObservableCollection<PropertyLine> SelectedProperties { get; } = [];

    /// <summary>Item selecionado no painel esquerdo (conta ou container).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditAccountCommand), nameof(RemoveAccountCommand), nameof(RefreshAccountCommand), nameof(AddExistingContainerCommand), nameof(RemovePinnedContainerCommand))]
    public partial object? SelectedNavigationItem { get; set; }

    [ObservableProperty]
    public partial string? ContainerFilter { get; set; }

    private AccountNodeViewModel? SelectedAccount => SelectedNavigationItem switch
    {
        AccountNodeViewModel account => account,
        ContainerNodeViewModel container => container.Account,
        _ => null,
    };

    // ------------------------------------------------------------------ contas

    /// <summary>Carrega as contas salvas (na inicialização).</summary>
    public async Task LoadAccountsAsync()
    {
        foreach (var definition in await _accountStore.ListAsync())
        {
            try
            {
                var secret = await _accountStore.GetSecretAsync(definition.Id);
                await AddAccountNodeAsync(new AccountNodeViewModel(definition.Name, _registry.Create(definition, secret), definition));
            }
            catch (Exception ex) when (ex is StorageException or InvalidOperationException or System.Security.Cryptography.CryptographicException or PlatformNotSupportedException)
            {
                Log.Error($"Conta '{definition.Name}': {ex.Message}");
            }
        }
    }

    /// <summary>Conta transitória, não salva (ex.: demonstração).</summary>
    public Task AddAccountAsync(string name, IStorageProvider provider) =>
        AddAccountNodeAsync(new AccountNodeViewModel(name, provider));

    [RelayCommand]
    private async Task AddAccountAsync()
    {
        var editor = new AccountEditorViewModel(_registry);
        if (!await _dialogs.EditAccountAsync(editor))
        {
            return;
        }

        var (definition, secret) = editor.Build();
        if (!await TrySaveAccountAsync(definition, secret))
        {
            return;
        }

        var node = new AccountNodeViewModel(definition.Name, _registry.Create(definition, secret), definition);
        await AddAccountNodeAsync(node);
        SelectedNavigationItem = node;
    }

    private bool IsPersistedAccountSelected() => SelectedAccount?.IsPersisted == true;

    [RelayCommand(CanExecute = nameof(IsPersistedAccountSelected))]
    private async Task EditAccountAsync()
    {
        if (SelectedAccount is not { Definition: { } current } node)
        {
            return;
        }

        var editor = new AccountEditorViewModel(_registry, current, () => _accountStore.GetSecretAsync(current.Id));
        if (!await _dialogs.EditAccountAsync(editor))
        {
            return;
        }

        var (definition, secret) = editor.Build();
        if (!await TrySaveAccountAsync(definition, secret))
        {
            return;
        }

        var effectiveSecret = secret ?? await _accountStore.GetSecretAsync(definition.Id);
        if (Explorer.Provider == node.Provider)
        {
            await Explorer.CloseAsync();
        }

        node.Update(definition, _registry.Create(definition, effectiveSecret));
        Connected.Set(node.Id, node.Provider);
        await LoadContainersAsync(node);
        Log.Info($"Conta '{definition.Name}' atualizada.");
    }

    private bool IsAccountSelected() => SelectedAccount is not null;

    [RelayCommand(CanExecute = nameof(IsAccountSelected))]
    private async Task RemoveAccountAsync()
    {
        if (SelectedAccount is not { } node)
        {
            return;
        }

        var message = node.IsPersisted
            ? $"Remover a conta '{node.Name}' deste computador?\n\nOs buckets e arquivos na nuvem NÃO são afetados."
            : $"Fechar a conta '{node.Name}'?";
        if (!await _dialogs.ConfirmAsync("Remover conta", message, "Remover"))
        {
            return;
        }

        if (node.Definition is { } definition)
        {
            await _accountStore.DeleteAsync(definition.Id);
        }

        if (Explorer.Provider == node.Provider)
        {
            await Explorer.CloseAsync();
        }

        Accounts.Remove(node);
        Connected.Remove(node.Id);
        SelectedNavigationItem = null;
        Log.Info($"Conta '{node.Name}' removida.");
    }

    [RelayCommand(CanExecute = nameof(IsAccountSelected))]
    private Task RefreshAccountAsync() =>
        SelectedAccount is { } node ? LoadContainersAsync(node) : Task.CompletedTask;

    // ------------------------------------------------------------------ containers

    /// <summary>Acrescenta à conta um bucket que a credencial acessa mas não consegue listar (ou de outra conta).</summary>
    [RelayCommand(CanExecute = nameof(IsPersistedAccountSelected))]
    private async Task AddExistingContainerAsync()
    {
        if (SelectedAccount is not { IsPersisted: true } node)
        {
            return;
        }

        var name = await _dialogs.PromptAsync("Adicionar bucket existente", $"Nome do bucket a exibir na conta '{node.Name}':");
        if (name is null)
        {
            return;
        }

        name = name.Trim();
        if (ValidateContainerName(name) is { } error)
        {
            await _dialogs.ShowErrorAsync("Adicionar bucket existente", error);
            return;
        }

        await AddPinnedContainerAsync(node, name);
    }

    private async Task AddPinnedContainerAsync(AccountNodeViewModel node, string name)
    {
        if (node.Definition is not { } definition)
        {
            return;
        }

        if (node.Containers.Any(c => c.Name == name))
        {
            SelectedNavigationItem = node.Containers.First(c => c.Name == name);
            return;
        }

        // Só entra na lista o bucket que existe e que esta credencial consegue abrir.
        if (await StorageProviderRegistry.CheckContainerAsync(node.Provider, name) is { } problem)
        {
            Log.Error($"Bucket '{name}' não adicionado à conta '{node.Name}': {problem}");
            await _dialogs.ShowErrorAsync("Adicionar bucket", $"O bucket '{name}' não foi adicionado: {problem}");
            return;
        }

        var updated = definition.WithPinnedContainers([.. definition.PinnedContainers, name]);
        if (!await TrySaveAccountAsync(updated, secret: null))
        {
            return;
        }

        node.Update(updated, node.Provider);
        await LoadContainersAsync(node);
        SelectedNavigationItem = node.Containers.FirstOrDefault(c => c.Name == name);
        Log.Info($"Bucket '{name}' adicionado à conta '{node.Name}'.");
    }

    private bool IsPinnedContainerSelected() => SelectedNavigationItem is ContainerNodeViewModel { IsPinned: true };

    /// <summary>Tira da lista um bucket informado manualmente. O bucket em si não é alterado.</summary>
    [RelayCommand(CanExecute = nameof(IsPinnedContainerSelected))]
    private async Task RemovePinnedContainerAsync()
    {
        if (SelectedNavigationItem is not ContainerNodeViewModel { IsPinned: true, Account: { Definition: { } definition } node } container)
        {
            return;
        }

        var updated = definition.WithPinnedContainers(definition.PinnedContainers.Where(n => n != container.Name));
        if (!await TrySaveAccountAsync(updated, secret: null))
        {
            return;
        }

        if (Explorer.Container == container.Name && Explorer.Provider == node.Provider)
        {
            await Explorer.CloseAsync();
        }

        node.Update(updated, node.Provider);
        SelectedNavigationItem = node;
        await LoadContainersAsync(node);
        Log.Info($"Bucket '{container.Name}' removido da lista da conta '{node.Name}'.");
    }

    /// <summary>Regras de nome de bucket do S3 (o Azure é um subconjunto: sem pontos).</summary>
    public static string? ValidateContainerName(string name) =>
        BucketNameRegex().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal)
            ? null
            : "Nome inválido: use de 3 a 63 caracteres, só letras minúsculas, números, '-' e '.', começando e terminando com letra ou número.";

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$")]
    private static partial Regex BucketNameRegex();

    partial void OnContainerFilterChanged(string? value)
    {
        foreach (var account in Accounts)
        {
            account.ApplyFilter(value);
        }
    }

    partial void OnSelectedNavigationItemChanged(object? value)
    {
        if (value is ContainerNodeViewModel container)
        {
            _ = Explorer.OpenContainerAsync(container.Account.Provider, container.Name, container.Account.Id);
        }
    }

    private async Task<bool> TrySaveAccountAsync(AccountDefinition definition, string? secret)
    {
        try
        {
            await _accountStore.SaveAsync(definition, secret);
            return true;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or System.Security.Cryptography.CryptographicException)
        {
            await _dialogs.ShowErrorAsync("Salvar conta", ex.Message);
            return false;
        }
    }

    private async Task AddAccountNodeAsync(AccountNodeViewModel node)
    {
        Accounts.Add(node);
        Connected.Set(node.Id, node.Provider);
        node.ApplyFilter(ContainerFilter);
        await LoadContainersAsync(node);
    }

    private async Task LoadContainersAsync(AccountNodeViewModel node)
    {
        try
        {
            await node.LoadAsync();
            Log.Info($"Conta '{node.Name}': {node.TotalContainers} buckets.");
        }
        catch (StorageException ex)
        {
            Log.Error($"Conta '{node.Name}': {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ propriedades

    private void OnExplorerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExplorerViewModel.SelectedRow))
        {
            _ = LoadPropertiesAsync(Explorer.SelectedRow);
            UpdateDetailPanes();
        }
        else if (e.PropertyName is nameof(ExplorerViewModel.SelectionCount) or nameof(ExplorerViewModel.Container))
        {
            NotifyTransferCommands();
            NotifyObjectCommands();
            if (e.PropertyName == nameof(ExplorerViewModel.SelectionCount))
            {
                UpdateDetailPanes();
            }
        }
    }

    private async Task LoadPropertiesAsync(TreeRowViewModel? row)
    {
        _propertiesLoad?.Cancel();
        _propertiesLoad?.Dispose();
        _propertiesLoad = null;
        SelectedProperties.Clear();
        if (row is not { IsLoadMore: false } || row.Item is not { } item)
        {
            return;
        }

        SelectedProperties.Add(new PropertyLine("Container", item.Container));
        SelectedProperties.Add(new PropertyLine("Chave", item.Key));
        SelectedProperties.Add(new PropertyLine("Tipo", item.IsFolder ? "Pasta" : "Arquivo"));
        if (item.IsFolder || Explorer.Provider is not { } provider)
        {
            return;
        }

        SelectedProperties.Add(new PropertyLine("Tamanho", $"{Format.Bytes(item.Size)} ({Format.Count(item.Size ?? 0)} bytes)"));
        SelectedProperties.Add(new PropertyLine("Modificado", Format.Date(item.LastModified)));
        SelectedProperties.Add(new PropertyLine("Classe", item.StorageClass ?? "—"));
        SelectedProperties.Add(new PropertyLine("URL", provider.GetItemUrl(item.Ref).ToString()));

        // Detalhes completos (HEAD do objeto) chegam depois, sem travar a navegação.
        var cts = _propertiesLoad = new CancellationTokenSource();
        try
        {
            await Task.Delay(150, cts.Token); // debounce ao navegar com o teclado
            var properties = await provider.GetPropertiesAsync(item.Ref, cts.Token);
            if (cts.IsCancellationRequested || Explorer.SelectedRow != row)
            {
                return;
            }

            SelectedProperties.Add(new PropertyLine("ETag", properties.ETag ?? "—"));
            SelectedProperties.Add(new PropertyLine("Content-Type", properties.ContentType ?? "—"));
            if (properties.VersionId is { } version)
            {
                SelectedProperties.Add(new PropertyLine("Versão", version));
            }

            foreach (var (key, value) in properties.Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
            {
                SelectedProperties.Add(new PropertyLine($"Header: {key}", value));
            }

            foreach (var (key, value) in properties.Metadata.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase))
            {
                SelectedProperties.Add(new PropertyLine($"Metadado: {key}", value));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (StorageException ex)
        {
            if (Explorer.SelectedRow == row)
            {
                SelectedProperties.Add(new PropertyLine("Erro", ex.Message));
            }
        }
    }

    public void Dispose()
    {
        _propertiesLoad?.Cancel();
        _propertiesLoad?.Dispose();
        _refreshDebounce?.Cancel();
        _refreshDebounce?.Dispose();
        Transfers.JobCompleted -= OnTransferCompleted;
        Transfers.Dispose();
        Explorer.Dispose();
        if (_ownsEngine)
        {
            Transfers.Engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
