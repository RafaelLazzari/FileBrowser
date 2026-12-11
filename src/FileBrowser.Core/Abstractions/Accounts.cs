using FileBrowser.Core.Models;

namespace FileBrowser.Core.Abstractions;

/// <summary>Persistência das contas cadastradas.</summary>
public interface IAccountStore
{
    Task<IReadOnlyList<AccountDefinition>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Insere ou atualiza a conta. <paramref name="secret"/>: novo segredo; null mantém o segredo atual;
    /// string vazia remove o segredo.
    /// </summary>
    Task SaveAsync(AccountDefinition account, string? secret, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    Task<string?> GetSecretAsync(Guid id, CancellationToken cancellationToken = default);
}

/// <summary>Criptografia local de segredos (DPAPI no Windows; Keychain/libsecret no futuro).</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] plaintext);

    byte[] Unprotect(byte[] protectedData);
}

/// <summary>Cria a instância de provedor de uma conta. Cada projeto de provedor registra a sua.</summary>
public interface IStorageProviderFactory
{
    bool CanCreate(ProviderKind kind);

    IStorageProvider Create(AccountDefinition account, string? secret);
}

/// <summary>Escolhe a fábrica certa para cada tipo de conta.</summary>
public sealed class StorageProviderRegistry(IEnumerable<IStorageProviderFactory> factories)
{
    private readonly List<IStorageProviderFactory> _factories = [.. factories];

    public IStorageProvider Create(AccountDefinition account, string? secret)
    {
        ArgumentNullException.ThrowIfNull(account);
        var factory = _factories.FirstOrDefault(f => f.CanCreate(account.Kind))
            ?? throw new NotSupportedException($"Nenhum provedor registrado para '{account.Kind}'.");
        return factory.Create(account, secret);
    }

    /// <summary>
    /// Verifica se o container existe e pode ser aberto com a credencial (lê a primeira página da listagem).
    /// Devolve null se estiver acessível, ou o motivo em linguagem do usuário.
    /// </summary>
    public static async Task<string?> CheckContainerAsync(IStorageProvider provider, string container, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        try
        {
            var pages = provider.ListAsync(container, string.Empty, new ListOptions { PageSize = 1 }, cancellationToken).GetAsyncEnumerator(cancellationToken);
            await using (pages.ConfigureAwait(false))
            {
                await pages.MoveNextAsync().ConfigureAwait(false);
            }

            return null;
        }
        catch (StorageNotFoundException)
        {
            return provider.Kind == ProviderKind.AzureBlob ? "o container não existe." : "o bucket não existe.";
        }
        catch (StorageAccessDeniedException)
        {
            return provider.Kind == ProviderKind.AzureBlob
                ? "a credencial não tem permissão para listar este container (papel Leitor de Dados de Blob de Armazenamento ou SAS com listagem)."
                : "a credencial não tem permissão para acessar este bucket (s3:ListBucket).";
        }
        catch (StorageException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Testa a conexão: lista os containers e abre cada container informado manualmente. Sem permissão de listar
    /// containers, o teste passa se todos os containers informados estiverem acessíveis.
    /// </summary>
    public async Task<ConnectionTestResult> TestConnectionAsync(AccountDefinition account, string? secret, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        IStorageProvider provider;
        try
        {
            provider = Create(account, secret);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return ConnectionTestResult.Fail(ex.Message);
        }

        var pinned = account.PinnedContainers;
        var azure = account.Kind == ProviderKind.AzureBlob;
        var term = azure ? "containers" : "buckets";
        string? listing;
        try
        {
            var containers = await provider.ListContainersAsync(cancellationToken).ConfigureAwait(false);
            listing = $"{containers.Count} {term} listados";
        }
        catch (StorageAccessDeniedException) when (pinned.Count > 0)
        {
            listing = null;
        }
        catch (StorageAccessDeniedException)
        {
            // Negar a operação exige autenticar a credencial: ela é válida, só não pode listar buckets.
            return ConnectionTestResult.Warn(
                (azure
                    ? "Credencial válida, mas sem permissão para listar os containers da conta (comum em SAS de um só container). "
                    : "Credencial válida, mas sem permissão para listar os buckets (s3:ListAllMyBuckets). ") +
                $"Você pode salvar a conta e informar os {term} no campo \"Buckets\" ou, depois, em \"Adicionar bucket existente…\".");
        }
        catch (StorageException ex)
        {
            return ConnectionTestResult.Fail(ex.Message);
        }

        var failures = new List<string>();
        foreach (var container in pinned)
        {
            if (await CheckContainerAsync(provider, container, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                failures.Add($"• {container}: {problem}");
            }
        }

        if (failures.Count > 0)
        {
            return ConnectionTestResult.Fail($"Estes {term} não puderam ser abertos:\n" + string.Join('\n', failures));
        }

        return ConnectionTestResult.Ok(listing switch
        {
            null => $"Conexão OK. Sem permissão para listar todos os {term}, mas os {pinned.Count} {term} informados estão acessíveis.",
            _ when pinned.Count > 0 => $"Conexão OK: {listing}; os {pinned.Count} {term} informados estão acessíveis.",
            _ => $"Conexão OK: {listing}.",
        });
    }
}

/// <summary>Resultado do teste de conexão. <see cref="Warning"/>: conectou, mas com uma limitação a informar.</summary>
public sealed record ConnectionTestResult(bool Success, string Message, bool Warning = false)
{
    public static ConnectionTestResult Ok(string message) => new(true, message);

    public static ConnectionTestResult Warn(string message) => new(true, message, Warning: true);

    public static ConnectionTestResult Fail(string message) => new(false, message);
}

/// <summary>Configurações persistidas do app (opções de transferência, preferências de interface).</summary>
public interface ISettingsStore
{
    Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default);

    Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default);
}

/// <summary>Configurações só em memória (testes).</summary>
public sealed class InMemorySettingsStore : ISettingsStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object?> _values = new();

    public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(_values.TryGetValue(key, out var value) && value is T typed ? typed : default);

    public Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        _values[key] = value;
        return Task.CompletedTask;
    }
}
