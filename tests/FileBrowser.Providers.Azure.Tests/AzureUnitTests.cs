using Azure;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Providers.Azure.Tests;

/// <summary>Sem rede: ids de bloco, montagem do cliente, SAS local e tradução de erros.</summary>
public sealed class AzureUnitTests
{
    // Conta de desenvolvimento pública e documentada do Azurite (não é segredo).
    private const string DevConnection =
        "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1;";

    [Fact]
    public void Ids_de_bloco_tem_tamanho_fixo_e_voltam_para_sessao_e_parte()
    {
        var session = Guid.NewGuid().ToString("N");
        var first = AzureBlobStorageProvider.BlockIds.For(session, 1);
        var last = AzureBlobStorageProvider.BlockIds.For(session, 50_000);

        Assert.Equal(first.Length, last.Length);
        Assert.Equal((session, 50_000), AzureBlobStorageProvider.BlockIds.TryParse(last));
        Assert.Null(AzureBlobStorageProvider.BlockIds.TryParse("bloco-de-outra-ferramenta"));
        Assert.Null(AzureBlobStorageProvider.BlockIds.TryParse(Convert.ToBase64String("000001"u8.ToArray())));
    }

    [Fact]
    public async Task URL_de_compartilhamento_com_chave_e_assinada_localmente()
    {
        var provider = new AzureStorageProviderFactory().Create(Account(AzureAuthMode.ConnectionString), DevConnection);

        var url = await provider.CreateShareUrlAsync(new ItemRef("dados", "pasta/relatório.pdf"), TimeSpan.FromHours(1), cancellationToken: TestContext.Current.CancellationToken);

        Assert.StartsWith("http://127.0.0.1:10000/devstoreaccount1/dados/pasta/relat%C3%B3rio.pdf?", url.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("sp=r", url.Query, StringComparison.Ordinal);
        Assert.Contains("sig=", url.Query, StringComparison.Ordinal);
    }

    [Fact]
    public void Chave_compartilhada_usa_o_endpoint_padrao_da_conta()
    {
        var account = Account(AzureAuthMode.SharedKey, (AzureAccountSettings.AccountName, "minhaconta"));

        var provider = new AzureStorageProviderFactory().Create(account, Convert.ToBase64String(new byte[64]));

        Assert.Equal("https://minhaconta.blob.core.windows.net/c/a.txt", provider.GetItemUrl(new ItemRef("c", "a.txt")).AbsoluteUri);
        Assert.Equal(ProviderKind.AzureBlob, provider.Kind);
    }

    [Theory]
    [InlineData(AzureAuthMode.ConnectionString, null)]
    [InlineData(AzureAuthMode.SharedKey, "chave")]
    [InlineData(AzureAuthMode.Sas, "sv=2024&sig=x")]
    public void Conta_incompleta_explica_o_que_falta(AzureAuthMode mode, string? secret)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new AzureStorageProviderFactory().Create(Account(mode), secret));

        Assert.StartsWith("Informe", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SAS_e_Entra_ID_aceitam_URL_do_servico()
    {
        var sas = Account(AzureAuthMode.Sas, (AzureAccountSettings.Endpoint, "https://conta.blob.core.windows.net"));
        var entra = Account(AzureAuthMode.EntraId, (AzureAccountSettings.AccountName, "conta"));

        Assert.Equal("conta.blob.core.windows.net", new AzureStorageProviderFactory().Create(sas, "?sv=2024&sig=x").GetItemUrl(new ItemRef("c", "k")).Host);
        Assert.Equal("conta.blob.core.windows.net", new AzureStorageProviderFactory().Create(entra, null).GetItemUrl(new ItemRef("c", "k")).Host);
    }

    [Theory]
    [InlineData(404, "BlobNotFound", typeof(StorageNotFoundException))]
    [InlineData(403, "AuthorizationPermissionMismatch", typeof(StorageAccessDeniedException))]
    [InlineData(403, "AuthenticationFailed", typeof(StorageException))]
    [InlineData(409, "ContainerAlreadyExists", typeof(StorageConflictException))]
    [InlineData(500, "InternalError", typeof(StorageException))]
    public async Task Erros_do_Azure_viram_excecoes_do_FileBrowser(int status, string code, Type expected)
    {
        var ex = await Assert.ThrowsAnyAsync<StorageException>(() =>
            AzureBlobStorageProvider.Translate(() => Task.FromException<bool>(new RequestFailedException(status, "falhou", code, null))));

        Assert.Equal(expected, ex.GetType());
    }

    [Fact]
    public async Task Servidor_inacessivel_vira_falha_de_rede()
    {
        var failures = new AggregateException(new RequestFailedException("recusada"), new RequestFailedException("recusada de novo"));

        var ex = await Assert.ThrowsAsync<StorageException>(() => AzureBlobStorageProvider.Translate(() => Task.FromException<bool>(failures)));

        Assert.StartsWith("Falha de rede após 2 tentativas", ex.Message, StringComparison.Ordinal);
    }

    private static AccountDefinition Account(AzureAuthMode mode, params (string Key, string Value)[] settings)
    {
        var values = settings.ToDictionary(s => s.Key, s => s.Value);
        values[AzureAccountSettings.Auth] = mode.ToString();
        return new AccountDefinition { Name = "Azure", Kind = ProviderKind.AzureBlob, Settings = values };
    }
}
