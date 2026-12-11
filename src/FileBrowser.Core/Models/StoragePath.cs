namespace FileBrowser.Core.Models;

/// <summary>
/// Utilitários de chave. Em object storage não há pastas reais: uma "pasta" é um prefixo terminado em '/'.
/// </summary>
public static class StoragePath
{
    public const char Delimiter = '/';

    public static bool IsFolderKey(string key) => key.Length > 0 && key[^1] == Delimiter;

    public static string EnsureFolder(string key) =>
        key.Length == 0 || IsFolderKey(key) ? key : key + Delimiter;

    /// <summary>Último segmento, sem a barra final. "a/b/" → "b"; "a/b/c.txt" → "c.txt".</summary>
    public static string GetName(string key)
    {
        var trimmed = key.TrimEnd(Delimiter);
        var index = trimmed.LastIndexOf(Delimiter);
        return index < 0 ? trimmed : trimmed[(index + 1)..];
    }

    /// <summary>Prefixo pai, com barra final. "a/b/c.txt" → "a/b/"; "a/" → "".</summary>
    public static string GetParent(string key)
    {
        var trimmed = key.TrimEnd(Delimiter);
        var index = trimmed.LastIndexOf(Delimiter);
        return index < 0 ? string.Empty : trimmed[..(index + 1)];
    }

    public static string Combine(string folder, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return EnsureFolder(folder) + name.TrimStart(Delimiter);
    }

    /// <summary>Segmentos de pasta de um prefixo: "a/b/" → [("a","a/"), ("b","a/b/")].</summary>
    public static IReadOnlyList<(string Name, string Prefix)> GetSegments(string prefix)
    {
        var result = new List<(string, string)>();
        var current = string.Empty;
        foreach (var part in prefix.Split(Delimiter, StringSplitOptions.RemoveEmptyEntries))
        {
            current += part + Delimiter;
            result.Add((part, current));
        }

        return result;
    }
}
