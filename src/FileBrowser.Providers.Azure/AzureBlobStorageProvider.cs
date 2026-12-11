using System.Runtime.CompilerServices;
using System.Text;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Transfers;

namespace FileBrowser.Providers.Azure;

/// <summary>
/// <see cref="IStorageProvider"/> para Azure Blob Storage (contas Standard/Premium, com ou sem namespace hierárquico).
/// Pastas são virtuais (prefixos com "/"). O Azure não aceita nome de blob terminado em "/", então uma pasta vazia
/// segue a convenção do Data Lake (namespace hierárquico): blob de tamanho zero com o nome da pasta sem a barra e o
/// metadado <c>hdi_isfolder=true</c>. Assim as pastas criadas aqui e as de contas Data Lake Gen2 aparecem igual.
/// </summary>
public sealed partial class AzureBlobStorageProvider(BlobServiceClient service) : IStorageProvider, IIncompleteUploadsFeature
{
    private const int DeleteConcurrency = 16;

    /// <summary>Metadado que marca um blob como pasta (convenção do Data Lake Gen2 / Hadoop).</summary>
    public const string FolderMetadataKey = "hdi_isfolder";

    public ProviderKind Kind => ProviderKind.AzureBlob;

    public ProviderCapabilities Capabilities =>
        ProviderCapabilities.ServerSideCopy | ProviderCapabilities.ShareUrls | ProviderCapabilities.Versioning | ProviderCapabilities.ObjectTags
        | ProviderCapabilities.StorageTiers | ProviderCapabilities.ArchiveRestore | ProviderCapabilities.Acl | ProviderCapabilities.Cors
        | ProviderCapabilities.ServerSideEncryption;

    internal BlobServiceClient Service => service;

