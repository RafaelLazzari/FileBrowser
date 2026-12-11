using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Providers.S3;

/// <summary>Implementação de <see cref="IStorageProvider"/> para Amazon S3 e armazenamentos S3-compatíveis.</summary>
public sealed partial class S3StorageProvider(IAmazonS3 client, ProviderKind kind = ProviderKind.AmazonS3) : IStorageProvider, IIncompleteUploadsFeature
{
    private const int MaxDeleteBatch = 1000;

    public ProviderKind Kind => kind;

    public ProviderCapabilities Capabilities =>
        ProviderCapabilities.ServerSideCopy | ProviderCapabilities.ShareUrls | ProviderCapabilities.Versioning | ProviderCapabilities.ObjectTags
        | ProviderCapabilities.StorageTiers | ProviderCapabilities.ArchiveRestore | ProviderCapabilities.Acl | ProviderCapabilities.ContainerPolicy
        | ProviderCapabilities.Lifecycle | ProviderCapabilities.Cors | ProviderCapabilities.ServerSideEncryption;

    public async Task<IReadOnlyList<StorageContainer>> ListContainersAsync(CancellationToken cancellationToken = default)
    {
        var response = await Translate(() => client.ListBucketsAsync(cancellationToken)).ConfigureAwait(false);
        return (response.Buckets ?? [])
            .Select(b => new StorageContainer(b.BucketName, ToOffset(b.CreationDate), b.BucketRegion))
            .ToList();
    }

    public Task CreateContainerAsync(string name, CancellationToken cancellationToken = default) =>
        Translate(() => client.PutBucketAsync(new PutBucketRequest { BucketName = name, UseClientRegion = true }, cancellationToken));

    public Task DeleteContainerAsync(string name, CancellationToken cancellationToken = default) =>
        Translate(() => client.DeleteBucketAsync(name, cancellationToken));

    public async IAsyncEnumerable<IReadOnlyList<StorageItem>> ListAsync(
        string container,
        string prefix,
        ListOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        options ??= ListOptions.Default;
        var request = new ListObjectsV2Request
        {
            BucketName = container,
            Prefix = prefix,
            Delimiter = options.Recursive ? null : StoragePath.Delimiter.ToString(),
            MaxKeys = Math.Clamp(options.PageSize, 1, 1000),
        };

        while (true)
        {
            var response = await Translate(() => client.ListObjectsV2Async(request, cancellationToken)).ConfigureAwait(false);
            var page = new List<StorageItem>();

            foreach (var commonPrefix in response.CommonPrefixes ?? [])
            {
                page.Add(StorageItem.Folder(container, commonPrefix));
            }

            foreach (var obj in response.S3Objects ?? [])
            {
                // O marcador da própria pasta ("prefixo/") e marcadores no modo recursivo não são arquivos.
                if (obj.Key == prefix)
                {
                    continue;
                }

                if (options.Recursive && StoragePath.IsFolderKey(obj.Key))
                {
                    if (options.IncludeFolderMarkers)
                    {
                        page.Add(StorageItem.Folder(container, obj.Key));
                    }

                    continue;
                }

                page.Add(new StorageItem(
                    container,
                    obj.Key,
                    StorageItemKind.File,
                    obj.Size,
                    ToOffset(obj.LastModified),
                    obj.ETag,
                    obj.StorageClass?.Value));
            }

            // CommonPrefixes e Contents vêm em listas separadas; reordenar mantém a ordem lexicográfica do contrato.
            page.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
            if (page.Count > 0)
            {
                yield return page;
            }

            if (response.IsTruncated != true)
            {
                yield break;
            }

            request.ContinuationToken = response.NextContinuationToken;
        }
    }

    public async Task<ItemProperties> GetPropertiesAsync(ItemRef item, CancellationToken cancellationToken = default)
    {
        var response = await Translate(() => client.GetObjectMetadataAsync(item.Container, item.Key, cancellationToken)).ConfigureAwait(false);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in response.Headers.Keys)
        {
            headers[key] = response.Headers[key];
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in response.Metadata.Keys)
        {
            metadata[StripMetaPrefix(key)] = response.Metadata[key];
        }

