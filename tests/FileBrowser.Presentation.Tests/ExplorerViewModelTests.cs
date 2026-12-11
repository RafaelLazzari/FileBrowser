using System.Collections.Specialized;
using System.Diagnostics;
using FileBrowser.Presentation.ViewModels;
using FileBrowser.Providers.InMemory;

namespace FileBrowser.Presentation.Tests;

public sealed class ExplorerViewModelTests : IDisposable
{
    private readonly InMemoryStorageProvider _provider = new();
    private readonly FakeDialogs _dialogs = new();
    private readonly FakeClipboard _clipboard = new();
    private readonly ExplorerViewModel _explorer;

    public ExplorerViewModelTests()
    {
        _explorer = new ExplorerViewModel(new LogViewModel(), _dialogs, _clipboard);
        var date = DateTimeOffset.UnixEpoch;
        foreach (var key in new[]
        {
            "z.txt", "a.txt",
            "docs/1.txt", "docs/2.txt", "docs/sub/3.txt",
            "img/x.png",
        })
        {
            _provider.Seed("c", key, 10, date);
        }
    }

    public void Dispose() => _explorer.Dispose();

    private string[] Visible => _explorer.Rows.Select(r => new string(' ', r.Depth * 2) + r.DisplayName).ToArray();

    private TreeRowViewModel Row(string key) => _explorer.Rows.Single(r => r.Item.Key == key && !r.IsLoadMore);

    private void Select(params string[] keys)
    {
        var rows = keys.Select(Row).ToList();
        _explorer.SelectedRow = rows[0];
        _explorer.SetSelection(rows);
    }

    private async Task<string[]> AllKeysAsync(InMemoryStorageProvider? provider = null)
    {
        var keys = new List<string>();
        await foreach (var page in (provider ?? _provider).ListAsync("c", string.Empty, new Core.Models.ListOptions { Recursive = true, IncludeFolderMarkers = true }, TestContext.Current.CancellationToken))
        {
            keys.AddRange(page.Select(i => i.Key));
        }

        return [.. keys];
    }

    // ------------------------------------------------------------------ Fase 1

    [Fact]
    public async Task Carga_parcial_mostra_carregar_mais_e_continua_de_onde_parou()
    {
        var provider = new InMemoryStorageProvider();
        for (var i = 0; i < 7; i++)
        {
            provider.Seed("c", $"f{i}.txt", 1, DateTimeOffset.UnixEpoch);
        }

        _explorer.PageSize = 2;
        _explorer.MaxItemsPerLoad = 4;
        await _explorer.OpenContainerAsync(provider, "c");

        Assert.Equal(["f0.txt", "f1.txt", "f2.txt", "f3.txt", "Carregar mais…"], Visible);
        Assert.Contains("há mais", _explorer.StatusText, StringComparison.Ordinal);

        await _explorer.LoadMoreAsync(_explorer.Rows[^1]);

        Assert.Equal(["f0.txt", "f1.txt", "f2.txt", "f3.txt", "f4.txt", "f5.txt", "f6.txt"], Visible);
    }

    [Fact]
    public async Task Carregar_mais_em_subpasta_fica_no_fim_da_subarvore()
    {
        var provider = new InMemoryStorageProvider();
        for (var i = 0; i < 5; i++)
        {
            provider.Seed("c", $"pasta/f{i}.txt", 1, DateTimeOffset.UnixEpoch);
        }

        provider.Seed("c", "z.txt", 1, DateTimeOffset.UnixEpoch);
        _explorer.PageSize = 2;
        _explorer.MaxItemsPerLoad = 2;
        await _explorer.OpenContainerAsync(provider, "c");
        await _explorer.ExpandAsync(Row("pasta/"));

        Assert.Equal(["pasta", "  f0.txt", "  f1.txt", "  Carregar mais…", "z.txt"], Visible);

        _explorer.Collapse(Row("pasta/"));
        Assert.Equal(["pasta", "z.txt"], Visible);

        await _explorer.ExpandAsync(Row("pasta/"));
        await _explorer.LoadMoreAsync(_explorer.Rows.Single(r => r.IsLoadMore));
        Assert.Equal(["pasta", "  f0.txt", "  f1.txt", "  f2.txt", "  f3.txt", "  Carregar mais…", "z.txt"], Visible);
    }

    [Fact]
    public async Task Filtro_aplica_no_primeiro_nivel_e_mantem_subarvores_expandidas()
    {
        await _explorer.OpenContainerAsync(_provider, "c");
        await _explorer.ExpandAsync(Row("docs/"));

        _explorer.FilterText = "DOC";
        Assert.Equal(["docs", "  sub", "  1.txt", "  2.txt"], Visible);

        _explorer.FilterText = "txt";
        Assert.Equal(["a.txt", "z.txt"], Visible);

        _explorer.FilterText = null;
        Assert.Equal(["docs", "  sub", "  1.txt", "  2.txt", "img", "a.txt", "z.txt"], Visible);
    }