    public async Task<IReadOnlyList<StorageContainer>> ListContainersAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<StorageContainer>();
        await Translate(async () =>
        {
            await foreach (var container in service.GetBlobContainersAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                result.Add(new StorageContainer(container.Name, container.Properties.LastModified));
            }

            return true;
        }).ConfigureAwait(false);
        return result;
    }

    public Task CreateContainerAsync(string name, CancellationToken cancellationToken = default) =>
        Translate(() => service.CreateBlobContainerAsync(name, cancellationToken: cancellationToken));

    public async Task DeleteContainerAsync(string name, CancellationToken cancellationToken = default)
    {
        // O Azure apaga containers com blobs sem reclamar; o contrato (igual ao S3) exige container vazio.
        await foreach (var _ in ListAsync(name, string.Empty, new ListOptions { Recursive = true, IncludeFolderMarkers = true, PageSize = 1 }, cancellationToken).ConfigureAwait(false))
        {
            throw new StorageConflictException($"O container '{name}' não está vazio.");
        }

        await Translate(() => service.DeleteBlobContainerAsync(name, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<IReadOnlyList<StorageItem>> ListAsync(
        string container,
        string prefix,
        ListOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        options ??= ListOptions.Default;
        var client = service.GetBlobContainerClient(container);
        var pageSize = Math.Clamp(options.PageSize, 1, 5000);
        var listPrefix = prefix.Length == 0 ? null : prefix;

        if (options.Recursive)
        {
            var pages = client.GetBlobsAsync(BlobTraits.Metadata, BlobStates.None, listPrefix, cancellationToken).AsPages(pageSizeHint: pageSize);
            var enumerator = pages.GetAsyncEnumerator(cancellationToken);
            await using var disposeEnumerator = enumerator.ConfigureAwait(false);
            while (await Translate(() => enumerator.MoveNextAsync().AsTask()).ConfigureAwait(false))
            {
                var page = new List<StorageItem>();
                foreach (var blob in enumerator.Current.Values)
                {
                    if (IsFolderMarker(blob))
                    {
                        if (options.IncludeFolderMarkers && StoragePath.EnsureFolder(blob.Name) != prefix)
                        {
                            page.Add(StorageItem.Folder(container, blob.Name));
                        }

                        continue;
                    }

                    page.Add(ToItem(container, blob));
                }

                if (page.Count > 0)
                {
                    yield return page;
                }
            }

            yield break;
        }

        var hierarchy = client.GetBlobsByHierarchyAsync(BlobTraits.Metadata, BlobStates.None, StoragePath.Delimiter.ToString(), listPrefix, cancellationToken)
            .AsPages(pageSizeHint: pageSize);
        var folders = new HashSet<string>(StringComparer.Ordinal); // pasta com filhos e marcador vêm separados: mostra uma vez
        var levels = hierarchy.GetAsyncEnumerator(cancellationToken);
        await using var disposeLevels = levels.ConfigureAwait(false);
        while (await Translate(() => levels.MoveNextAsync().AsTask()).ConfigureAwait(false))
        {
            var page = new List<StorageItem>();
            foreach (var entry in levels.Current.Values)
            {
                if (entry.IsPrefix || IsFolderMarker(entry.Blob))
                {
                    var folder = StorageItem.Folder(container, entry.IsPrefix ? entry.Prefix : entry.Blob.Name);
                    if (folders.Add(folder.Key))
                    {
                        page.Add(folder);
                    }
                }
                else
                {
                    page.Add(ToItem(container, entry.Blob));
                }
            }

            page.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
            if (page.Count > 0)
            {
                yield return page;
            }
        }
    }

    public async Task<ItemProperties> GetPropertiesAsync(ItemRef item, CancellationToken cancellationToken = default)
    {
        var blob = Blob(item);
        var properties = (await Translate(() => blob.GetPropertiesAsync(cancellationToken: cancellationToken)).ConfigureAwait(false)).Value;
        return ToProperties(item, properties);
    }

    internal static ItemProperties ToProperties(ItemRef item, BlobProperties properties)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                headers[name] = value;
            }
        }

        Add("Content-Type", properties.ContentType);
        Add("Cache-Control", properties.CacheControl);
        Add("Content-Disposition", properties.ContentDisposition);
        Add("Content-Encoding", properties.ContentEncoding);
        Add("Content-Language", properties.ContentLanguage);
        Add("Content-MD5", properties.ContentHash is { Length: > 0 } md5 ? Convert.ToBase64String(md5) : null);
        Add("ETag", properties.ETag.ToString());
        Add("Last-Modified", properties.LastModified.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        Add("x-ms-creation-time", properties.CreatedOn.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        Add("x-ms-blob-type", properties.BlobType.ToString());
        Add("x-ms-access-tier", properties.AccessTier.ToString());
        Add("x-ms-access-tier-inferred", properties.AccessTierInferred ? "true" : null);
        Add("x-ms-archive-status", properties.ArchiveStatus);
        Add("x-ms-rehydrate-priority", properties.RehydratePriority);
        Add("x-ms-server-encrypted", properties.IsServerEncrypted ? "true" : "false");
        Add("x-ms-encryption-scope", properties.EncryptionScope);
        Add("x-ms-version-id", properties.VersionId);
        Add("x-ms-lease-state", properties.LeaseState.ToString());
        Add("x-ms-tag-count", properties.TagCount > 0 ? properties.TagCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);

        return new ItemProperties(
            item,
            properties.ContentLength,
            properties.LastModified,
            properties.ETag.ToString(),
            properties.ContentType,
            properties.AccessTier?.ToString() ?? "Hot",
            headers,
            new Dictionary<string, string>(properties.Metadata, StringComparer.OrdinalIgnoreCase),
            properties.VersionId);
    }

    public Task CreateFolderAsync(ItemRef folder, CancellationToken cancellationToken = default) =>
        Translate(() => Blob(new ItemRef(folder.Container, MarkerName(folder.Key))).UploadAsync(
            new MemoryStream([]),
            new BlobUploadOptions { Metadata = new Dictionary<string, string> { [FolderMetadataKey] = "true" } },
            cancellationToken));

    public async Task SetMetadataAsync(ItemRef item, ItemMetadata metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        // No Azure cabeçalhos e metadados são alterados no lugar (sem copiar o blob). Set Blob Properties substitui
        // todos os cabeçalhos HTTP: os que não são editados na tela (Content-Language, MD5) são preservados.
        var blob = Blob(item);
        var current = (await Translate(() => blob.GetPropertiesAsync(cancellationToken: cancellationToken)).ConfigureAwait(false)).Value;
        await Translate(() => blob.SetHttpHeadersAsync(
            new BlobHttpHeaders
            {
                ContentType = metadata.ContentType,
                CacheControl = metadata.CacheControl,
                ContentDisposition = metadata.ContentDisposition,
                ContentEncoding = metadata.ContentEncoding,
                ContentLanguage = current.ContentLanguage,
                ContentHash = current.ContentHash,
            },
            cancellationToken: cancellationToken)).ConfigureAwait(false);
        await Translate(() => blob.SetMetadataAsync(
            new Dictionary<string, string>(metadata.UserMetadata ?? new Dictionary<string, string>()),
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string container, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var all = new List<string>();
        foreach (var key in keys)
        {
            if (!StoragePath.IsFolderKey(key))
            {
                all.Add(key);
                continue;
            }

            await foreach (var page in ListAsync(container, key, new ListOptions { Recursive = true, IncludeFolderMarkers = true }, cancellationToken).ConfigureAwait(false))
            {
                all.AddRange(page.Select(i => i.IsFolder ? MarkerName(i.Key) : i.Key));
            }

            // O marcador da própria pasta tem o nome sem a barra: só é apagado se for mesmo um marcador (não um arquivo
            // homônimo "pasta" ao lado da pasta "pasta/").
            if (await IsFolderMarkerAsync(new ItemRef(container, MarkerName(key)), cancellationToken).ConfigureAwait(false))
            {
                all.Add(MarkerName(key));
            }
        }

        var client = service.GetBlobContainerClient(container);
        await Parallel.ForEachAsync(
            all.Distinct(StringComparer.Ordinal),
            new ParallelOptions { MaxDegreeOfParallelism = DeleteConcurrency, CancellationToken = cancellationToken },
            async (key, ct) => await Translate(() => client.GetBlobClient(key).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: ct)).ConfigureAwait(false))
            .ConfigureAwait(false);
    }

    public async Task CopyAsync(ItemRef source, ItemRef target, CopyOptions? options = null, CancellationToken cancellationToken = default)
    {
        var targetBlob = Blob(target);
        if (options is { Overwrite: false } && (await Translate(() => targetBlob.ExistsAsync(cancellationToken)).ConfigureAwait(false)).Value)
        {
            throw new StorageConflictException($"'{target}' já existe.");
        }

        // Cópia no servidor dentro da mesma conta: a credencial do destino autoriza a leitura da origem.
        var operation = await Translate(() => targetBlob.StartCopyFromUriAsync(Blob(source).Uri, cancellationToken: cancellationToken)).ConfigureAwait(false);
        await Translate(async () => await operation.WaitForCompletionAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }

    public async Task UploadAsync(ItemRef target, Stream content, long length, UploadOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new UploadOptions();
        await Translate(() => Blob(target).UploadAsync(
            content,
            new BlobUploadOptions
            {
                HttpHeaders = ToHeaders(options),
                Metadata = options.UserMetadata is null ? null : new Dictionary<string, string>(options.UserMetadata),
                AccessTier = ToTier(options.StorageClass),
            },
            cancellationToken)).ConfigureAwait(false);
    }

    public Task<IUploadSession> BeginUploadAsync(ItemRef target, UploadOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IUploadSession>(new AzureUploadSession(this, target, Guid.NewGuid().ToString("N"), options ?? new UploadOptions(MimeTypes.Get(target.Key))));

    public async Task<IUploadSession> ResumeUploadAsync(ItemRef target, string sessionId, CancellationToken cancellationToken = default)
    {
        // Blocos não confirmados ficam no Azure por 7 dias. As opções do upload (cabeçalhos, metadados) não são
        // guardadas pelo Azure: na retomada o tipo é deduzido da extensão.
        var parts = await ListSessionPartsAsync(target, sessionId, cancellationToken).ConfigureAwait(false);
        if (parts.Count == 0)
        {
            throw new StorageNotFoundException($"Sessão de upload '{sessionId}' não encontrada para '{target}' (concluída, abortada ou expirada).");
        }

        var session = new AzureUploadSession(this, target, sessionId, new UploadOptions(MimeTypes.Get(target.Key)));
        foreach (var part in parts)
        {
            session.AddExistingPart(part);
        }

        return session;
    }

    public async Task<Stream> OpenReadAsync(ItemRef item, long offset = 0, long? length = null, CancellationToken cancellationToken = default)
    {
        var response = await Translate(() => Blob(item).DownloadStreamingAsync(
            new BlobDownloadOptions { Range = offset > 0 || length is not null ? new HttpRange(offset, length) : default },
            cancellationToken)).ConfigureAwait(false);
        return response.Value.Content;
    }

    public Uri GetItemUrl(ItemRef item) => Blob(item).Uri;

    public async Task<Uri> CreateShareUrlAsync(ItemRef item, TimeSpan expiresIn, SharePermissions permissions = SharePermissions.Read, CancellationToken cancellationToken = default)
    {
        var blob = Blob(item);
        var sasPermissions = permissions.HasFlag(SharePermissions.Write)
            ? BlobSasPermissions.Create | BlobSasPermissions.Write
            : BlobSasPermissions.Read;
        var expiresOn = DateTimeOffset.UtcNow.Add(expiresIn);

        if (blob.CanGenerateSasUri)
        {
            // Conta com chave compartilhada (ou cadeia de conexão com chave): SAS assinada localmente.
            return blob.GenerateSasUri(sasPermissions, expiresOn);
        }

        // Entra ID: SAS de delegação de usuário (validade máxima de 7 dias), assinada com uma chave pedida ao serviço.
        if (expiresIn > TimeSpan.FromDays(7))
        {
            throw new StorageException("Com login Entra ID a URL pode valer no máximo 7 dias.");
        }

        var key = await Translate(() => service.GetUserDelegationKeyAsync(DateTimeOffset.UtcNow.AddMinutes(-5), expiresOn, cancellationToken)).ConfigureAwait(false);
        var builder = new BlobSasBuilder
        {
            BlobContainerName = item.Container,
            BlobName = item.Key,
            Resource = "b",
            StartsOn = DateTimeOffset.UtcNow.AddMinutes(-5),
            ExpiresOn = expiresOn,
        };
        builder.SetPermissions(sasPermissions);
        return new BlobUriBuilder(blob.Uri) { Sas = builder.ToSasQueryParameters(key.Value, service.AccountName) }.ToUri();
    }

    public TFeature? GetFeature<TFeature>()
        where TFeature : class => this as TFeature;

    // ---------------------------------------------------------------- uploads incompletos (blocos não confirmados)

    public async Task<IReadOnlyList<IncompleteUpload>> ListIncompleteUploadsAsync(string container, CancellationToken cancellationToken = default)
    {
        var result = new List<IncompleteUpload>();
        var client = service.GetBlobContainerClient(container);
        var candidates = new List<string>();
        await Translate(async () =>
        {
            // Um blob só com blocos não confirmados aparece com tamanho zero quando a listagem inclui "uncommitted".
            // (Uma regravação ainda não concluída de um arquivo que já existe não aparece aqui.)
            await foreach (var blob in client.GetBlobsAsync(BlobTraits.Metadata, BlobStates.Uncommitted, prefix: null, cancellationToken).ConfigureAwait(false))
            {
                if (blob.Properties.ContentLength is null or 0 && !IsFolderMarker(blob))
                {
                    candidates.Add(blob.Name);
                }
            }

            return true;
        }).ConfigureAwait(false);

        foreach (var name in candidates)
        {
            var target = new ItemRef(container, name);
            foreach (var session in (await UncommittedBlocksAsync(target, cancellationToken).ConfigureAwait(false)).Select(b => BlockIds.TryParse(b.Name)).OfType<(string Session, int Part)>().Select(b => b.Session).Distinct())
            {
                result.Add(new IncompleteUpload(target, session, null));
            }
        }

        return result;
    }

    public async Task AbortIncompleteUploadAsync(IncompleteUpload upload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        await DiscardUncommittedAsync(upload.Item, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// O Azure não tem "abortar": blocos não confirmados somem ao confirmar uma lista de blocos (ou em 7 dias).
    /// Blob que ainda não existe: confirma vazio e apaga. Blob existente montado por blocos: confirma de novo os mesmos
    /// blocos (conteúdo inalterado). Blob existente gravado de uma vez (sem lista de blocos): não é tocado — os blocos
    /// expiram sozinhos em 7 dias, e o arquivo nunca corre risco.
    /// </summary>
    internal async Task DiscardUncommittedAsync(ItemRef item, CancellationToken cancellationToken)
    {
        var blocks = BlockBlob(item);
        BlockList list;
        try
        {
            list = (await Translate(() => blocks.GetBlockListAsync(BlockListTypes.All, cancellationToken: cancellationToken)).ConfigureAwait(false)).Value;
        }
        catch (StorageNotFoundException)
        {
            return;
        }

        if (!list.UncommittedBlocks.Any())
        {
            return;
        }

        BlobProperties current;
        try
        {
            current = (await Translate(() => blocks.GetPropertiesAsync(cancellationToken: cancellationToken)).ConfigureAwait(false)).Value;
        }
        catch (StorageNotFoundException)
        {
            // Só existem blocos não confirmados: o blob ainda não existe.
            await Translate(() => blocks.CommitBlockListAsync([], cancellationToken: cancellationToken)).ConfigureAwait(false);
            await Translate(() => blocks.DeleteIfExistsAsync(cancellationToken: cancellationToken)).ConfigureAwait(false);
            return;
        }

        if (!list.CommittedBlocks.Any())
        {
            return;
        }

        await Translate(() => blocks.CommitBlockListAsync(
            list.CommittedBlocks.Select(b => b.Name),
            new CommitBlockListOptions
            {
                HttpHeaders = new BlobHttpHeaders
                {
                    ContentType = current.ContentType,
                    CacheControl = current.CacheControl,
                    ContentDisposition = current.ContentDisposition,
                    ContentEncoding = current.ContentEncoding,
                    ContentLanguage = current.ContentLanguage,
                    ContentHash = current.ContentHash,
                },
                Metadata = current.Metadata,
                AccessTier = current.AccessTierInferred ? null : current.AccessTier,
            },
            cancellationToken)).ConfigureAwait(false);
    }

    private async Task<List<int>> ListSessionPartsAsync(ItemRef target, string sessionId, CancellationToken cancellationToken)
    {
        try
        {
            return [.. (await UncommittedBlocksAsync(target, cancellationToken).ConfigureAwait(false))
                .Select(b => BlockIds.TryParse(b.Name))
                .OfType<(string Session, int Part)>()
                .Where(b => b.Session == sessionId)
                .Select(b => b.Part)
                .Order()];
        }
        catch (StorageNotFoundException)
        {
            return [];
        }
    }

    private async Task<IEnumerable<BlobBlock>> UncommittedBlocksAsync(ItemRef target, CancellationToken cancellationToken) =>
        (await Translate(() => BlockBlob(target).GetBlockListAsync(BlockListTypes.Uncommitted, cancellationToken: cancellationToken)).ConfigureAwait(false)).Value.UncommittedBlocks;

    // ---------------------------------------------------------------- utilitários

    internal static string MarkerName(string folderKey) => folderKey.TrimEnd(StoragePath.Delimiter);

    private static bool IsFolderMarker(BlobItem blob) =>
        blob.Metadata is { } metadata && metadata.TryGetValue(FolderMetadataKey, out var value) && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> IsFolderMarkerAsync(ItemRef item, CancellationToken cancellationToken)
    {
        try
        {
            var properties = await GetPropertiesAsync(item, cancellationToken).ConfigureAwait(false);
            return properties.Metadata.TryGetValue(FolderMetadataKey, out var value) && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }
        catch (StorageNotFoundException)
        {
            return false;
        }
    }

    internal BlobClient Blob(ItemRef item) => service.GetBlobContainerClient(item.Container).GetBlobClient(item.Key);

    internal BlockBlobClient BlockBlob(ItemRef item) => service.GetBlobContainerClient(item.Container).GetBlockBlobClient(item.Key);

    private static StorageItem ToItem(string container, BlobItem blob) =>
        new(container, blob.Name, StorageItemKind.File, blob.Properties.ContentLength, blob.Properties.LastModified, blob.Properties.ETag?.ToString(), blob.Properties.AccessTier?.ToString());

    internal static BlobHttpHeaders ToHeaders(UploadOptions options) => new()
    {
        ContentType = options.ContentType,
        CacheControl = options.CacheControl,
        ContentDisposition = options.ContentDisposition,
    };

    internal static AccessTier? ToTier(string? tier) => string.IsNullOrWhiteSpace(tier) ? default(AccessTier?) : new AccessTier(tier.Trim());

    internal static string? DescribeAuthError(string? errorCode) => errorCode switch
    {
        "AuthenticationFailed" => "A credencial foi recusada (chave, SAS ou token inválido ou expirado).",
        "AuthorizationFailure" => "A credencial não tem permissão para esta operação (ou o acesso por esta rede está bloqueado).",
        "AuthorizationPermissionMismatch" => "O papel (RBAC) da conta não permite esta operação.",
        "KeyBasedAuthenticationNotPermitted" => "A conta de armazenamento não aceita autenticação por chave: use Entra ID.",
        "InvalidAuthenticationInfo" => "As informações de autenticação são inválidas.",
        _ => null,
    };

    internal static async Task<T> Translate<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new StorageNotFoundException(ex.Message, ex);
        }
        catch (RequestFailedException ex) when (ex.Status == 403 && ex.ErrorCode is "AuthenticationFailed" or "InvalidAuthenticationInfo" or "KeyBasedAuthenticationNotPermitted")
        {
            // 403 também é usado para credencial inválida: isso não é falta de permissão.
            throw new StorageException($"{DescribeAuthError(ex.ErrorCode)} ({ex.ErrorCode})", ex);
        }
        catch (RequestFailedException ex) when (ex.Status == 403)
        {
            throw new StorageAccessDeniedException($"{DescribeAuthError(ex.ErrorCode) ?? "Acesso negado."} ({ex.ErrorCode})", ex);
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            throw new StorageConflictException($"{ex.ErrorCode}: {FirstLine(ex.Message)}", ex);
        }
        catch (RequestFailedException ex)
        {
            throw new StorageException($"{ex.ErrorCode ?? ex.Status.ToString(System.Globalization.CultureInfo.InvariantCulture)}: {FirstLine(ex.Message)}", ex);
        }
        catch (global::Azure.Identity.AuthenticationFailedException ex)
        {
            throw new StorageException($"Login no Entra ID falhou: {FirstLine(ex.Message)}", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new StorageException($"Falha de rede: {ex.Message}", ex);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is RequestFailedException or HttpRequestException))
        {
            // O SDK esgota as novas tentativas e junta as falhas (ex.: servidor inacessível).
            var last = ex.InnerExceptions[^1];
            throw new StorageException($"Falha de rede após {ex.InnerExceptions.Count} tentativas: {FirstLine((last.InnerException ?? last).Message)}", ex);
        }
    }

    internal static Task Translate(Func<Task> action) => Translate(async () =>
    {
        await action().ConfigureAwait(false);
        return true;
    });

    private static string FirstLine(string message) => message.Split('\n', 2)[0].Trim();

    /// <summary>Ids de bloco: "fb" + sessão (32 hex) + número da parte (6 dígitos), em Base64 — todos do mesmo tamanho.</summary>
    internal static class BlockIds
    {
        public static string For(string sessionId, int part) =>
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"fb{sessionId}{part.ToString("D6", System.Globalization.CultureInfo.InvariantCulture)}"));

        public static (string Session, int Part)? TryParse(string blockId)
        {
            try
            {
                var text = Encoding.ASCII.GetString(Convert.FromBase64String(blockId));
                return text.Length == 40 && text.StartsWith("fb", StringComparison.Ordinal)
                    && int.TryParse(text.AsSpan(34), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var part)
                    ? (text[2..34], part)
                    : null;
            }
            catch (FormatException)
            {
                return null; // bloco de outra ferramenta
            }
        }
    }

    private sealed class AzureUploadSession(AzureBlobStorageProvider provider, ItemRef target, string sessionId, UploadOptions options) : IUploadSession
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> _parts = new();
        private bool _finished;

        public ItemRef Target => target;

        public string SessionId => sessionId;

        public long MinPartSize => 1;

        public int MaxParts => 50_000;

        public IReadOnlyCollection<int> CompletedParts => [.. _parts.Keys.Order()];

        internal void AddExistingPart(int part) => _parts[part] = true;

        public void Detach() => _finished = true;

        public async Task UploadPartAsync(int partNumber, Stream content, long length, CancellationToken cancellationToken = default)
        {
            await Translate(() => provider.BlockBlob(target).StageBlockAsync(BlockIds.For(sessionId, partNumber), content, cancellationToken: cancellationToken)).ConfigureAwait(false);
            _parts[partNumber] = true;
        }

        public async Task CompleteAsync(CancellationToken cancellationToken = default)
        {
            await Translate(() => provider.BlockBlob(target).CommitBlockListAsync(
                _parts.Keys.Order().Select(p => BlockIds.For(sessionId, p)),
                new CommitBlockListOptions
                {
                    HttpHeaders = ToHeaders(options),
                    Metadata = options.UserMetadata is null ? null : new Dictionary<string, string>(options.UserMetadata),
                    AccessTier = ToTier(options.StorageClass),
                },
                cancellationToken)).ConfigureAwait(false);
            _finished = true;
        }

        public async Task AbortAsync(CancellationToken cancellationToken = default)
        {
            await provider.DiscardUncommittedAsync(target, cancellationToken).ConfigureAwait(false);
            _finished = true;
        }

        /// <summary>Sessão descartada sem Complete/Abort: descarta os blocos para não deixá-los cobrados por 7 dias.</summary>
        public async ValueTask DisposeAsync()
        {
            if (!_finished)
            {
                await AbortAsync().ConfigureAwait(false);
            }
        }
    }
}
