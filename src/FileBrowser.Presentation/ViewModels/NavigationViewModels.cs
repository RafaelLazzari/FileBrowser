using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Presentation.ViewModels;

/// <summary>Nó do painel esquerdo: uma conta, com seus containers como filhos.</summary>
public sealed partial class AccountNodeViewModel : ObservableObject
{
    private List<StorageContainer> _all = [];
    private HashSet<string> _pinned = [];
    private string? _filter;

    public AccountNodeViewModel(string name, IStorageProvider provider, AccountDefinition? definition = null)
    {
        Id = definition?.Id ?? Guid.NewGuid();
        Name = name;
        Provider = provider;
        Definition = definition;
    }

    [ObservableProperty]
    public partial string Name { get; private set; }

    [ObservableProperty]
    public partial IStorageProvider Provider { get; private set; }

    /// <summary>Id da conta salva (ou um Id da sessão, para contas transitórias) — usado nas transferências.</summary>
    public Guid Id { get; }

    /// <summary>Conta salva; null para contas transitórias (demonstração).</summary>
    public AccountDefinition? Definition { get; private set; }

    public bool IsPersisted => Definition is not null;

    /// <summary>Containers visíveis (após o filtro do painel).</summary>
    public ObservableCollection<ContainerNodeViewModel> Containers { get; } = [];

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    public int TotalContainers => _all.Count;

    public void Update(AccountDefinition definition, IStorageProvider provider)
    {
        Definition = definition;
        Name = definition.Name;
        Provider = provider;
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var pinned = Definition?.PinnedContainers ?? [];
        try
        {
            IReadOnlyList<StorageContainer> listed;
            try
            {
                listed = await Provider.ListContainersAsync(cancellationToken);
                ErrorText = null;
            }
            catch (StorageAccessDeniedException) when (pinned.Count > 0)
            {
                // Credencial restrita: mostra só os buckets informados pelo usuário.
                listed = [];
                ErrorText = null;
            }

            var listedNames = listed.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            _all = listed
                .Concat(pinned.Where(n => !listedNames.Contains(n)).Select(n => new StorageContainer(n)))
                .OrderBy(c => c.Name, StringComparer.Ordinal)
                .ToList();
            _pinned = pinned.ToHashSet(StringComparer.Ordinal);
        }
        catch (StorageAccessDeniedException ex)
        {
            _all = [];
            ErrorText = "Sem permissão para listar os buckets. Use \"Adicionar bucket\" (acima) para informar os buckets que você acessa.";
            throw new StorageAccessDeniedException(ex.Message, ex);
        }
        catch (StorageException ex)
        {
            _all = [];
            ErrorText = ex.Message;
            throw;
        }
        finally
        {
            ApplyFilter(_filter);
        }
    }

    public void ApplyFilter(string? filter)
    {
        _filter = filter;
        Containers.Clear();
        foreach (var container in _all.Where(c => string.IsNullOrWhiteSpace(filter) || c.Name.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            Containers.Add(new ContainerNodeViewModel(this, container, _pinned.Contains(container.Name)));
        }
    }
}

public sealed class ContainerNodeViewModel(AccountNodeViewModel account, StorageContainer container, bool isPinned = false)
{
    /// <summary>Bucket informado manualmente na conta (pode ser removido da lista sem excluí-lo).</summary>
    public bool IsPinned { get; } = isPinned;

    public AccountNodeViewModel Account { get; } = account;

    public StorageContainer Container { get; } = container;

    public string Name => Container.Name;

    public string? Region => Container.Region;
}
