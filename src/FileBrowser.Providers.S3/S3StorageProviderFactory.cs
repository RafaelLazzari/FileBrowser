using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Providers.S3;

/// <summary>Como uma conta S3 obtém credenciais.</summary>
public enum S3AuthMode
{
    /// <summary>Access Key ID + Secret Access Key cadastrados no app (segredo cifrado).</summary>
    AccessKey,

    /// <summary>Perfil do ~/.aws/credentials ou ~/.aws/config.</summary>
    Profile,

    /// <summary>Cadeia padrão do SDK: variáveis de ambiente, perfil default, IAM role da máquina...</summary>
    Environment,
}

/// <summary>Chaves usadas em <see cref="AccountDefinition.Settings"/> para contas S3.</summary>
public static class S3AccountSettings
{
    public const string Auth = "auth";
    public const string Region = "region";
    public const string Endpoint = "endpoint";
    public const string PathStyle = "pathStyle";
    public const string AccessKeyId = "accessKeyId";
    public const string Profile = "profile";
    public const string RoleArn = "roleArn";
    public const string ExternalId = "externalId";
    public const string MfaSerial = "mfaSerial";

    public static S3AuthMode GetAuthMode(AccountDefinition account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return Enum.TryParse<S3AuthMode>(account.Get(Auth), out var mode) ? mode : S3AuthMode.AccessKey;
    }

    public static S3ConnectionSettings ToConnectionSettings(AccountDefinition account, string? secret)
    {
        ArgumentNullException.ThrowIfNull(account);
        var endpoint = account.Get(Endpoint);
        var mode = GetAuthMode(account);
        return new S3ConnectionSettings
        {
            Region = account.Get(Region) ?? "us-east-1",
            ServiceUrl = endpoint is null ? null : new Uri(endpoint),
            ForcePathStyle = account.Get(PathStyle) is { } pathStyle ? bool.Parse(pathStyle) : endpoint is not null,
            AccessKeyId = mode == S3AuthMode.AccessKey ? account.Get(AccessKeyId) : null,
            SecretAccessKey = mode == S3AuthMode.AccessKey ? secret : null,
            ProfileName = mode == S3AuthMode.Profile ? account.Get(Profile) ?? "default" : null,
            RoleArn = account.Get(RoleArn),
            ExternalId = account.Get(ExternalId),
            MfaSerial = account.Get(MfaSerial),
        };
    }
}

/// <param name="mfaCodePrompt">Pede o código MFA (contas com AssumeRole + MFA). Sem ele, essas contas falham ao conectar.</param>
public sealed class S3StorageProviderFactory(Func<string, CancellationToken, Task<string?>>? mfaCodePrompt = null) : IStorageProviderFactory
{
    public S3StorageProviderFactory()
        : this(null)
    {
    }

    public bool CanCreate(ProviderKind kind) => kind is ProviderKind.AmazonS3 or ProviderKind.S3Compatible;

    public IStorageProvider Create(AccountDefinition account, string? secret)
    {
        ArgumentNullException.ThrowIfNull(account);
        var settings = S3AccountSettings.ToConnectionSettings(account, secret) with { MfaCodePrompt = mfaCodePrompt };
        if (S3AccountSettings.GetAuthMode(account) == S3AuthMode.AccessKey
            && (string.IsNullOrEmpty(settings.AccessKeyId) || string.IsNullOrEmpty(settings.SecretAccessKey)))
        {
            throw new InvalidOperationException("Informe o Access Key ID e o Secret Access Key.");
        }

        return new S3StorageProvider(S3ClientFactory.Create(settings), account.Kind);
    }
}