    [Fact]
    public async Task Ordenacao_por_tamanho_mantem_pastas_primeiro_e_inverte_no_segundo_clique()
    {
        var provider = new InMemoryStorageProvider();
        provider.Seed("c", "grande.bin", 300, DateTimeOffset.UnixEpoch);
        provider.Seed("c", "pequeno.bin", 1, DateTimeOffset.UnixEpoch);
        provider.Seed("c", "medio.bin", 20, DateTimeOffset.UnixEpoch);
        provider.Seed("c", "b/x", 1, DateTimeOffset.UnixEpoch);
        provider.Seed("c", "a/x", 1, DateTimeOffset.UnixEpoch);
        await _explorer.OpenContainerAsync(provider, "c");

        _explorer.SortBy(SortColumn.Size);
        Assert.Equal(["a", "b", "pequeno.bin", "medio.bin", "grande.bin"], Visible);

        _explorer.SortBy(SortColumn.Size);
        Assert.Equal(["b", "a", "grande.bin", "medio.bin", "pequeno.bin"], Visible);

        _explorer.SortBy(SortColumn.Name);
        Assert.Equal(["a", "b", "grande.bin", "medio.bin", "pequeno.bin"], Visible);
    }

    [Fact]
    public async Task Nova_pasta_cria_no_provedor_e_aparece_selecionada()
    {
        await _explorer.OpenContainerAsync(_provider, "c");
        _dialogs.PromptAnswers.Enqueue("nova");

        await _explorer.NewFolderCommand.ExecuteAsync(null);

        Assert.Contains("nova/", await AllKeysAsync());
        Assert.Equal(["docs", "img", "nova", "a.txt", "z.txt"], Visible);
        Assert.Equal("nova/", _explorer.SelectedRow?.Item.Key);
    }

    [Fact]
    public async Task Nova_pasta_com_barra_no_nome_e_recusada()
    {
        await _explorer.OpenContainerAsync(_provider, "c");
        _dialogs.PromptAnswers.Enqueue("a/b");

        await _explorer.NewFolderCommand.ExecuteAsync(null);

        Assert.Single(_dialogs.Errors);
        Assert.DoesNotContain("a/b/", await AllKeysAsync());
    }

