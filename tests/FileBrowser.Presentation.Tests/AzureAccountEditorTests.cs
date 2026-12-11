using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Presentation.ViewModels;
using FileBrowser.Providers.Azure;

namespace FileBrowser.Presentation.Tests;

/// <summary>Fase 6: tipos de conta Azure no editor de conta.</summary>
public sealed class AzureAccountEditorTests
{
    private static AccountEditorViewModel Editor(AccountDefinition? existing = null) =>
        new(new StorageProviderRegistry([new AzureStorageProviderFactory()]), existing);

    private static AccountTypeOption Type(AzureAuthMode mode) => AccountEditorViewModel.AccountTypes.Single(t => t.Azure == mode);

    [Fact]
    public void Chave_compartilhada_mostra_os_campos_certos_e_grava_a_conta()
    {
        var editor = Editor();
        editor.SelectedType = Type(AzureAuthMode.SharedKey);

        Assert.True(editor.ShowAzureAccount);
        Assert.True(editor.ShowAzureSecret);
        Assert.False(editor.ShowRegion);
        Assert.False(editor.ShowAccessKey);
        Assert.False(editor.ShowAssumeRole);
        Assert.Equal("Chave de acesso", editor.AzureSecretLabel);

        editor.Name = "Produção";
        Assert.Equal("Informe o nome da conta de armazenamento.", editor.Validate());
        editor.AzureAccountName = "minhaconta";
        Assert.Contains("chave de acesso", editor.Validate(), StringComparison.Ordinal);
        editor.SecretAccessKey = "segredo";
        Assert.Null(editor.Validate());

        var (account, secret) = editor.Build();
        Assert.Equal(ProviderKind.AzureBlob, account.Kind);
        Assert.Equal("SharedKey", account.Get(AzureAccountSettings.Auth));
        Assert.Equal("minhaconta", account.Get(AzureAccountSettings.AccountName));
        Assert.Null(account.Get("region"));
        Assert.Equal("segredo", secret);
    }

    [Fact]
    public void Entra_ID_nao_tem_segredo_e_aceita_tenant_e_URL()
    {
        var editor = Editor();
        editor.SelectedType = Type(AzureAuthMode.EntraId);
        editor.Name = "Entra";
        editor.Endpoint = "https://conta.blob.core.windows.net";
        editor.TenantId = "contoso.onmicrosoft.com";

        Assert.False(editor.ShowAzureSecret);
        Assert.True(editor.ShowTenant);
        Assert.Null(editor.Validate());
        var (account, secret) = editor.Build();
        Assert.Equal("contoso.onmicrosoft.com", account.Get(AzureAccountSettings.TenantId));
        Assert.Equal("https://conta.blob.core.windows.net", account.Get(AzureAccountSettings.Endpoint));
        Assert.Equal(string.Empty, secret); // sem segredo salvo
    }

    [Fact]
    public void Editar_conta_SAS_recarrega_o_tipo_e_mantem_o_segredo_salvo()
    {
        var existing = new AccountDefinition
        {
            Name = "SAS",
            Kind = ProviderKind.AzureBlob,
            Settings = new Dictionary<string, string>
            {
                [AzureAccountSettings.Auth] = "Sas",
                [AzureAccountSettings.AccountName] = "conta",
            },
        }.WithPinnedContainers(["dados"]);

        var editor = Editor(existing);

        Assert.Equal(AzureAuthMode.Sas, editor.SelectedType.Azure);
        Assert.Equal("conta", editor.AzureAccountName);
        Assert.Null(editor.Validate());
        Assert.Null(editor.Build().Secret); // em branco = manter o SAS salvo
    }

    [Fact]
    public async Task Teste_de_conexao_com_servidor_inacessivel_mostra_erro_de_rede()
    {
        // Sem rede: o endpoint não responde e o teste devolve o erro do SDK, sem travar nem lançar.
        var editor = Editor();
        editor.SelectedType = Type(AzureAuthMode.ConnectionString);
        editor.Name = "Local";
        editor.SecretAccessKey = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://127.0.0.1:9/devstoreaccount1;";

        await editor.TestConnectionCommand.ExecuteAsync(null);

        Assert.False(editor.TestSucceeded);
        Assert.StartsWith("Falha de rede", editor.TestResult, StringComparison.Ordinal);
    }
}
