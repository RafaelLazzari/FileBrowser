using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Presentation.ViewModels;

/// <summary>
/// Base das abas de detalhe do item selecionado (Metadados, Tags, Permissões, Preview, Versões). O conteúdo só é carregado
/// quando a aba está visível e é recarregado ao trocar de item.
/// </summary>
public abstract partial class DetailPaneViewModel : ObservableObject
{
    private CancellationTokenSource? _load;
    private bool _loaded;

    protected IStorageProvider? Provider { get; private set; }

    protected StorageItem? Item { get; private set; }

    protected IDialogService Dialogs { get; }

    protected LogViewModel Log { get; }

    protected DetailPaneViewModel(IDialogService dialogs, LogViewModel log)
    {
        Dialogs = dialogs;
        Log = log;
    }

    /// <summary>Mensagem no lugar do conteúdo (ex.: "Selecione um arquivo"). Null quando há conteúdo.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasContent))]
    public partial string? Message { get; protected set; } = "Selecione um arquivo.";

    [ObservableProperty]
    public partial bool IsBusy { get; protected set; }

    public bool HasContent => Message is null;

    public bool IsActive { get; private set; }

    /// <summary>Item selecionado na árvore mudou.</summary>
    public void SetItem(IStorageProvider? provider, StorageItem? item)
    {
        Provider = provider;
        Item = item;
        _loaded = false;
        _load?.Cancel();
        Clear();
        Message = provider is null || item is null || item.IsFolder ? "Selecione um arquivo." : null;
        if (IsActive && Message is null)
        {
            _ = LoadAsync();
        }
    }

