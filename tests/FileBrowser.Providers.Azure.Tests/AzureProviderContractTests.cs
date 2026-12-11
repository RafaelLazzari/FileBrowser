using Azure.Storage.Blobs;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Testing;
using Testcontainers.Azurite;

namespace FileBrowser.Providers.Azure.Tests;

/// <summary>
/// Azurite para os testes: um já em execução (variável FILEBROWSER_AZURITE_CONNECTION com a cadeia de conexão, útil
/// sem Docker: <c>npx azurite --skipApiVersionCheck</c>) ou um container via Testcontainers.
/// </summary>
public sealed class AzuriteFixture : IAsyncLifetime
{
    private const string Image = "mcr.microsoft.com/azure-storage/azurite:3.35.0";

    private AzuriteContainer? _container;

    public string? UnavailableReason { get; private set; }

    public string? ConnectionString { get; private set; }

    public async ValueTask InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("FILEBROWSER_AZURITE_CONNECTION") is { Length: > 0 } external)
        {
            ConnectionString = external;
            return;
        }

        try
        {
            _container = new AzuriteBuilder(Image).WithCommand("--skipApiVersionCheck").Build();
            await _container.StartAsync();
            ConnectionString = _container.GetConnectionString();
        }
#pragma warning disable CA1031 // qualquer falha ao subir o container significa "ambiente sem Docker"
        catch (Exception ex) when (Environment.GetEnvironmentVariable("FILEBROWSER_REQUIRE_DOCKER") != "true")
#pragma warning restore CA1031
        {
            UnavailableReason = $"Azurite/Docker indisponível: {ex.GetType().Name}: {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    public AzureBlobStorageProvider CreateProvider() => new(new BlobServiceClient(ConnectionString));
}

public sealed class AzureProviderContractTests(AzuriteFixture azurite) : StorageProviderContractTests, IClassFixture<AzuriteFixture>
{
    protected override string? SkipReason => azurite.UnavailableReason;

    protected override Task<IStorageProvider> CreateProviderAsync() => Task.FromResult<IStorageProvider>(azurite.CreateProvider());
}

/// <summary>Recursos específicos do Azure contra o Azurite.</summary>
public sealed class AzureFeatureTests(AzuriteFixture azurite) : IClassFixture<AzuriteFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(AzureBlobStorageProvider Provider, string Container)> StartAsync()
    {
        Assert.SkipWhen(azurite.UnavailableReason is not null, azurite.UnavailableReason ?? string.Empty);
        var provider = azurite.CreateProvider();
        var container = $"az-{Guid.NewGuid():N}"[..24];
        await provider.CreateContainerAsync(container, Ct);
        return (provider, container);
    }

    private static async Task PutAsync(AzureBlobStorageProvider provider, ItemRef item, string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        await provider.UploadAsync(item, new MemoryStream(bytes), bytes.Length, new UploadOptions("text/plain"), Ct);
    }

    [Fact]
    public async Task SetMetadata_altera_no_lugar_sem_perder_o_conteudo()
    {
        var (provider, container) = await StartAsync();
        var item = new ItemRef(container, "a.txt");
        await PutAsync(provider, item, "conteudo");

        await provider.SetMetadataAsync(item, new ItemMetadata("text/csv", "max-age=5", UserMetadata: new Dictionary<string, string> { ["projeto"] = "fb" }), Ct);

        var properties = await provider.GetPropertiesAsync(item, Ct);
        Assert.Equal("text/csv", properties.ContentType);
        Assert.Equal("max-age=5", properties.Headers["Cache-Control"]);
        Assert.Equal("fb", properties.Metadata["projeto"]);
        Assert.Equal(8, properties.Size);
    }

    [Fact]
    public async Task Camada_de_acesso_muda_e_aparece_na_listagem()
    {
        var (provider, container) = await StartAsync();
        var item = new ItemRef(container, "frio.txt");
        await PutAsync(provider, item, "x");

        await provider.SetTierAsync(item, "Cool", Ct);

        var listed = new List<StorageItem>();
        await foreach (var page in provider.ListAsync(container, "", cancellationToken: Ct))
        {
            listed.AddRange(page);
        }

        Assert.Equal("Cool", Assert.Single(listed).StorageClass);
        Assert.Equal("Cool", (await provider.GetPropertiesAsync(item, Ct)).StorageClass);
    }

    [Fact]
    public async Task Configuracao_e_acesso_do_container_sao_lidos()
    {
        var (provider, container) = await StartAsync();
        await PutAsync(provider, new ItemRef(container, "a.txt"), "x");

        var sections = await provider.GetConfigurationAsync(container, Ct);
        var access = await provider.GetAccessControlAsync(new ItemRef(container, "a.txt"), Ct);

        Assert.Contains(sections, s => s.Name == "Container" && s.Value!.Contains("Acesso público", StringComparison.Ordinal));
        Assert.Contains(access.Grants, g => g.Permission == "Bloqueado");
    }

    [Fact]
    public async Task Pasta_vazia_usa_marcador_do_Data_Lake_e_excluir_pasta_preserva_arquivo_homonimo()
    {
        var (provider, container) = await StartAsync();
        await provider.CreateFolderAsync(new ItemRef(container, "relatorios/"), Ct);
        await PutAsync(provider, new ItemRef(container, "relatorios"), "arquivo sem extensão");
        await PutAsync(provider, new ItemRef(container, "relatorios/2026.txt"), "x");

        var marker = await provider.GetPropertiesAsync(new ItemRef(container, "relatorios"), Ct);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount("arquivo sem extensão"), marker.Size); // o upload substituiu o marcador pelo arquivo
        await provider.CreateFolderAsync(new ItemRef(container, "vazia/"), Ct);
        Assert.Equal("true", (await provider.GetPropertiesAsync(new ItemRef(container, "vazia"), Ct)).Metadata[AzureBlobStorageProvider.FolderMetadataKey]);

        await provider.DeleteAsync(container, ["relatorios/", "vazia/"], Ct);

        var left = new List<string>();
        await foreach (var page in provider.ListAsync(container, "", new ListOptions { Recursive = true, IncludeFolderMarkers = true }, Ct))
        {
            left.AddRange(page.Select(i => i.Key));
        }

        Assert.Equal(["relatorios"], left);
    }

    [Fact]
    public async Task Upload_abortado_descarta_blocos_e_mantem_arquivo_existente()
    {
        var (provider, container) = await StartAsync();
        var item = new ItemRef(container, "existente.txt");
        await PutAsync(provider, item, "original");

        await using (var session = await provider.BeginUploadAsync(item, cancellationToken: Ct))
        {
            await session.UploadPartAsync(1, new MemoryStream([1, 2, 3]), 3, Ct);
            await session.AbortAsync(Ct);
        }

        await using var read = await provider.OpenReadAsync(item, cancellationToken: Ct);
        Assert.Equal("original", await new StreamReader(read).ReadToEndAsync(Ct));
        Assert.Equal("text/plain", (await provider.GetPropertiesAsync(item, Ct)).ContentType);
    }
}
