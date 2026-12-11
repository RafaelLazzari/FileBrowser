using System.Text;
using System.Text.RegularExpressions;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Core.Transfers;

/// <summary>
/// Filtro de inclusão/exclusão por padrão glob no caminho relativo (ex.: <c>*.log</c>, <c>tmp/*</c>, <c>**/node_modules/**</c>).
/// Padrão sem "/" casa com o nome do arquivo em qualquer pasta.
/// </summary>
public sealed class TransferFilter
{
    private readonly List<Regex> _include;
    private readonly List<Regex> _exclude;

    public TransferFilter(IEnumerable<string>? include = null, IEnumerable<string>? exclude = null)
    {
        _include = (include ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(ToRegex).ToList();
        _exclude = (exclude ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(ToRegex).ToList();
    }

    public static TransferFilter None { get; } = new();

    public bool IsEmpty => _include.Count == 0 && _exclude.Count == 0;

    /// <summary>Lê padrões separados por ";" , "," ou quebra de linha.</summary>
    public static TransferFilter Parse(string? include, string? exclude) => new(Split(include), Split(exclude));

    public bool Matches(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var path = relativePath.Replace('\\', '/');
        var name = path[(path.LastIndexOf('/') + 1)..];
        bool Hit(Regex r) => r.IsMatch(path) || r.IsMatch(name);
        return (_include.Count == 0 || _include.Any(Hit)) && !_exclude.Any(Hit);
    }

    private static string[] Split(string? text) =>
        (text ?? string.Empty).Split([';', ',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static Regex ToRegex(string glob)
    {
        var pattern = new StringBuilder("^");
        var g = glob.Trim().Replace('\\', '/');
        for (var i = 0; i < g.Length; i++)
        {
            var c = g[i];
            if (c == '*' && i + 1 < g.Length && g[i + 1] == '*')
            {
                pattern.Append(".*");
                i++;
                if (i + 1 < g.Length && g[i + 1] == '/')
                {
                    i++;
                    pattern.Append("/?");
                }
            }
            else
            {
                pattern.Append(c switch
                {
                    '*' => "[^/]*",
                    '?' => "[^/]",
                    _ => Regex.Escape(c.ToString()),
                });
            }
        }

        return new Regex(pattern.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}

/// <summary>Resultado do planejamento: jobs prontos e quantos destinos já existem (para perguntar ao usuário).</summary>
public sealed record TransferPlan(IReadOnlyList<TransferJob> Jobs, int Conflicts, int Filtered)
{
    public long TotalBytes => Jobs.Sum(j => j.Size);

    /// <summary>Mesmos jobs com outra política de conflito.</summary>
    public TransferPlan WithConflict(ConflictPolicy policy) => this with { Jobs = Jobs.Select(j => j with { Conflict = policy }).ToList() };
}

/// <summary>Expande arquivos e pastas (locais ou remotos) em jobs de um arquivo cada.</summary>
public static class TransferPlanner
{
    /// <summary>Upload de arquivos e pastas locais para <paramref name="prefix"/> (pastas mantêm a estrutura).</summary>
    public static async Task<TransferPlan> PlanUploadAsync(
        IEnumerable<string> localPaths,
        TransferLocation targetFolder,
        IStorageProvider targetProvider,
        TransferFilter? filter = null,
        ConflictPolicy conflict = ConflictPolicy.OverwriteIfDifferent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(localPaths);
        ArgumentNullException.ThrowIfNull(targetFolder);
        filter ??= TransferFilter.None;
        var prefix = targetFolder.Key.Length == 0 ? string.Empty : StoragePath.EnsureFolder(targetFolder.Key);
        var batch = Guid.NewGuid();
        var jobs = new List<TransferJob>();
        var filtered = 0;
        var topLevel = new List<(string Key, bool IsFolder)>();

        foreach (var path in localPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(path))
            {
                var name = Path.GetFileName(path);
                if (!filter.Matches(name))
                {
                    filtered++;
                    continue;
                }

                topLevel.Add((prefix + name, false));
                jobs.Add(NewUpload(batch, path, targetFolder with { Key = prefix + name }, conflict));
            }
            else if (Directory.Exists(path))
            {
                var root = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                topLevel.Add((prefix + root + "/", true));
                var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint };
                foreach (var file in Directory.EnumerateFiles(path, "*", options))
                {
                    var relative = root + "/" + Path.GetRelativePath(path, file).Replace(Path.DirectorySeparatorChar, '/');
                    if (!filter.Matches(relative))
                    {
                        filtered++;
                        continue;
                    }

                    jobs.Add(NewUpload(batch, file, targetFolder with { Key = prefix + relative }, conflict));
                }
            }
            else
            {
                throw new FileNotFoundException("Arquivo ou pasta não encontrado.", path);
            }
        }

        var existing = await ExistingKeysAsync(targetProvider, targetFolder.Container, topLevel, cancellationToken).ConfigureAwait(false);
        return new TransferPlan(jobs, jobs.Count(j => existing.Contains(j.Target!.Key)), filtered);
    }

    /// <summary>Download de itens remotos (arquivos e pastas) para uma pasta local.</summary>
    public static async Task<TransferPlan> PlanDownloadAsync(
        IStorageProvider sourceProvider,
        Guid sourceAccountId,
        IEnumerable<StorageItem> items,
        string localFolder,
        TransferFilter? filter = null,
        ConflictPolicy conflict = ConflictPolicy.OverwriteIfDifferent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(localFolder);
        filter ??= TransferFilter.None;
        var root = Path.GetFullPath(localFolder);
        var batch = Guid.NewGuid();
        var jobs = new List<TransferJob>();
        var filtered = 0;

        await foreach (var (item, relative) in ExpandAsync(sourceProvider, items, cancellationToken).ConfigureAwait(false))
        {
            if (!filter.Matches(relative))
            {
                filtered++;
                continue;
            }

            jobs.Add(new TransferJob
            {
                BatchId = batch,
                Kind = TransferKind.Download,
                Source = new TransferLocation(sourceAccountId, item.Container, item.Key),
                LocalPath = ToSafeLocalPath(root, relative),
                Size = item.Size ?? 0,
                SourceModified = item.LastModified,
                Conflict = conflict,
            });
        }

        return new TransferPlan(jobs, jobs.Count(j => File.Exists(j.LocalPath)), filtered);
    }

    /// <summary>Copiar ou mover itens remotos para outra pasta (mesma conta, outra conta ou outro provedor).</summary>
    public static async Task<TransferPlan> PlanCopyAsync(
        IStorageProvider sourceProvider,
        Guid sourceAccountId,
        IEnumerable<StorageItem> items,
        TransferLocation targetFolder,
        IStorageProvider targetProvider,
        bool move,
        TransferFilter? filter = null,
        ConflictPolicy conflict = ConflictPolicy.OverwriteIfDifferent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(targetFolder);
        filter ??= TransferFilter.None;
        var list = items.ToList();
        var prefix = targetFolder.Key.Length == 0 ? string.Empty : StoragePath.EnsureFolder(targetFolder.Key);
        foreach (var folder in list.Where(i => i.IsFolder))
        {
            if (sourceAccountId == targetFolder.AccountId && folder.Container == targetFolder.Container && prefix.StartsWith(folder.Key, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Não é possível copiar a pasta '{folder.Key}' para dentro dela mesma.");
            }
        }

        var batch = Guid.NewGuid();
        var jobs = new List<TransferJob>();
        var filtered = 0;
        await foreach (var (item, relative) in ExpandAsync(sourceProvider, list, cancellationToken).ConfigureAwait(false))
        {
            if (!filter.Matches(relative))
            {
                filtered++;
                continue;
            }

            jobs.Add(new TransferJob
            {
                BatchId = batch,
                Kind = move ? TransferKind.Move : TransferKind.Copy,
                Source = new TransferLocation(sourceAccountId, item.Container, item.Key),
                Target = targetFolder with { Key = prefix + relative },
                Size = item.Size ?? 0,
                SourceModified = item.LastModified,
                Conflict = conflict,
            });
        }

        var topLevel = list.Select(i => (prefix + (i.IsFolder ? i.Name + "/" : i.Name), i.IsFolder)).ToList();
        var existing = await ExistingKeysAsync(targetProvider, targetFolder.Container, topLevel, cancellationToken).ConfigureAwait(false);
        return new TransferPlan(jobs, jobs.Count(j => existing.Contains(j.Target!.Key)), filtered);
    }

    /// <summary>
    /// Caminho local para um caminho relativo vindo do storage, sempre dentro de <paramref name="root"/>: caracteres
    /// inválidos viram "_" e segmentos "." / ".." não sobem de pasta.
    /// </summary>
    /// <summary>
    /// Caracteres proibidos em nomes de arquivo no Windows. São trocados em qualquer sistema, para que o mesmo download
    /// gere os mesmos nomes e continue válido se a pasta for copiada para o Windows ou um compartilhamento NTFS.
    /// </summary>
    private const string WindowsInvalidFileNameChars = "\"<>|:*?\\/";

    public static string ToSafeLocalPath(string root, string relative)
    {
        ArgumentNullException.ThrowIfNull(relative);
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(segment =>
        {
            var clean = new string(segment.Select(c => c < 32 || WindowsInvalidFileNameChars.Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
            return clean is "" or "." or ".." ? "_" : clean;
        });
        var full = Path.GetFullPath(Path.Combine([root, .. segments]));
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)
            ? full
            : throw new InvalidOperationException($"Caminho fora da pasta de destino: {relative}");
    }

    private static TransferJob NewUpload(Guid batch, string path, TransferLocation target, ConflictPolicy conflict)
    {
        var info = new FileInfo(path);
        return new TransferJob
        {
            BatchId = batch,
            Kind = TransferKind.Upload,
            LocalPath = info.FullName,
            Target = target,
            Size = info.Length,
            SourceModified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
            Conflict = conflict,
        };
    }

    /// <summary>Arquivos de cada item: o próprio arquivo, ou todos os arquivos abaixo da pasta (caminho relativo inclui o nome da pasta).</summary>
    private static async IAsyncEnumerable<(StorageItem Item, string Relative)> ExpandAsync(
        IStorageProvider provider,
        IEnumerable<StorageItem> items,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var item in items)
        {
            if (!item.IsFolder)
            {
                yield return (item, item.Name);
                continue;
            }

            var folderName = item.Name;
            await foreach (var page in provider.ListAsync(item.Container, item.Key, new ListOptions { Recursive = true }, cancellationToken).ConfigureAwait(false))
            {
                foreach (var child in page.Where(c => !c.IsFolder))
                {
                    yield return (child, folderName + "/" + child.Key[item.Key.Length..]);
                }
            }
        }
    }

    private static async Task<HashSet<string>> ExistingKeysAsync(IStorageProvider provider, string container, IEnumerable<(string Key, bool IsFolder)> entries, CancellationToken cancellationToken)
    {
        var existing = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var (key, isFolder) in entries)
            {
                if (isFolder)
                {
                    await foreach (var page in provider.ListAsync(container, key, new ListOptions { Recursive = true }, cancellationToken).ConfigureAwait(false))
                    {
                        existing.UnionWith(page.Where(i => !i.IsFolder).Select(i => i.Key));
                    }
                }
                else
                {
                    try
                    {
                        await provider.GetPropertiesAsync(new ItemRef(container, key), cancellationToken).ConfigureAwait(false);
                        existing.Add(key);
                    }
                    catch (StorageNotFoundException)
                    {
                    }
                }
            }
        }
        catch (StorageAccessDeniedException)
        {
            // Sem permissão de leitura no destino: não dá para saber; o motor aplica a política em cada arquivo.
        }

        return existing;
    }
}
