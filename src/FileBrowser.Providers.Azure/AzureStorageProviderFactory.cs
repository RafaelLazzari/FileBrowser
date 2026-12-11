using Azure.Core;
using Azure.Identity;
using Azure.Storage;
using Azure.Storage.Blobs;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Providers.Azure;

/// <summary>Como uma conta Azure Blob se autentica.</summary>
public enum AzureAuthMode
{
    /// <summary>Cadeia de conexão completa (segredo). Serve também para o Azurite.</summary>
    ConnectionString,

    /// <summary>Nome da conta + chave de acesso (segredo).</summary>
    SharedKey,

    /// <summary>URL do serviço + token SAS (segredo). Um SAS de container só enxerga o próprio container.</summary>
    Sas,

    /// <summary>Login Microsoft Entra ID (Azure CLI, Visual Studio, variáveis de ambiente ou navegador) com papéis RBAC.</summary>
    EntraId,
}

/// <summary>Chaves usadas em <see cref="AccountDefinition.Settings"/> para contas Azure Blob.</summary>
public static class AzureAccountSettings
{
    public const string Auth = "auth";
    public const string AccountName = "accountName";
    public const string Endpoint = "endpoint";
    public const string TenantId = "tenantId";

    public static AzureAuthMode GetAuthMode(AccountDefinition account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return Enum.TryParse<AzureAuthMode>(account.Get(Auth), out var mode) ? mode : AzureAuthMode.ConnectionString;
    }

    /// <summary>URL do serviço Blob: o endpoint informado ou https://{conta}.blob.core.windows.net.</summary>
    public static Uri? GetServiceUri(AccountDefinition account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.Get(Endpoint) is { Length: > 0 } endpoint)
        {
            return new Uri(endpoint);
        }

        return account.Get(AccountName) is { Length: > 0 } name ? new Uri($"https://{name}.blob.core.windows.net") : null;
    }

    /// <summary>Monta o cliente do serviço. <paramref name="secret"/>: cadeia de conexão, chave ou SAS, conforme o modo.</summary>
    public static BlobServiceClient CreateClient(AccountDefinition account, string? secret, TokenCredential? entraCredential = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        var options = new BlobClientOptions();
        options.Retry.MaxRetries = 3;
        options.Retry.Delay = TimeSpan.FromMilliseconds(500);
        options.Retry.MaxDelay = TimeSpan.FromSeconds(5);
        switch (GetAuthMode(account))
        {
            case AzureAuthMode.ConnectionString:
                return string.IsNullOrWhiteSpace(secret)
                    ? throw new InvalidOperationException("Informe a cadeia de conexão da conta de armazenamento.")
                    : new BlobServiceClient(secret.Trim(), options);

            case AzureAuthMode.SharedKey:
                var name = account.Get(AccountName);
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(secret))
                {
                    throw new InvalidOperationException("Informe o nome da conta e a chave de acesso.");
                }

                return new BlobServiceClient(GetServiceUri(account)!, new StorageSharedKeyCredential(name, secret.Trim()), options);

            case AzureAuthMode.Sas:
                var uri = GetServiceUri(account) ?? throw new InvalidOperationException("Informe o nome da conta ou a URL do serviço Blob.");
                return string.IsNullOrWhiteSpace(secret)
                    ? throw new InvalidOperationException("Informe o token SAS.")
                    : new BlobServiceClient(uri, new global::Azure.AzureSasCredential(secret.Trim().TrimStart('?')), options);

            case AzureAuthMode.EntraId:
                var serviceUri = GetServiceUri(account) ?? throw new InvalidOperationException("Informe o nome da conta ou a URL do serviço Blob.");
                return new BlobServiceClient(serviceUri, entraCredential ?? CreateEntraCredential(account.Get(TenantId)), options);

            default:
                throw new NotSupportedException();
        }
    }

    /// <summary>
    /// Credencial Entra ID: reaproveita um login existente (Azure CLI, Visual Studio, PowerShell, variáveis de ambiente)
    /// e, se não houver, abre o navegador para entrar.
    /// </summary>
    public static TokenCredential CreateEntraCredential(string? tenantId) =>
        new DefaultAzureCredential(new DefaultAzureCredentialOptions
        {
            TenantId = string.IsNullOrWhiteSpace(tenantId) ? null : tenantId.Trim(),
            ExcludeInteractiveBrowserCredential = false,
            ExcludeManagedIdentityCredential = true,
        });
}

public sealed class AzureStorageProviderFactory : IStorageProviderFactory
{
    public bool CanCreate(ProviderKind kind) => kind == ProviderKind.AzureBlob;

    public IStorageProvider Create(AccountDefinition account, string? secret) =>
        new AzureBlobStorageProvider(AzureAccountSettings.CreateClient(account, secret));
}
