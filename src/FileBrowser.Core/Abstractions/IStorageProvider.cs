using FileBrowser.Core.Models;

namespace FileBrowser.Core.Abstractions;

/// <summary>
/// Contrato único entre a UI / motor de transferências e um provedor de armazenamento (S3, Azure Blob...).
/// Tudo que é comum aos provedores fica aqui; recursos opcionais ficam em interfaces de feature
/// obtidas por <see cref="GetFeature{TFeature}"/>.
/// </summary>
public interface IStorageProvider
{
    ProviderKind Kind { get; }

    ProviderCapabilities Capabilities { get; }

    // ---- Containers (painel esquerdo) ----
    Task<IReadOnlyList<StorageContainer>> ListContainersAsync(CancellationToken cancellationToken = default);

    Task CreateContainerAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Exclui um container vazio.</summary>
    Task DeleteContainerAsync(string name, CancellationToken cancellationToken = default);

    // ---- Navegação (árvore do painel direito) ----

    /// <summary>
    /// Lista o conteúdo de <paramref name="prefix"/> em páginas. No modo hierárquico devolve pastas virtuais
    /// (prefixos comuns) e arquivos do nível; no modo recursivo devolve só arquivos de todos os níveis.
    /// Itens chegam em ordem lexicográfica da chave.
    /// </summary>
    IAsyncEnumerable<IReadOnlyList<StorageItem>> ListAsync(
        string container,
        string prefix,
        ListOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<ItemProperties> GetPropertiesAsync(ItemRef item, CancellationToken cancellationToken = default);

    // ---- Operações ----
    Task CreateFolderAsync(ItemRef folder, CancellationToken cancellationToken = default);

    Task SetMetadataAsync(ItemRef item, ItemMetadata metadata, CancellationToken cancellationToken = default);

    /// <summary>Exclui em lote. Chaves terminadas em '/' excluem a pasta inteira (recursivo).</summary>
    Task DeleteAsync(string container, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default);

    /// <summary>Cópia server-side dentro da mesma conta.</summary>
    Task CopyAsync(ItemRef source, ItemRef target, CopyOptions? options = null, CancellationToken cancellationToken = default);

    // ---- Transferência em blocos (orquestrada pelo motor de fila na Fase 2) ----
    /// <summary>Envio em uma única requisição, para arquivos pequenos (abaixo do tamanho de parte).</summary>
    Task UploadAsync(ItemRef target, Stream content, long length, UploadOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retoma um upload em partes iniciado antes (ex.: o app foi fechado). <see cref="IUploadSession.CompletedParts"/>
    /// diz quais partes já estão no servidor. Lança <see cref="StorageNotFoundException"/> se a sessão não existe mais.
    /// </summary>
    Task<IUploadSession> ResumeUploadAsync(ItemRef target, string sessionId, CancellationToken cancellationToken = default);

    Task<IUploadSession> BeginUploadAsync(ItemRef target, UploadOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Abre a leitura de um intervalo de bytes. <paramref name="length"/> nulo lê até o fim.</summary>
    Task<Stream> OpenReadAsync(ItemRef item, long offset = 0, long? length = null, CancellationToken cancellationToken = default);

    /// <summary>URL "permanente" do objeto (só funciona se ele for público). Para link temporário use <see cref="CreateShareUrlAsync"/>.</summary>
    Uri GetItemUrl(ItemRef item);

    /// <summary>URL temporária: presigned URL (S3) ou SAS (Azure).</summary>
    Task<Uri> CreateShareUrlAsync(ItemRef item, TimeSpan expiresIn, SharePermissions permissions = SharePermissions.Read, CancellationToken cancellationToken = default);

    /// <summary>Devolve a implementação de um recurso opcional, ou null se o provedor não o suporta.</summary>
    TFeature? GetFeature<TFeature>()
        where TFeature : class;
}

/// <summary>
/// Upload em blocos. S3: Multipart Upload (partes ≥ 5 MiB exceto a última, até 10.000).
/// Azure: StageBlock + CommitBlockList (até 50.000 blocos).
/// Partes podem ser enviadas em paralelo e em qualquer ordem.
/// </summary>
public interface IUploadSession : IAsyncDisposable
{
    ItemRef Target { get; }

    /// <summary>Identificador para retomar após reiniciar o app (UploadId no S3).</summary>
    string SessionId { get; }

    long MinPartSize { get; }

    int MaxParts { get; }

    /// <summary>Partes (base 1) já armazenadas no servidor — preenchido ao retomar.</summary>
    IReadOnlyCollection<int> CompletedParts { get; }

    /// <summary>Envia a parte <paramref name="partNumber"/> (base 1).</summary>
    Task UploadPartAsync(int partNumber, Stream content, long length, CancellationToken cancellationToken = default);

    Task CompleteAsync(CancellationToken cancellationToken = default);

    Task AbortAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Solta a sessão sem abortar, para retomar depois (pausa, fechamento do app). Sem isso, descartar uma sessão
    /// não concluída a aborta, para não deixar partes cobradas no bucket.
    /// </summary>
    void Detach();
}
