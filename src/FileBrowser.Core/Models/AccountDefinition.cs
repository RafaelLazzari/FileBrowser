namespace FileBrowser.Core.Models;

/// <summary>
/// Conta cadastrada pelo usuário. <see cref="Settings"/> guarda só dados não sensíveis, específicos do provedor
/// (região, endpoint, perfil...). O segredo é armazenado à parte, criptografado (ver <c>IAccountStore</c>).
/// </summary>
public sealed record AccountDefinition
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public required string Name { get; init; }

    public required ProviderKind Kind { get; init; }

    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();

    public string? Get(string key) => Settings.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    /// <summary>Chave de <see cref="Settings"/> com os containers informados manualmente (um por linha).</summary>
    public const string PinnedContainersKey = "containers";

    private static readonly char[] Separators = ['\n', '\r', ',', ';', ' ', '\t'];

    /// <summary>
    /// Containers informados pelo usuário. Exibidos mesmo quando a credencial não pode listar todos os containers
    /// (ex.: IAM sem <c>s3:ListAllMyBuckets</c>) ou quando o bucket é de outra conta.
    /// </summary>
    public IReadOnlyList<string> PinnedContainers => ParseContainerNames(Get(PinnedContainersKey));

    public AccountDefinition WithPinnedContainers(IEnumerable<string> names)
    {
        var settings = new Dictionary<string, string>(Settings);
        var list = names.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0)
        {
            settings.Remove(PinnedContainersKey);
        }
        else
        {
            settings[PinnedContainersKey] = string.Join('\n', list);
        }

        return this with { Settings = settings };
    }

    public static IReadOnlyList<string> ParseContainerNames(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList();
}
