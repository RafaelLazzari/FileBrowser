using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Search;
using FileBrowser.Core.Transfers;

namespace FileBrowser.Presentation.ViewModels;

public sealed record SearchResultRow(StorageItem Item)
{
    public string Key => Item.Key;

    public string SizeText => Format.Bytes(Item.Size);

    public string ModifiedText => Format.Date(Item.LastModified);

    public string StorageClass => Item.StorageClass ?? string.Empty;
}

/// <summary>Busca recursiva por nome, tamanho, data e classe abaixo da pasta atual.</summary>
public sealed partial class SearchViewModel(IStorageProvider provider, string container, string prefix, IDialogService dialogs) : DialogViewModel
{
    public const int MaxResults = 10_000;

    public override string Title => "Buscar";

    public override string? ConfirmText => null;

    public string Scope => $"{container}/{prefix}";

    public static IReadOnlyList<string> StorageClasses { get; } =
        ["(qualquer)", "STANDARD", "INTELLIGENT_TIERING", "STANDARD_IA", "ONEZONE_IA", "GLACIER_IR", "GLACIER", "DEEP_ARCHIVE", "Hot", "Cool", "Cold", "Archive"];

    [ObservableProperty]
    public partial string? NamePattern { get; set; }

    [ObservableProperty]
    public partial decimal? MinSizeMiB { get; set; }