    /// <summary>A aba ficou visível (true) ou oculta.</summary>
    public void SetActive(bool active)
    {
        IsActive = active;
        if (active && !_loaded && Provider is not null && Item is { IsFolder: false })
        {
            _ = LoadAsync();
        }
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (Provider is not { } provider || Item is not { IsFolder: false } item)
        {
            return;
        }

        _load?.Cancel();
        _load?.Dispose();
        var cts = new CancellationTokenSource();
        _load = cts;
        _loaded = true;
        IsBusy = true;
        try
        {
            Message = null;
            await LoadCoreAsync(provider, item, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (NotSupportedException ex)
        {
            Message = ex.Message;
        }
        catch (StorageAccessDeniedException ex)
        {
            Message = $"Sem permissão: {ex.Message}";
        }
        catch (Exception ex) when (ex is StorageException or IOException or InvalidOperationException)
        {
            Message = $"Não foi possível carregar: {ex.Message}";
        }
        finally
        {
            if (_load == cts)
            {
                IsBusy = false;
            }
        }
    }

    protected abstract Task LoadCoreAsync(IStorageProvider provider, StorageItem item, CancellationToken cancellationToken);

    protected abstract void Clear();

    /// <summary>Recurso opcional do provedor, ou uma mensagem explicando que ele não existe.</summary>
    protected static TFeature Require<TFeature>(IStorageProvider provider, string what)
        where TFeature : class =>
        provider.GetFeature<TFeature>() ?? throw new NotSupportedException($"{what} não é suportado por este provedor.");
}

/// <summary>Par chave/valor editável (metadados de usuário, tags).</summary>
public sealed partial class KeyValueRow : ObservableObject
{
    [ObservableProperty]
    public partial string Key { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Value { get; set; } = string.Empty;
}

/// <summary>Aba Metadados: cabeçalhos HTTP e metadados de usuário (x-amz-meta-*).</summary>
public sealed partial class MetadataEditorViewModel(IDialogService dialogs, LogViewModel log) : DetailPaneViewModel(dialogs, log)
{
    [ObservableProperty]
    public partial string? ContentType { get; set; }

    [ObservableProperty]
    public partial string? CacheControl { get; set; }

    [ObservableProperty]
    public partial string? ContentDisposition { get; set; }

    [ObservableProperty]
    public partial string? ContentEncoding { get; set; }

    public ObservableCollection<KeyValueRow> UserMetadata { get; } = [];

    protected override void Clear()
    {
        ContentType = CacheControl = ContentDisposition = ContentEncoding = null;
        UserMetadata.Clear();
    }

    protected override async Task LoadCoreAsync(IStorageProvider provider, StorageItem item, CancellationToken cancellationToken)
    {
        var properties = await provider.GetPropertiesAsync(item.Ref, cancellationToken);
        string? Header(string name) => properties.Headers.TryGetValue(name, out var value) ? value : null;
        ContentType = properties.ContentType;
        CacheControl = Header("Cache-Control");
        ContentDisposition = Header("Content-Disposition");
        ContentEncoding = Header("Content-Encoding");
        UserMetadata.Clear();
        foreach (var (key, value) in properties.Metadata.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase))
        {
            UserMetadata.Add(new KeyValueRow { Key = key, Value = value });
        }
    }

    [RelayCommand]
    private void AddMetadata() => UserMetadata.Add(new KeyValueRow { Key = "nova-chave" });

    [RelayCommand]
    private void RemoveMetadata(KeyValueRow? row)
    {
        if (row is not null)
        {
            UserMetadata.Remove(row);
        }
    }

    public string? Validate()
    {
        var keys = UserMetadata.Select(m => m.Key.Trim()).ToList();
        if (keys.Any(string.IsNullOrEmpty))
        {
            return "Há metadados sem chave.";
        }

        if (keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != keys.Count)
        {
            return "Há chaves de metadados repetidas (o S3 não diferencia maiúsculas).";
        }

        if (keys.Any(k => k.Any(c => c > 127 || char.IsWhiteSpace(c) || c == ':')))
        {
            return "Chaves de metadados aceitam só letras sem acento, números, '-' e '_'.";
        }

        var size = UserMetadata.Sum(m => Encoding.UTF8.GetByteCount(m.Key) + Encoding.UTF8.GetByteCount(m.Value));
        return size > 2048 ? "Os metadados de usuário passam de 2 KB (limite do S3)." : null;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (Provider is not { } provider || Item is not { } item)
        {
            return;
        }

        if (Validate() is { } problem)
        {
            await Dialogs.ShowErrorAsync("Metadados", problem);
            return;
        }

        IsBusy = true;
        try
        {
            static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            await provider.SetMetadataAsync(
                item.Ref,
                new ItemMetadata(
                    Clean(ContentType),
                    Clean(CacheControl),
                    Clean(ContentDisposition),
                    Clean(ContentEncoding),
                    UserMetadata.ToDictionary(m => m.Key.Trim(), m => m.Value, StringComparer.OrdinalIgnoreCase)));
            Log.Info($"Metadados de '{item.Key}' salvos.");
        }
        catch (StorageException ex)
        {
            Log.Error($"Metadados de '{item.Key}': {ex.Message}");
            await Dialogs.ShowErrorAsync("Metadados", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }

        await LoadAsync();
    }
}

/// <summary>Aba Tags: tags do objeto (S3: até 10).</summary>
public sealed partial class TagsEditorViewModel(IDialogService dialogs, LogViewModel log) : DetailPaneViewModel(dialogs, log)
{
    public const int MaxTags = 10;

    public ObservableCollection<KeyValueRow> Tags { get; } = [];

    protected override void Clear() => Tags.Clear();

    protected override async Task LoadCoreAsync(IStorageProvider provider, StorageItem item, CancellationToken cancellationToken)
    {
        var tags = await Require<ITaggingFeature>(provider, "Tags de objeto").GetTagsAsync(item.Ref, cancellationToken);
        Tags.Clear();
        foreach (var (key, value) in tags.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            Tags.Add(new KeyValueRow { Key = key, Value = value });
        }
    }

    [RelayCommand]
    private void AddTag() => Tags.Add(new KeyValueRow { Key = "chave" });

    [RelayCommand]
    private void RemoveTag(KeyValueRow? row)
    {
        if (row is not null)
        {
            Tags.Remove(row);
        }
    }

    public string? Validate()
    {
        if (Tags.Count > MaxTags)
        {
            return $"No máximo {MaxTags} tags por objeto.";
        }

        var keys = Tags.Select(t => t.Key.Trim()).ToList();
        if (keys.Any(string.IsNullOrEmpty))
        {
            return "Há tags sem chave.";
        }

        if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Count)
        {
            return "Há chaves de tag repetidas.";
        }

        return keys.Any(k => k.Length > 128) || Tags.Any(t => t.Value.Length > 256)
            ? "Chave até 128 caracteres e valor até 256."
            : null;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (Provider?.GetFeature<ITaggingFeature>() is not { } tagging || Item is not { } item)
        {
            return;
        }

        if (Validate() is { } problem)
        {
            await Dialogs.ShowErrorAsync("Tags", problem);
            return;
        }

        IsBusy = true;
        try
        {
            await tagging.SetTagsAsync(item.Ref, Tags.ToDictionary(t => t.Key.Trim(), t => t.Value, StringComparer.Ordinal));
            Log.Info($"Tags de '{item.Key}' salvas ({Tags.Count}).");
        }
        catch (StorageException ex)
        {
            Log.Error($"Tags de '{item.Key}': {ex.Message}");
            await Dialogs.ShowErrorAsync("Tags", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }

        await LoadAsync();
    }
}

/// <summary>Aba Permissões: ACL do objeto, somente leitura.</summary>
public sealed partial class AccessViewModel(IDialogService dialogs, LogViewModel log) : DetailPaneViewModel(dialogs, log)
{
    [ObservableProperty]
    public partial string? Owner { get; private set; }

    [ObservableProperty]
    public partial string? Note { get; private set; }

    public ObservableCollection<AccessGrant> Grants { get; } = [];

    protected override void Clear()
    {
        Owner = Note = null;
        Grants.Clear();
    }

    protected override async Task LoadCoreAsync(IStorageProvider provider, StorageItem item, CancellationToken cancellationToken)
    {
        var info = await Require<IAccessControlFeature>(provider, "Consulta de permissões").GetAccessControlAsync(item.Ref, cancellationToken);
        Owner = info.Owner ?? "—";
        Note = info.Note;
        Grants.Clear();
        foreach (var grant in info.Grants)
        {
            Grants.Add(grant);
        }
    }
}

public enum PreviewMode
{
    Auto,
    Text,
    Hex,
}

/// <summary>Aba Preview: imagem, texto, tabela CSV ou hexadecimal das primeiras partes do arquivo.</summary>
public sealed partial class PreviewViewModel(IDialogService dialogs, LogViewModel log) : DetailPaneViewModel(dialogs, log)
{
    public const int MaxImageBytes = 20 * 1024 * 1024;
    public const int MaxTextBytes = 512 * 1024;
    public const int MaxHexBytes = 16 * 1024;
    public const int MaxCsvRows = 1000;

    private static readonly HashSet<string> ImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico"];

    private static readonly HashSet<string> TextExtensions =
    [
        ".txt", ".log", ".md", ".json", ".xml", ".yml", ".yaml", ".html", ".htm", ".css", ".js", ".ts", ".cs", ".py", ".java",
        ".sql", ".ini", ".conf", ".config", ".sh", ".ps1", ".bat", ".properties", ".env", ".toml", ".svg", ".tf", ".go", ".rs",
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowImage), nameof(ShowText), nameof(ShowTable))]
    public partial string Kind { get; private set; } = "none";

    [ObservableProperty]
    public partial byte[]? ImageBytes { get; private set; }

    [ObservableProperty]
    public partial string? Text { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<string>? CsvHeader { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<IReadOnlyList<string>>? CsvRows { get; private set; }

    [ObservableProperty]
    public partial string? Info { get; private set; }

    [ObservableProperty]
    public partial PreviewMode Mode { get; set; }

    public bool ShowImage => Kind == "image";

    public bool ShowText => Kind is "text" or "hex";

    public bool ShowTable => Kind == "csv";

    partial void OnModeChanged(PreviewMode value) => _ = LoadAsync();

    protected override void Clear()
    {
        Kind = "none";
        ImageBytes = null;
        Text = null;
        CsvHeader = null;
        CsvRows = null;
        Info = null;
    }

    protected override async Task LoadCoreAsync(IStorageProvider provider, StorageItem item, CancellationToken cancellationToken)
    {
        Clear();
        if (item.StorageClass is "GLACIER" or "DEEP_ARCHIVE" or "Archive")
        {
            Message = "Objeto arquivado (Glacier / Archive): restaure-o antes de visualizar (menu Arquivos → Restaurar do Glacier).";
            return;
        }

        var extension = Path.GetExtension(item.Key).ToLowerInvariant();
        var size = item.Size ?? 0;
        var mode = Mode;
        if (mode == PreviewMode.Auto && ImageExtensions.Contains(extension))
        {
            if (size > MaxImageBytes)
            {
                Message = $"Imagem grande demais para pré-visualizar ({Format.Bytes(size)}; limite {Format.Bytes(MaxImageBytes)}).";
                return;
            }

            ImageBytes = await ReadAsync(provider, item, MaxImageBytes, cancellationToken);
            Kind = "image";
            Info = Format.Bytes(ImageBytes.Length);
            return;
        }

        var csv = extension is ".csv" or ".tsv";
        if (mode == PreviewMode.Text || (mode == PreviewMode.Auto && (csv || TextExtensions.Contains(extension))))
        {
            var bytes = await ReadAsync(provider, item, MaxTextBytes, cancellationToken);
            var text = DecodeText(bytes);
            var truncated = size > bytes.Length;
            if (csv && mode == PreviewMode.Auto)
            {
                var rows = CsvParser.Parse(text, extension == ".tsv" ? '\t' : CsvParser.DetectSeparator(text), MaxCsvRows + 1, dropIncompleteLastRow: truncated);
                if (rows.Count > 0)
                {
                    CsvHeader = rows[0];
                    CsvRows = rows.Skip(1).Take(MaxCsvRows).ToList();
                    Kind = "csv";
                    Info = $"{CsvRows.Count} linhas{(truncated || rows.Count > MaxCsvRows ? " (início do arquivo)" : string.Empty)}";
                    return;
                }
            }

            Text = text;
            Kind = "text";
            Info = truncated ? $"Primeiros {Format.Bytes(bytes.Length)} de {Format.Bytes(size)}" : Format.Bytes(bytes.Length);
            return;
        }

        var head = await ReadAsync(provider, item, MaxHexBytes, cancellationToken);
        Text = ToHex(head);
        Kind = "hex";
        Info = size > head.Length ? $"Primeiros {Format.Bytes(head.Length)} de {Format.Bytes(size)} (hexadecimal)" : $"{Format.Bytes(head.Length)} (hexadecimal)";
    }

    private static async Task<byte[]> ReadAsync(IStorageProvider provider, StorageItem item, int limit, CancellationToken cancellationToken)
    {
        var length = item.Size is { } size ? Math.Min(size, limit) : limit;
        if (length == 0)
        {
            return [];
        }

        await using var stream = await provider.OpenReadAsync(item.Ref, 0, length, cancellationToken);
        var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.Length > limit ? buffer.ToArray()[..limit] : buffer.ToArray();
    }

    /// <summary>UTF-8 (com ou sem BOM), UTF-16 com BOM; senão Latin-1.</summary>
    public static string DecodeText(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
        {
            return new StreamReader(new MemoryStream(bytes), detectEncodingFromByteOrderMarks: true).ReadToEnd();
        }

        try
        {
            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            return text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
        }
        catch (DecoderFallbackException ex) when (ex.Index >= bytes.Length - 4)
        {
            // O corte no limite de leitura pode partir um caractere multibyte no fim.
            return new UTF8Encoding(false).GetString(bytes).TrimEnd('�');
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    public static string ToHex(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var text = new StringBuilder();
        for (var offset = 0; offset < bytes.Length; offset += 16)
        {
            var line = bytes.AsSpan(offset, Math.Min(16, bytes.Length - offset));
            text.Append(offset.ToString("x8", CultureInfo.InvariantCulture)).Append("  ");
            for (var i = 0; i < 16; i++)
            {
                text.Append(i < line.Length ? line[i].ToString("x2", CultureInfo.InvariantCulture) : "  ").Append(i == 7 ? "  " : " ");
            }

            text.Append(" |");
            foreach (var b in line)
            {
                text.Append(b is >= 32 and < 127 ? (char)b : '.');
            }

            text.Append('|').Append('\n');
        }

        return text.ToString();
    }
}

/// <summary>Aba Versões: histórico do objeto (bucket com versionamento).</summary>
public sealed partial class VersionsViewModel(IDialogService dialogs, LogViewModel log) : DetailPaneViewModel(dialogs, log)
{
    private List<VersionRow> _selected = [];

    public ObservableCollection<VersionRow> Versions { get; } = [];

    [ObservableProperty]
    public partial string? Status { get; private set; }

    /// <summary>Chamado depois de restaurar/apagar uma versão (a árvore pode mudar).</summary>
    public event EventHandler? Changed;

    public void SetSelection(IEnumerable<VersionRow> rows)
    {
        _selected = rows.ToList();
        RestoreCommand.NotifyCanExecuteChanged();
        DeleteVersionCommand.NotifyCanExecuteChanged();
        DownloadVersionCommand.NotifyCanExecuteChanged();
    }

    protected override void Clear()
    {
        Versions.Clear();
        Status = null;
        SetSelection([]);
    }

    protected override async Task LoadCoreAsync(IStorageProvider provider, StorageItem item, CancellationToken cancellationToken)
    {
        var versioning = Require<IVersioningFeature>(provider, "Versionamento");
        var enabled = await TryGetEnabledAsync(versioning, item.Container, cancellationToken);
        var versions = new List<VersionRow>();
        await foreach (var version in versioning.ListVersionsAsync(item.Ref, cancellationToken))
        {
            versions.Add(new VersionRow(version));
        }

        Versions.Clear();
        foreach (var row in versions)
        {
            Versions.Add(row);
        }

        Status = enabled switch
        {
            true => $"Versionamento ativado · {versions.Count} versões",
            false when versions.Count <= 1 => "O versionamento não está ativado neste bucket: só existe a versão atual.",
            false => $"Versionamento suspenso · {versions.Count} versões guardadas",
            null => $"{versions.Count} versões",
        };
    }

    private static async Task<bool?> TryGetEnabledAsync(IVersioningFeature versioning, string container, CancellationToken cancellationToken)
    {
        try
        {
            return await versioning.GetVersioningEnabledAsync(container, cancellationToken);
        }
        catch (StorageException)
        {
            return null; // sem s3:GetBucketVersioning: ainda dá para listar as versões
        }
    }

    private bool HasOneRestorable() => _selected is [{ IsDeleteMarker: false, IsLatest: false }];

    private bool HasOneContent() => _selected is [{ IsDeleteMarker: false }];

    private bool HasSelection() => _selected.Count > 0;

    [RelayCommand(CanExecute = nameof(HasOneRestorable))]
    private async Task RestoreAsync()
    {
        if (Provider?.GetFeature<IVersioningFeature>() is not { } versioning || Item is not { } item || _selected is not [var row])
        {
            return;
        }

        if (!await Dialogs.ConfirmAsync("Restaurar versão", $"Tornar a versão de {row.ModifiedText} a versão atual de '{item.Name}'? A versão atual continua no histórico.", "Restaurar"))
        {
            return;
        }

        await RunAsync(() => versioning.RestoreVersionAsync(item.Ref, row.VersionId), $"Versão {row.ShortId} de '{item.Key}' restaurada.");
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DeleteVersionAsync()
    {
        if (Provider?.GetFeature<IVersioningFeature>() is not { } versioning || Item is not { } item)
        {
            return;
        }

        var rows = _selected.ToList();
        if (!await Dialogs.ConfirmAsync("Apagar versões", $"Apagar em definitivo {rows.Count} versões de '{item.Name}'? Esta ação não pode ser desfeita.", "Apagar"))
        {
            return;
        }

        await RunAsync(
            async () =>
            {
                foreach (var row in rows)
                {
                    await versioning.DeleteVersionAsync(item.Ref, row.VersionId);
                }
            },
            $"{rows.Count} versões de '{item.Key}' apagadas.");
    }

    [RelayCommand(CanExecute = nameof(HasOneContent))]
    private async Task DownloadVersionAsync()
    {
        if (Provider?.GetFeature<IVersioningFeature>() is not { } versioning || Item is not { } item || _selected is not [var row])
        {
            return;
        }

        var suggested = $"{Path.GetFileNameWithoutExtension(item.Name)} ({row.ModifiedText.Replace('/', '-').Replace(':', 'h')}){Path.GetExtension(item.Name)}";
        if (await Dialogs.PickSaveFileAsync("Salvar versão", suggested) is not { } path)
        {
            return;
        }

        await RunAsync(
            async () =>
            {
                await using var source = await versioning.OpenVersionReadAsync(item.Ref, row.VersionId);
                await using var target = File.Create(path);
                await source.CopyToAsync(target);
            },
            $"Versão {row.ShortId} de '{item.Key}' salva em {path}.",
            reload: false);
    }

    private async Task RunAsync(Func<Task> action, string success, bool reload = true)
    {
        IsBusy = true;
        try
        {
            await action();
            Log.Info(success);
        }
        catch (Exception ex) when (ex is StorageException or IOException or UnauthorizedAccessException)
        {
            Log.Error(ex.Message);
            await Dialogs.ShowErrorAsync("Versões", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }

        if (reload)
        {
            await LoadAsync();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}

public sealed record VersionRow(ItemVersion Version)
{
    public string VersionId => Version.VersionId;

    public string ShortId => VersionId.Length > 12 ? VersionId[..12] + "…" : VersionId;

    public bool IsLatest => Version.IsLatest;

    public bool IsDeleteMarker => Version.IsDeleteMarker;

    public string ModifiedText => Format.Date(Version.LastModified);

    public string SizeText => Version.IsDeleteMarker ? "—" : Format.Bytes(Version.Size);

    public string StateText => (IsLatest, IsDeleteMarker) switch
    {
        (true, true) => "Atual · marcador de exclusão",
        (true, false) => "Atual",
        (false, true) => "Marcador de exclusão",
        _ => string.Empty,
    };
}

/// <summary>Leitor de CSV (RFC 4180: aspas, aspas duplicadas e quebras de linha dentro de aspas).</summary>
public static class CsvParser
{
    public static char DetectSeparator(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var firstLine = text.AsSpan(0, Math.Min(text.Length, 4096));
        var end = firstLine.IndexOfAny('\r', '\n');
        if (end >= 0)
        {
            firstLine = firstLine[..end];
        }

        int semicolons = firstLine.Count(';'), commas = firstLine.Count(','), tabs = firstLine.Count('\t');
        return tabs > commas && tabs > semicolons ? '\t' : semicolons > commas ? ';' : ',';
    }

    public static List<IReadOnlyList<string>> Parse(string text, char separator, int maxRows, bool dropIncompleteLastRow = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        var rows = new List<IReadOnlyList<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var i = 0;
        while (i < text.Length && rows.Count < maxRows)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append('"');
                    i += 2;
                    continue;
                }

                if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    field.Append(c);
                }
            }
            else if (c == '"' && field.Length == 0)
            {
                quoted = true;
            }
            else if (c == separator)
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (c is '\r' or '\n')
            {
                row.Add(field.ToString());
                field.Clear();
                rows.Add(row);
                row = [];
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }
            }
            else
            {
                field.Append(c);
            }

            i++;
        }

        if (rows.Count < maxRows && (field.Length > 0 || row.Count > 0) && !dropIncompleteLastRow)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }

        return rows;
    }
}
