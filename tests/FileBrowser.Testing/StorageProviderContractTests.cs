using System.Text;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using Xunit;

namespace FileBrowser.Testing;

/// <summary>
/// Bateria de testes que define o comportamento esperado de qualquer <see cref="IStorageProvider"/>.
/// Para um novo provedor, herde esta classe e implemente <see cref="CreateProviderAsync"/>.
/// </summary>
public abstract class StorageProviderContractTests
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Motivo para pular os testes (ex.: Docker indisponível), ou null para executar.</summary>
    protected virtual string? SkipReason => null;

    protected abstract Task<IStorageProvider> CreateProviderAsync();

    [Fact]
    public async Task CreateContainer_aparece_na_listagem_e_pode_ser_excluido()
    {
        var provider = await StartAsync();
        var name = NewContainerName();

        await provider.CreateContainerAsync(name, Ct);
        Assert.Contains(await provider.ListContainersAsync(Ct), c => c.Name == name);

        await provider.DeleteContainerAsync(name, Ct);
        Assert.DoesNotContain(await provider.ListContainersAsync(Ct), c => c.Name == name);
    }

    [Fact]
    public async Task ListAsync_hierarquico_devolve_pastas_e_arquivos_do_nivel_em_ordem()
    {
        var (provider, container) = await StartWithContainerAsync();
        await PutAsync(provider, container, "b.txt", "b");
        await PutAsync(provider, container, "a.txt", "a");
        await PutAsync(provider, container, "docs/1.txt", "1");
        await PutAsync(provider, container, "docs/sub/2.txt", "2");
        await PutAsync(provider, container, "img/x.png", "x");
        await provider.CreateFolderAsync(new ItemRef(container, "vazia/"), Ct);

        var root = await ListAllAsync(provider, container, string.Empty);
        Assert.Equal(["a.txt", "b.txt", "docs/", "img/", "vazia/"], root.Select(i => i.Key));
        Assert.All(root.Where(i => i.Key.EndsWith('/')), i => Assert.True(i.IsFolder));
        Assert.Equal(1, root.Single(i => i.Key == "a.txt").Size);

        var docs = await ListAllAsync(provider, container, "docs/");
        Assert.Equal(["docs/1.txt", "docs/sub/"], docs.Select(i => i.Key));

        Assert.Empty(await ListAllAsync(provider, container, "vazia/")); // o marcador não é listado como filho
    }

    [Fact]
    public async Task ListAsync_recursivo_devolve_somente_arquivos_de_todos_os_niveis()
    {
        var (provider, container) = await StartWithContainerAsync();
        await PutAsync(provider, container, "a.txt", "a");
        await PutAsync(provider, container, "docs/1.txt", "1");
        await PutAsync(provider, container, "docs/sub/2.txt", "2");
        await provider.CreateFolderAsync(new ItemRef(container, "vazia/"), Ct);

        var all = await ListAllAsync(provider, container, string.Empty, new ListOptions { Recursive = true });
        Assert.Equal(["a.txt", "docs/1.txt", "docs/sub/2.txt"], all.Select(i => i.Key));
        Assert.All(all, i => Assert.False(i.IsFolder));
    }

    [Fact]
    public async Task ListAsync_recursivo_com_marcadores_inclui_pastas_vazias()
    {
        var (provider, container) = await StartWithContainerAsync();
        await PutAsync(provider, container, "docs/1.txt", "1");
        await provider.CreateFolderAsync(new ItemRef(container, "docs/vazia/"), Ct);

        var all = await ListAllAsync(provider, container, "docs/", new ListOptions { Recursive = true, IncludeFolderMarkers = true });

        Assert.Equal(["docs/1.txt", "docs/vazia/"], all.Select(i => i.Key));
        Assert.True(all[1].IsFolder);
    }

    [Fact]
    public async Task GetItemUrl_contem_container_e_chave_escapada()
    {
        var (provider, container) = await StartWithContainerAsync();

        var url = provider.GetItemUrl(new ItemRef(container, "pasta/relatório final.pdf")).AbsoluteUri;

        Assert.Contains(container, url, StringComparison.Ordinal);
        Assert.EndsWith("pasta/relat%C3%B3rio%20final.pdf", url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListAsync_respeita_o_tamanho_de_pagina()
    {
        var (provider, container) = await StartWithContainerAsync();
        for (var i = 0; i < 5; i++)
        {
            await PutAsync(provider, container, $"f{i}.txt", "x");
        }

        var pages = new List<IReadOnlyList<StorageItem>>();
        await foreach (var page in provider.ListAsync(container, string.Empty, new ListOptions { PageSize = 2 }, Ct))
        {
            pages.Add(page);
        }

        Assert.Equal([2, 2, 1], pages.Select(p => p.Count));
    }

    [Fact]
    public async Task Upload_em_partes_e_leitura_por_intervalo()
    {
        var (provider, container) = await StartWithContainerAsync();
        var target = new ItemRef(container, "grande.bin");
        var part2 = "fim-do-arquivo"u8.ToArray();
        long firstPartSize;

        await using (var session = await provider.BeginUploadAsync(target, new UploadOptions("application/octet-stream"), Ct))
        {
            // A primeira parte precisa ter o tamanho mínimo do provedor (5 MiB no S3); a última pode ser menor.
            firstPartSize = Math.Max(session.MinPartSize, 1024);
            var part1 = new byte[firstPartSize];
            Array.Fill(part1, (byte)'A');

            // Partes enviadas fora de ordem: o provedor deve montar o objeto pela numeração.
            await session.UploadPartAsync(2, new MemoryStream(part2), part2.Length, Ct);
            await session.UploadPartAsync(1, new MemoryStream(part1), part1.Length, Ct);
            await session.CompleteAsync(Ct);
        }

        var properties = await provider.GetPropertiesAsync(target, Ct);
        Assert.Equal(firstPartSize + part2.Length, properties.Size);

        await using (var head = await provider.OpenReadAsync(target, 0, 3, Ct))
        {
            Assert.Equal("AAA", await ReadStringAsync(head));
        }

        await using var tail = await provider.OpenReadAsync(target, firstPartSize, part2.Length, Ct);
        Assert.Equal("fim-do-arquivo", await ReadStringAsync(tail));
    }

    [Fact]
    public async Task Upload_simples_grava_conteudo_tipo_e_metadados()
    {
        var (provider, container) = await StartWithContainerAsync();
        var target = new ItemRef(container, "pequeno.json");
        var bytes = "{\"a\":1}"u8.ToArray();

        await provider.UploadAsync(target, new MemoryStream(bytes), bytes.Length, new UploadOptions("application/json", new Dictionary<string, string> { ["origem"] = "teste" }), Ct);

        var properties = await provider.GetPropertiesAsync(target, Ct);
        Assert.Equal(bytes.Length, properties.Size);
        Assert.Equal("application/json", properties.ContentType);
        Assert.Equal("teste", properties.Metadata["origem"]);
        await using var read = await provider.OpenReadAsync(target, cancellationToken: Ct);
        Assert.Equal("{\"a\":1}", await ReadStringAsync(read));
    }

    [Fact]
    public async Task Upload_em_partes_retomado_por_sessao_informa_partes_ja_enviadas()
    {
        var (provider, container) = await StartWithContainerAsync();
        var target = new ItemRef(container, "retomado.bin");
        string sessionId;
        long partSize;
        await using (var first = await provider.BeginUploadAsync(target, cancellationToken: Ct))
        {
            partSize = Math.Max(first.MinPartSize, 1024);
            sessionId = first.SessionId;
            await first.UploadPartAsync(1, new MemoryStream(new byte[partSize]), partSize, Ct);
            first.Detach(); // simula o app fechando no meio
        }

        var incomplete = await provider.GetFeature<IIncompleteUploadsFeature>()!.ListIncompleteUploadsAsync(container, Ct);
        Assert.Contains(incomplete, u => u.SessionId == sessionId && u.Item == target);

        await using (var resumed = await provider.ResumeUploadAsync(target, sessionId, Ct))
        {
            Assert.Equal([1], resumed.CompletedParts);
            await resumed.UploadPartAsync(2, new MemoryStream("fim"u8.ToArray()), 3, Ct);
            await resumed.CompleteAsync(Ct);
        }

        Assert.Equal(partSize + 3, (await provider.GetPropertiesAsync(target, Ct)).Size);
        Assert.DoesNotContain(await provider.GetFeature<IIncompleteUploadsFeature>()!.ListIncompleteUploadsAsync(container, Ct), u => u.SessionId == sessionId);
        await Assert.ThrowsAsync<StorageNotFoundException>(() => provider.ResumeUploadAsync(target, sessionId, Ct));
    }

    [Fact]
    public async Task Upload_incompleto_pode_ser_abortado_pela_lista()
    {
        var (provider, container) = await StartWithContainerAsync();
        var target = new ItemRef(container, "abandonado.bin");
        var session = await provider.BeginUploadAsync(target, cancellationToken: Ct);
        await session.UploadPartAsync(1, new MemoryStream([1, 2, 3]), 3, Ct);
        session.Detach();
        await session.DisposeAsync();
        var feature = provider.GetFeature<IIncompleteUploadsFeature>()!;

        var upload = Assert.Single(await feature.ListIncompleteUploadsAsync(container, Ct), u => u.Item == target);
        await feature.AbortIncompleteUploadAsync(upload, Ct);

        Assert.DoesNotContain(await feature.ListIncompleteUploadsAsync(container, Ct), u => u.Item == target);
    }

    [Fact]
    public async Task Tags_do_objeto_sao_gravadas_substituidas_e_removidas()
    {
        var (provider, container) = await StartWithContainerAsync();
        if (provider.GetFeature<ITaggingFeature>() is not { } tagging)
        {
            return;
        }

        var item = new ItemRef(container, "com-tags.txt");
        await PutAsync(provider, container, item.Key, "x");

        await tagging.SetTagsAsync(item, new Dictionary<string, string> { ["projeto"] = "fb", ["ambiente"] = "dev" }, Ct);
        Assert.Equal("fb", (await tagging.GetTagsAsync(item, Ct))["projeto"]);

        await tagging.SetTagsAsync(item, new Dictionary<string, string> { ["ambiente"] = "prod" }, Ct);
        Assert.Equal(["ambiente"], (await tagging.GetTagsAsync(item, Ct)).Keys);

        await tagging.SetTagsAsync(item, new Dictionary<string, string>(), Ct);
        Assert.Empty(await tagging.GetTagsAsync(item, Ct));
    }

    [Fact]
    public async Task Upload_aplica_cache_control_e_disposition()
    {
        var (provider, container) = await StartWithContainerAsync();
        var item = new ItemRef(container, "site/index.html");
        var bytes = "<html></html>"u8.ToArray();

        await provider.UploadAsync(item, new MemoryStream(bytes), bytes.Length, new UploadOptions("text/html", CacheControl: "max-age=60", ContentDisposition: "inline"), Ct);

        var properties = await provider.GetPropertiesAsync(item, Ct);
        Assert.Equal("text/html", properties.ContentType);
        Assert.Equal("max-age=60", properties.Headers["Cache-Control"]);
        Assert.Equal("inline", properties.Headers["Content-Disposition"]);
    }

    [Fact]
    public async Task GetProperties_de_item_inexistente_lanca_NotFound()
    {
        var (provider, container) = await StartWithContainerAsync();
        await Assert.ThrowsAsync<StorageNotFoundException>(() => provider.GetPropertiesAsync(new ItemRef(container, "nao-existe.txt"), Ct));
    }

    [Fact]
    public async Task SetMetadata_altera_content_type_e_metadados_de_usuario()
    {
        var (provider, container) = await StartWithContainerAsync();
        var item = new ItemRef(container, "meta.txt");
        await PutAsync(provider, container, item.Key, "conteudo");

        await provider.SetMetadataAsync(item, new ItemMetadata("text/plain", UserMetadata: new Dictionary<string, string> { ["origem"] = "teste" }), Ct);

        var properties = await provider.GetPropertiesAsync(item, Ct);
        Assert.Equal("text/plain", properties.ContentType);
        Assert.Equal("teste", properties.Metadata["origem"]);
    }

    [Fact]
    public async Task Copy_e_Delete_de_pasta_recursivo()
    {
        var (provider, container) = await StartWithContainerAsync();
        await PutAsync(provider, container, "origem/a.txt", "conteudo-a");
        await PutAsync(provider, container, "origem/sub/b.txt", "b");
        await PutAsync(provider, container, "fica.txt", "c");

        await provider.CopyAsync(new ItemRef(container, "origem/a.txt"), new ItemRef(container, "copia.txt"), cancellationToken: Ct);
        await using (var copy = await provider.OpenReadAsync(new ItemRef(container, "copia.txt"), cancellationToken: Ct))
        {
            Assert.Equal("conteudo-a", await ReadStringAsync(copy));
        }

        await provider.DeleteAsync(container, ["origem/", "copia.txt"], Ct);

        var remaining = await ListAllAsync(provider, container, string.Empty, new ListOptions { Recursive = true });
        Assert.Equal(["fica.txt"], remaining.Select(i => i.Key));
    }

    [Fact]
    public async Task DeleteContainer_com_objetos_lanca_Conflict()
    {
        var (provider, container) = await StartWithContainerAsync();
        await PutAsync(provider, container, "x.txt", "x");

        await Assert.ThrowsAsync<StorageConflictException>(() => provider.DeleteContainerAsync(container, Ct));
    }

    [Fact]
    public async Task CreateShareUrl_devolve_url_absoluta()
    {
        var (provider, container) = await StartWithContainerAsync();
        await PutAsync(provider, container, "compartilhado.txt", "x");

        var url = await provider.CreateShareUrlAsync(new ItemRef(container, "compartilhado.txt"), TimeSpan.FromMinutes(5), cancellationToken: Ct);

        Assert.True(url.IsAbsoluteUri);
    }

    // ---- utilitários ----

    protected static string NewContainerName() => $"ct-{Guid.NewGuid():N}"[..24];

    protected static async Task PutAsync(IStorageProvider provider, string container, string key, string content)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var bytes = Encoding.UTF8.GetBytes(content);
        await using var session = await provider.BeginUploadAsync(new ItemRef(container, key), cancellationToken: Ct);
        await session.UploadPartAsync(1, new MemoryStream(bytes), bytes.Length, Ct);
        await session.CompleteAsync(Ct);
    }

    protected static async Task<List<StorageItem>> ListAllAsync(IStorageProvider provider, string container, string prefix, ListOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var result = new List<StorageItem>();
        await foreach (var page in provider.ListAsync(container, prefix, options, Ct))
        {
            result.AddRange(page);
        }

        return result;
    }

    private static async Task<string> ReadStringAsync(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(Ct);
    }

    private async Task<IStorageProvider> StartAsync()
    {
        Assert.SkipWhen(SkipReason is not null, SkipReason ?? string.Empty);
        return await CreateProviderAsync();
    }

    private async Task<(IStorageProvider Provider, string Container)> StartWithContainerAsync()
    {
        var provider = await StartAsync();
        var container = NewContainerName();
        await provider.CreateContainerAsync(container, Ct);
        return (provider, container);
    }
}
