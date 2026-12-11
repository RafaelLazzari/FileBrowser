using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Presentation.ViewModels;

public sealed record ShareUrlRow(string Key, string Url);

public sealed record DurationUnit(string Display, TimeSpan Unit)
{
    public override string ToString() => Display;
}

/// <summary>Gerador de URLs pré-assinadas (uma ou várias), com cópia e exportação.</summary>
public sealed partial class ShareUrlsViewModel(IStorageProvider provider, IReadOnlyList<StorageItem> files, IDialogService dialogs, IClipboardService clipboard) : DialogViewModel
{
    /// <summary>Limite da assinatura SigV4 do S3.</summary>
    public static readonly TimeSpan MaxExpiration = TimeSpan.FromDays(7);

    public static IReadOnlyList<DurationUnit> Units { get; } =
    [
        new("minutos", TimeSpan.FromMinutes(1)),
        new("horas", TimeSpan.FromHours(1)),
        new("dias", TimeSpan.FromDays(1)),
    ];

    public override string Title => "Gerar URLs de compartilhamento";

    public override string? ConfirmText => null;

    public string Summary => files.Count == 1 ? files[0].Key : $"{Format.Count(files.Count)} arquivos";

    [ObservableProperty]
    public partial decimal? Amount { get; set; } = 1;

    [ObservableProperty]
    public partial DurationUnit Unit { get; set; } = Units[1];

    [ObservableProperty]
    public partial bool AllowUpload { get; set; }

    [ObservableProperty]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    public partial string? ExpiresText { get; private set; }

    public ObservableCollection<ShareUrlRow> Urls { get; } = [];

    public TimeSpan Expiration => Unit.Unit * (double)(Amount ?? 0);

    [RelayCommand]
    public async Task GenerateAsync()
    {
        Error = null;
        if (Expiration <= TimeSpan.Zero)
        {
            Error = "Informe a validade.";
            return;
        }

        if (Expiration > MaxExpiration && provider.Kind is ProviderKind.AmazonS3 or ProviderKind.S3Compatible)
        {
            Error = "No S3 uma URL assinada vale no máximo 7 dias.";
            return;
        }

        Urls.Clear();
        var permissions = AllowUpload ? SharePermissions.Write : SharePermissions.Read;
        try
        {
            foreach (var file in files)
            {
                var url = await provider.CreateShareUrlAsync(file.Ref, Expiration, permissions);
                Urls.Add(new ShareUrlRow(file.Key, url.AbsoluteUri));
            }

            ExpiresText = $"Válidas até {Format.Date(DateTimeOffset.Now + Expiration)}{(AllowUpload ? " · permitem enviar (PUT), não baixar" : string.Empty)}. Quem tiver a URL tem acesso.";
        }
        catch (Exception ex) when (ex is StorageException or NotSupportedException or InvalidOperationException)
        {
            Error = ex.Message;
        }

        CopyAllCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
    }

    private bool HasUrls() => Urls.Count > 0;

    [RelayCommand(CanExecute = nameof(HasUrls))]
    private Task CopyAllAsync() =>
        clipboard.SetTextAsync(Urls.Count == 1 ? Urls[0].Url : string.Join(Environment.NewLine, Urls.Select(u => u.Url)));

    [RelayCommand]
    private Task CopyOneAsync(ShareUrlRow? row) => row is null ? Task.CompletedTask : clipboard.SetTextAsync(row.Url);

    [RelayCommand(CanExecute = nameof(HasUrls))]
    private async Task ExportAsync()
    {
        if (await dialogs.PickSaveFileAsync("Exportar URLs", "urls.csv") is not { } path)
        {
            return;
        }

        var csv = new StringBuilder("chave,url\n");
        foreach (var row in Urls)
        {
            csv.Append(CsvExport.Escape(row.Key)).Append(',').Append(CsvExport.Escape(row.Url)).Append('\n');
        }

        await File.WriteAllTextAsync(path, csv.ToString(), new UTF8Encoding(true));
    }
}

/// <summary>Escolha da nova classe de armazenamento.</summary>
public sealed partial class StorageClassDialogViewModel(IReadOnlyList<string> tiers, string? current, int count) : DialogViewModel
{
    public override string Title => "Alterar classe de armazenamento";

    public override string ConfirmText => "Alterar";

    public IReadOnlyList<string> Tiers => tiers;

    public string Summary => $"{Format.Count(count)} arquivos. A troca copia cada objeto sobre ele mesmo (cobra uma requisição por objeto; " +
        "classes IA/Glacier têm tempo mínimo de cobrança e taxa de recuperação).";

