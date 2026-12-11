using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Providers.Azure;
using FileBrowser.Providers.S3;

namespace FileBrowser.Presentation.ViewModels;

public sealed record AccountTypeOption(string Display, ProviderKind Kind, S3AuthMode Auth, AzureAuthMode? Azure = null)
{
    public override string ToString() => Display;
}

/// <summary>Formulário "Adicionar/Editar conta" (Amazon S3, S3-compatíveis e Azure Blob Storage).</summary>
public sealed partial class AccountEditorViewModel : ObservableObject
{
    private readonly StorageProviderRegistry _registry;
    private readonly AccountDefinition? _existing;
    private readonly Func<Task<string?>> _loadExistingSecret;

    public AccountEditorViewModel(StorageProviderRegistry registry, AccountDefinition? existing = null, Func<Task<string?>>? loadExistingSecret = null)
    {
        _registry = registry;
        _existing = existing;
        _loadExistingSecret = loadExistingSecret ?? (() => Task.FromResult<string?>(null));
        SelectedType = AccountTypes[0];

        if (existing is not null)
        {
            Name = existing.Name;
            var auth = S3AccountSettings.GetAuthMode(existing);
            var azureAuth = AzureAccountSettings.GetAuthMode(existing);
            SelectedType = AccountTypes.FirstOrDefault(t => t.Kind == existing.Kind && (existing.Kind == ProviderKind.AzureBlob ? t.Azure == azureAuth : t.Auth == auth))
                ?? AccountTypes[0];
            AzureAccountName = existing.Get(AzureAccountSettings.AccountName) ?? string.Empty;
            TenantId = existing.Get(AzureAccountSettings.TenantId) ?? string.Empty;
            Region = existing.Get(S3AccountSettings.Region) ?? Region;
            Endpoint = existing.Get(S3AccountSettings.Endpoint) ?? string.Empty;
            PathStyle = existing.Get(S3AccountSettings.PathStyle) is not { } p || bool.Parse(p);
            AccessKeyId = existing.Get(S3AccountSettings.AccessKeyId) ?? string.Empty;
            ProfileName = existing.Get(S3AccountSettings.Profile) ?? ProfileName;
            RoleArn = existing.Get(S3AccountSettings.RoleArn) ?? string.Empty;
            ExternalId = existing.Get(S3AccountSettings.ExternalId) ?? string.Empty;
            MfaSerial = existing.Get(S3AccountSettings.MfaSerial) ?? string.Empty;
            Buckets = string.Join(Environment.NewLine, existing.PinnedContainers);
        }
    }

    public static IReadOnlyList<AccountTypeOption> AccountTypes { get; } =
    [
        new("Amazon S3 — chave de acesso", ProviderKind.AmazonS3, S3AuthMode.AccessKey),
        new("Amazon S3 — perfil do AWS CLI (~/.aws)", ProviderKind.AmazonS3, S3AuthMode.Profile),
        new("Amazon S3 — credenciais do ambiente", ProviderKind.AmazonS3, S3AuthMode.Environment),
        new("S3 compatível (MinIO, Wasabi, Ceph...)", ProviderKind.S3Compatible, S3AuthMode.AccessKey),
        new("Azure Blob — cadeia de conexão", ProviderKind.AzureBlob, S3AuthMode.AccessKey, AzureAuthMode.ConnectionString),
        new("Azure Blob — nome da conta e chave de acesso", ProviderKind.AzureBlob, S3AuthMode.AccessKey, AzureAuthMode.SharedKey),
        new("Azure Blob — token SAS", ProviderKind.AzureBlob, S3AuthMode.AccessKey, AzureAuthMode.Sas),
        new("Azure Blob — login Microsoft Entra ID", ProviderKind.AzureBlob, S3AuthMode.AccessKey, AzureAuthMode.EntraId),
    ];

    public bool IsEditing => _existing is not null;