        return new ItemProperties(
            item,
            response.ContentLength,
            ToOffset(response.LastModified),
            response.ETag,
            response.Headers.ContentType,
            response.StorageClass?.Value ?? "STANDARD",
            headers,
            metadata,
            response.VersionId);
    }

    public Task CreateFolderAsync(ItemRef folder, CancellationToken cancellationToken = default) =>
        Translate(() => client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = folder.Container,
                Key = StoragePath.EnsureFolder(folder.Key),
                InputStream = new MemoryStream([]),
            },
            cancellationToken));

    public Task SetMetadataAsync(ItemRef item, ItemMetadata metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        // No S3 metadados são imutáveis: a alteração é uma cópia do objeto sobre ele mesmo com REPLACE
        // (CopyInPlaceAsync mantém classe de armazenamento e criptografia).
        return CopyInPlaceAsync(
            item,
            (request, _) =>
            {
                request.ContentType = metadata.ContentType;
                request.Headers.CacheControl = metadata.CacheControl;
                request.Headers.ContentDisposition = metadata.ContentDisposition;
                request.Headers.ContentEncoding = metadata.ContentEncoding;
                foreach (var (key, value) in metadata.UserMetadata ?? new Dictionary<string, string>())
                {
                    request.Metadata.Add(key, value);
                }
            },
            keepMetadata: false,
            cancellationToken);
    }

    public async Task DeleteAsync(string container, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);

        var batch = new List<KeyVersion>(MaxDeleteBatch);
        foreach (var key in keys)
        {
            if (StoragePath.IsFolderKey(key))
            {
                await foreach (var page in ListAsync(container, key, new ListOptions { Recursive = true }, cancellationToken).ConfigureAwait(false))
                {
                    foreach (var child in page)
                    {
                        await AddAsync(child.Key).ConfigureAwait(false);
                    }
                }
            }

            await AddAsync(key).ConfigureAwait(false); // arquivo, ou marcador da pasta se existir
        }

        await FlushAsync().ConfigureAwait(false);

        async Task AddAsync(string key)
        {
            batch.Add(new KeyVersion { Key = key });
            if (batch.Count == MaxDeleteBatch)
            {
                await FlushAsync().ConfigureAwait(false);
            }
        }

        async Task FlushAsync()
        {
            if (batch.Count == 0)
            {
                return;
            }

            var request = new DeleteObjectsRequest { BucketName = container, Objects = [.. batch], Quiet = true };
            batch.Clear();
            await Translate(() => client.DeleteObjectsAsync(request, cancellationToken)).ConfigureAwait(false);
        }
    }

    public async Task CopyAsync(ItemRef source, ItemRef target, CopyOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options is { Overwrite: false } && await ExistsAsync(target, cancellationToken).ConfigureAwait(false))
        {
            throw new StorageConflictException($"'{target}' já existe.");
        }

        // Fase 2: objetos > 5 GB precisam de UploadPartCopy (cópia multipart server-side).
        await Translate(() => client.CopyObjectAsync(source.Container, source.Key, target.Container, target.Key, cancellationToken)).ConfigureAwait(false);
    }

    public async Task<IUploadSession> BeginUploadAsync(ItemRef target, UploadOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new UploadOptions();
        var request = new InitiateMultipartUploadRequest
        {
            BucketName = target.Container,
            Key = target.Key,
            ContentType = options.ContentType,
            StorageClass = options.StorageClass is null ? null : S3StorageClass.FindValue(options.StorageClass),
            ServerSideEncryptionMethod = ToEncryptionMethod(options.Encryption),
            ServerSideEncryptionKeyManagementServiceKeyId = options.EncryptionKeyId,
        };
        request.Headers.CacheControl = options.CacheControl;
        request.Headers.ContentDisposition = options.ContentDisposition;
        foreach (var (key, value) in options.UserMetadata ?? new Dictionary<string, string>())
        {
            request.Metadata.Add(key, value);
        }

        var response = await Translate(() => client.InitiateMultipartUploadAsync(request, cancellationToken)).ConfigureAwait(false);
        return new S3UploadSession(client, target, response.UploadId);
    }

    public async Task<Stream> OpenReadAsync(ItemRef item, long offset = 0, long? length = null, CancellationToken cancellationToken = default)
    {
        var request = new GetObjectRequest { BucketName = item.Container, Key = item.Key };
        if (offset > 0 || length is not null)
        {
            request.ByteRange = new ByteRange(offset, length is null ? long.MaxValue : offset + length.Value - 1);
        }

        var response = await Translate(() => client.GetObjectAsync(request, cancellationToken)).ConfigureAwait(false);
        return response.ResponseStream;
    }

    public Uri GetItemUrl(ItemRef item)
    {
        var key = string.Join('/', item.Key.Split('/').Select(Uri.EscapeDataString));
        if (!string.IsNullOrEmpty(client.Config.ServiceURL))
        {
            return new Uri($"{client.Config.ServiceURL.TrimEnd('/')}/{item.Container}/{key}"); // path-style
        }

        var region = client.Config.RegionEndpoint?.SystemName ?? "us-east-1";
        return new Uri($"https://{item.Container}.s3.{region}.amazonaws.com/{key}");
    }

    public async Task<Uri> CreateShareUrlAsync(ItemRef item, TimeSpan expiresIn, SharePermissions permissions = SharePermissions.Read, CancellationToken cancellationToken = default)
    {
        var request = new GetPreSignedUrlRequest
        {
            BucketName = item.Container,
            Key = item.Key,
            Expires = DateTime.UtcNow.Add(expiresIn),
            Verb = permissions.HasFlag(SharePermissions.Write) ? HttpVerb.PUT : HttpVerb.GET,
        };
        if (client.Config.ServiceURL?.StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true)
        {
            request.Protocol = Protocol.HTTP;
        }

        var url = await client.GetPreSignedURLAsync(request).ConfigureAwait(false);
        return new Uri(url);
    }

    public TFeature? GetFeature<TFeature>()
        where TFeature : class => this as TFeature;

    public async Task UploadAsync(ItemRef target, Stream content, long length, UploadOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new UploadOptions();
        var request = new PutObjectRequest
        {
            BucketName = target.Container,
            Key = target.Key,
            InputStream = content,
            AutoCloseStream = false,
            ContentType = options.ContentType,
            StorageClass = options.StorageClass is null ? null : S3StorageClass.FindValue(options.StorageClass),
            ServerSideEncryptionMethod = ToEncryptionMethod(options.Encryption),
            ServerSideEncryptionKeyManagementServiceKeyId = options.EncryptionKeyId,
        };
        request.Headers.ContentLength = length;
        request.Headers.CacheControl = options.CacheControl;
        request.Headers.ContentDisposition = options.ContentDisposition;
        foreach (var (key, value) in options.UserMetadata ?? new Dictionary<string, string>())
        {
            request.Metadata.Add(key, value);
        }

        await Translate(() => client.PutObjectAsync(request, cancellationToken)).ConfigureAwait(false);
    }

    public async Task<IUploadSession> ResumeUploadAsync(ItemRef target, string sessionId, CancellationToken cancellationToken = default)
    {
        var session = new S3UploadSession(client, target, sessionId);
        var request = new ListPartsRequest { BucketName = target.Container, Key = target.Key, UploadId = sessionId };
        while (true)
        {
            // Upload abortado ou concluído responde NoSuchUpload (404) → StorageNotFoundException.
            var response = await Translate(() => client.ListPartsAsync(request, cancellationToken)).ConfigureAwait(false);
            foreach (var part in response.Parts ?? [])
            {
                session.AddExistingPart(part.PartNumber ?? 0, part.ETag);
            }

            if (response.IsTruncated != true)
            {
                return session;
            }

            request.PartNumberMarker = response.NextPartNumberMarker?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    public async Task<IReadOnlyList<IncompleteUpload>> ListIncompleteUploadsAsync(string container, CancellationToken cancellationToken = default)
    {
        var result = new List<IncompleteUpload>();
        var request = new ListMultipartUploadsRequest { BucketName = container };
        while (true)
        {
            var response = await Translate(() => client.ListMultipartUploadsAsync(request, cancellationToken)).ConfigureAwait(false);
            result.AddRange((response.MultipartUploads ?? []).Select(u =>
                new IncompleteUpload(new ItemRef(container, u.Key), u.UploadId, ToOffset(u.Initiated))));
            if (response.IsTruncated != true)
            {
                return result;
            }

            request.KeyMarker = response.NextKeyMarker;
            request.UploadIdMarker = response.NextUploadIdMarker;
        }
    }

    public Task AbortIncompleteUploadAsync(IncompleteUpload upload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        return Translate(() => client.AbortMultipartUploadAsync(upload.Item.Container, upload.Item.Key, upload.SessionId, cancellationToken));
    }

    private async Task<bool> ExistsAsync(ItemRef item, CancellationToken cancellationToken)
    {
        try
        {
            await GetPropertiesAsync(item, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (StorageNotFoundException)
        {
            return false;
        }
    }

    private static string StripMetaPrefix(string key) =>
        key.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase) ? key["x-amz-meta-".Length..] : key;

    private static DateTimeOffset? ToOffset(DateTime? value) =>
        value is null ? null : new DateTimeOffset(DateTime.SpecifyKind(value.Value.ToUniversalTime(), DateTimeKind.Utc));

    internal static string? DescribeCredentialError(string? errorCode) => errorCode switch
    {
        "InvalidAccessKeyId" => "O Access Key ID não existe ou foi desativado.",
        "SignatureDoesNotMatch" => "O Secret Access Key não confere com o Access Key ID.",
        "ExpiredToken" or "TokenRefreshRequired" => "A credencial temporária expirou.",
        "InvalidToken" => "O token de sessão é inválido.",
        "RequestTimeTooSkewed" => "O relógio deste computador está muito diferente do horário da AWS.",
        _ => null,
    };

    internal static async Task<T> Translate<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new StorageNotFoundException(ex.Message, ex);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.Forbidden && DescribeCredentialError(ex.ErrorCode) is { } problem)
        {
            // 403 também é usado para credencial inválida: isso não é falta de permissão.
            throw new StorageException($"{problem} ({ex.ErrorCode}: {ex.Message})", ex);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            // A AWS aceitou e identificou a credencial, mas a política não permite a operação.
            throw new StorageAccessDeniedException($"{ex.ErrorCode}: {ex.Message}", ex);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            throw new StorageConflictException(ex.Message, ex);
        }
        catch (AmazonServiceException ex)
        {
            throw new StorageException($"{ex.ErrorCode}: {ex.Message}", ex);
        }
        catch (AmazonClientException ex)
        {
            // Credenciais ausentes/inválidas no cliente, perfil não encontrado, falha de assinatura...
            throw new StorageException(ex.Message, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new StorageException($"Falha de rede: {ex.Message}", ex);
        }
    }

    private sealed class S3UploadSession(IAmazonS3 client, ItemRef target, string uploadId) : IUploadSession
    {
        private readonly ConcurrentDictionary<int, string> _etags = new();
        private bool _finished;

        public ItemRef Target => target;

        public string SessionId => uploadId;

        public long MinPartSize => 5L * 1024 * 1024;

        public int MaxParts => 10_000;

        public IReadOnlyCollection<int> CompletedParts => [.. _etags.Keys.Order()];

        internal void AddExistingPart(int partNumber, string etag) => _etags[partNumber] = etag;

        public void Detach() => _finished = true;

        public async Task UploadPartAsync(int partNumber, Stream content, long length, CancellationToken cancellationToken = default)
        {
            var response = await Translate(() => client.UploadPartAsync(
                new UploadPartRequest
                {
                    BucketName = target.Container,
                    Key = target.Key,
                    UploadId = uploadId,
                    PartNumber = partNumber,
                    PartSize = length,
                    InputStream = content,
                },
                cancellationToken)).ConfigureAwait(false);
            _etags[partNumber] = response.ETag;
        }

        public async Task CompleteAsync(CancellationToken cancellationToken = default)
        {
            var request = new CompleteMultipartUploadRequest
            {
                BucketName = target.Container,
                Key = target.Key,
                UploadId = uploadId,
                PartETags = _etags.OrderBy(p => p.Key).Select(p => new PartETag { PartNumber = p.Key, ETag = p.Value }).ToList(),
            };
            await Translate(() => client.CompleteMultipartUploadAsync(request, cancellationToken)).ConfigureAwait(false);
            _finished = true;
        }

        public async Task AbortAsync(CancellationToken cancellationToken = default)
        {
            await Translate(() => client.AbortMultipartUploadAsync(target.Container, target.Key, uploadId, cancellationToken)).ConfigureAwait(false);
            _finished = true;
        }

        /// <summary>Sessão descartada sem Complete/Abort é abortada para não deixar partes cobradas no bucket.</summary>
        public async ValueTask DisposeAsync()
        {
            if (!_finished)
            {
                await AbortAsync().ConfigureAwait(false);
            }
        }
    }
}
