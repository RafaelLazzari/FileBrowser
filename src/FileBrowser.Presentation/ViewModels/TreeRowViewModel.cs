using CommunityToolkit.Mvvm.ComponentModel;
using FileBrowser.Core.Models;

namespace FileBrowser.Presentation.ViewModels;

/// <summary>
/// Uma linha da árvore‑grade. A árvore é mantida como hierarquia (<see cref="Children"/>) e exibida achatada
/// em <see cref="ExplorerViewModel.Rows"/>: só os nós de pais expandidos aparecem na lista.
/// </summary>
public sealed partial class TreeRowViewModel : ObservableObject
{
    public const double IndentPerLevel = 18;

    internal TreeRowViewModel(StorageItem item, TreeRowViewModel? parent, string? displayName = null, bool isLoadMore = false)
    {
        Item = item;
        Parent = parent;
        Depth = parent is null ? -1 : parent.Depth + 1;
        DisplayName = displayName ?? item.Name;
        IsLoadMore = isLoadMore;
    }

    public StorageItem Item { get; }

    public TreeRowViewModel? Parent { get; }

    /// <summary>Nível na árvore; a raiz invisível é -1 e as linhas do primeiro nível são 0.</summary>
    public int Depth { get; }

    public string DisplayName { get; }

    /// <summary>Linha especial "Carregar mais…" no fim de uma pasta com carga parcial.</summary>
    public bool IsLoadMore { get; }

    public bool IsFolder => Item.IsFolder && !IsLoadMore;

    public bool IsFile => !Item.IsFolder && !IsLoadMore;

    public double IndentWidth => Math.Max(0, Depth) * IndentPerLevel;

    public string SizeText => IsFile ? Format.Bytes(Item.Size) : string.Empty;

    public string ModifiedText => IsLoadMore ? string.Empty : Format.Date(Item.LastModified);

    public string StorageClass => IsLoadMore ? string.Empty : Item.StorageClass ?? string.Empty;

    public string ExpanderGlyph => !IsFolder ? string.Empty : IsExpanded ? "▾" : "▸";

    /// <summary>Nome acessível do botão de expandir (leitores de tela).</summary>
    public string ExpanderName => IsExpanded ? $"Recolher {DisplayName}" : $"Expandir {DisplayName}";

    /// <summary>Filhos já carregados: pastas primeiro, depois arquivos.</summary>
    internal List<TreeRowViewModel> Children { get; set; } = [];

    internal int FolderChildCount { get; set; }

    internal bool ChildrenLoaded { get; set; }

    /// <summary>Listagem em andamento (carga parcial): continua de onde parou ao clicar em "Carregar mais…".</summary>
    internal IAsyncEnumerator<IReadOnlyList<StorageItem>>? PendingPages { get; set; }

    /// <summary>Página já lida do provedor (para saber se há mais) e ainda não exibida.</summary>
    internal IReadOnlyList<StorageItem>? BufferedPage { get; set; }

    internal TreeRowViewModel? LoadMoreRow { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpanderGlyph), nameof(ExpanderName))]
    public partial bool IsExpanded { get; internal set; }

    [ObservableProperty]
    public partial bool IsLoading { get; internal set; }

    internal static TreeRowViewModel CreateLoadMore(TreeRowViewModel parent) =>
        new(new StorageItem(parent.Item.Container, parent.Item.Key, StorageItemKind.File), parent, "Carregar mais…", isLoadMore: true);

    public override string ToString() => IsLoadMore ? $"{Item.Key}[mais]" : Item.Key;
}
