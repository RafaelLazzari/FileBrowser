using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Amazon.S3;

namespace FileBrowser.Providers.S3;

/// <summary>Dados de conexão de uma conta S3. O segredo nunca é persistido em texto plano (DPAPI no SqliteAccountStore).</summary>
public sealed record S3ConnectionSettings
{
    /// <summary>Região AWS (ex.: us-east-1). Para S3-compatíveis normalmente "us-east-1".</summary>
    public string Region { get; init; } = "us-east-1";

    /// <summary>Endpoint customizado para S3-compatíveis (MinIO, Wasabi...). Nulo = AWS.</summary>
    public Uri? ServiceUrl { get; init; }

    /// <summary>Endereçamento por caminho (https://host/bucket). Necessário para a maioria dos S3-compatíveis.</summary>
    public bool ForcePathStyle { get; init; }

    public string? AccessKeyId { get; init; }

    public string? SecretAccessKey { get; init; }

    /// <summary>Perfil do arquivo ~/.aws/credentials ou ~/.aws/config.</summary>
    public string? ProfileName { get; init; }

    /// <summary>AssumeRole: ARN do papel assumido com as credenciais acima (ou do perfil/ambiente).</summary>
    public string? RoleArn { get; init; }

    public string? ExternalId { get; init; }

    /// <summary>ARN/serial do dispositivo MFA exigido pela política de confiança do papel.</summary>
    public string? MfaSerial { get; init; }

    /// <summary>Pede o código MFA ao usuário (serial → código; null = cancelado).</summary>
    public Func<string, CancellationToken, Task<string?>>? MfaCodePrompt { get; init; }

    /// <summary>Abre a página de login do SSO (IAM Identity Center) no navegador.</summary>
    public Action<Uri>? OpenBrowser { get; init; }

    public bool IsS3Compatible => ServiceUrl is not null;
}

public static class S3ClientFactory
{
    public static IAmazonS3 Create(S3ConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var config = new AmazonS3Config { ForcePathStyle = settings.ForcePathStyle };
        if (settings.ServiceUrl is not null)
        {
            config.ServiceURL = settings.ServiceUrl.ToString();
            config.AuthenticationRegion = settings.Region;

            // S3-compatíveis nem sempre aceitam os checksums padrão do SDK v4 (CRC32 com trailer).
            config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region);
        }

        var credentials = ResolveCredentials(settings);
        if (!string.IsNullOrWhiteSpace(settings.RoleArn))
        {
            credentials = new AssumeRoleCredentials(
                credentials ?? Amazon.Runtime.Credentials.DefaultAWSCredentialsIdentityResolver.GetCredentials(config),
                settings.RoleArn.Trim(),
                settings.ExternalId,
                settings.MfaSerial,
                settings.MfaCodePrompt,
                settings.ServiceUrl is null ? RegionEndpoint.GetBySystemName(settings.Region) : null);
        }

        return credentials is null ? new AmazonS3Client(config) : new AmazonS3Client(credentials, config);
    }

    private static AWSCredentials? ResolveCredentials(S3ConnectionSettings settings)
    {
        if (!string.IsNullOrEmpty(settings.AccessKeyId) && !string.IsNullOrEmpty(settings.SecretAccessKey))
        {
            return new BasicAWSCredentials(settings.AccessKeyId, settings.SecretAccessKey);
        }

        if (!string.IsNullOrEmpty(settings.ProfileName))
        {
            if (!new CredentialProfileStoreChain().TryGetAWSCredentials(settings.ProfileName, out var fromProfile))
            {
                throw new InvalidOperationException($"Perfil AWS '{settings.ProfileName}' não encontrado.");
            }

            if (fromProfile is SSOAWSCredentials sso)
            {
                // Perfil SSO sem token válido: o SDK pede o login no navegador (como o "aws sso login").
                sso.Options.ClientName = "FileBrowser";
                sso.Options.SsoVerificationCallback = args =>
                {
                    if (Uri.TryCreate(args.VerificationUriComplete, UriKind.Absolute, out var uri))
                    {
                        (settings.OpenBrowser ?? DefaultOpenBrowser)(uri);
                    }
                };
            }

            return fromProfile;
        }

        return null; // cadeia padrão do SDK (variáveis de ambiente, perfil default, IAM role...)
    }

    private static void DefaultOpenBrowser(Uri uri) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
}

/// <summary>
/// Credenciais temporárias de um papel IAM (STS AssumeRole), renovadas antes de expirar. Com MFA, o código é pedido ao
/// usuário de forma assíncrona (o pedido não bloqueia a interface) a cada renovação.
/// </summary>
internal sealed class AssumeRoleCredentials(
    AWSCredentials source,
    string roleArn,
    string? externalId,
    string? mfaSerial,
    Func<string, CancellationToken, Task<string?>>? mfaPrompt,
    RegionEndpoint? region) : RefreshingAWSCredentials
{
    private static readonly TimeSpan Duration = TimeSpan.FromHours(1);

    protected override CredentialsRefreshState GenerateNewCredentials() =>
        Task.Run(GenerateNewCredentialsAsync).GetAwaiter().GetResult();

    protected override async Task<CredentialsRefreshState> GenerateNewCredentialsAsync()
    {
        var request = new Amazon.SecurityToken.Model.AssumeRoleRequest
        {
            RoleArn = roleArn,
            RoleSessionName = $"filebrowser-{Environment.UserName}".Length > 64 ? "filebrowser" : $"filebrowser-{Environment.UserName}",
            DurationSeconds = (int)Duration.TotalSeconds,
            ExternalId = string.IsNullOrWhiteSpace(externalId) ? null : externalId.Trim(),
        };
        if (!string.IsNullOrWhiteSpace(mfaSerial))
        {
            var code = mfaPrompt is null ? null : await mfaPrompt(mfaSerial.Trim(), CancellationToken.None).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(code))
            {
                throw new AmazonClientException("Código MFA não informado: não foi possível assumir o papel.");
            }

            request.SerialNumber = mfaSerial.Trim();
            request.TokenCode = code.Trim();
        }

        using var sts = new Amazon.SecurityToken.AmazonSecurityTokenServiceClient(
            source,
            new Amazon.SecurityToken.AmazonSecurityTokenServiceConfig { RegionEndpoint = region ?? RegionEndpoint.USEast1 });
        var response = await sts.AssumeRoleAsync(request).ConfigureAwait(false);
        var credentials = response.Credentials;
        return new CredentialsRefreshState(
            new ImmutableCredentials(credentials.AccessKeyId, credentials.SecretAccessKey, credentials.SessionToken),
            credentials.Expiration?.ToUniversalTime() ?? DateTime.UtcNow.Add(Duration));
    }
}
