using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Providers.InMemory;

/// <summary>Conta de demonstração: cada conta InMemory recebe os dados de <see cref="DemoData"/> (uma instância por Id).</summary>
public sealed class InMemoryStorageProviderFactory : IStorageProviderFactory
{
    private readonly Dictionary<Guid, InMemoryStorageProvider> _instances = [];

    public TimeSpan PageLatency { get; set; }

    public bool CanCreate(ProviderKind kind) => kind == ProviderKind.InMemory;

    public IStorageProvider Create(AccountDefinition account, string? secret)
    {
        ArgumentNullException.ThrowIfNull(account);
        lock (_instances)
        {
            if (!_instances.TryGetValue(account.Id, out var provider))
            {
                provider = DemoData.CreateProvider();
                provider.PageLatency = PageLatency;
                _instances[account.Id] = provider;
            }

            return provider;
        }
    }
}