    [ObservableProperty]
    public partial string? SelectedTier { get; set; } = tiers.FirstOrDefault(t => t != current) ?? tiers.FirstOrDefault();

    public override Task<string?> ValidateAsync() => Task.FromResult(SelectedTier is null ? "Escolha uma classe." : null);
}

/// <summary>Escolha da criptografia no servidor (SSE-S3 ou SSE-KMS).</summary>
public sealed partial class EncryptionDialogViewModel(IReadOnlyList<string> options, int count) : DialogViewModel
{
    public override string Title => "Alterar criptografia";

    public override string ConfirmText => "Aplicar";

    public IReadOnlyList<string> Options => options;

    public string Summary => $"{Format.Count(count)} arquivos serão copiados sobre eles mesmos com a nova criptografia.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsKey))]
    public partial string? Algorithm { get; set; } = options.FirstOrDefault();

    /// <summary>ARN, id ou alias da chave KMS (vazio = chave gerenciada aws/s3).</summary>
    [ObservableProperty]
    public partial string? KeyId { get; set; }

    public bool NeedsKey => Algorithm?.StartsWith("aws:kms", StringComparison.Ordinal) == true;

    public override Task<string?> ValidateAsync() => Task.FromResult(Algorithm is null ? "Escolha a criptografia." : null);
}

/// <summary>Pedido de restauração do Glacier/Deep Archive.</summary>
public sealed partial class RestoreDialogViewModel(int count) : DialogViewModel
{
    public static IReadOnlyList<string> Priorities { get; } = ["Standard", "Expedited", "Bulk"];

    public override string Title => "Restaurar do Glacier";

    public override string ConfirmText => "Pedir restauração";

    public string Summary => $"{Format.Count(count)} arquivos. Uma cópia temporária fica disponível pelos dias informados; " +
        "Expedited: 1–5 min (não vale para Deep Archive) · Standard: 3–5 h (Deep Archive: até 12 h) · Bulk: 5–12 h (Deep Archive: até 48 h).";

    [ObservableProperty]
    public partial decimal? Days { get; set; } = 7;

    [ObservableProperty]
    public partial string Priority { get; set; } = "Standard";

    public override Task<string?> ValidateAsync() => Task.FromResult(Days is null or < 1 or > 365 ? "Dias: de 1 a 365." : null);
}

/// <summary>Configuração do bucket, só leitura (o app não administra buckets).</summary>
public sealed partial class ContainerConfigurationViewModel(IContainerConfigurationFeature feature, string container) : DialogViewModel
{
    public override string Title => $"Configuração do bucket — {container}";

    public override string? ConfirmText => null;

    public ObservableCollection<ContainerConfigRow> Sections { get; } = [];

    [ObservableProperty]
    public partial string Status { get; private set; } = "Carregando…";

    [RelayCommand]
    public async Task LoadAsync()
    {
        Status = "Carregando…";
        try
        {
            var sections = await feature.GetConfigurationAsync(container);
            Sections.Clear();
            foreach (var section in sections)
            {
                Sections.Add(new ContainerConfigRow(section));
            }

            Status = "Somente leitura: alterações de configuração do bucket são feitas no console do provedor.";
        }
        catch (StorageException ex)
        {
            Status = $"Não foi possível ler a configuração: {ex.Message}";
        }
    }
}

public sealed record ContainerConfigRow(ContainerConfigSection Section)
{
    public string Name => Section.Name;

    public string Text => Section.Error ?? Section.Value ?? "Não configurado";

    public bool IsError => Section.Error is not null;

    public bool IsEmpty => Section.Error is null && Section.Value is null;
}

/// <summary>Exportação de listagens para CSV (Excel pt-BR abre UTF-8 com BOM).</summary>
public static class CsvExport
{
    public static string Escape(string? value)
    {
        value ??= string.Empty;
        return value.IndexOfAny([',', '"', '\n', '\r', ';']) >= 0 ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : value;
    }

    public static string Build(IEnumerable<StorageItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var csv = new StringBuilder("chave,tipo,tamanho_bytes,modificado_utc,classe,etag\n");
        foreach (var item in items)
        {
            csv.Append(Escape(item.Key)).Append(',')
                .Append(item.IsFolder ? "pasta" : "arquivo").Append(',')
                .Append(item.Size?.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(item.LastModified?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(',')
                .Append(Escape(item.StorageClass)).Append(',')
                .Append(Escape(item.ETag?.Trim('"'))).Append('\n');
        }

        return csv.ToString();
    }
}
