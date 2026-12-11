using FileBrowser.Core.Models;
using FileBrowser.Core.Search;
using FileBrowser.Providers.InMemory;

namespace FileBrowser.Core.Tests;

public class ItemSearchTests
{
    private static readonly DateTimeOffset Jan = new(2026, 1, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jun = new(2026, 6, 10, 0, 0, 0, TimeSpan.Zero);

    private static async Task<List<string>> SearchAsync(SearchCriteria criteria, string prefix = "")
    {
        var provider = new InMemoryStorageProvider();
        provider.Seed("b", "docs/Relatorio-2026.pdf", 2_000_000, Jun);
        provider.Seed("b", "docs/antigo/relatorio-2020.pdf", 10, Jan, "GLACIER");
        provider.Seed("b", "fotos/praia.jpg", 500_000, Jun);
        provider.Seed("b", "fotos/2026/rio.JPG", 800_000, Jan);
        provider.Seed("b", "leia-me.txt", 100, Jun);
        var keys = new List<string>();
        await foreach (var page in ItemSearch.SearchAsync(provider, "b", prefix, criteria, cancellationToken: TestContext.Current.CancellationToken))
        {
            keys.AddRange(page.Select(i => i.Key));
        }

        return keys;
    }

    [Fact]
    public async Task Texto_sem_curinga_busca_no_nome_sem_diferenciar_maiusculas() =>
        Assert.Equal(["docs/Relatorio-2026.pdf", "docs/antigo/relatorio-2020.pdf"], await SearchAsync(new SearchCriteria { NamePattern = "relatorio" }));

    [Fact]
    public async Task Curinga_casa_o_nome_em_qualquer_pasta() =>
        Assert.Equal(["fotos/2026/rio.JPG", "fotos/praia.jpg"], await SearchAsync(new SearchCriteria { NamePattern = "*.jpg" }));

    [Fact]
    public async Task Tamanho_data_e_classe_filtram() =>
        Assert.Equal(["docs/Relatorio-2026.pdf"], await SearchAsync(new SearchCriteria { MinSize = 1_000_000, ModifiedAfter = Jun.AddDays(-1) }));

    [Fact]
    public async Task Busca_fica_no_prefixo_e_padroes_com_barra_valem_para_o_caminho_relativo()
    {
        Assert.Equal(["docs/antigo/relatorio-2020.pdf"], await SearchAsync(new SearchCriteria { StorageClass = "glacier" }, "docs/"));
        Assert.Equal(["fotos/2026/rio.JPG"], await SearchAsync(new SearchCriteria { NamePattern = "2026/*" }, "fotos/"));
    }
}
