namespace FileBrowser.Core.Models;

/// <summary>Tipo de provedor de armazenamento.</summary>
public enum ProviderKind
{
    InMemory,
    AmazonS3,
    S3Compatible,
    AzureBlob,
}

/// <summary>
/// Recursos opcionais. A UI usa estas flags para mostrar, esconder ou desabilitar funcionalidades.
/// Ver o mapeamento S3 × Azure em docs/02-plano-desenvolvimento.md (seção 2.4).
/// </summary>
[Flags]
public enum ProviderCapabilities
{
    None = 0,
    ServerSideCopy = 1 << 0,
    ShareUrls = 1 << 1,
    Versioning = 1 << 2,
    ObjectTags = 1 << 3,
    StorageTiers = 1 << 4,
    ArchiveRestore = 1 << 5,
    Acl = 1 << 6,
    ContainerPolicy = 1 << 7,
    Lifecycle = 1 << 8,
    Cors = 1 << 9,
    ServerSideEncryption = 1 << 10,

    /// <summary>Pastas são entidades reais (Azure ADLS Gen2 / HNS), não apenas prefixos.</summary>
    HierarchicalNamespace = 1 << 11,
}

/// <summary>Bucket (S3) ou container (Azure).</summary>
public sealed record StorageContainer(string Name, DateTimeOffset? CreatedOn = null, string? Region = null);

public enum StorageItemKind
{
    Folder,
    File,
}

/// <summary>Referência a um item: container + chave completa (pastas terminam com '/').</summary>
public readonly record struct ItemRef(string Container, string Key)
{
    public override string ToString() => $"{Container}/{Key}";
}

/// <summary>Item retornado pela listagem: pasta virtual (prefixo) ou arquivo.</summary>
public sealed record StorageItem(
    string Container,
    string Key,
    StorageItemKind Kind,
    long? Size = null,
    DateTimeOffset? LastModified = null,
    string? ETag = null,
    string? StorageClass = null)
{
    public bool IsFolder => Kind == StorageItemKind.Folder;

    public string Name => StoragePath.GetName(Key);

    public ItemRef Ref => new(Container, Key);

    public static StorageItem Folder(string container, string key) =>
        new(container, StoragePath.EnsureFolder(key), StorageItemKind.Folder);
}

public sealed record ListOptions
{
    /// <summary>Quando verdadeiro lista todas as chaves abaixo do prefixo (modo flat), sem pastas virtuais.</summary>
    public bool Recursive { get; init; }

    /// <summary>
    /// Só no modo recursivo: inclui também os marcadores de pasta (chaves terminadas em '/') como itens do tipo pasta.
    /// Usado por operações que precisam preservar pastas vazias (renomear, copiar pasta).
    /// </summary>
    public bool IncludeFolderMarkers { get; init; }

    /// <summary>Tamanho da página pedido ao provedor (S3 máx. 1000, Azure máx. 5000).</summary>
    public int PageSize { get; init; } = 1000;

    public static ListOptions Default { get; } = new();
}

public sealed record ItemProperties(
    ItemRef Item,
    long Size,
    DateTimeOffset? LastModified,
    string? ETag,
    string? ContentType,
    string? StorageClass,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyDictionary<string, string> Metadata,
    string? VersionId = null);

/// <summary>Cabeçalhos HTTP padronizados + metadados de usuário (x-amz-meta-* / x-ms-meta-*).</summary>
public sealed record ItemMetadata(
    string? ContentType = null,
    string? CacheControl = null,
    string? ContentDisposition = null,
    string? ContentEncoding = null,
    IReadOnlyDictionary<string, string>? UserMetadata = null);

/// <param name="Encryption">Criptografia no servidor: null (padrão do container), "AES256" (SSE-S3) ou "aws:kms" (SSE-KMS). Azure: escopo de criptografia.</param>
/// <param name="EncryptionKeyId">Chave KMS (ARN/alias) quando <paramref name="Encryption"/> é "aws:kms".</param>
public sealed record UploadOptions(
    string? ContentType = null,
    IReadOnlyDictionary<string, string>? UserMetadata = null,
    string? StorageClass = null,
    string? CacheControl = null,
    string? ContentDisposition = null,
    string? Encryption = null,
    string? EncryptionKeyId = null);

public sealed record CopyOptions(bool Overwrite = true);

[Flags]
public enum SharePermissions
{
    Read = 1,
    Write = 2,
}
