using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Azure.Storage.Blobs.Models;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Providers.Azure;

/// <summary>Recursos das Fases 3 e 4 no Azure: tags de índice, camadas e reidratação, versões, acesso e configuração.</summary>
public sealed partial class AzureBlobStorageProvider : ITaggingFeature, IStorageTierFeature, IVersioningFeature, IAccessControlFeature, IContainerConfigurationFeature
{
    public const string ArchiveTier = "Archive";

    // ---------------------------------------------------------------- tags de índice de blob

    public async Task<IReadOnlyDictionary<string, string>> GetTagsAsync(ItemRef item, CancellationToken cancellationToken = default)
    {
        var response = await Translate(() => Blob(item).GetTagsAsync(cancellationToken: cancellationToken)).ConfigureAwait(false);
        return new Dictionary<string, string>(response.Value.Tags, StringComparer.Ordinal);
    }

    public Task SetTagsAsync(ItemRef item, IReadOnlyDictionary<string, string> tags, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);
        if (tags.Count > 10)
        {
            throw new StorageException("O Azure aceita no máximo 10 tags por blob.");
        }

        return Translate(() => Blob(item).SetTagsAsync(new Dictionary<string, string>(tags), cancellationToken: cancellationToken));
    }

    // ---------------------------------------------------------------- camadas de acesso

    public IReadOnlyList<string> AvailableTiers { get; } = ["Hot", "Cool", "Cold", ArchiveTier];

    public Task SetTierAsync(ItemRef item, string tier, CancellationToken cancellationToken = default) =>
        Translate(() => Blob(item).SetAccessTierAsync(new AccessTier(tier), cancellationToken: cancellationToken));

    /// <summary>
    /// Reidratação de um blob em Archive: o blob volta para Hot de forma permanente (no Azure não há cópia temporária
    /// como no Glacier, então <paramref name="days"/> não se aplica). "Expedited" usa prioridade alta.
    /// </summary>
    public async Task RequestRestoreAsync(ItemRef item, int days, string priority, CancellationToken cancellationToken = default)
    {
        var properties = (await Translate(() => Blob(item).GetPropertiesAsync(cancellationToken: cancellationToken)).ConfigureAwait(false)).Value;
        if (properties.ArchiveStatus is { Length: > 0 } status)
        {
            throw new StorageConflictException($"A reidratação já está em andamento ({status}).");
        }

        if (properties.AccessTier != AccessTier.Archive)
        {
            throw new StorageConflictException($"O blob não está em Archive (camada atual: {properties.AccessTier}).");
        }

        var rehydrate = string.Equals(priority, "Expedited", StringComparison.OrdinalIgnoreCase) ? RehydratePriority.High : RehydratePriority.Standard;
        await Translate(() => Blob(item).SetAccessTierAsync(AccessTier.Hot, rehydratePriority: rehydrate, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- versões

    /// <summary>O versionamento é configurado na conta de armazenamento (plano de gerenciamento): não é lido aqui.</summary>
    public Task<bool?> GetVersioningEnabledAsync(string container, CancellationToken cancellationToken = default) => Task.FromResult<bool?>(null);

    public Task SetVersioningEnabledAsync(string container, bool enabled, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("O FileBrowser não altera a configuração da conta de armazenamento.");

    public async IAsyncEnumerable<ItemVersion> ListVersionsAsync(ItemRef item, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var client = Service.GetBlobContainerClient(item.Container);
        var versions = new List<ItemVersion>();
        await Translate(async () =>
        {
            await foreach (var blob in client.GetBlobsAsync(BlobTraits.None, BlobStates.Version, item.Key, cancellationToken).ConfigureAwait(false))
            {
                if (blob.Name == item.Key && blob.VersionId is { } versionId)
                {
                    versions.Add(new ItemVersion(item, versionId, blob.IsLatestVersion == true, IsDeleteMarker: false, blob.Properties.ContentLength, blob.Properties.LastModified));
                }
            }

            return true;
        }).ConfigureAwait(false);

        // Mais recente primeiro (o Version ID do Azure é a data e hora da versão).
        foreach (var version in versions.OrderByDescending(v => v.VersionId, StringComparer.Ordinal))
        {
            yield return version;
        }
    }

    public async Task RestoreVersionAsync(ItemRef item, string versionId, CancellationToken cancellationToken = default)
    {
        var source = Blob(item).WithVersion(versionId).Uri;
        var operation = await Translate(() => Blob(item).StartCopyFromUriAsync(source, cancellationToken: cancellationToken)).ConfigureAwait(false);
        await Translate(async () => await operation.WaitForCompletionAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }

    public Task DeleteVersionAsync(ItemRef item, string versionId, CancellationToken cancellationToken = default) =>
        Translate(() => Blob(item).WithVersion(versionId).DeleteAsync(cancellationToken: cancellationToken));

    public async Task<Stream> OpenVersionReadAsync(ItemRef item, string versionId, CancellationToken cancellationToken = default)
    {
        var response = await Translate(() => Blob(item).WithVersion(versionId).DownloadStreamingAsync(cancellationToken: cancellationToken)).ConfigureAwait(false);
        return response.Value.Content;
    }

    // ---------------------------------------------------------------- acesso (somente leitura)

    public async Task<AccessControlInfo> GetAccessControlAsync(ItemRef item, CancellationToken cancellationToken = default)
    {
        // No Azure não há ACL por blob: o acesso vem do nível público do container, de políticas de acesso
        // armazenadas (SAS) e de papéis RBAC (estes ficam no portal / Azure CLI).
        var grants = new List<AccessGrant>();
        string? note = "No Azure as permissões são do container (acesso público e políticas de SAS) e da conta (papéis RBAC no portal).";
        try
        {
            var policy = (await Translate(() => Service.GetBlobContainerClient(item.Container).GetAccessPolicyAsync(cancellationToken: cancellationToken)).ConfigureAwait(false)).Value;
            grants.Add(policy.BlobPublicAccess switch
            {
                PublicAccessType.Blob => new AccessGrant("Qualquer pessoa (anônimo)", "Público", "Ler blobs"),
                PublicAccessType.BlobContainer => new AccessGrant("Qualquer pessoa (anônimo)", "Público", "Ler e listar o container"),
                _ => new AccessGrant("Acesso anônimo", "Público", "Bloqueado"),
            });
            foreach (var identifier in policy.SignedIdentifiers ?? [])
            {
                var access = identifier.AccessPolicy;
                grants.Add(new AccessGrant(
                    $"Política de SAS '{identifier.Id}'",
                    "Política armazenada",
                    $"{access?.Permissions} até {access?.PolicyExpiresOn?.ToString("d", CultureInfo.CurrentCulture) ?? "—"}"));
            }
        }
        catch (StorageAccessDeniedException)
        {
            note = "Sem permissão para ler a política de acesso do container. " + note;
        }

        return new AccessControlInfo(Service.AccountName, grants, note);
    }

    // ---------------------------------------------------------------- configuração do container (somente leitura)

    public async Task<IReadOnlyList<ContainerConfigSection>> GetConfigurationAsync(string container, CancellationToken cancellationToken = default)
    {
        var client = Service.GetBlobContainerClient(container);
        return
        [
            await SectionAsync("Conta", async () =>
            {
                var info = (await Service.GetAccountInfoAsync(cancellationToken).ConfigureAwait(false)).Value;
                return $"{Service.AccountName} · {info.AccountKind} · {info.SkuName}" + (info.IsHierarchicalNamespaceEnabled ? " · namespace hierárquico (Data Lake Gen2)" : string.Empty);
            }).ConfigureAwait(false),
            await SectionAsync("Container", async () =>
            {
                var p = (await client.GetPropertiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Value;
                var text = new StringBuilder()
                    .AppendLine(CultureInfo.CurrentCulture, $"Modificado: {p.LastModified.ToLocalTime():g}")
                    .AppendLine(CultureInfo.CurrentCulture, $"Acesso público: {p.PublicAccess?.ToString() ?? "nenhum"}")
                    .AppendLine(CultureInfo.CurrentCulture, $"Lease: {p.LeaseState}");
                if (p.DefaultEncryptionScope is { Length: > 0 } scope)
                {
                    text.AppendLine(CultureInfo.CurrentCulture, $"Escopo de criptografia padrão: {scope}{(p.PreventEncryptionScopeOverride == true ? " (obrigatório)" : string.Empty)}");
                }

                if (p.HasImmutabilityPolicy == true || p.HasLegalHold == true)
                {
                    text.AppendLine(CultureInfo.CurrentCulture, $"Imutabilidade: política={p.HasImmutabilityPolicy}, retenção legal={p.HasLegalHold}");
                }

                foreach (var (key, value) in p.Metadata)
                {
                    text.AppendLine(CultureInfo.CurrentCulture, $"Metadado {key} = {value}");
                }

                return text.ToString().TrimEnd();
            }).ConfigureAwait(false),
            await SectionAsync("Criptografia", () => Task.FromResult<string?>("Sempre ativa no Azure Storage (chaves da Microsoft ou do cliente, definidas na conta).")).ConfigureAwait(false),
            await SectionAsync("Políticas de acesso armazenadas", async () =>
            {
                var policy = (await client.GetAccessPolicyAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Value;
                var lines = (policy.SignedIdentifiers ?? []).Select(i => $"{i.Id}: {i.AccessPolicy?.Permissions} até {i.AccessPolicy?.PolicyExpiresOn:g}").ToList();
                return lines.Count == 0 ? null : string.Join('\n', lines);
            }).ConfigureAwait(false),
            await SectionAsync("Serviço Blob (CORS, exclusão reversível, site estático)", async () =>
            {
                var p = (await Service.GetPropertiesAsync(cancellationToken).ConfigureAwait(false)).Value;
                var text = new StringBuilder();
                foreach (var rule in p.Cors ?? [])
                {
                    text.AppendLine(CultureInfo.CurrentCulture, $"CORS: {rule.AllowedOrigins} → {rule.AllowedMethods} (cabeçalhos {rule.AllowedHeaders}, cache {rule.MaxAgeInSeconds}s)");
                }

                text.AppendLine(CultureInfo.CurrentCulture, $"Exclusão reversível de blobs: {(p.DeleteRetentionPolicy?.Enabled == true ? $"{p.DeleteRetentionPolicy.Days} dias" : "desativada")}");
                text.AppendLine(CultureInfo.CurrentCulture, $"Site estático: {(p.StaticWebsite?.Enabled == true ? $"ativo (índice {p.StaticWebsite.IndexDocument})" : "desativado")}");
                text.AppendLine(CultureInfo.CurrentCulture, $"Log de acesso: {(p.Logging is { } log && (log.Read || log.Write || log.Delete) ? "ativo" : "desativado")}");
                return text.ToString().TrimEnd();
            }).ConfigureAwait(false),
        ];
    }

    private static async Task<ContainerConfigSection> SectionAsync(string name, Func<Task<string?>> read)
    {
        try
        {
            return new ContainerConfigSection(name, await Translate(read).ConfigureAwait(false));
        }
        catch (StorageAccessDeniedException ex)
        {
            return new ContainerConfigSection(name, null, $"Sem permissão ({ex.Message})");
        }
        catch (StorageException ex)
        {
            return new ContainerConfigSection(name, null, ex.Message);
        }
    }
}
