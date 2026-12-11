using System.Runtime.CompilerServices;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Providers.InMemory;

/// <summary>
/// Provedor totalmente em memória, com o mesmo comportamento de listagem do S3 (ordem lexicográfica,
/// pastas virtuais por delimitador). Objetos podem ter conteúdo real ou só um tamanho declarado (dados fictícios).
/// </summary>
public sealed partial class InMemoryStorageProvider : IStorageProvider, IIncompleteUploadsFeature
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, InMemoryUploadSession> _sessions = new();

    private readonly Lock _gate = new();
    private readonly SortedDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);

    /// <summary>Atraso simulado por página de listagem, para reproduzir a latência de rede na UI.</summary>
    public TimeSpan PageLatency { get; set; }

    /// <summary>Simula uma credencial sem permissão de listar containers (ex.: IAM sem s3:ListAllMyBuckets).</summary>
    public bool DenyListContainers { get; set; }

    public ProviderKind Kind => ProviderKind.InMemory;

    public ProviderCapabilities Capabilities =>
        ProviderCapabilities.ServerSideCopy | ProviderCapabilities.ShareUrls | ProviderCapabilities.ObjectTags | ProviderCapabilities.StorageTiers
        | ProviderCapabilities.ArchiveRestore | ProviderCapabilities.Versioning | ProviderCapabilities.Acl | ProviderCapabilities.ServerSideEncryption
        | ProviderCapabilities.ContainerPolicy;

    public Task<IReadOnlyList<StorageContainer>> ListContainersAsync(CancellationToken cancellationToken = default)
    {
        if (DenyListContainers)
        {
            throw new StorageAccessDeniedException("AccessDenied: not authorized to perform: s3:ListAllMyBuckets");
        }

        lock (_gate)
        {
            IReadOnlyList<StorageContainer> result = _buckets.Values.Select(b => b.Info).ToList();
            return Task.FromResult(result);
        }
    }

    public Task CreateContainerAsync(string name, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_buckets.TryAdd(name, new Bucket(new StorageContainer(name, DateTimeOffset.UtcNow, "local"))))
            {
                throw new StorageConflictException($"O container '{name}' já existe.");
            }
        }

        return Task.CompletedTask;
    }

    public Task DeleteContainerAsync(string name, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var bucket = GetBucket(name);
            if (bucket.Objects.Count > 0)
            {
                throw new StorageConflictException($"O container '{name}' não está vazio.");
            }

            _buckets.Remove(name);
        }

        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<IReadOnlyList<StorageItem>> ListAsync(
        string container,
        string prefix,
        ListOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        options ??= ListOptions.Default;
        List<StorageItem> all;
        lock (_gate)
        {
            all = Enumerate(GetBucket(container), container, prefix, options.Recursive, options.IncludeFolderMarkers).ToList();
        }

        for (var offset = 0; offset < all.Count; offset += options.PageSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PageLatency > TimeSpan.Zero)
            {
                await Task.Delay(PageLatency, cancellationToken).ConfigureAwait(false);
            }

            yield return all.GetRange(offset, Math.Min(options.PageSize, all.Count - offset));
        }
    }

    public Task<ItemProperties> GetPropertiesAsync(ItemRef item, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var obj = GetObject(item);
            return Task.FromResult(new ItemProperties(
                item,
                obj.Size,
                obj.LastModified,
                obj.ETag,
                obj.Metadata.ContentType,
                obj.StorageClass,
                HeadersOf(obj),
                obj.Metadata.UserMetadata ?? new Dictionary<string, string>(),
                obj.VersionId == NullVersion ? null : obj.VersionId));
        }
    }

    public Task CreateFolderAsync(ItemRef folder, CancellationToken cancellationToken = default)
    {
        Put(new ItemRef(folder.Container, StoragePath.EnsureFolder(folder.Key)), [], new ItemMetadata());
        return Task.CompletedTask;
    }

    public Task SetMetadataAsync(ItemRef item, ItemMetadata metadata, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var obj = GetObject(item);
            Replace(GetBucket(item.Container), item.Key, obj with { Metadata = metadata, LastModified = DateTimeOffset.UtcNow });
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(string container, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        lock (_gate)
        {
            var bucket = GetBucket(container);
            var objects = bucket.Objects;
            foreach (var key in keys)
            {
                if (StoragePath.IsFolderKey(key))
                {
                    foreach (var child in objects.Keys.Where(k => k.StartsWith(key, StringComparison.Ordinal)).ToList())
                    {
                        Replace(bucket, child, null);
                    }
                }
                else if (objects.ContainsKey(key))
                {
                    Replace(bucket, key, null);
                }
            }
        }

        return Task.CompletedTask;
    }

    public Task CopyAsync(ItemRef source, ItemRef target, CopyOptions? options = null, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var obj = GetObject(source);
            var targetBucket = GetBucket(target.Container);
            if (options is { Overwrite: false } && targetBucket.Objects.ContainsKey(target.Key))
            {
                throw new StorageConflictException($"'{target}' já existe.");
            }

            Replace(targetBucket, target.Key, obj with { LastModified = DateTimeOffset.UtcNow, Tags = null });
        }

        return Task.CompletedTask;
    }

    /// <summary>Falha simulada: chamado antes de cada parte/upload; lance uma exceção para simular queda de rede.</summary>
    public Action<ItemRef, int>? OnUploadPart { get; set; }

    /// <summary>Falha simulada na leitura: chamado em cada OpenReadAsync com o offset pedido.</summary>
    public Action<ItemRef, long>? OnRead { get; set; }

    public async Task UploadAsync(ItemRef target, Stream content, long length, UploadOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        OnUploadPart?.Invoke(target, 0);
        lock (_gate)
        {
            _ = GetBucket(target.Container);
        }

        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        options ??= new UploadOptions();
        Put(target, buffer.ToArray(), MetadataOf(options), options.StorageClass, options.Encryption);
    }

    public Task<IUploadSession> BeginUploadAsync(ItemRef target, UploadOptions? options = null, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _ = GetBucket(target.Container);
        }

        var session = new InMemoryUploadSession(this, target, options ?? new UploadOptions(), DateTimeOffset.UtcNow);
        _sessions[session.SessionId] = session;
        return Task.FromResult<IUploadSession>(session);
    }

    public Task<IUploadSession> ResumeUploadAsync(ItemRef target, string sessionId, CancellationToken cancellationToken = default) =>
        _sessions.TryGetValue(sessionId, out var session) && session.Target == target
            ? Task.FromResult<IUploadSession>(session.Reopen())
            : throw new StorageNotFoundException($"Upload '{sessionId}' não encontrado.");

    public Task<IReadOnlyList<IncompleteUpload>> ListIncompleteUploadsAsync(string container, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<IncompleteUpload>>(_sessions.Values
            .Where(s => s.Target.Container == container)
            .OrderBy(s => s.Target.Key, StringComparer.Ordinal)
            .Select(s => new IncompleteUpload(s.Target, s.SessionId, s.Initiated))
            .ToList());

    public Task AbortIncompleteUploadAsync(IncompleteUpload upload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        _sessions.TryRemove(upload.SessionId, out _);
        return Task.CompletedTask;
    }

    public Task<Stream> OpenReadAsync(ItemRef item, long offset = 0, long? length = null, CancellationToken cancellationToken = default)
    {
        OnRead?.Invoke(item, offset);
        lock (_gate)
        {
            var obj = GetObject(item);
            var content = obj.Content ?? new byte[obj.Size];
            var start = (int)Math.Min(offset, content.Length);
            var count = (int)Math.Min(length ?? long.MaxValue, content.Length - start);
            Stream stream = new MemoryStream(content, start, count, writable: false);
            return Task.FromResult(stream);
        }
    }

    public Uri GetItemUrl(ItemRef item) =>
        new($"memory://{item.Container}/{string.Join('/', item.Key.Split('/').Select(Uri.EscapeDataString))}");

    public Task<Uri> CreateShareUrlAsync(ItemRef item, TimeSpan expiresIn, SharePermissions permissions = SharePermissions.Read, CancellationToken cancellationToken = default)
    {
        var expires = DateTimeOffset.UtcNow.Add(expiresIn).ToUnixTimeSeconds();
        return Task.FromResult(new Uri($"memory://{item.Container}/{Uri.EscapeDataString(item.Key)}?expires={expires}"));
    }

    public TFeature? GetFeature<TFeature>()
        where TFeature : class => this as TFeature;

    /// <summary>Adiciona um objeto fictício só com tamanho declarado (não aloca o conteúdo).</summary>
    public void Seed(string container, string key, long size, DateTimeOffset lastModified, string storageClass = "STANDARD")
    {
        lock (_gate)
        {
            if (!_buckets.TryGetValue(container, out var bucket))
            {
                bucket = new Bucket(new StorageContainer(container, lastModified, "local"));
                _buckets.Add(container, bucket);
            }

            bucket.Objects[key] = new StoredObject(null, size, lastModified, $"\"{key.GetHashCode(StringComparison.Ordinal):x8}\"", storageClass, new ItemMetadata());
        }
    }

    internal void Put(ItemRef target, byte[] content, ItemMetadata metadata, string? storageClass = null, string? encryption = null)
    {
        lock (_gate)
        {
            Replace(GetBucket(target.Container), target.Key, new StoredObject(
                content,
                content.Length,
                DateTimeOffset.UtcNow,
#pragma warning disable CA5351 // ETag igual ao do S3 (MD5 do conteúdo); não é uso criptográfico
                $"\"{Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(content))}\"",
#pragma warning restore CA5351
                storageClass ?? "STANDARD",
                metadata) { Encryption = encryption });
        }
    }

    private static IEnumerable<StorageItem> Enumerate(Bucket bucket, string container, string prefix, bool recursive, bool includeMarkers)
    {
        string? lastFolder = null;
        foreach (var (key, obj) in bucket.Objects.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)))
        {
            if (key == prefix)
            {
                continue; // marcador da própria pasta
            }

            var rest = key[prefix.Length..];
            var slash = rest.IndexOf(StoragePath.Delimiter, StringComparison.Ordinal);
            if (!recursive && slash >= 0)
            {
                var folder = prefix + rest[..(slash + 1)];
                if (folder != lastFolder)
                {
                    lastFolder = folder;
                    yield return StorageItem.Folder(container, folder);
                }

                continue;
            }

            if (recursive && StoragePath.IsFolderKey(key))
            {
                if (includeMarkers)
                {
                    yield return StorageItem.Folder(container, key);
                }

                continue;
            }

            yield return new StorageItem(container, key, StorageItemKind.File, obj.Size, obj.LastModified, obj.ETag, obj.StorageClass);
        }
    }

    private Bucket GetBucket(string name) =>
        _buckets.TryGetValue(name, out var bucket)
            ? bucket
            : throw new StorageNotFoundException($"Container '{name}' não encontrado.");

    private StoredObject GetObject(ItemRef item) =>
        GetBucket(item.Container).Objects.TryGetValue(item.Key, out var obj)
            ? obj
            : throw new StorageNotFoundException($"Item '{item}' não encontrado.");

    private sealed record Bucket(StorageContainer Info)
    {
        public SortedDictionary<string, StoredObject> Objects { get; } = new(StringComparer.Ordinal);

        public bool Versioned { get; set; }

        /// <summary>Histórico por chave, do mais antigo ao mais novo (null = marcador de exclusão).</summary>
        public Dictionary<string, List<(string VersionId, DateTimeOffset Modified, StoredObject? Object)>> Versions { get; } = new(StringComparer.Ordinal);
    }

    private sealed record StoredObject(
        byte[]? Content,
        long Size,
        DateTimeOffset LastModified,
        string ETag,
        string StorageClass,
        ItemMetadata Metadata)
    {
        public string VersionId { get; init; } = NullVersion;

        public IReadOnlyDictionary<string, string>? Tags { get; init; }

        public string? Encryption { get; init; }

        /// <summary>Restauração do Glacier pedida (cabeçalho x-amz-restore).</summary>
        public string? Restore { get; init; }
    }

    private sealed class InMemoryUploadSession(InMemoryStorageProvider owner, ItemRef target, UploadOptions options, DateTimeOffset initiated) : IUploadSession
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte[]> _parts = new();
        private bool _finished;

        public ItemRef Target => target;

        public string SessionId { get; } = Guid.NewGuid().ToString("N");

        public DateTimeOffset Initiated => initiated;

        public long MinPartSize => 1;

        public int MaxParts => 10_000;

        public IReadOnlyCollection<int> CompletedParts => [.. _parts.Keys.Order()];

        public InMemoryUploadSession Reopen()
        {
            _finished = false;
            return this;
        }

        public async Task UploadPartAsync(int partNumber, Stream content, long length, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(content);
            owner.OnUploadPart?.Invoke(target, partNumber);
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (buffer.Length != length)
            {
                throw new StorageException($"Parte {partNumber}: esperado {length} bytes, recebido {buffer.Length}.");
            }

            _parts[partNumber] = buffer.ToArray();
        }

        public Task CompleteAsync(CancellationToken cancellationToken = default)
        {
            var content = _parts.OrderBy(p => p.Key).SelectMany(p => p.Value).ToArray();
            owner.Put(target, content, MetadataOf(options), options.StorageClass, options.Encryption);
            owner._sessions.TryRemove(SessionId, out _);
            _finished = true;
            return Task.CompletedTask;
        }

        public Task AbortAsync(CancellationToken cancellationToken = default)
        {
            _parts.Clear();
            owner._sessions.TryRemove(SessionId, out _);
            _finished = true;
            return Task.CompletedTask;
        }

        public void Detach() => _finished = true;

        public ValueTask DisposeAsync() => _finished ? ValueTask.CompletedTask : new ValueTask(AbortAsync());
    }
}
