using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Presentation.ViewModels;

public sealed record BreadcrumbSegment(string Name, string Prefix);

public enum SortColumn
{
    Name,
    Size,
    Modified,
    StorageClass,
}

/// <summary>
/// Painel direito: árvore de pastas e arquivos do container selecionado, com carga sob demanda por prefixo.
/// Deve ser usado a partir de um único contexto (thread de UI); as cargas são assíncronas mas aplicadas em série.
/// </summary>
public sealed partial class ExplorerViewModel(LogViewModel log, IDialogService dialogs, IClipboardService clipboard) : ObservableObject, IDisposable
{
    private readonly List<IAsyncDisposable> _pendingListings = [];
    private TreeRowViewModel? _root;
    private CancellationTokenSource _navigation = new();
    private List<TreeRowViewModel> _selectedRows = [];

    /// <summary>Linhas visíveis (árvore achatada) — fonte do DataGrid.</summary>
    public RangeObservableCollection<TreeRowViewModel> Rows { get; } = [];

    public ObservableCollection<BreadcrumbSegment> Breadcrumb { get; } = [];

    /// <summary>Itens pedidos por página ao provedor; cada página vira um único evento de inserção na grade.</summary>
    public int PageSize { get; set; } = 1000;

    /// <summary>Itens carregados por vez em cada pasta; acima disso aparece "Carregar mais…".</summary>
    public int MaxItemsPerLoad { get; set; } = 5000;

