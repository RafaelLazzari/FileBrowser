using System.Runtime.CompilerServices;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Transfers;

namespace FileBrowser.Core.Search;

/// <summary>
/// Critérios da busca recursiva. <see cref="NamePattern"/>: texto contido no nome (sem curingas) ou padrão com * e ?
/// (com '/', vale para o caminho relativo à pasta de origem).
/// </summary>
public sealed record SearchCriteria
{
    public string? NamePattern { get; init; }

    public bool CaseSensitive { get; init; }

    public long? MinSize { get; init; }

    public long? MaxSize { get; init; }

    public DateTimeOffset? ModifiedAfter { get; init; }

    public DateTimeOffset? ModifiedBefore { get; init; }

    public string? StorageClass { get; init; }

    public bool Matches(StorageItem item, string prefix)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(prefix);
        if (MinSize is { } min && (item.Size ?? 0) < min)
        {
            return false;
        }

        if (MaxSize is { } max && (item.Size ?? 0) > max)
        {
            return false;
        }

        if (ModifiedAfter is { } after && (item.LastModified is null || item.LastModified < after))
        {
            return false;
        }

        if (ModifiedBefore is { } before && (item.LastModified is null || item.LastModified >= before))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(StorageClass) && !string.Equals(item.StorageClass ?? "STANDARD", StorageClass, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(NamePattern))
        {
            return true;
        }

        var pattern = NamePattern.Trim();
        if (pattern.IndexOfAny(['*', '?']) < 0)
        {
            return item.Name.Contains(pattern, CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }

        var relative = item.Key.StartsWith(prefix, StringComparison.Ordinal) ? item.Key[prefix.Length..] : item.Key;
        if (!CaseSensitive)
        {
            relative = relative.ToLowerInvariant();
            pattern = pattern.ToLowerInvariant();
        }

        return TransferFilter.Parse(pattern, null).Matches(relative);
    }
}

public static class ItemSearch
{
    /// <summary>Percorre recursivamente o prefixo e devolve os arquivos que atendem aos critérios, em lotes (uma página por vez).</summary>
    public static async IAsyncEnumerable<IReadOnlyList<StorageItem>> SearchAsync(
        IStorageProvider provider,
        string container,
        string prefix,
        SearchCriteria criteria,
        Action<long>? onScanned = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(criteria);
        long scanned = 0;
        await foreach (var page in provider.ListAsync(container, prefix, new ListOptions { Recursive = true }, cancellationToken).ConfigureAwait(false))
        {
            scanned += page.Count;
            onScanned?.Invoke(scanned);
            var matches = page.Where(i => !i.IsFolder && criteria.Matches(i, prefix)).ToList();
            if (matches.Count > 0)
            {
                yield return matches;
            }
        }
    }
}