    public string Title => IsEditing ? "Editar conta" : "Adicionar conta";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAccessKey), nameof(ShowProfile), nameof(ShowEndpoint), nameof(ShowAssumeRole), nameof(ShowRegion), nameof(IsAzure),
        nameof(ShowAzureAccount), nameof(ShowAzureEndpoint), nameof(ShowAzureSecret), nameof(ShowTenant), nameof(AzureSecretLabel), nameof(AzureSecretHint))]
    public partial AccountTypeOption SelectedType { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Region { get; set; } = "us-east-1";

    [ObservableProperty]
    public partial string Endpoint { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool PathStyle { get; set; } = true;

    [ObservableProperty]
    public partial string AccessKeyId { get; set; } = string.Empty;

    /// <summary>Vazio ao editar = manter o segredo já salvo.</summary>
    [ObservableProperty]
    public partial string SecretAccessKey { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProfileName { get; set; } = "default";

    /// <summary>Buckets informados manualmente (um por linha) — para credenciais sem permissão de listar buckets.</summary>
    [ObservableProperty]
    public partial string Buckets { get; set; } = string.Empty;

    /// <summary>AssumeRole (opcional): papel assumido a partir das credenciais acima.</summary>
    [ObservableProperty]
    public partial string RoleArn { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ExternalId { get; set; } = string.Empty;

    /// <summary>Dispositivo MFA exigido pelo papel (o código é pedido ao conectar).</summary>
    [ObservableProperty]
    public partial string MfaSerial { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? TestResult { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestOk), nameof(TestFailed), nameof(TestWarning))]
    public partial bool? TestSucceeded { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestOk), nameof(TestWarning))]
    public partial bool TestHasWarning { get; private set; }

    public bool TestOk => TestSucceeded == true && !TestHasWarning;

    public bool TestWarning => TestSucceeded == true && TestHasWarning;

    public bool TestFailed => TestSucceeded == false;

    [ObservableProperty]
    public partial bool IsTesting { get; private set; }

    /// <summary>Nome da conta de armazenamento Azure (chave compartilhada, SAS ou Entra ID).</summary>
    [ObservableProperty]
    public partial string AzureAccountName { get; set; } = string.Empty;

    /// <summary>Locatário (tenant) do Entra ID; vazio = o padrão do login.</summary>
    [ObservableProperty]
    public partial string TenantId { get; set; } = string.Empty;

    public bool IsAzure => SelectedType.Kind == ProviderKind.AzureBlob;

    public bool ShowAccessKey => !IsAzure && SelectedType.Auth == S3AuthMode.AccessKey;

    public bool ShowProfile => !IsAzure && SelectedType.Auth == S3AuthMode.Profile;

    public bool ShowRegion => !IsAzure;

    public bool ShowAzureAccount => SelectedType.Azure is AzureAuthMode.SharedKey or AzureAuthMode.Sas or AzureAuthMode.EntraId;

    public bool ShowAzureEndpoint => SelectedType.Azure is AzureAuthMode.Sas or AzureAuthMode.EntraId;

    public bool ShowAzureSecret => SelectedType.Azure is AzureAuthMode.ConnectionString or AzureAuthMode.SharedKey or AzureAuthMode.Sas;

    public bool ShowTenant => SelectedType.Azure == AzureAuthMode.EntraId;

    public string AzureSecretLabel => SelectedType.Azure switch
    {
        AzureAuthMode.ConnectionString => "Cadeia de conexão",
        AzureAuthMode.SharedKey => "Chave de acesso",
        _ => "Token SAS",
    };

    public string AzureSecretHint => SelectedType.Azure switch
    {
        AzureAuthMode.ConnectionString => "Portal do Azure → conta de armazenamento → Chaves de acesso. Para o Azurite: UseDevelopmentStorage=true.",
        AzureAuthMode.SharedKey => "Portal do Azure → conta de armazenamento → Chaves de acesso (key1 ou key2).",
        _ => "Começa com sv=… (o ? inicial é opcional). Um SAS de container só enxerga aquele container: informe-o em \"Buckets\".",
    };

    public bool ShowEndpoint => SelectedType.Kind == ProviderKind.S3Compatible;

    public bool ShowAssumeRole => SelectedType.Kind == ProviderKind.AmazonS3;

    public string SecretWatermark => IsEditing ? "(manter o segredo salvo)" : string.Empty;

    /// <summary>Mensagem de erro de validação, ou null se o formulário está válido.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            return "Informe um nome para a conta.";
        }

        if (ShowEndpoint && !Uri.TryCreate(Endpoint, UriKind.Absolute, out _))
        {
            return "Informe o endpoint completo, por exemplo https://s3.wasabisys.com ou http://localhost:9000.";
        }

        if (IsAzure)
        {
            return ValidateAzure();
        }

        if (string.IsNullOrWhiteSpace(Region))
        {
            return "Informe a região (ex.: us-east-1).";
        }

        if (ShowAccessKey && string.IsNullOrWhiteSpace(AccessKeyId))
        {
            return "Informe o Access Key ID.";
        }

        if (ShowAccessKey && !IsEditing && string.IsNullOrEmpty(SecretAccessKey))
        {
            return "Informe o Secret Access Key.";
        }

        if (ShowProfile && string.IsNullOrWhiteSpace(ProfileName))
        {
            return "Informe o nome do perfil.";
        }

        if (ShowAssumeRole && RoleArn.Trim() is { Length: > 0 } role && !role.StartsWith("arn:aws", StringComparison.Ordinal))
        {
            return "O papel deve ser um ARN, por exemplo arn:aws:iam::123456789012:role/NomeDoPapel.";
        }

        if (ShowAssumeRole && MfaSerial.Trim().Length > 0 && RoleArn.Trim().Length == 0)
        {
            return "O MFA é usado ao assumir um papel: informe também o ARN do papel.";
        }

        if (AccountDefinition.ParseContainerNames(Buckets).FirstOrDefault(n => MainWindowViewModel.ValidateContainerName(n) is not null) is { } invalid)
        {
            return $"Nome de bucket inválido: '{invalid}'. Informe um bucket por linha.";
        }

        return null;
    }

    private string? ValidateAzure()
    {
        if (ShowAzureEndpoint && Endpoint.Trim().Length > 0 && !Uri.TryCreate(Endpoint.Trim(), UriKind.Absolute, out _))
        {
            return "A URL do serviço Blob deve ser completa, por exemplo https://minhaconta.blob.core.windows.net.";
        }

        if (SelectedType.Azure == AzureAuthMode.SharedKey && string.IsNullOrWhiteSpace(AzureAccountName))
        {
            return "Informe o nome da conta de armazenamento.";
        }

        if (SelectedType.Azure is AzureAuthMode.Sas or AzureAuthMode.EntraId && string.IsNullOrWhiteSpace(AzureAccountName) && Endpoint.Trim().Length == 0)
        {
            return "Informe o nome da conta de armazenamento ou a URL do serviço Blob.";
        }

        if (ShowAzureSecret && !IsEditing && string.IsNullOrWhiteSpace(SecretAccessKey))
        {
            return $"Informe: {AzureSecretLabel.ToLowerInvariant()}.";
        }

        return AccountDefinition.ParseContainerNames(Buckets).FirstOrDefault(n => MainWindowViewModel.ValidateContainerName(n) is not null) is { } invalid
            ? $"Nome de container inválido: '{invalid}'. Informe um por linha."
            : null;
    }

    /// <summary>
    /// Conta pronta para salvar. Segredo: novo valor; null = manter o salvo; "" = remover (tipo sem chave).
    /// </summary>
    public (AccountDefinition Account, string? Secret) Build()
    {
        var settings = new Dictionary<string, string>();
        if (IsAzure)
        {
            settings[AzureAccountSettings.Auth] = SelectedType.Azure!.Value.ToString();
            if (ShowAzureAccount && AzureAccountName.Trim().Length > 0)
            {
                settings[AzureAccountSettings.AccountName] = AzureAccountName.Trim();
            }

            if (ShowAzureEndpoint && Endpoint.Trim().Length > 0)
            {
                settings[AzureAccountSettings.Endpoint] = Endpoint.Trim();
            }

            if (ShowTenant && TenantId.Trim().Length > 0)
            {
                settings[AzureAccountSettings.TenantId] = TenantId.Trim();
            }
        }
        else
        {
            settings[S3AccountSettings.Auth] = SelectedType.Auth.ToString();
            settings[S3AccountSettings.Region] = Region.Trim();
        }

        if (ShowEndpoint)
        {
            settings[S3AccountSettings.Endpoint] = Endpoint.Trim();
            settings[S3AccountSettings.PathStyle] = PathStyle.ToString();
        }

        if (ShowAccessKey)
        {
            settings[S3AccountSettings.AccessKeyId] = AccessKeyId.Trim();
        }

        if (ShowProfile)
        {
            settings[S3AccountSettings.Profile] = ProfileName.Trim();
        }

        if (ShowAssumeRole && RoleArn.Trim().Length > 0)
        {
            settings[S3AccountSettings.RoleArn] = RoleArn.Trim();
            if (ExternalId.Trim().Length > 0)
            {
                settings[S3AccountSettings.ExternalId] = ExternalId.Trim();
            }

            if (MfaSerial.Trim().Length > 0)
            {
                settings[S3AccountSettings.MfaSerial] = MfaSerial.Trim();
            }
        }

        var account = new AccountDefinition
        {
            Id = _existing?.Id ?? Guid.NewGuid(),
            Name = Name.Trim(),
            Kind = SelectedType.Kind,
            Settings = settings,
        }.WithPinnedContainers(AccountDefinition.ParseContainerNames(Buckets));

        string? secret = !ShowAccessKey && !ShowAzureSecret ? string.Empty
            : SecretAccessKey.Length > 0 ? SecretAccessKey
            : IsEditing ? null
            : string.Empty;
        return (account, secret);
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        if (Validate() is { } error)
        {
            (TestSucceeded, TestResult) = (false, error);
            return;
        }

        await RunTestAsync();
    }

    /// <summary>
    /// Validação completa antes de salvar: além do formulário, cada bucket informado precisa existir e abrir com esta
    /// credencial. Devolve a mensagem de erro, ou null se pode salvar.
    /// </summary>
    public async Task<string?> ValidateForSaveAsync()
    {
        if (Validate() is { } error)
        {
            return error;
        }

        if (AccountDefinition.ParseContainerNames(Buckets).Count == 0)
        {
            return null;
        }

        var result = await RunTestAsync();
        return result.Success ? null : result.Message;
    }

    private async Task<ConnectionTestResult> RunTestAsync()
    {
        IsTesting = true;
        TestResult = "Testando…";
        TestSucceeded = null;
        TestHasWarning = false;
        try
        {
            var (account, secret) = Build();
            secret ??= await _loadExistingSecret();
            var result = await _registry.TestConnectionAsync(account, secret);
            (TestHasWarning, TestSucceeded, TestResult) = (result.Warning, result.Success, result.Message);
            return result;
        }
        finally
        {
            IsTesting = false;
        }
    }
}
