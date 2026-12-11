using FileBrowser.Core.Models;

namespace FileBrowser.Core.Abstractions;

/// <summary>Upload em partes iniciado e nunca concluído nem abortado (ocupa espaço e é cobrado no S3).</summary>
public sealed record IncompleteUpload(ItemRef Item, string SessionId, DateTimeOffset? Initiated);

/// <summary>Lista e descarta uploads em partes incompletos de um container.</summary>
public interface IIncompleteUploadsFeature
{
    Task<IReadOnlyList<IncompleteUpload>> ListIncompleteUploadsAsync(string container, CancellationToken cancellationToken = default);

    Task AbortIncompleteUploadAsync(IncompleteUpload upload, CancellationToken cancellationToken = default);
}

// Recursos opcionais. Assinaturas iniciais, desenhadas para caber em S3 e Azure; serão detalhadas nas Fases 3 e 4.

/// <summary>S3: object versioning + delete markers. Azure: blob versioning + soft delete.</summary>
public interface IVersioningFeature
{
    Task<bool?> GetVersioningEnabledAsync(string container, CancellationToken cancellationToken = default);

    Task SetVersioningEnabledAsync(string container, bool enabled, CancellationToken cancellationToken = default);

    IAsyncEnumerable<ItemVersion> ListVersionsAsync(ItemRef item, CancellationToken cancellationToken = default);

    /// <summary>Torna a versão indicada a versão atual (cópia da versão sobre o item).</summary>
    Task RestoreVersionAsync(ItemRef item, string versionId, CancellationToken cancellationToken = default);

    /// <summary>Apaga uma versão em definitivo (não há lixeira).</summary>
    Task DeleteVersionAsync(ItemRef item, string versionId, CancellationToken cancellationToken = default);

    /// <summary>Lê o conteúdo de uma versão específica (para baixar uma versão antiga).</summary>
    Task<Stream> OpenVersionReadAsync(ItemRef item, string versionId, CancellationToken cancellationToken = default);
}

public sealed record ItemVersion(
    ItemRef Item,
    string VersionId,
    bool IsLatest,
    bool IsDeleteMarker,
    long? Size,
    DateTimeOffset? LastModified);

/// <summary>S3: object tagging. Azure: blob index tags.</summary>
public interface ITaggingFeature
{
    Task<IReadOnlyDictionary<string, string>> GetTagsAsync(ItemRef item, CancellationToken cancellationToken = default);

    Task SetTagsAsync(ItemRef item, IReadOnlyDictionary<string, string> tags, CancellationToken cancellationToken = default);
}

/// <summary>S3: storage class + RestoreObject (Glacier). Azure: access tier + rehydrate.</summary>
public interface IStorageTierFeature
{
    /// <summary>Classes/tiers disponíveis (ex.: STANDARD, GLACIER... ou Hot, Cool, Cold, Archive).</summary>
    IReadOnlyList<string> AvailableTiers { get; }

    Task SetTierAsync(ItemRef item, string tier, CancellationToken cancellationToken = default);

    /// <summary>Pede a restauração de um item arquivado. <paramref name="priority"/>: Expedited/Standard/Bulk ou Standard/High.</summary>
    Task RequestRestoreAsync(ItemRef item, int days, string priority, CancellationToken cancellationToken = default);
}

// ---------------------------------------------------------------- Fase 3

/// <summary>Um direito concedido na ACL. <c>GranteeType</c>: CanonicalUser, Group, Email…; <c>Permission</c>: READ, WRITE, FULL_CONTROL…</summary>
public sealed record AccessGrant(string Grantee, string GranteeType, string Permission);

/// <param name="Note">Observação para o usuário (ex.: "ACLs desativadas no bucket — o acesso é controlado pela política").</param>
public sealed record AccessControlInfo(string? Owner, IReadOnlyList<AccessGrant> Grants, string? Note = null);

/// <summary>Consulta (somente leitura) de quem tem acesso a um item. S3: ACL do objeto. Azure: nível de acesso público do container.</summary>
public interface IAccessControlFeature
{
    Task<AccessControlInfo> GetAccessControlAsync(ItemRef item, CancellationToken cancellationToken = default);
}

/// <summary>Troca a criptografia no servidor de um item existente (S3: cópia sobre si mesmo com SSE).</summary>
public interface IEncryptionFeature
{
    /// <summary>Opções aceitas em <see cref="SetEncryptionAsync"/> (ex.: "AES256", "aws:kms").</summary>
    IReadOnlyList<string> EncryptionOptions { get; }

    Task SetEncryptionAsync(ItemRef item, string algorithm, string? keyId = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Um aspecto da configuração do container (política, CORS, ciclo de vida…). <paramref name="Value"/> null = não configurado;
/// <paramref name="Error"/> preenchido quando a leitura falhou (ex.: sem permissão).
/// </summary>
public sealed record ContainerConfigSection(string Name, string? Value, string? Error = null);

/// <summary>
/// Configuração do container, somente leitura: o app não administra buckets (não cria, não exclui, não altera política).
/// </summary>
public interface IContainerConfigurationFeature
{
    Task<IReadOnlyList<ContainerConfigSection>> GetConfigurationAsync(string container, CancellationToken cancellationToken = default);
}