    [ObservableProperty]
    public partial decimal? MaxSizeMiB { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? ModifiedAfter { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? ModifiedBefore { get; set; }

    [ObservableProperty]
    public partial string StorageClass { get; set; } = "(qualquer)";

    [ObservableProperty]
    public partial string Status { get; private set; } = "Informe os critérios e clique em Buscar.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GoToItemCommand))]
    public partial SearchResultRow? SelectedResult { get; set; }

    public ObservableCollection<SearchResultRow> Results { get; } = [];

    /// <summary>"Ir para": o usuário quer ver o item na árvore.</summary>
    public event EventHandler<StorageItem>? GoTo;

    public SearchCriteria BuildCriteria() => new()
    {
        NamePattern = NamePattern,
        MinSize = MinSizeMiB is { } min ? (long)(min * TransferOptions.MiB) : null,
        MaxSize = MaxSizeMiB is { } max ? (long)(max * TransferOptions.MiB) : null,
        ModifiedAfter = ModifiedAfter?.Date is { } after ? new DateTimeOffset(after, ModifiedAfter.Value.Offset) : null,
        ModifiedBefore = ModifiedBefore?.Date is { } before ? new DateTimeOffset(before.AddDays(1), ModifiedBefore.Value.Offset) : null,
        StorageClass = StorageClass == "(qualquer)" ? null : StorageClass,
    };

    [RelayCommand(IncludeCancelCommand = true)]
    public async Task SearchAsync(CancellationToken cancellationToken)
    {
        Results.Clear();
        var criteria = BuildCriteria();
        long scanned = 0;
        Status = "Buscando…";
        try
        {
            var buffer = new List<SearchResultRow>();
            await foreach (var page in ItemSearch.SearchAsync(provider, container, prefix, criteria, n => scanned = n, cancellationToken))
            {
                foreach (var item in page)
                {
                    if (Results.Count >= MaxResults)
                    {
                        break;
                    }

                    Results.Add(new SearchResultRow(item));
                }

                Status = $"{Format.Count(Results.Count)} encontrados · {Format.Count(scanned)} itens verificados…";
                if (Results.Count >= MaxResults)
                {
                    Status = $"Mostrando os primeiros {Format.Count(MaxResults)} resultados. Refine a busca.";
                    break;
                }
            }

            if (Results.Count < MaxResults)
            {
                Status = $"{Format.Count(Results.Count)} encontrados em {Format.Count(scanned)} itens.";
            }
        }
        catch (OperationCanceledException)
        {
            Status = $"Busca interrompida: {Format.Count(Results.Count)} encontrados em {Format.Count(scanned)} itens.";
        }
        catch (StorageException ex)
        {
            Status = $"Erro: {ex.Message}";
        }

        ExportCommand.NotifyCanExecuteChanged();
    }

    private bool HasResults() => Results.Count > 0;

    private bool HasSelected() => SelectedResult is not null;

    [RelayCommand(CanExecute = nameof(HasSelected))]
    private void GoToItem()
    {
        if (SelectedResult is { } row)
        {
            GoTo?.Invoke(this, row.Item);
        }
    }

    [RelayCommand(CanExecute = nameof(HasResults))]
    private async Task ExportAsync()
    {
        if (await dialogs.PickSaveFileAsync("Exportar resultados", "busca.csv") is { } path)
        {
            await File.WriteAllTextAsync(path, CsvExport.Build(Results.Select(r => r.Item)), new UTF8Encoding(true));
        }
    }
}

public sealed record SyncDirectionOption(string Display, SyncDirection Direction)
{
    public override string ToString() => Display;
}

public sealed record SyncCompareOption(string Display, SyncCompare Compare)
{
    public override string ToString() => Display;
}

public sealed record SyncActionRow(SyncAction Action)
{
    public string KindText => Action.Kind switch
    {
        SyncActionKind.New => "Novo",
        SyncActionKind.Changed => "Alterado",
        _ => "Apagar no destino",
    };

    public string Path => Action.RelativePath;

    public string LocalText => Action.LocalSize is null ? "—" : $"{Format.Bytes(Action.LocalSize)} · {Format.Date(Action.LocalModified)}";

    public string RemoteText => Action.RemoteSize is null ? "—" : $"{Format.Bytes(Action.RemoteSize)} · {Format.Date(Action.RemoteModified)}";
}

/// <summary>Sincronização de pasta: analisar → revisar as diferenças → sincronizar (pela fila de transferências).</summary>
public sealed partial class FolderSyncViewModel(IStorageProvider provider, TransferLocation remoteFolder, IDialogService dialogs) : DialogViewModel
{
    public static IReadOnlyList<SyncDirectionOption> Directions { get; } =
    [
        new("Enviar: pasta local → bucket", SyncDirection.Upload),
        new("Receber: bucket → pasta local", SyncDirection.Download),
    ];

    public static IReadOnlyList<SyncCompareOption> Compares { get; } =
    [
        new("Tamanho e data", SyncCompare.SizeAndDate),
        new("Somente tamanho", SyncCompare.SizeOnly),
    ];

    public override string Title => "Sincronizar pasta";

    public override string ConfirmText => "Sincronizar";

    public string RemoteText => $"{remoteFolder.Container}/{remoteFolder.Key}";

    public TransferLocation RemoteFolder => remoteFolder;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnalyzed))]
    public partial SyncPlan? Plan { get; private set; }

    [ObservableProperty]
    public partial string? LocalFolder { get; set; }

    [ObservableProperty]
    public partial SyncDirectionOption Direction { get; set; } = Directions[0];

    [ObservableProperty]
    public partial SyncCompareOption Compare { get; set; } = Compares[0];

    /// <summary>Espelhar: apaga no destino o que não existe na origem.</summary>
    [ObservableProperty]
    public partial bool DeleteExtra { get; set; }

    [ObservableProperty]
    public partial string? IncludeFilter { get; set; }

    [ObservableProperty]
    public partial string? ExcludeFilter { get; set; }

    [ObservableProperty]
    public partial string Status { get; private set; } = "Escolha a pasta local e clique em Analisar. Nada é alterado antes de Sincronizar.";

    public ObservableCollection<SyncActionRow> Actions { get; } = [];

    public bool IsAnalyzed => Plan is not null;

    // Qualquer mudança nas opções invalida a análise.
    partial void OnLocalFolderChanged(string? value) => Invalidate();

    partial void OnDirectionChanged(SyncDirectionOption value) => Invalidate();

    partial void OnCompareChanged(SyncCompareOption value) => Invalidate();

    partial void OnDeleteExtraChanged(bool value) => Invalidate();

    partial void OnIncludeFilterChanged(string? value) => Invalidate();

    partial void OnExcludeFilterChanged(string? value) => Invalidate();

    private void Invalidate()
    {
        if (Plan is not null)
        {
            Plan = null;
            Actions.Clear();
            Status = "As opções mudaram: analise de novo.";
        }
    }

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (await dialogs.PickFolderAsync("Pasta local para sincronizar") is { } folder)
        {
            LocalFolder = folder;
        }
    }

    [RelayCommand]
    public async Task AnalyzeAsync()
    {
        if (string.IsNullOrWhiteSpace(LocalFolder))
        {
            Status = "Escolha a pasta local.";
            return;
        }

        Status = "Analisando…";
        Actions.Clear();
        try
        {
            var options = new SyncOptions(Direction.Direction, Compare.Compare, DeleteExtra) { Filter = TransferFilter.Parse(IncludeFilter, ExcludeFilter) };
            var folder = LocalFolder;
            var plan = await Task.Run(() => FolderSync.AnalyzeAsync(folder, provider, remoteFolder, options));
            foreach (var action in plan.Actions.Take(5000))
            {
                Actions.Add(new SyncActionRow(action));
            }

            Plan = plan;
            var deletes = plan.Count(SyncActionKind.Extra);
            Status = plan.Actions.Count == 0
                ? $"Tudo sincronizado ({Format.Count(plan.Unchanged)} arquivos iguais)."
                : $"{Format.Count(plan.Count(SyncActionKind.New))} novos · {Format.Count(plan.Count(SyncActionKind.Changed))} alterados" +
                  (deletes > 0 ? $" · {Format.Count(deletes)} a apagar" : string.Empty) +
                  $" · {Format.Count(plan.Unchanged)} iguais · {Format.Bytes(plan.TransferBytes)} a transferir" +
                  (plan.Actions.Count > Actions.Count ? $" (mostrando {Format.Count(Actions.Count)})" : string.Empty);
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = $"Erro: {ex.Message}";
        }
    }

    public override Task<string?> ValidateAsync() => Task.FromResult(
        Plan is null ? "Clique em Analisar antes de sincronizar."
        : Plan.Actions.Count == 0 ? "Não há diferenças para sincronizar."
        : null);
}
