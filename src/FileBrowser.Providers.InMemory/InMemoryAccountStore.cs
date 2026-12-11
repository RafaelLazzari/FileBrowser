using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Providers.InMemory;

/// <summary>Armazenamento de contas em memória, para testes e para rodar o app sem gravar nada em disco.</summary>
public sealed class InMemoryAccountStore : IAccountStore
{
    private readonly Lock _gate = new();
    private readonly List<AccountDefinition> _accounts = [];
    private readonly Dictionary<Guid, string> _secrets = [];

    public Task<IReadOnlyList<AccountDefinition>> ListAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<AccountDefinition>>([.. _accounts]);
        }
    }

    public Task SaveAsync(AccountDefinition account, string? secret, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        lock (_gate)
        {
            var index = _accounts.FindIndex(a => a.Id == account.Id);
            if (index >= 0)
            {
                _accounts[index] = account;
            }
            else
            {
                _accounts.Add(account);
            }

            if (secret == string.Empty)
            {
                _secrets.Remove(account.Id);
            }
            else if (secret is not null)
            {
                _secrets[account.Id] = secret;
            }
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _accounts.RemoveAll(a => a.Id == id);
            _secrets.Remove(id);
        }

        return Task.CompletedTask;
    }

    public Task<string?> GetSecretAsync(Guid id, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_secrets.TryGetValue(id, out var secret) ? secret : null);
        }
    }
}
