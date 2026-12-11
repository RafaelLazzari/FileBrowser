using System.Runtime.CompilerServices;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Providers.InMemory;

/// <summary>Recursos opcionais simulados (tags, classes, Glacier, versões, ACL, criptografia, configuração do container).</summary>
public sealed partial class InMemoryStorageProvider :
    ITaggingFeature, IStorageTierFeature, IVersioningFeature, IAccessControlFeature, IEncryptionFeature, IContainerConfigurationFeature
{
    private const string NullVersion = "null";

    /// <summary>Ativa o versionamento do container (simula a configuração feita fora do app).</summary>
    public void EnableVersioning(string container)
    {
        lock (_gate)
        {
            GetBucket(container).Versioned = true;
        }
    }

    /// <summary>Política simulada (exibida na configuração do container).</summary>
    public string? ContainerPolicy { get; set; }

    private static ItemMetadata MetadataOf(UploadOptions options) =>
        new(options.ContentType, options.CacheControl, options.ContentDisposition, UserMetadata: options.UserMetadata);

    private static Dictionary<string, string> HeadersOf(StoredObject obj)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                headers[name] = value;
            }
        }

        Add("Content-Type", obj.Metadata.ContentType);
        Add("Cache-Control", obj.Metadata.CacheControl);
        Add("Content-Disposition", obj.Metadata.ContentDisposition);
        Add("Content-Encoding", obj.Metadata.ContentEncoding);
        Add("x-amz-server-side-encryption", obj.Encryption);
        Add("x-amz-restore", obj.Restore);
        Add("x-amz-version-id", obj.VersionId == NullVersion ? null : obj.VersionId);
        return headers;
    }

    /// <summary>Troca (ou remove, com null) o objeto atual, registrando a versão quando o container é versionado.</summary>
    private static void Replace(Bucket bucket, string key, StoredObject? value)
    {
        if (!bucket.Versioned)
        {
            if (value is null)
            {
                bucket.Objects.Remove(key);
            }
            else
            {
                bucket.Objects[key] = value;
            }

            return;
        }

        if (!bucket.Versions.TryGetValue(key, out var history))
        {
            history = [];
            bucket.Versions[key] = history;
            if (bucket.Objects.TryGetValue(key, out var existing))
            {
                history.Add((existing.VersionId, existing.LastModified, existing)); // objeto anterior ao versionamento ("null")
            }
        }

        var versionId = Guid.NewGuid().ToString("N");
        if (value is null)
        {
            history.Add((versionId, DateTimeOffset.UtcNow, null));
            bucket.Objects.Remove(key);
        }
        else
        {
            value = value with { VersionId = versionId };
            history.Add((versionId, value.LastModified, value));
            bucket.Objects[key] = value;
        }
    }

    // ------------------------------------------------------------------ tags

    public Task<IReadOnlyDictionary<string, string>> GetTagsAsync(ItemRef item, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(GetObject(item).Tags ?? new Dictionary<string, string>());
        }
    }

    public Task SetTagsAsync(ItemRef item, IReadOnlyDictionary<string, string> tags, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);
        if (tags.Count > 10)
        {
            throw new StorageException("O S3 aceita no máximo 10 tags por objeto.");
        }

        lock (_gate)
        {
            var bucket = GetBucket(item.Container);
            bucket.Objects[item.Key] = GetObject(item) with { Tags = new Dictionary<string, string>(tags) };
        }

        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ classes / restauração

    public IReadOnlyList<string> AvailableTiers { get; } = ["STANDARD", "STANDARD_IA", "GLACIER_IR", "GLACIER", "DEEP_ARCHIVE"];

    public Task SetTierAsync(ItemRef item, string tier, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var obj = GetObject(item);
            if (obj.StorageClass is "GLACIER" or "DEEP_ARCHIVE" && obj.Restore?.Contains("ongoing-request=\"false\"", StringComparison.Ordinal) != true)
            {
                throw new StorageException("InvalidObjectState: restaure o objeto do Glacier antes de mudar a classe.");
            }

            Replace(GetBucket(item.Container), item.Key, obj with { StorageClass = tier, LastModified = DateTimeOffset.UtcNow, Restore = null });
        }

        return Task.CompletedTask;
    }

    /// <summary>Simulação: a restauração fica "em andamento" (como no S3 real, leva horas).</summary>
    public Task RequestRestoreAsync(ItemRef item, int days, string priority, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var obj = GetObject(item);
            if (obj.StorageClass is not ("GLACIER" or "DEEP_ARCHIVE"))
            {
                throw new StorageException("InvalidObjectState: só objetos em GLACIER ou DEEP_ARCHIVE precisam ser restaurados.");
            }

            if (obj.Restore?.Contains("ongoing-request=\"true\"", StringComparison.Ordinal) == true)
            {
                throw new StorageConflictException("RestoreAlreadyInProgress: a restauração já foi pedida.");
            }

            GetBucket(item.Container).Objects[item.Key] = obj with { Restore = "ongoing-request=\"true\"" };
        }

        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ versões

    public Task<bool?> GetVersioningEnabledAsync(string container, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult<bool?>(GetBucket(container).Versioned);
        }
    }

    public Task SetVersioningEnabledAsync(string container, bool enabled, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("O FileBrowser não altera a configuração dos containers.");

    public async IAsyncEnumerable<ItemVersion> ListVersionsAsync(ItemRef item, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        List<ItemVersion> result;
        lock (_gate)
        {
            var bucket = GetBucket(item.Container);
            if (bucket.Versions.TryGetValue(item.Key, out var history))
            {
                result = history
                    .Select((v, i) => new ItemVersion(item, v.VersionId, i == history.Count - 1, v.Object is null, v.Object?.Size, v.Modified))
                    .Reverse()
                    .ToList();
            }
            else
            {
                result = bucket.Objects.TryGetValue(item.Key, out var obj) ? [new ItemVersion(item, obj.VersionId, true, false, obj.Size, obj.LastModified)] : [];
            }
        }

        await Task.Yield();
        foreach (var version in result)
        {
            yield return version;
        }
    }

    public Task RestoreVersionAsync(ItemRef item, string versionId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var bucket = GetBucket(item.Container);
            var version = FindVersion(bucket, item, versionId);
            Replace(bucket, item.Key, version with { LastModified = DateTimeOffset.UtcNow });
        }

        return Task.CompletedTask;
    }

    public Task DeleteVersionAsync(ItemRef item, string versionId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var bucket = GetBucket(item.Container);
            if (!bucket.Versions.TryGetValue(item.Key, out var history))
            {
                if (bucket.Objects.TryGetValue(item.Key, out var obj) && obj.VersionId == versionId)
                {
                    bucket.Objects.Remove(item.Key);
                    return Task.CompletedTask;
                }

                throw new StorageNotFoundException($"Versão '{versionId}' não encontrada.");
            }

            var index = history.FindIndex(v => v.VersionId == versionId);
            if (index < 0)
            {
                throw new StorageNotFoundException($"Versão '{versionId}' não encontrada.");
            }

            history.RemoveAt(index);
            if (index == history.Count)
            {
                // Apagou a versão atual: a anterior (se não for marcador) volta a ser a atual.
                if (history.Count > 0 && history[^1].Object is { } previous)
                {
                    bucket.Objects[item.Key] = previous;
                }
                else
                {
                    bucket.Objects.Remove(item.Key);
                }
            }
        }

        return Task.CompletedTask;
    }

    public Task<Stream> OpenVersionReadAsync(ItemRef item, string versionId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var version = FindVersion(GetBucket(item.Container), item, versionId);
            return Task.FromResult<Stream>(new MemoryStream(version.Content ?? new byte[Math.Min(version.Size, 1024 * 1024)], writable: false));
        }
    }

    private static StoredObject FindVersion(Bucket bucket, ItemRef item, string versionId)
    {
        if (bucket.Versions.TryGetValue(item.Key, out var history))
        {
            var found = history.FirstOrDefault(v => v.VersionId == versionId);
            return found.VersionId is null
                ? throw new StorageNotFoundException($"Versão '{versionId}' não encontrada.")
                : found.Object ?? throw new StorageException("Esta versão é um marcador de exclusão e não tem conteúdo.");
        }

        return bucket.Objects.TryGetValue(item.Key, out var obj) && obj.VersionId == versionId
            ? obj
            : throw new StorageNotFoundException($"Versão '{versionId}' não encontrada.");
    }

    // ------------------------------------------------------------------ ACL, criptografia e configuração

    public Task<AccessControlInfo> GetAccessControlAsync(ItemRef item, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _ = GetObject(item);
        }

        return Task.FromResult(new AccessControlInfo("demo-owner", [new AccessGrant("demo-owner (proprietário)", "CanonicalUser", "FULL_CONTROL")]));
    }

    public IReadOnlyList<string> EncryptionOptions { get; } = ["AES256", "aws:kms"];

    public Task SetEncryptionAsync(ItemRef item, string algorithm, string? keyId = null, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Replace(GetBucket(item.Container), item.Key, GetObject(item) with { Encryption = algorithm, LastModified = DateTimeOffset.UtcNow });
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ContainerConfigSection>> GetConfigurationAsync(string container, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var bucket = GetBucket(container);
            IReadOnlyList<ContainerConfigSection> sections =
            [
                new("Região", bucket.Info.Region),
                new("Versionamento", bucket.Versioned ? "Ativado" : "Nunca ativado"),
                new("Criptografia padrão", "AES256"),
                new("Política do bucket", ContainerPolicy),
                new("CORS", null),
                new("Ciclo de vida", null, "Sem permissão (s3:GetLifecycleConfiguration)."),
            ];
            return Task.FromResult(sections);
        }
    }
}
