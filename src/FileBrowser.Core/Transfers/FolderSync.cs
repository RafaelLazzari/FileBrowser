using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Core.Transfers;

public enum SyncDirection
{
    /// <summary>Pasta local → bucket.</summary>
    Upload,

    /// <summary>Bucket → pasta local.</summary>
    Download,
}

public enum SyncCompare
{
    /// <summary>Diferente se o tamanho mudou ou se a origem é mais nova que o destino.</summary>
    SizeAndDate,

    /// <summary>Diferente só se o tamanho mudou (mais rápido de decidir, menos preciso).</summary>
    SizeOnly,
}

public enum SyncActionKind
{
    /// <summary>Só existe na origem: será copiado.</summary>
    New,

    /// <summary>Existe nos dois lados e é diferente: será substituído no destino.</summary>
    Changed,

    /// <summary>Só existe no destino: será apagado (somente com "espelhar").</summary>
    Extra,
}

public sealed record SyncAction(
    SyncActionKind Kind,
    string RelativePath,
    long? LocalSize,
    DateTimeOffset? LocalModified,
    long? RemoteSize,
    DateTimeOffset? RemoteModified);

/// <param name="DeleteExtra">Espelhar: apaga no destino o que não existe na origem.</param>
public sealed record SyncOptions(SyncDirection Direction, SyncCompare Compare = SyncCompare.SizeAndDate, bool DeleteExtra = false)
{
    public TransferFilter Filter { get; init; } = TransferFilter.None;

    /// <summary>Tolerância de data (sistemas de arquivos guardam a data com precisões diferentes).</summary>
    public TimeSpan DateTolerance { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>Resultado da análise: o que muda, os jobs de transferência e o que seria apagado.</summary>
public sealed record SyncPlan(
    IReadOnlyList<SyncAction> Actions,
    int Unchanged,
    IReadOnlyList<TransferJob> Jobs,
    IReadOnlyList<string> RemoteDeletes,
    IReadOnlyList<string> LocalDeletes)
{
    public int Count(SyncActionKind kind) => Actions.Count(a => a.Kind == kind);

    public long TransferBytes => Jobs.Sum(j => j.Size);
}

/// <summary>Sincronização de pasta: compara uma pasta local com um prefixo do bucket e monta o plano (analisar → revisar → sincronizar).</summary>
public static class FolderSync
{
    public static async Task<SyncPlan> AnalyzeAsync(
        string localRoot,
        IStorageProvider provider,
        TransferLocation remoteFolder,
        SyncOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(remoteFolder);
        ArgumentNullException.ThrowIfNull(options);
        var root = Path.GetFullPath(localRoot);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Pasta local não encontrada: {root}");
        }

        var prefix = remoteFolder.Key.Length == 0 || remoteFolder.Key.EndsWith('/') ? remoteFolder.Key : remoteFolder.Key + "/";

        var local = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System }))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
            if (options.Filter.Matches(relative))
            {
                local[relative] = file;
            }
        }

        var remote = new Dictionary<string, StorageItem>(StringComparer.Ordinal);
        await foreach (var page in provider.ListAsync(remoteFolder.Container, prefix, new ListOptions { Recursive = true }, cancellationToken).ConfigureAwait(false))
        {
            foreach (var item in page.Where(i => !i.IsFolder))
            {
                var relative = item.Key[prefix.Length..];
                if (options.Filter.Matches(relative))
                {
                    remote[relative] = item;
                }
            }
        }

        var actions = new List<SyncAction>();
        var jobs = new List<TransferJob>();
        var remoteDeletes = new List<string>();
        var localDeletes = new List<string>();
        var unchanged = 0;
        var batch = Guid.NewGuid();
        var upload = options.Direction == SyncDirection.Upload;

        foreach (var relative in local.Keys.Union(remote.Keys).Order(StringComparer.Ordinal))
        {
            local.TryGetValue(relative, out var file);
            remote.TryGetValue(relative, out var item);
            var localModified = file is null ? (DateTimeOffset?)null : new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
            SyncActionKind kind;
            if (upload ? file is null : item is null)
            {
                if (!options.DeleteExtra)
                {
                    continue; // só existe no destino e não é espelhamento: fica como está
                }

                kind = SyncActionKind.Extra;
                if (upload)
                {
                    remoteDeletes.Add(item!.Key);
                }
                else
                {
                    localDeletes.Add(file!.FullName);
                }
            }
            else if (upload ? item is null : file is null)
            {
                kind = SyncActionKind.New;
            }
            else if (IsDifferent(file!, localModified!.Value, item!, options, upload))
            {
                kind = SyncActionKind.Changed;
            }
            else
            {
                unchanged++;
                continue;
            }

            actions.Add(new SyncAction(kind, relative, file?.Length, localModified, item?.Size, item?.LastModified));
            if (kind == SyncActionKind.Extra)
            {
                continue;
            }

            jobs.Add(upload
                ? new TransferJob
                {
                    BatchId = batch,
                    Kind = TransferKind.Upload,
                    LocalPath = file!.FullName,
                    Target = remoteFolder with { Key = prefix + relative },
                    Size = file.Length,
                    SourceModified = localModified,
                    Conflict = ConflictPolicy.Overwrite,
                }
                : new TransferJob
                {
                    BatchId = batch,
                    Kind = TransferKind.Download,
                    Source = remoteFolder with { Key = item!.Key },
                    LocalPath = TransferPlanner.ToSafeLocalPath(root, relative),
                    Size = item.Size ?? 0,
                    SourceModified = item.LastModified,
                    Conflict = ConflictPolicy.Overwrite,
                });
        }

        return new SyncPlan(actions, unchanged, jobs, remoteDeletes, localDeletes);
    }

    private static bool IsDifferent(FileInfo file, DateTimeOffset localModified, StorageItem item, SyncOptions options, bool upload)
    {
        if (file.Length != (item.Size ?? 0))
        {
            return true;
        }

        if (options.Compare == SyncCompare.SizeOnly || item.LastModified is not { } remoteModified)
        {
            return false;
        }

        // O S3 grava a data do upload, não a do arquivo: no envio, só é "mais novo" o arquivo alterado depois do último envio.
        return upload
            ? localModified - remoteModified > options.DateTolerance
            : remoteModified - localModified > options.DateTolerance;
    }
}