    public IStorageProvider? Provider { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NewFolderCommand))]
    public partial string? Container { get; private set; }

    [ObservableProperty]
    public partial string Prefix { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RenameCommand))]
    public partial TreeRowViewModel? SelectedRow { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = "Selecione um container à esquerda.";

    /// <summary>Modo flat: lista todas as chaves abaixo do prefixo atual, sem hierarquia.</summary>
    [ObservableProperty]
    public partial bool IsFlat { get; set; }

    /// <summary>Filtro por nome aplicado ao nível atual (primeiro nível da árvore).</summary>
    [ObservableProperty]
    public partial string? FilterText { get; set; }

    [ObservableProperty]
    public partial SortColumn SortColumn { get; private set; }

    [ObservableProperty]
    public partial bool SortDescending { get; private set; }

    public IReadOnlyList<TreeRowViewModel> SelectedRows => _selectedRows;

    /// <summary>Quantos itens estão selecionados (para habilitar comandos de outras telas).</summary>
    [ObservableProperty]
    public partial int SelectionCount { get; private set; }

    private bool IsDefaultSort => SortColumn == SortColumn.Name && !SortDescending;

    private bool HasFilter => !string.IsNullOrWhiteSpace(FilterText);

    /// <summary>Conta do container aberto (para transferências).</summary>
    public Guid AccountId { get; private set; }

    public Task OpenContainerAsync(IStorageProvider provider, string container, Guid accountId = default)
    {
        AccountId = accountId;
        Provider = provider;
        Container = container;
        FilterText = null;
        return NavigateAsync(string.Empty);
    }

    /// <summary>Limpa o painel (ex.: a conta exibida foi removida).</summary>
    public async Task CloseAsync()
    {
        await CancelNavigationAsync();
        Provider = null;
        Container = null;
        Prefix = string.Empty;
        _root = null;
        Breadcrumb.Clear();
        Rows.ReplaceAll([]);
        SelectedRow = null;
        StatusText = "Selecione um container à esquerda.";
    }

    /// <summary>Chamado pela view quando a seleção (múltipla) do DataGrid muda.</summary>
    public void SetSelection(IEnumerable<TreeRowViewModel> rows)
    {
        _selectedRows = rows.Where(r => !r.IsLoadMore).ToList();
        SelectionCount = _selectedRows.Count;
        DeleteCommand.NotifyCanExecuteChanged();
        CopyKeyCommand.NotifyCanExecuteChanged();
        CopyUrlCommand.NotifyCanExecuteChanged();
    }

    // ------------------------------------------------------------------ navegação

    [RelayCommand]
    public async Task NavigateAsync(string prefix)
    {
        if (Provider is null || Container is null)
        {
            return;
        }

        await CancelNavigationAsync();

        Prefix = StoragePath.EnsureFolder(prefix);
        Breadcrumb.Clear();
        Breadcrumb.Add(new BreadcrumbSegment(Container, string.Empty));
        foreach (var (name, segmentPrefix) in StoragePath.GetSegments(Prefix))
        {
            Breadcrumb.Add(new BreadcrumbSegment(name, segmentPrefix));
        }

        Rows.ReplaceAll([]);
        SelectedRow = null;
        SetSelection([]);
        _root = new TreeRowViewModel(StorageItem.Folder(Container, Prefix), parent: null) { IsExpanded = true };
        await LoadChildrenAsync(_root, _navigation.Token);
    }

    [RelayCommand]
    private Task RefreshAsync() => NavigateAsync(Prefix);

    [RelayCommand]
    private Task UpAsync() => NavigateAsync(StoragePath.GetParent(Prefix));

    partial void OnIsFlatChanged(bool value) => _ = NavigateAsync(Prefix);

    partial void OnFilterTextChanged(string? value) => RebuildRows();

    /// <summary>Duplo clique / Enter: pasta vira a nova raiz; "Carregar mais…" continua a listagem.</summary>
    [RelayCommand]
    private Task OpenAsync(TreeRowViewModel? row) => row switch
    {
        { IsLoadMore: true } => LoadMoreAsync(row),
        { IsFolder: true } => NavigateAsync(row.Item.Key),
        _ => Task.CompletedTask,
    };

    [RelayCommand]
    private Task ToggleExpandAsync(TreeRowViewModel? row)
    {
        if (row is not { IsFolder: true })
        {
            return Task.CompletedTask;
        }

        if (row.IsExpanded)
        {
            Collapse(row);
            return Task.CompletedTask;
        }

        return ExpandAsync(row);
    }

    public async Task ExpandAsync(TreeRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!row.IsFolder || row.IsExpanded)
        {
            return;
        }

        row.IsExpanded = true;
        if (row.ChildrenLoaded || row.IsLoading || row.PendingPages is not null)
        {
            // Filhos já carregados (ou chegando): reexibe a subárvore visível de uma vez.
            if (IsVisible(row))
            {
                Rows.InsertRange(IndexOfRow(row) + 1, FlattenVisible(row).ToList());
            }

            return;
        }

        await LoadChildrenAsync(row, _navigation.Token);
    }

    public void Collapse(TreeRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!row.IsExpanded)
        {
            return;
        }

        if (IsVisible(row))
        {
            Rows.RemoveRange(IndexOfRow(row) + 1, CountVisibleDescendants(row));
        }

        row.IsExpanded = false;
    }

    public async Task LoadMoreAsync(TreeRowViewModel loadMoreRow)
    {
        ArgumentNullException.ThrowIfNull(loadMoreRow);
        if (loadMoreRow.Parent is { } parent && parent.LoadMoreRow == loadMoreRow)
        {
            SetLoadMore(parent, show: false);
            await LoadChildrenAsync(parent, _navigation.Token);
        }
    }

    // ------------------------------------------------------------------ ordenação

    /// <summary>Clique no cabeçalho: mesma coluna inverte a direção; outra coluna ordena ascendente.</summary>
    public void SortBy(SortColumn column)
    {
        SortDescending = column == SortColumn && !SortDescending;
        SortColumn = column;
        if (_root is not null)
        {
            SortRecursive(_root);
            RebuildRows();
        }

        StatusText = $"Ordenado por {Describe(column)} ({(SortDescending ? "decrescente" : "crescente")})";
    }

    private static string Describe(SortColumn column) => column switch
    {
        SortColumn.Size => "tamanho",
        SortColumn.Modified => "data de modificação",
        SortColumn.StorageClass => "classe",
        _ => "nome",
    };

    // ------------------------------------------------------------------ operações

    private bool HasContainer() => Provider is not null && Container is not null;

    [RelayCommand(CanExecute = nameof(HasContainer))]
    private async Task NewFolderAsync()
    {
        var name = await dialogs.PromptAsync("Nova pasta", $"Nome da nova pasta em '{Container}/{Prefix}':");
        if (name is null || _root is null)
        {
            return;
        }

        if (ValidateName(name) is { } error)
        {
            await dialogs.ShowErrorAsync("Nova pasta", error);
            return;
        }

        var key = Prefix + name.Trim() + StoragePath.Delimiter;
        await RunAsync("criar pasta", async () =>
        {
            await Provider!.CreateFolderAsync(new ItemRef(Container!, key));
            if (_root.Children.All(c => c.Item.Key != key))
            {
                AddChild(_root, StorageItem.Folder(Container!, key));
            }

            SelectedRow = Rows.FirstOrDefault(r => r.Item.Key == key && !r.IsLoadMore);
            log.Info($"Pasta criada: {Container}/{key}");
        });
    }

    private bool HasSelection() => _selectedRows.Count > 0;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DeleteAsync()
    {
        var rows = _selectedRows.ToList();
        if (rows.Count == 0 || Provider is null || Container is null)
        {
            return;
        }

        var message = rows.Count == 1
            ? rows[0].IsFolder
                ? $"Excluir a pasta '{rows[0].Item.Key}' e TODO o seu conteúdo?"
                : $"Excluir '{rows[0].Item.Key}'?"
            : $"Excluir {rows.Count} itens selecionados ({rows.Count(r => r.IsFolder)} pastas com todo o conteúdo)?";
        if (!await dialogs.ConfirmAsync("Excluir", message + "\n\nEsta ação não pode ser desfeita.", "Excluir"))
        {
            return;
        }

        await RunAsync("excluir", async () =>
        {
            StatusText = $"Excluindo {rows.Count} itens…";
            await Provider.DeleteAsync(Container, rows.Select(r => r.Item.Key).ToList());
            foreach (var row in rows)
            {
                RemoveChild(row);
            }

            RebuildRows();
            log.Info($"Excluídos {rows.Count} itens de {Container}.");
            StatusText = $"{rows.Count} itens excluídos";
        });
    }

    private bool CanRename() => SelectedRow is { IsLoadMore: false };

    [RelayCommand(CanExecute = nameof(CanRename))]
    private async Task RenameAsync()
    {
        if (SelectedRow is not { IsLoadMore: false } row || Provider is null || Container is null)
        {
            return;
        }

        var newName = await dialogs.PromptAsync("Renomear", $"Novo nome para '{row.Item.Name}':", row.Item.Name);
        if (newName is null || newName.Trim() == row.Item.Name)
        {
            return;
        }

        if (ValidateName(newName) is { } error)
        {
            await dialogs.ShowErrorAsync("Renomear", error);
            return;
        }

        var oldKey = row.Item.Key;
        var newKey = StoragePath.GetParent(oldKey) + newName.Trim() + (row.IsFolder ? "/" : string.Empty);
        await RunAsync("renomear", async () =>
        {
            if (row.IsFolder)
            {
                await RenameFolderAsync(oldKey, newKey);
            }
            else
            {
                // Objeto storage não renomeia: copia server-side e exclui o original.
                await Provider.CopyAsync(new ItemRef(Container, oldKey), new ItemRef(Container, newKey), new CopyOptions(Overwrite: false));
                await Provider.DeleteAsync(Container, [oldKey]);
            }

            var parent = row.Parent!;
            RemoveChild(row);
            AddChild(parent, row.Item with { Key = newKey, LastModified = row.IsFolder ? null : DateTimeOffset.UtcNow });
            SelectedRow = Rows.FirstOrDefault(r => r.Item.Key == newKey && !r.IsLoadMore);
            log.Info($"Renomeado: {Container}/{oldKey} → {newKey}");
            StatusText = "Renomeado";
        });
    }

    private async Task RenameFolderAsync(string oldPrefix, string newPrefix)
    {
        var provider = Provider!;
        var container = Container!;

        var keys = new List<string>();
        await foreach (var page in provider.ListAsync(container, oldPrefix, new ListOptions { Recursive = true, IncludeFolderMarkers = true }))
        {
            keys.AddRange(page.Select(i => i.Key));
        }

        await foreach (var page in provider.ListAsync(container, newPrefix, new ListOptions { PageSize = 1 }))
        {
            if (page.Count > 0)
            {
                throw new StorageConflictException($"Já existe uma pasta '{newPrefix}'.");
            }
        }

        if (keys.Count > 1000
            && !await dialogs.ConfirmAsync("Renomear pasta", $"A pasta tem {Format.Count(keys.Count)} objetos. Cada um será copiado e excluído (pode demorar e gerar custo de requisições). Continuar?", "Renomear"))
        {
            throw new OperationCanceledException();
        }

        for (var i = 0; i < keys.Count; i++)
        {
            StatusText = $"Renomeando… {Format.Count(i + 1)}/{Format.Count(keys.Count)}";
            var target = newPrefix + keys[i][oldPrefix.Length..];
            if (StoragePath.IsFolderKey(keys[i]))
            {
                await provider.CreateFolderAsync(new ItemRef(container, target));
            }
            else
            {
                await provider.CopyAsync(new ItemRef(container, keys[i]), new ItemRef(container, target));
            }
        }

        await provider.CreateFolderAsync(new ItemRef(container, newPrefix)); // preserva a pasta mesmo se vazia
        await provider.DeleteAsync(container, [oldPrefix]);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task CopyKeyAsync() =>
        clipboard.SetTextAsync(string.Join(Environment.NewLine, _selectedRows.Select(r => r.Item.Key)));

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task CopyUrlAsync() => Provider is null
        ? Task.CompletedTask
        : clipboard.SetTextAsync(string.Join(Environment.NewLine, _selectedRows.Select(r => Provider.GetItemUrl(r.Item.Ref).ToString())));

    private static string? ValidateName(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            return "O nome não pode ficar vazio.";
        }

        if (name.Contains(StoragePath.Delimiter, StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal))
        {
            return "O nome não pode conter '/' nem '\\'.";
        }

        return name is "." or ".." ? "Nome inválido." : null;
    }

    private async Task RunAsync(string operation, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            StatusText = "Operação cancelada";
        }
        catch (StorageException ex)
        {
            log.Error($"Falha ao {operation}: {ex.Message}");
            StatusText = $"Falha ao {operation}";
            await dialogs.ShowErrorAsync($"Falha ao {operation}", ex.Message);
        }
    }

    // ------------------------------------------------------------------ carga

    private async Task LoadChildrenAsync(TreeRowViewModel node, CancellationToken cancellationToken)
    {
        var provider = Provider!;
        var flat = IsFlat && node == _root;
        var stopwatch = Stopwatch.StartNew();
        var loaded = 0;

        node.IsLoading = true;
        IsLoading = true;
        try
        {
            if (node.PendingPages is null)
            {
                var options = new ListOptions { Recursive = flat, PageSize = PageSize };
                node.PendingPages = provider.ListAsync(node.Item.Container, node.Item.Key, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
                _pendingListings.Add(node.PendingPages);
            }

            var hasMore = false;
            while (await NextPageAsync(node) is { } page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AppendChildren(node, page, flat);
                loaded += page.Count;
                if (node == _root)
                {
                    StatusText = $"Carregando… {Format.Count(node.Children.Count)} itens";
                }

                // No limite, lê a próxima página antes de oferecer "Carregar mais…": só aparece se houver mesmo mais itens.
                if (loaded >= MaxItemsPerLoad && await NextPageAsync(node) is { } next)
                {
                    node.BufferedPage = next;
                    hasMore = true;
                    break;
                }
            }

            if (hasMore)
            {
                SetLoadMore(node, show: true);
            }
            else
            {
                await ReleaseListingAsync(node);
                node.ChildrenLoaded = true;
            }

            log.Info($"Listados {Format.Count(loaded)} itens de {node.Item.Ref} em {stopwatch.ElapsedMilliseconds} ms{(hasMore ? " (há mais)" : string.Empty)}.");
        }
        catch (OperationCanceledException)
        {
            // navegação mudou; nada a fazer
        }
        catch (StorageException ex)
        {
            await ReleaseListingAsync(node);
            log.Error($"Falha ao listar {node.Item.Ref}: {ex.Message}");
            StatusText = $"Erro: {ex.Message}";
        }
        finally
        {
            node.IsLoading = false;
            IsLoading = _root?.IsLoading == true;
            if (!cancellationToken.IsCancellationRequested && !StatusText.StartsWith("Erro", StringComparison.Ordinal))
            {
                StatusText = _root?.LoadMoreRow is not null
                    ? $"{Format.Count(Rows.Count)} {Localization.Localizer.T("itens exibidos — há mais itens nesta pasta")}"
                    : $"{Format.Count(Rows.Count)} {Localization.Localizer.T("itens exibidos")}";
            }
        }
    }

    private static async Task<IReadOnlyList<StorageItem>?> NextPageAsync(TreeRowViewModel node)
    {
        if (node.BufferedPage is { } buffered)
        {
            node.BufferedPage = null;
            return buffered;
        }

        return await node.PendingPages!.MoveNextAsync() ? node.PendingPages.Current : null;
    }

    private async Task ReleaseListingAsync(TreeRowViewModel node)
    {
        node.BufferedPage = null;
        if (node.PendingPages is { } pages)
        {
            node.PendingPages = null;
            _pendingListings.Remove(pages);
            await pages.DisposeAsync();
        }
    }

    private async Task CancelNavigationAsync()
    {
        await _navigation.CancelAsync();
        _navigation.Dispose();
        _navigation = new CancellationTokenSource();
        foreach (var listing in _pendingListings.ToList())
        {
            try
            {
                await listing.DisposeAsync();
            }
            catch (OperationCanceledException)
            {
            }
        }

        _pendingListings.Clear();
    }

    /// <summary>
    /// Anexa uma página de filhos mantendo "pastas primeiro". Com a ordenação padrão e sem filtro, as linhas entram
    /// incrementalmente em <see cref="Rows"/>; caso contrário a lista é reconstruída.
    /// </summary>
    private void AppendChildren(TreeRowViewModel parent, IReadOnlyList<StorageItem> page, bool flat)
    {
        var prefixLength = parent.Item.Key.Length;
        TreeRowViewModel Create(StorageItem item) =>
            new(item, parent, flat ? item.Key[prefixLength..] : null);

        var folders = page.Where(i => i.IsFolder).Select(Create).ToList();
        var files = page.Where(i => !i.IsFolder).Select(Create).ToList();

        if (!IsDefaultSort || (HasFilter && parent == _root))
        {
            parent.Children.InsertRange(parent.FolderChildCount, folders);
            parent.FolderChildCount += folders.Count;
            parent.Children.AddRange(files);
            SortChildren(parent);
            RebuildRows();
            return;
        }

        var visible = parent.IsExpanded && IsVisible(parent);
        if (folders.Count > 0)
        {
            var insertAt = visible
                ? parent.FolderChildCount > 0 ? IndexAfterSubtree(parent.Children[parent.FolderChildCount - 1]) : IndexOfRow(parent) + 1
                : -1;
            parent.Children.InsertRange(parent.FolderChildCount, folders);
            parent.FolderChildCount += folders.Count;
            if (visible)
            {
                Rows.InsertRange(insertAt, folders);
            }
        }

        if (files.Count > 0)
        {
            var insertAt = visible
                ? parent.Children.Count > 0 ? IndexAfterSubtree(parent.Children[^1]) : IndexOfRow(parent) + 1
                : -1;
            parent.Children.AddRange(files);
            if (visible)
            {
                Rows.InsertRange(insertAt, files);
            }
        }
    }

    private void SetLoadMore(TreeRowViewModel node, bool show)
    {
        var visible = node.IsExpanded && IsVisible(node);
        if (show && node.LoadMoreRow is null)
        {
            var insertAt = visible ? IndexAfterSubtree(node) : -1;
            node.LoadMoreRow = TreeRowViewModel.CreateLoadMore(node);
            if (visible)
            {
                Rows.InsertRange(insertAt, [node.LoadMoreRow]);
            }
        }
        else if (!show && node.LoadMoreRow is { } row)
        {
            if (visible && Rows.IndexOf(row) is >= 0 and var index)
            {
                Rows.RemoveRange(index, 1);
            }

            node.LoadMoreRow = null;
        }
    }

    // ------------------------------------------------------------------ árvore

    private void AddChild(TreeRowViewModel parent, StorageItem item)
    {
        var row = new TreeRowViewModel(item, parent);
        if (row.IsFolder)
        {
            parent.Children.Insert(parent.FolderChildCount, row);
            parent.FolderChildCount++;
        }
        else
        {
            parent.Children.Add(row);
        }

        SortChildren(parent);
        RebuildRows();
    }

    private static void RemoveChild(TreeRowViewModel row)
    {
        if (row.Parent is { } parent && parent.Children.Remove(row) && row.IsFolder)
        {
            parent.FolderChildCount--;
        }
    }

    private void RebuildRows()
    {
        var selected = SelectedRow;
        Rows.ReplaceAll(_root is null ? [] : FlattenVisible(_root));
        if (selected is not null && Rows.Contains(selected))
        {
            SelectedRow = null;
            SelectedRow = selected;
        }
    }

    private void SortRecursive(TreeRowViewModel node)
    {
        SortChildren(node);
        foreach (var child in node.Children)
        {
            SortRecursive(child);
        }
    }

    /// <summary>Pastas sempre antes dos arquivos; dentro de cada grupo, pela coluna escolhida.</summary>
    private void SortChildren(TreeRowViewModel node)
    {
        if (node.Children.Count < 2)
        {
            return;
        }

        var folders = node.Children.Take(node.FolderChildCount).ToList();
        var files = node.Children.Skip(node.FolderChildCount).ToList();
        folders.Sort(Compare);
        files.Sort(Compare);
        node.Children = [.. folders, .. files];
    }

    private int Compare(TreeRowViewModel a, TreeRowViewModel b)
    {
        var result = SortColumn switch
        {
            SortColumn.Size when a.IsFile => Nullable.Compare(a.Item.Size, b.Item.Size),
            SortColumn.Modified => Nullable.Compare(a.Item.LastModified, b.Item.LastModified),
            SortColumn.StorageClass => string.CompareOrdinal(a.Item.StorageClass, b.Item.StorageClass),
            _ => 0,
        };
        if (result == 0)
        {
            result = string.CompareOrdinal(a.Item.Key, b.Item.Key);
        }

        return SortDescending ? -result : result;
    }

    private bool MatchesFilter(TreeRowViewModel row) =>
        row.Parent != _root || row.IsLoadMore || !HasFilter
        || row.DisplayName.Contains(FilterText!.Trim(), StringComparison.OrdinalIgnoreCase);

    private int IndexOfRow(TreeRowViewModel row) => row == _root ? -1 : Rows.IndexOf(row);

    private int IndexAfterSubtree(TreeRowViewModel row) => IndexOfRow(row) + 1 + CountVisibleDescendants(row);

    private bool IsVisible(TreeRowViewModel row)
    {
        for (var node = row; node.Parent is { } parent; node = parent)
        {
            if (!parent.IsExpanded || !MatchesFilter(node))
            {
                return false;
            }
        }

        return true;
    }

    private int CountVisibleDescendants(TreeRowViewModel row)
    {
        if (!row.IsExpanded)
        {
            return 0;
        }

        var count = row.LoadMoreRow is null ? 0 : 1;
        foreach (var child in row.Children)
        {
            if (MatchesFilter(child))
            {
                count += 1 + CountVisibleDescendants(child);
            }
        }

        return count;
    }

    private IEnumerable<TreeRowViewModel> FlattenVisible(TreeRowViewModel row)
    {
        foreach (var child in row.Children)
        {
            if (!MatchesFilter(child))
            {
                continue;
            }

            yield return child;
            if (child.IsExpanded)
            {
                foreach (var descendant in FlattenVisible(child))
                {
                    yield return descendant;
                }
            }
        }

        if (row.LoadMoreRow is not null)
        {
            yield return row.LoadMoreRow;
        }
    }

    public void Dispose()
    {
        _navigation.Cancel();
        _navigation.Dispose();
    }
}
