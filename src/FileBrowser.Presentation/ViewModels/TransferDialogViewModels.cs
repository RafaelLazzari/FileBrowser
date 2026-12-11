using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Transfers;

namespace FileBrowser.Presentation.ViewModels;

public sealed record ConflictOption(string Display, ConflictPolicy Policy)
{
    public override string ToString() => Display;
}

/// <summary>Confirmação antes de enfileirar: resumo, o que fazer com destinos existentes e filtros.</summary>
public sealed partial class TransferRequestViewModel(string title, string summary, int conflicts, ConflictPolicy defaultPolicy) : DialogViewModel
{
    public static IReadOnlyList<ConflictOption> ConflictOptions { get; } =
    [
        new("Substituir somente se diferente (tamanho)", ConflictPolicy.OverwriteIfDifferent),
        new("Substituir sempre", ConflictPolicy.Overwrite),
        new("Não substituir (ignorar existentes)", ConflictPolicy.Skip),
    ];

    public override string Title => title;

    public override string ConfirmText => "Iniciar";

    public string Summary => summary;

    public int Conflicts => conflicts;

    public bool HasConflicts => conflicts > 0;

    public string ConflictText => $"{Format.Count(conflicts)} itens já existem no destino.";

    [ObservableProperty]
    public partial ConflictOption SelectedConflict { get; set; } = ConflictOptions.FirstOrDefault(o => o.Policy == defaultPolicy) ?? ConflictOptions[0];

    /// <summary>Padrões a incluir (vazio = tudo), separados por ";". Ex.: <c>*.jpg; *.png</c>.</summary>
    [ObservableProperty]
    public partial string? IncludeFilter { get; set; }

    /// <summary>Padrões a excluir. Ex.: <c>*.tmp; **/node_modules/**</c>.</summary>
    [ObservableProperty]
    public partial string? ExcludeFilter { get; set; }

    public TransferFilter Filter => TransferFilter.Parse(IncludeFilter, ExcludeFilter);

    public override Task<string?> ValidateAsync()
    {
        try
        {
            _ = Filter;
            return Task.FromResult<string?>(null);
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult<string?>($"Filtro inválido: {ex.Message}");
        }
    }
}

/// <summary>Tela Opções → Transferências.</summary>
public sealed partial class OptionsViewModel : DialogViewModel
{
    public OptionsViewModel(TransferOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        MaxConcurrentJobs = options.MaxConcurrentJobs;
        PartConcurrency = options.PartConcurrency;
        PartSizeMiB = (int)Math.Max(1, options.PartSize / TransferOptions.MiB);
        BandwidthLimitKiBps = (int)(options.BandwidthLimit / 1024);
        MaxRetries = options.MaxRetries;
        VerifyChecksum = options.VerifyChecksum;
        SelectedConflict = TransferRequestViewModel.ConflictOptions.FirstOrDefault(o => o.Policy == options.DefaultConflict) ?? TransferRequestViewModel.ConflictOptions[0];
        foreach (var rule in options.UploadRules)
        {
            UploadRules.Add(UploadRuleRow.From(rule));
        }

        _base = options;
    }

    /// <summary>Regras padrão de upload, aplicadas em ordem (a de baixo sobrepõe a de cima).</summary>
    public ObservableCollection<UploadRuleRow> UploadRules { get; } = [];

    public static IReadOnlyList<string> StorageClasses { get; } = ["", "STANDARD", "INTELLIGENT_TIERING", "STANDARD_IA", "ONEZONE_IA", "GLACIER_IR", "GLACIER", "DEEP_ARCHIVE", "Hot", "Cool", "Cold", "Archive"];

    public static IReadOnlyList<string> EncryptionChoices { get; } = ["", "AES256", "aws:kms"];

    [RelayCommand]
    private void AddRule() => UploadRules.Add(new UploadRuleRow { Pattern = "*.html" });

    [RelayCommand]
    private void RemoveRule(UploadRuleRow? row)
    {
        if (row is not null)
        {
            UploadRules.Remove(row);
        }
    }

    private readonly TransferOptions _base;

    public override string Title => "Opções";

    public override string ConfirmText => "Salvar";

    [ObservableProperty]
    public partial decimal? MaxConcurrentJobs { get; set; }

    [ObservableProperty]
    public partial decimal? PartConcurrency { get; set; }

    [ObservableProperty]
    public partial decimal? PartSizeMiB { get; set; }

    /// <summary>0 = sem limite.</summary>
    [ObservableProperty]
    public partial decimal? BandwidthLimitKiBps { get; set; }

    [ObservableProperty]
    public partial decimal? MaxRetries { get; set; }

    [ObservableProperty]
    public partial bool VerifyChecksum { get; set; }

    [ObservableProperty]
    public partial ConflictOption SelectedConflict { get; set; }

    public override Task<string?> ValidateAsync() => Task.FromResult<string?>(
        MaxConcurrentJobs is null or < 1 or > 32 ? "Arquivos ao mesmo tempo: de 1 a 32."
        : PartConcurrency is null or < 1 or > 32 ? "Partes ao mesmo tempo: de 1 a 32."
        : PartSizeMiB is null or < 5 or > 5120 ? "Tamanho da parte: de 5 a 5120 MiB (mínimo do S3: 5 MiB)."
        : BandwidthLimitKiBps is null or < 0 ? "Limite de banda: 0 (sem limite) ou mais."
        : MaxRetries is null or < 0 or > 20 ? "Novas tentativas: de 0 a 20."
        : UploadRules.Select(r => r.Validate()).FirstOrDefault(e => e is not null));