    [Fact]
    public async Task Excluir_multiplos_itens_remove_no_provedor_e_na_arvore()
    {
        await _explorer.OpenContainerAsync(_provider, "c");
        Select("docs/", "a.txt");

        await _explorer.DeleteCommand.ExecuteAsync(null);

        Assert.Equal(["img/x.png", "z.txt"], await AllKeysAsync());
        Assert.Equal(["img", "z.txt"], Visible);
        Assert.Contains("1 pastas", _dialogs.Confirmations.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Excluir_cancelado_nao_altera_nada()
    {
        await _explorer.OpenContainerAsync(_provider, "c");
        Select("a.txt");
        _dialogs.ConfirmAnswer = false;

        await _explorer.DeleteCommand.ExecuteAsync(null);

        Assert.Contains("a.txt", await AllKeysAsync());
        Assert.Equal(["docs", "img", "a.txt", "z.txt"], Visible);
    }

    [Fact]
    public async Task Renomear_arquivo_copia_e_exclui_o_original()
    {
        await _explorer.OpenContainerAsync(_provider, "c");
        Select("a.txt");
        _dialogs.PromptAnswers.Enqueue("b.txt");

        await _explorer.RenameCommand.ExecuteAsync(null);

        var keys = await AllKeysAsync();
        Assert.Contains("b.txt", keys);
        Assert.DoesNotContain("a.txt", keys);
        Assert.Equal(["docs", "img", "b.txt", "z.txt"], Visible);
        Assert.Equal("b.txt", _explorer.SelectedRow?.Item.Key);
    }

    [Fact]
    public async Task Renomear_para_nome_existente_mostra_erro_e_preserva_os_dois()
    {
        await _explorer.OpenContainerAsync(_provider, "c");
        Select("a.txt");
        _dialogs.PromptAnswers.Enqueue("z.txt");

        await _explorer.RenameCommand.ExecuteAsync(null);

        Assert.Single(_dialogs.Errors);
        Assert.Contains("a.txt", await AllKeysAsync());
    }

    [Fact]
    public async Task Renomear_pasta_move_todo_o_conteudo_incluindo_subpastas_vazias()
    {
        _provider.Seed("c", "docs/vazia/", 0, DateTimeOffset.UnixEpoch);
        await _explorer.OpenContainerAsync(_provider, "c");
        Select("docs/");
        _dialogs.PromptAnswers.Enqueue("documentos");

        await _explorer.RenameCommand.ExecuteAsync(null);

        Assert.Equal(
            ["a.txt", "documentos/", "documentos/1.txt", "documentos/2.txt", "documentos/sub/3.txt", "documentos/vazia/", "img/x.png", "z.txt"],
            await AllKeysAsync());
        Assert.Equal(["documentos", "img", "a.txt", "z.txt"], Visible);
    }

    [Fact]
    public async Task Copiar_chave_e_url_vao_para_a_area_de_transferencia()
    {
        await _explorer.OpenContainerAsync(_provider, "c");
        await _explorer.ExpandAsync(Row("docs/"));
        Select("docs/1.txt", "a.txt");

        await _explorer.CopyKeyCommand.ExecuteAsync(null);
        Assert.Equal($"docs/1.txt{Environment.NewLine}a.txt", _clipboard.Text);

        await _explorer.CopyUrlCommand.ExecuteAsync(null);
        Assert.StartsWith("memory://c/docs/1.txt", _clipboard.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Abrir_container_lista_pastas_primeiro_e_depois_arquivos()
    {
        await _explorer.OpenContainerAsync(_provider, "c");

        Assert.Equal(["docs", "img", "a.txt", "z.txt"], Visible);
        Assert.Equal(["c"], _explorer.Breadcrumb.Select(b => b.Name));
    }

    [Fact]
    public async Task Expandir_insere_filhos_logo_abaixo_com_indentacao()
    {
        await _explorer.OpenContainerAsync(_provider, "c");

        await _explorer.ExpandAsync(Row("docs/"));

        Assert.Equal(["docs", "  sub", "  1.txt", "  2.txt", "img", "a.txt", "z.txt"], Visible);
        Assert.True(Row("docs/").IsExpanded);
    }

    [Fact]
    public async Task Recolher_remove_a_subarvore_inteira_e_reexpandir_restaura_sem_nova_listagem()
    {
        await _explorer.OpenContainerAsync(_provider, "c");
        var docs = Row("docs/");
        await _explorer.ExpandAsync(docs);
        await _explorer.ExpandAsync(Row("docs/sub/"));
        Assert.Equal(["docs", "  sub", "    3.txt", "  1.txt", "  2.txt", "img", "a.txt", "z.txt"], Visible);

        _explorer.Collapse(docs);
        Assert.Equal(["docs", "img", "a.txt", "z.txt"], Visible);

        _provider.Seed("c", "docs/novo.txt", 1, DateTimeOffset.UnixEpoch); // não deve aparecer: usa o cache
        await _explorer.ExpandAsync(docs);
        Assert.Equal(["docs", "  sub", "    3.txt", "  1.txt", "  2.txt", "img", "a.txt", "z.txt"], Visible);
    }

    [Fact]
    public async Task Navegar_para_pasta_muda_a_raiz_e_o_breadcrumb()
    {
        await _explorer.OpenContainerAsync(_provider, "c");

        await _explorer.NavigateAsync("docs/sub/");

        Assert.Equal(["3.txt"], Visible);
        Assert.Equal(["c", "docs", "sub"], _explorer.Breadcrumb.Select(b => b.Name));
        Assert.Equal("docs/sub/", _explorer.Prefix);
    }

    [Fact]
    public async Task Modo_flat_lista_todas_as_chaves_com_caminho_relativo()
    {
        await _explorer.OpenContainerAsync(_provider, "c");
        await _explorer.NavigateAsync("docs/");

        _explorer.IsFlat = true;
        await _explorer.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(["1.txt", "2.txt", "sub/3.txt"], Visible);
    }

    [Fact]
    public async Task Paginas_que_chegam_mantem_pastas_antes_dos_arquivos()
    {
        // Página 1 traz arquivos "a..."; página 2 traz a pasta "b/". A pasta deve subir para antes dos arquivos.
        var provider = new InMemoryStorageProvider();
        for (var i = 0; i < 3; i++)
        {
            provider.Seed("c", $"a{i}.txt", 1, DateTimeOffset.UnixEpoch);
        }

        provider.Seed("c", "b/x.txt", 1, DateTimeOffset.UnixEpoch);
        provider.Seed("c", "c.txt", 1, DateTimeOffset.UnixEpoch);
        _explorer.PageSize = 2; // páginas: [a0, a1] [a2, b/] [c.txt]

        await _explorer.OpenContainerAsync(provider, "c");

        Assert.Equal(["b", "a0.txt", "a1.txt", "a2.txt", "c.txt"], Visible);
    }

    [Fact]
    public async Task Spike_50_mil_itens_em_uma_pasta()
    {
        var provider = DemoData.CreateProvider(largeFolderFiles: 50_000);
        _explorer.MaxItemsPerLoad = int.MaxValue; // mede a pasta inteira, sem "Carregar mais…"
        var events = 0;
        _explorer.Rows.CollectionChanged += (_, e) => events += e.Action == NotifyCollectionChangedAction.Add ? 1 : 0;
        await _explorer.OpenContainerAsync(provider, DemoData.LargeFolderContainer);

        var stopwatch = Stopwatch.StartNew();
        await _explorer.ExpandAsync(Row("arquivos/"));
        var expand = stopwatch.Elapsed;

        Assert.Equal(50_000 + 1 + 20, _explorer.Rows.Count);
        // Raiz: 1 evento para a pasta + 1 para os 20 arquivos; depois 50 páginas de 1000 = um evento por página, não por item.
        Assert.Equal(52, events);

        stopwatch.Restart();
        _explorer.Collapse(Row("arquivos/"));
        Assert.Equal(21, _explorer.Rows.Count);

        Assert.True(expand < TimeSpan.FromSeconds(5), $"Expandir 50 mil itens levou {expand}.");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Recolher 50 mil itens levou {stopwatch.Elapsed}.");
    }
}
