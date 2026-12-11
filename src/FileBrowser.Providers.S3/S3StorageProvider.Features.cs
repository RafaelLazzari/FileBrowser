using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Providers.S3;

/// <summary>Recursos opcionais do S3 (Fases 3 e 4): tags, classes, Glacier, versões, ACL, criptografia e configuração do bucket (só leitura).</summary>
public sealed partial class S3StorageProvider :
    ITaggingFeature, IStorageTierFeature, IVersioningFeature, IAccessControlFeature, IEncryptionFeature, IContainerConfigurationFeature
{
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    // ------------------------------------------------------------------ tags

    public async Task<IReadOnlyDictionary<string, string>> GetTagsAsync(ItemRef item, CancellationToken cancellationToken = default)
    {
        var response = await Translate(() => client.GetObjectTaggingAsync(new GetObjectTaggingRequest { BucketName = item.Container, Key = item.Key }, cancellationToken)).ConfigureAwait(false);
        return (response.Tagging ?? []).ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);
    }

    public async Task SetTagsAsync(ItemRef item, IReadOnlyDictionary<string, string> tags, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);
        if (tags.Count == 0)
        {
            await Translate(() => client.DeleteObjectTaggingAsync(new DeleteObjectTaggingRequest { BucketName = item.Container, Key = item.Key }, cancellationToken)).ConfigureAwait(false);
            return;
        }

        await Translate(() => client.PutObjectTaggingAsync(
            new PutObjectTaggingRequest
            {
                BucketName = item.Container,
                Key = item.Key,
                Tagging = new Tagging { TagSet = tags.Select(t => new Tag { Key = t.Key, Value = t.Value }).ToList() },
            },
            cancellationToken)).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ classes de armazenamento / Glacier

    public IReadOnlyList<string> AvailableTiers { get; } =
        ["STANDARD", "INTELLIGENT_TIERING", "STANDARD_IA", "ONEZONE_IA", "GLACIER_IR", "GLACIER", "DEEP_ARCHIVE", "REDUCED_REDUNDANCY"];

    public Task SetTierAsync(ItemRef item, string tier, CancellationToken cancellationToken = default) =>
        CopyInPlaceAsync(item, (request, _) => request.StorageClass = S3StorageClass.FindValue(tier), keepMetadata: true, cancellationToken);

    /// <param name="priority">Expedited, Standard ou Bulk.</param>
    public Task RequestRestoreAsync(ItemRef item, int days, string priority, CancellationToken cancellationToken = default) =>
        Translate(() => client.RestoreObjectAsync(
            new RestoreObjectRequest
            {
                BucketName = item.Container,
                Key = item.Key,
                Days = days,
                Tier = GlacierJobTier.FindValue(priority),
            },
            cancellationToken));

    // ------------------------------------------------------------------ versões

    public async Task<bool?> GetVersioningEnabledAsync(string container, CancellationToken cancellationToken = default)
    {
        var response = await Translate(() => client.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = container }, cancellationToken)).ConfigureAwait(false);
        return response.VersioningConfig?.Status == VersionStatus.Enabled;
    }

    /// <summary>O app não altera a configuração de buckets.</summary>
    public Task SetVersioningEnabledAsync(string container, bool enabled, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("O FileBrowser não altera a configuração dos buckets. Ative o versionamento pelo console da AWS.");

    public async IAsyncEnumerable<ItemVersion> ListVersionsAsync(ItemRef item, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = new ListVersionsRequest { BucketName = item.Container, Prefix = item.Key };
        while (true)
        {
            var response = await Translate(() => client.ListVersionsAsync(request, cancellationToken)).ConfigureAwait(false);
            foreach (var version in response.Versions ?? [])
            {
                if (version.Key == item.Key)
                {
                    yield return new ItemVersion(
                        item,
                        version.VersionId ?? "null",
                        version.IsLatest == true,
                        version.IsDeleteMarker == true,
                        version.IsDeleteMarker == true ? null : version.Size,
                        ToOffset(version.LastModified));
                }
            }

            // As versões chegam ordenadas por chave: passou da chave pedida, não há mais nada dela.
            if (response.IsTruncated != true || (response.Versions?.Count > 0 && string.CompareOrdinal(response.Versions[^1].Key, item.Key) > 0))
            {
                yield break;
            }

            request.KeyMarker = response.NextKeyMarker;
            request.VersionIdMarker = response.NextVersionIdMarker;
        }
    }

    public Task RestoreVersionAsync(ItemRef item, string versionId, CancellationToken cancellationToken = default) =>
        Translate(() => client.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = item.Container,
                SourceKey = item.Key,
                SourceVersionId = versionId,
                DestinationBucket = item.Container,
                DestinationKey = item.Key,
            },
            cancellationToken));

    public Task DeleteVersionAsync(ItemRef item, string versionId, CancellationToken cancellationToken = default) =>
        Translate(() => client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = item.Container, Key = item.Key, VersionId = versionId }, cancellationToken));

    public async Task<Stream> OpenVersionReadAsync(ItemRef item, string versionId, CancellationToken cancellationToken = default)
    {
        var response = await Translate(() => client.GetObjectAsync(new GetObjectRequest { BucketName = item.Container, Key = item.Key, VersionId = versionId }, cancellationToken)).ConfigureAwait(false);
        return response.ResponseStream;
    }

    // ------------------------------------------------------------------ ACL (somente leitura)

    public async Task<AccessControlInfo> GetAccessControlAsync(ItemRef item, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await client.GetObjectAclAsync(new GetObjectAclRequest { BucketName = item.Container, Key = item.Key }, cancellationToken).ConfigureAwait(false);
            var grants = (response.Grants ?? [])
                .Select(g => new AccessGrant(DescribeGrantee(g.Grantee), g.Grantee?.Type?.Value ?? "?", g.Permission?.Value ?? "?"))
                .ToList();
            var owner = response.Owner is null ? null : response.Owner.DisplayName ?? response.Owner.Id;
            var isPublic = grants.Any(g => g.Grantee.Contains("AllUsers", StringComparison.Ordinal));
            return new AccessControlInfo(owner, grants, isPublic ? "Atenção: o objeto pode ser lido publicamente (grupo AllUsers)." : null);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode == "AccessControlListNotSupported")
        {
            return new AccessControlInfo(null, [], "As ACLs estão desativadas neste bucket (Object Ownership = Bucket owner enforced). O acesso é definido pela política do bucket e pelo IAM.");
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.Forbidden && DescribeCredentialError(ex.ErrorCode) is null)
        {
            return new AccessControlInfo(null, [], $"Sem permissão para ler a ACL (s3:GetObjectAcl): {ex.Message}");
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new StorageNotFoundException(ex.Message, ex);
        }
        catch (AmazonServiceException ex)
        {
            throw new StorageException($"{ex.ErrorCode}: {ex.Message}", ex);
        }
    }

    private static string DescribeGrantee(S3Grantee? grantee) => grantee switch
    {
        null => "?",
        { URI: { Length: > 0 } uri } when uri.EndsWith("/AllUsers", StringComparison.Ordinal) => "Todos (AllUsers — público)",
        { URI: { Length: > 0 } uri } when uri.EndsWith("/AuthenticatedUsers", StringComparison.Ordinal) => "Qualquer conta AWS autenticada (AuthenticatedUsers)",
        { URI: { Length: > 0 } uri } when uri.EndsWith("/LogDelivery", StringComparison.Ordinal) => "Entrega de logs (LogDelivery)",
        { URI: { Length: > 0 } uri } => uri,
        { EmailAddress: { Length: > 0 } email } => email,
        _ => grantee.DisplayName is { Length: > 0 } name ? $"{name} ({grantee.CanonicalUser})" : grantee.CanonicalUser ?? "?",
    };

    // ------------------------------------------------------------------ criptografia

    public IReadOnlyList<string> EncryptionOptions { get; } = ["AES256", "aws:kms"];

    public Task SetEncryptionAsync(ItemRef item, string algorithm, string? keyId = null, CancellationToken cancellationToken = default) =>
        CopyInPlaceAsync(
            item,
            (request, _) =>
            {
                request.ServerSideEncryptionMethod = ToEncryptionMethod(algorithm);
                request.ServerSideEncryptionKeyManagementServiceKeyId = algorithm == "aws:kms" ? keyId : null;
            },
            keepMetadata: true,
            cancellationToken,
            keepEncryption: false);

    internal static ServerSideEncryptionMethod? ToEncryptionMethod(string? value) => value switch
    {
        null or "" => null,
        "AES256" => ServerSideEncryptionMethod.AES256,
        "aws:kms" => ServerSideEncryptionMethod.AWSKMS,
        "aws:kms:dsse" => ServerSideEncryptionMethod.AWSKMSDSSE,
        _ => throw new ArgumentException($"Criptografia desconhecida: {value}", nameof(value)),
    };

    /// <summary>
    /// Copia o objeto sobre ele mesmo (é assim que o S3 altera classe, criptografia e metadados). Mantém o que não é alterado:
    /// classe de armazenamento, criptografia, cabeçalhos e metadados (com <paramref name="keepMetadata"/>) e tags.
    /// </summary>
    private async Task CopyInPlaceAsync(
        ItemRef item,
        Action<CopyObjectRequest, GetObjectMetadataResponse> configure,
        bool keepMetadata,
        CancellationToken cancellationToken,
        bool keepEncryption = true)
    {
        var current = await Translate(() => client.GetObjectMetadataAsync(item.Container, item.Key, cancellationToken)).ConfigureAwait(false);
        if (current.ContentLength > 5L * 1024 * 1024 * 1024)
        {
            throw new StorageException("Objetos acima de 5 GB não podem ser alterados por cópia simples no S3 (limite do CopyObject).");
        }

        var request = new CopyObjectRequest
        {
            SourceBucket = item.Container,
            SourceKey = item.Key,
            DestinationBucket = item.Container,
            DestinationKey = item.Key,
            MetadataDirective = S3MetadataDirective.REPLACE,
            StorageClass = current.StorageClass ?? S3StorageClass.Standard,
        };
        if (keepEncryption && current.ServerSideEncryptionMethod is { } method && method != ServerSideEncryptionMethod.None)
        {
            request.ServerSideEncryptionMethod = method;
            request.ServerSideEncryptionKeyManagementServiceKeyId = current.ServerSideEncryptionKeyManagementServiceKeyId;
        }

        if (keepMetadata)
        {
            request.ContentType = current.Headers.ContentType;
            request.Headers.CacheControl = current.Headers.CacheControl;
            request.Headers.ContentDisposition = current.Headers.ContentDisposition;
            request.Headers.ContentEncoding = current.Headers.ContentEncoding;
            foreach (var key in current.Metadata.Keys)
            {
                request.Metadata.Add(StripMetaPrefix(key), current.Metadata[key]);
            }
        }

        configure(request, current);
        await Translate(() => client.CopyObjectAsync(request, cancellationToken)).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ configuração do bucket (somente leitura)

    public async Task<IReadOnlyList<ContainerConfigSection>> GetConfigurationAsync(string container, CancellationToken cancellationToken = default)
    {
        var sections = new[]
        {
            ReadSectionAsync("Região", "s3:GetBucketLocation", async () =>
            {
                var r = await client.GetBucketLocationAsync(new GetBucketLocationRequest { BucketName = container }, cancellationToken).ConfigureAwait(false);
                return string.IsNullOrEmpty(r.Location?.Value) ? "us-east-1" : r.Location.Value;
            }),
            ReadSectionAsync("Versionamento", "s3:GetBucketVersioning", async () =>
            {
                var r = await client.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = container }, cancellationToken).ConfigureAwait(false);
                var status = r.VersioningConfig?.Status?.Value;
                return status is null or "Off" ? "Nunca ativado" : status == "Enabled" ? "Ativado" : "Suspenso";
            }),
            ReadSectionAsync("Criptografia padrão", "s3:GetEncryptionConfiguration", async () =>
            {
                var r = await client.GetBucketEncryptionAsync(new GetBucketEncryptionRequest { BucketName = container }, cancellationToken).ConfigureAwait(false);
                var rules = r.ServerSideEncryptionConfiguration?.ServerSideEncryptionRules ?? [];
                return rules.Count == 0 ? null : string.Join(Environment.NewLine, rules.Select(rule =>
                {
                    var d = rule.ServerSideEncryptionByDefault;
                    var text = d?.ServerSideEncryptionAlgorithm?.Value ?? "?";
                    if (!string.IsNullOrEmpty(d?.ServerSideEncryptionKeyManagementServiceKeyId))
                    {
                        text += $" (chave {d.ServerSideEncryptionKeyManagementServiceKeyId})";
                    }

                    return rule.BucketKeyEnabled == true ? text + " · Bucket Key ativada" : text;
                }));
            }),
            ReadSectionAsync("Bloqueio de acesso público", "s3:GetBucketPublicAccessBlock", async () =>
            {
                var r = await client.GetPublicAccessBlockAsync(new GetPublicAccessBlockRequest { BucketName = container }, cancellationToken).ConfigureAwait(false);
                var c = r.PublicAccessBlockConfiguration;
                return c is null ? null : string.Join(Environment.NewLine,
                    $"BlockPublicAcls: {YesNo(c.BlockPublicAcls)}",
                    $"IgnorePublicAcls: {YesNo(c.IgnorePublicAcls)}",
                    $"BlockPublicPolicy: {YesNo(c.BlockPublicPolicy)}",
                    $"RestrictPublicBuckets: {YesNo(c.RestrictPublicBuckets)}");
            }),
            ReadSectionAsync("Propriedade de objetos (Object Ownership)", "s3:GetBucketOwnershipControls", async () =>
            {
                var r = await client.GetBucketOwnershipControlsAsync(new GetBucketOwnershipControlsRequest { BucketName = container }, cancellationToken).ConfigureAwait(false);
                var rules = r.OwnershipControls?.Rules ?? [];
                return rules.Count == 0 ? null : string.Join(", ", rules.Select(rule => rule.ObjectOwnership?.Value));
            }),
            ReadSectionAsync("Política do bucket", "s3:GetBucketPolicy", async () =>
            {
                var r = await client.GetBucketPolicyAsync(new GetBucketPolicyRequest { BucketName = container }, cancellationToken).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(r.Policy) ? null : PrettyPrint(r.Policy);
            }),
            ReadSectionAsync("CORS", "s3:GetBucketCORS", async () =>
            {
                var r = await client.GetCORSConfigurationAsync(new GetCORSConfigurationRequest { BucketName = container }, cancellationToken).ConfigureAwait(false);
                var rules = r.Configuration?.Rules ?? [];
                return rules.Count == 0 ? null : string.Join(Environment.NewLine + Environment.NewLine, rules.Select(rule => string.Join(Environment.NewLine,
                    $"Origens: {string.Join(", ", rule.AllowedOrigins ?? [])}",
                    $"Métodos: {string.Join(", ", rule.AllowedMethods ?? [])}",
                    $"Cabeçalhos: {string.Join(", ", rule.AllowedHeaders ?? [])}",
                    $"Expostos: {string.Join(", ", rule.ExposeHeaders ?? [])}",
                    $"Cache (s): {rule.MaxAgeSeconds}")));
            }),
            ReadSectionAsync("Ciclo de vida", "s3:GetLifecycleConfiguration", async () =>
            {
                var r = await client.GetLifecycleConfigurationAsync(new GetLifecycleConfigurationRequest { BucketName = container }, cancellationToken).ConfigureAwait(false);
                var rules = r.Configuration?.Rules ?? [];
                return rules.Count == 0 ? null : string.Join(Environment.NewLine, rules.Select(DescribeLifecycleRule));
            }),
            ReadSectionAsync("Tags do bucket", "s3:GetBucketTagging", async () =>
            {
                var r = await client.GetBucketTaggingAsync(new GetBucketTaggingRequest { BucketName = container }, cancellationToken).ConfigureAwait(false);
                var tags = r.TagSet ?? [];
                return tags.Count == 0 ? null : string.Join(Environment.NewLine, tags.Select(t => $"{t.Key} = {t.Value}"));
            }),
            ReadSectionAsync("Log de acesso", "s3:GetBucketLogging", async () =>
            {
                var r = await client.GetBucketLoggingAsync(new GetBucketLoggingRequest { BucketName = container }, cancellationToken).ConfigureAwait(false);
                var target = r.BucketLoggingConfig?.TargetBucketName;
                return string.IsNullOrEmpty(target) ? null : $"Para s3://{target}/{r.BucketLoggingConfig!.TargetPrefix}";
            }),
        };

        return await Task.WhenAll(sections).ConfigureAwait(false);
    }

    private static readonly HashSet<string> NotConfiguredCodes =
    [
        "NoSuchBucketPolicy", "NoSuchCORSConfiguration", "NoSuchLifecycleConfiguration", "ServerSideEncryptionConfigurationNotFoundError",
        "NoSuchPublicAccessBlockConfiguration", "NoSuchTagSet", "NoSuchTagSetError", "OwnershipControlsNotFoundError",
    ];

    private static async Task<ContainerConfigSection> ReadSectionAsync(string name, string permission, Func<Task<string?>> read)
    {
        try
        {
            return new ContainerConfigSection(name, await read().ConfigureAwait(false));
        }
        catch (AmazonS3Exception ex) when (NotConfiguredCodes.Contains(ex.ErrorCode ?? string.Empty))
        {
            return new ContainerConfigSection(name, null);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            return new ContainerConfigSection(name, null, $"Sem permissão ({permission}).");
        }
        catch (AmazonServiceException ex)
        {
            return new ContainerConfigSection(name, null, $"{ex.ErrorCode}: {ex.Message}");
        }
        catch (AmazonClientException ex)
        {
            return new ContainerConfigSection(name, null, ex.Message);
        }
    }

    private static string YesNo(bool? value) => value == true ? "sim" : "não";

    private static string PrettyPrint(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement, PrettyJson);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static string DescribeLifecycleRule(LifecycleRule rule)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"• {rule.Id ?? "(sem nome)"} [{rule.Status?.Value}]");
        if (rule.Filter?.LifecycleFilterPredicate is LifecyclePrefixPredicate prefix)
        {
            text.Append(CultureInfo.InvariantCulture, $" prefixo '{prefix.Prefix}'");
        }

        foreach (var transition in rule.Transitions ?? [])
        {
            text.Append(CultureInfo.InvariantCulture, $" · após {transition.Days} dias → {transition.StorageClass?.Value}");
        }

        if (rule.Expiration?.Days > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $" · expira em {rule.Expiration.Days} dias");
        }

        if (rule.NoncurrentVersionExpiration?.NoncurrentDays > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $" · versões antigas expiram em {rule.NoncurrentVersionExpiration.NoncurrentDays} dias");
        }

        if (rule.AbortIncompleteMultipartUpload?.DaysAfterInitiation > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $" · aborta uploads incompletos após {rule.AbortIncompleteMultipartUpload.DaysAfterInitiation} dias");
        }

        return text.ToString();
    }
}