    public TransferOptions Build() => _base with
    {
        MaxConcurrentJobs = (int)(MaxConcurrentJobs ?? 3),
        PartConcurrency = (int)(PartConcurrency ?? 4),
        PartSize = (long)(PartSizeMiB ?? 8) * TransferOptions.MiB,
        BandwidthLimit = (long)(BandwidthLimitKiBps ?? 0) * 1024,
        MaxRetries = (int)(MaxRetries ?? 5),
        VerifyChecksum = VerifyChecksum,
        DefaultConflict = SelectedConflict.Policy,
        UploadRules = UploadRules.Select(r => r.ToRule()).ToList(),
    };
}

/// <summary>Ferramentas → Uploads incompletos: lista uploads em partes abandonados no bucket e permite descartá-los.</summary>
public sealed partial class IncompleteUploadsViewModel(IIncompleteUploadsFeature feature, string container, IDialogService dialogs) : DialogViewModel
{
    private List<IncompleteUploadRow> _selected = [];

    public override string Title => $"Uploads incompletos — {container}";

    public override string? ConfirmText => null;

    public ObservableCollection<IncompleteUploadRow> Items { get; } = [];

    [ObservableProperty]
    public partial string Status { get; private set; } = "Carregando…";

    public void SetSelection(IEnumerable<IncompleteUploadRow> rows)
    {
        _selected = rows.ToList();
        AbortSelectedCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        try
        {
            var uploads = await feature.ListIncompleteUploadsAsync(container);
            Items.Clear();
            foreach (var upload in uploads)
            {
                Items.Add(new IncompleteUploadRow(upload));
            }

            Status = uploads.Count == 0
                ? "Nenhum upload incompleto neste bucket."
                : $"{uploads.Count} uploads incompletos. As partes já enviadas ocupam espaço e são cobradas até serem descartadas.";
        }
        catch (StorageException ex)
        {
            Status = $"Não foi possível listar: {ex.Message}";
        }

        AbortAllCommand.NotifyCanExecuteChanged();
    }

    private bool HasSelection() => _selected.Count > 0;

    private bool HasItems() => Items.Count > 0;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task AbortSelectedAsync() => AbortAsync(_selected.ToList());

    [RelayCommand(CanExecute = nameof(HasItems))]
    private Task AbortAllAsync() => AbortAsync(Items.ToList());

    private async Task AbortAsync(List<IncompleteUploadRow> rows)
    {
        if (rows.Count == 0 || !await dialogs.ConfirmAsync("Descartar uploads incompletos", $"Descartar {rows.Count} uploads incompletos? As partes enviadas serão apagadas e esses uploads não poderão ser retomados.", "Descartar"))
        {
            return;
        }

        var failures = 0;
        foreach (var row in rows)
        {
            try
            {
                await feature.AbortIncompleteUploadAsync(row.Upload);
            }
            catch (StorageException)
            {
                failures++;
            }
        }

        await LoadAsync();
        if (failures > 0)
        {
            Status = $"{failures} uploads não puderam ser descartados. " + Status;
        }
    }
}

public sealed record IncompleteUploadRow(IncompleteUpload Upload)
{
    public string Key => Upload.Item.Key;

    public string InitiatedText => Format.Date(Upload.Initiated);

    public string SessionId => Upload.SessionId;
}

/// <summary>Linha editável de uma regra de upload.</summary>
public sealed partial class UploadRuleRow : ObservableObject
{
    [ObservableProperty]
    public partial string Pattern { get; set; } = "*";

    [ObservableProperty]
    public partial string? ContentType { get; set; }

    [ObservableProperty]
    public partial string? CacheControl { get; set; }

    [ObservableProperty]
    public partial string? StorageClass { get; set; }

    [ObservableProperty]
    public partial string? Encryption { get; set; }

    [ObservableProperty]
    public partial string? EncryptionKeyId { get; set; }

    /// <summary>Metadados no formato <c>chave=valor; chave2=valor2</c>.</summary>
    [ObservableProperty]
    public partial string? Metadata { get; set; }

    public static UploadRuleRow From(UploadRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return new UploadRuleRow
        {
            Pattern = rule.Pattern,
            ContentType = rule.ContentType,
            CacheControl = rule.CacheControl,
            StorageClass = rule.StorageClass,
            Encryption = rule.Encryption,
            EncryptionKeyId = rule.EncryptionKeyId,
            Metadata = rule.Metadata is null ? null : string.Join("; ", rule.Metadata.Select(m => $"{m.Key}={m.Value}")),
        };
    }

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Pattern))
        {
            return "Toda regra precisa de um padrão (ex.: *.html).";
        }

        try
        {
            _ = TransferFilter.Parse(Pattern, null);
        }
        catch (ArgumentException ex)
        {
            return $"Padrão inválido '{Pattern}': {ex.Message}";
        }

        return ParseMetadata(Metadata) is null ? $"Metadados inválidos na regra '{Pattern}': use chave=valor; chave2=valor2." : null;
    }

    public UploadRule ToRule()
    {
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var metadata = ParseMetadata(Metadata);
        return new UploadRule
        {
            Pattern = Pattern.Trim(),
            ContentType = Clean(ContentType),
            CacheControl = Clean(CacheControl),
            StorageClass = Clean(StorageClass),
            Encryption = Clean(Encryption),
            EncryptionKeyId = Clean(Encryption) == "aws:kms" ? Clean(EncryptionKeyId) : null,
            Metadata = metadata is { Count: > 0 } ? metadata : null,
        };
    }

    /// <summary>"a=1; b=2" → dicionário; null se o texto for inválido.</summary>
    public static Dictionary<string, string>? ParseMetadata(string? text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in (text ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                return null;
            }

            result[pair[..equals].Trim()] = pair[(equals + 1)..].Trim();
        }

        return result;
    }
}
