using FileBrowser.Core.Models;
using FileBrowser.Core.Abstractions;
using FileBrowser.Providers.InMemory;
using FileBrowser.Testing;

namespace FileBrowser.Core.Tests;

/// <summary>O provedor em memória é a referência do contrato e precisa passar na mesma bateria do S3.</summary>
public sealed class InMemoryProviderContractTests : StorageProviderContractTests
{
    protected override Task<IStorageProvider> CreateProviderAsync() =>
        Task.FromResult<IStorageProvider>(new InMemoryStorageProvider());
}

public class DemoDataTests
{
    [Fact]
    public async Task Gera_os_containers_e_a_pasta_grande()
    {
        var provider = DemoData.CreateProvider(largeFolderFiles: 2_500);
        var ct = TestContext.Current.CancellationToken;

        var containers = await provider.ListContainersAsync(ct);
        Assert.Equal([DemoData.LargeFolderContainer, DemoData.HierarchyContainer, DemoData.EmptyContainer], containers.Select(c => c.Name));

        var count = 0;
        await foreach (var page in provider.ListAsync(DemoData.LargeFolderContainer, "arquivos/", cancellationToken: ct))
        {
            Assert.True(page.Count <= 1000);
            count += page.Count;
        }

        Assert.Equal(2_500, count);
    }
}

public class InMemoryFeatureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<InMemoryStorageProvider> WithObjectAsync(string content, bool versioned = false)
    {
        var provider = new InMemoryStorageProvider();
        await provider.CreateContainerAsync("b", Ct);
        if (versioned)
        {
            provider.EnableVersioning("b");
        }

        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        await provider.UploadAsync(new ItemRef("b", "a.txt"), new MemoryStream(bytes), bytes.Length, cancellationToken: Ct);
        return provider;
    }

    private static async Task<string> ReadAsync(Stream stream)
    {
        await using (stream)
        {
            using var reader = new StreamReader(stream);
            return await reader.ReadToEndAsync(Ct);
        }
    }

    [Fact]
    public async Task Versoes_sao_listadas_da_mais_nova_para_a_mais_antiga_e_restauradas()
    {
        var provider = await WithObjectAsync("v1", versioned: true);
        var item = new ItemRef("b", "a.txt");
        await provider.UploadAsync(item, new MemoryStream("v2"u8.ToArray()), 2, cancellationToken: Ct);
        var versioning = provider.GetFeature<IVersioningFeature>()!;

        var versions = await versioning.ListVersionsAsync(item, Ct).ToListAsync(Ct);
        Assert.Equal(2, versions.Count);
        Assert.True(versions[0].IsLatest);
        Assert.Equal("v1", await ReadAsync(await versioning.OpenVersionReadAsync(item, versions[1].VersionId, Ct)));

        await versioning.RestoreVersionAsync(item, versions[1].VersionId, Ct);

        Assert.Equal("v1", await ReadAsync(await provider.OpenReadAsync(item, cancellationToken: Ct)));
        Assert.Equal(3, (await versioning.ListVersionsAsync(item, Ct).ToListAsync(Ct)).Count);
    }

    [Fact]
    public async Task Excluir_com_versionamento_cria_marcador_e_apagar_o_marcador_traz_o_objeto_de_volta()
    {
        var provider = await WithObjectAsync("v1", versioned: true);
        var item = new ItemRef("b", "a.txt");
        var versioning = provider.GetFeature<IVersioningFeature>()!;

        await provider.DeleteAsync("b", ["a.txt"], Ct);
        await Assert.ThrowsAsync<StorageNotFoundException>(() => provider.GetPropertiesAsync(item, Ct));
        var marker = (await versioning.ListVersionsAsync(item, Ct).ToListAsync(Ct))[0];
        Assert.True(marker.IsDeleteMarker);

        await versioning.DeleteVersionAsync(item, marker.VersionId, Ct);

        Assert.Equal("v1", await ReadAsync(await provider.OpenReadAsync(item, cancellationToken: Ct)));
    }

    [Fact]
    public async Task Glacier_exige_restauracao_antes_de_mudar_a_classe()
    {
        var provider = await WithObjectAsync("x");
        var item = new ItemRef("b", "a.txt");
        var tiers = provider.GetFeature<IStorageTierFeature>()!;

        await tiers.SetTierAsync(item, "GLACIER", Ct);
        Assert.Equal("GLACIER", (await provider.GetPropertiesAsync(item, Ct)).StorageClass);
        await Assert.ThrowsAsync<StorageException>(() => tiers.SetTierAsync(item, "STANDARD", Ct));

        await tiers.RequestRestoreAsync(item, 3, "Standard", Ct);

        Assert.Contains("ongoing-request=\"true\"", (await provider.GetPropertiesAsync(item, Ct)).Headers["x-amz-restore"], StringComparison.Ordinal);
        await Assert.ThrowsAsync<StorageConflictException>(() => tiers.RequestRestoreAsync(item, 3, "Standard", Ct));
    }

    [Fact]
    public async Task Configuracao_do_container_e_somente_leitura()
    {
        var provider = await WithObjectAsync("x");
        provider.ContainerPolicy = "{}";
        var config = provider.GetFeature<IContainerConfigurationFeature>()!;

        var sections = await config.GetConfigurationAsync("b", Ct);

        Assert.Equal("{}", sections.Single(s => s.Name == "Política do bucket").Value);
        Assert.NotNull(sections.Single(s => s.Name == "Ciclo de vida").Error);
        await Assert.ThrowsAsync<NotSupportedException>(() => provider.GetFeature<IVersioningFeature>()!.SetVersioningEnabledAsync("b", true, Ct));
    }
}
