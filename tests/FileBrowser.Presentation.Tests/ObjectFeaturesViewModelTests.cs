using System.Text;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Transfers;
using FileBrowser.Presentation.ViewModels;
using FileBrowser.Providers.InMemory;
using FileBrowser.Providers.S3;

namespace FileBrowser.Presentation.Tests;

/// <summary>Fases 3 e 4: abas de detalhe e operações sobre objetos.</summary>
public sealed class ObjectFeaturesViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "filebrowser-tests", Guid.NewGuid().ToString("N"));
    private readonly InMemoryStorageProvider _provider = new();
    private readonly FakeDialogs _dialogs = new();
    private readonly FakeClipboard _clipboard = new();
    private readonly MainWindowViewModel _main;

    public ObjectFeaturesViewModelTests()
    {
        Directory.CreateDirectory(_dir);
        _main = new MainWindowViewModel(new InMemoryAccountStore(), new StorageProviderRegistry([new FixedProviderFactory(_provider)]), _dialogs, _clipboard);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _main.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task PutAsync(string key, string content, string? contentType = null)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        await _provider.UploadAsync(new ItemRef("dados", key), new MemoryStream(bytes), bytes.Length, new UploadOptions(contentType), Ct);
    }

    private async Task OpenAsync()
    {
        await _provider.CreateContainerAsync("dados", Ct);
        await _main.AddAccountAsync("Conta", _provider);
        _main.SelectedNavigationItem = _main.Accounts[0].Containers.Single();
        await _main.Explorer.RefreshCommand.ExecuteAsync(null);
    }

    private async Task SelectAsync(params string[] keys)
    {
        await _main.Explorer.RefreshCommand.ExecuteAsync(null);
        var rows = _main.Explorer.Rows.Where(r => keys.Contains(r.Item.Key)).ToList();
        _main.Explorer.SetSelection(rows);
        _main.Explorer.SelectedRow = rows[0];
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }

        Assert.True(condition());
    }

    [Fact]
    public async Task Aba_Metadados_carrega_edita_e_salva()
    {
        await _provider.CreateContainerAsync("dados", Ct);
        await PutAsync("a.txt", "x", "text/plain");
        await OpenAsync2();
        await SelectAsync("a.txt");

        _main.SelectedDetailTab = MainWindowViewModel.TabMetadata;
        await WaitAsync(() => _main.Metadata.ContentType == "text/plain");
        _main.Metadata.CacheControl = "max-age=10";
        _main.Metadata.AddMetadataCommand.Execute(null);
        _main.Metadata.UserMetadata[0].Key = "projeto";
        _main.Metadata.UserMetadata[0].Value = "fb";
        await _main.Metadata.SaveCommand.ExecuteAsync(null);

        var properties = await _provider.GetPropertiesAsync(new ItemRef("dados", "a.txt"), Ct);
        Assert.Equal("max-age=10", properties.Headers["Cache-Control"]);
        Assert.Equal("fb", properties.Metadata["projeto"]);
        Assert.Empty(_dialogs.Errors);
    }

    private async Task OpenAsync2()
    {
        await _main.AddAccountAsync("Conta", _provider);
        _main.SelectedNavigationItem = _main.Accounts[0].Containers.Single();
        await _main.Explorer.RefreshCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task Metadados_com_chave_invalida_nao_sao_salvos()
    {
        await OpenAsync();
        await PutAsync("a.txt", "x");
        await SelectAsync("a.txt");
        _main.SelectedDetailTab = MainWindowViewModel.TabMetadata;
        await WaitAsync(() => _main.Metadata.HasContent && !_main.Metadata.IsBusy);
        _main.Metadata.UserMetadata.Add(new KeyValueRow { Key = "com espaço", Value = "x" });

        await _main.Metadata.SaveCommand.ExecuteAsync(null);

        Assert.Contains("letras sem acento", Assert.Single(_dialogs.Errors), StringComparison.Ordinal);
        Assert.Empty((await _provider.GetPropertiesAsync(new ItemRef("dados", "a.txt"), Ct)).Metadata);
    }

    [Fact]
    public async Task Aba_Tags_salva_e_valida_limite()
    {
        await OpenAsync();
        await PutAsync("a.txt", "x");
        await SelectAsync("a.txt");
        _main.SelectedDetailTab = MainWindowViewModel.TabTags;
        await WaitAsync(() => _main.Tags.HasContent && !_main.Tags.IsBusy);

        _main.Tags.Tags.Add(new KeyValueRow { Key = "ambiente", Value = "dev" });
        await _main.Tags.SaveCommand.ExecuteAsync(null);
        Assert.Equal("dev", (await _provider.GetTagsAsync(new ItemRef("dados", "a.txt"), Ct))["ambiente"]);

        for (var i = 0; i < 10; i++)
        {
            _main.Tags.Tags.Add(new KeyValueRow { Key = $"t{i}", Value = "v" });
        }

        Assert.Contains("10 tags", _main.Tags.Validate(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Abas_so_carregam_quando_visiveis_e_pastas_nao_tem_detalhes()
    {
        await OpenAsync();
        await PutAsync("pasta/a.txt", "x");
        await SelectAsync("pasta/");

        _main.SelectedDetailTab = MainWindowViewModel.TabTags;

        Assert.Equal("Selecione um arquivo.", _main.Tags.Message);
        Assert.Equal("Selecione um arquivo.", _main.Preview.Message);
    }

    [Fact]
    public async Task Aba_Permissoes_mostra_a_acl()
    {
        await OpenAsync();
        await PutAsync("a.txt", "x");
        await SelectAsync("a.txt");

        _main.SelectedDetailTab = MainWindowViewModel.TabAccess;
        await WaitAsync(() => _main.Access.Grants.Count > 0);

        Assert.Equal("FULL_CONTROL", _main.Access.Grants[0].Permission);
    }

    [Theory]
    [InlineData("leia.txt", "olá, mundo", "text")]
    [InlineData("dados.csv", "nome;idade\nAna;30\n\"Silva; Jr\";40\n", "csv")]
    [InlineData("app.bin", "MZ\u0001\u0002binário", "hex")]
    public async Task Preview_escolhe_o_modo_pelo_tipo(string key, string content, string kind)
    {
        await OpenAsync();
        await PutAsync(key, content);
        await SelectAsync(key);

        _main.SelectedDetailTab = MainWindowViewModel.TabPreview;
        await WaitAsync(() => _main.Preview.Kind != "none");

        Assert.Equal(kind, _main.Preview.Kind);
        if (kind == "csv")
        {
            Assert.Equal(["nome", "idade"], _main.Preview.CsvHeader);
            Assert.Equal("Silva; Jr", _main.Preview.CsvRows![1][0]);
        }
        else if (kind == "text")
        {
            Assert.Equal("olá, mundo", _main.Preview.Text);
        }
        else
        {
            Assert.StartsWith("00000000  4d 5a 01 02", _main.Preview.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Preview_de_imagem_e_de_objeto_no_Glacier()
    {
        await OpenAsync();
        await _provider.UploadAsync(new ItemRef("dados", "foto.png"), new MemoryStream([0x89, 0x50, 0x4E, 0x47]), 4, cancellationToken: Ct);
        _provider.Seed("dados", "arquivo-morto.txt", 10, DateTimeOffset.UtcNow, "GLACIER");
        await SelectAsync("foto.png");
        _main.SelectedDetailTab = MainWindowViewModel.TabPreview;
        await WaitAsync(() => _main.Preview.Kind != "none");
        Assert.True(_main.Preview.ShowImage);
        Assert.Equal(4, _main.Preview.ImageBytes!.Length);

        await SelectAsync("arquivo-morto.txt");
        await WaitAsync(() => _main.Preview.Message?.Contains("Glacier", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Aba_Versoes_restaura_versao_antiga()
    {
        await OpenAsync();
        _provider.EnableVersioning("dados");
        await PutAsync("a.txt", "v1");
        await PutAsync("a.txt", "v2");
        await SelectAsync("a.txt");

        _main.SelectedDetailTab = MainWindowViewModel.TabVersions;
        await WaitAsync(() => _main.Versions.Versions.Count == 2);
        Assert.Contains("ativado", _main.Versions.Status, StringComparison.Ordinal);
        _main.Versions.SetSelection([_main.Versions.Versions[1]]);
        await _main.Versions.RestoreCommand.ExecuteAsync(null);

        await using var stream = await _provider.OpenReadAsync(new ItemRef("dados", "a.txt"), cancellationToken: Ct);
        Assert.Equal("v1", await new StreamReader(stream).ReadToEndAsync(Ct));
        await WaitAsync(() => _main.Versions.Versions.Count == 3);
    }

    [Fact]
    public async Task Gerar_URLs_para_pasta_inclui_todos_os_arquivos_e_copia()
    {
        await OpenAsync();
        await PutAsync("fotos/a.jpg", "a");
        await PutAsync("fotos/b/c.jpg", "c");
        await SelectAsync("fotos/");
        ShareUrlsViewModel? dialog = null;
        _dialogs.OnDialog = d =>
        {
            dialog = (ShareUrlsViewModel)d;
            dialog.GenerateAsync().GetAwaiter().GetResult();
            dialog.CopyAllCommand.Execute(null);
            return false;
        };

        await _main.ShareUrlsCommand.ExecuteAsync(null);

        Assert.Equal(2, dialog!.Urls.Count);
        Assert.Equal(2, _clipboard.Text!.Split(Environment.NewLine).Length);
    }

    [Fact]
    public async Task URL_do_S3_nao_passa_de_7_dias()
    {
        var s3 = new FixedKindProvider(ProviderKind.AmazonS3);
        var dialog = new ShareUrlsViewModel(s3, [new StorageItem("b", "a", StorageItemKind.File)], _dialogs, _clipboard) { Amount = 8, Unit = ShareUrlsViewModel.Units[2] };

        await dialog.GenerateAsync();

        Assert.Contains("7 dias", dialog.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Alterar_classe_e_restaurar_do_Glacier_em_lote()
    {
        await OpenAsync();
        await PutAsync("a.txt", "a");
        await PutAsync("b.txt", "b");
        await SelectAsync("a.txt", "b.txt");
        _dialogs.OnDialog = d =>
        {
            ((StorageClassDialogViewModel)d).SelectedTier = "GLACIER";
            return true;
        };

        await _main.ChangeStorageClassCommand.ExecuteAsync(null);

        Assert.All(await _provider.ListAsync("dados", "", cancellationToken: Ct).SelectMany(p => p.ToAsyncEnumerable()).ToListAsync(Ct), i => Assert.Equal("GLACIER", i.StorageClass));

        await SelectAsync("a.txt", "b.txt");
        _dialogs.OnDialog = d => d is RestoreDialogViewModel;
        await _main.RestoreArchivedCommand.ExecuteAsync(null);

        var props = await _provider.GetPropertiesAsync(new ItemRef("dados", "a.txt"), Ct);
        Assert.Contains("ongoing-request", props.Headers["x-amz-restore"], StringComparison.Ordinal);
        Assert.Contains(_main.Log.Entries, e => e.Message.Contains("Pedido de restauração: 2 de 2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Busca_encontra_e_Ir_para_seleciona_na_arvore()
    {
        await OpenAsync();
        await PutAsync("2026/janeiro/relatorio.pdf", "x");
        await PutAsync("2026/notas.txt", "x");
        _dialogs.OnDialog = d =>
        {
            var search = (SearchViewModel)d;
            search.NamePattern = "*.pdf";
            search.SearchCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            search.SelectedResult = Assert.Single(search.Results);
            search.GoToItemCommand.Execute(null);
            return false;
        };

        await _main.SearchCommand.ExecuteAsync(null);
        await WaitAsync(() => _main.Explorer.SelectedRow?.Item.Key == "2026/janeiro/relatorio.pdf");

        Assert.Equal("2026/janeiro/", _main.Explorer.Prefix);
    }

    [Fact]
    public async Task Exportar_lista_para_CSV()
    {
        await OpenAsync();
        await PutAsync("a, b.txt", "x");
        var path = Path.Combine(_dir, "lista.csv");
        var dialogs = new SaveDialogs(path);
        using var main = new MainWindowViewModel(new InMemoryAccountStore(), new StorageProviderRegistry([new FixedProviderFactory(_provider)]), dialogs, _clipboard);
        await main.AddAccountAsync("Conta", _provider);
        main.SelectedNavigationItem = main.Accounts[0].Containers.Single();
        await main.Explorer.RefreshCommand.ExecuteAsync(null);

        await main.ExportCsvCommand.ExecuteAsync(null);

        var lines = await File.ReadAllLinesAsync(path, Ct);
        Assert.Equal("chave,tipo,tamanho_bytes,modificado_utc,classe,etag", lines[0].TrimStart('﻿'));
        Assert.StartsWith("\"a, b.txt\",arquivo,1,", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sincronizar_pasta_envia_diferencas_e_espelha_com_confirmacao()
    {
        await OpenAsync();
        await _main.InitializeAsync();
        await PutAsync("sobra.txt", "x");
        File.WriteAllText(Path.Combine(_dir, "novo.txt"), "novo");
        _dialogs.OnDialog = d =>
        {
            var sync = (FolderSyncViewModel)d;
            sync.LocalFolder = _dir;
            sync.DeleteExtra = true;
            sync.AnalyzeCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Assert.Equal(2, sync.Actions.Count);
            return true;
        };

        await _main.FolderSyncCommand.ExecuteAsync(null);
        await _main.Transfers.Engine.WhenIdleAsync(Ct);

        Assert.Contains(_dialogs.Confirmations, m => m.Contains("Apagar 1 arquivos do bucket", StringComparison.Ordinal));
        await Assert.ThrowsAsync<StorageNotFoundException>(() => _provider.GetPropertiesAsync(new ItemRef("dados", "sobra.txt"), Ct));
        Assert.Equal(4, (await _provider.GetPropertiesAsync(new ItemRef("dados", "novo.txt"), Ct)).Size);
    }

    [Fact]
    public async Task Sincronizar_sem_analisar_nao_fecha_o_dialogo()
    {
        var sync = new FolderSyncViewModel(_provider, new TransferLocation(Guid.NewGuid(), "dados", ""), _dialogs);

        Assert.Contains("Analisar", await sync.ValidateAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Configuracao_do_bucket_e_exibida_somente_leitura()
    {
        await OpenAsync();
        _provider.ContainerPolicy = "{\"Version\":\"2012-10-17\"}";
        ContainerConfigurationViewModel? dialog = null;
        _dialogs.OnDialog = d =>
        {
            dialog = (ContainerConfigurationViewModel)d;
            return false;
        };

        await _main.ContainerConfigurationCommand.ExecuteAsync(null);

        Assert.Contains(dialog!.Sections, s => s.Name == "Política do bucket" && s.Text.Contains("2012-10-17", StringComparison.Ordinal));
        Assert.Contains(dialog.Sections, s => s.IsError);
        Assert.Null(dialog.ConfirmText);
    }

    [Fact]
    public void Editor_de_conta_grava_AssumeRole_com_MFA()
    {
        var editor = new AccountEditorViewModel(new StorageProviderRegistry([new FixedProviderFactory(_provider)]))
        {
            Name = "Prod",
            AccessKeyId = "AKIA",
            SecretAccessKey = "s",
            RoleArn = "arn:aws:iam::123456789012:role/Leitura",
            MfaSerial = "arn:aws:iam::123456789012:mfa/ana",
        };

        Assert.Null(editor.Validate());
        var (account, _) = editor.Build();
        Assert.Equal("arn:aws:iam::123456789012:role/Leitura", account.Get(S3AccountSettings.RoleArn));
        Assert.Equal("arn:aws:iam::123456789012:mfa/ana", account.Get(S3AccountSettings.MfaSerial));

        editor.RoleArn = "Leitura";
        Assert.Contains("ARN", editor.Validate(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Regras_de_upload_editadas_nas_opcoes()
    {
        var options = new OptionsViewModel(new TransferOptions());
        options.AddRuleCommand.Execute(null);
        options.UploadRules[0].CacheControl = "max-age=60";
        options.UploadRules[0].Metadata = "origem=fb; time=dados";

        var rule = Assert.Single(options.Build().UploadRules);

        Assert.Equal("*.html", rule.Pattern);
        Assert.Equal("dados", rule.Metadata!["time"]);
        options.UploadRules[0].Metadata = "sem-igual";
        Assert.NotNull(await options.ValidateAsync());
    }

    [Fact]
    public void CSV_parser_lida_com_aspas_e_quebras_de_linha()
    {
        var rows = CsvParser.Parse("a,b\n\"x\ny\",\"com \"\"aspas\"\"\"\r\n1,2", ',', 10);

        Assert.Equal(3, rows.Count);
        Assert.Equal("x\ny", rows[1][0]);
        Assert.Equal("com \"aspas\"", rows[1][1]);
        Assert.Equal(';', CsvParser.DetectSeparator("a;b;c\n1;2;3"));
    }

    private sealed class SaveDialogs(string path) : IDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK") => Task.FromResult(true);

        public Task<string?> PromptAsync(string title, string label, string initialValue = "") => Task.FromResult<string?>(null);

        public Task<bool> EditAccountAsync(AccountEditorViewModel editor) => Task.FromResult(false);

        public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;

        public Task<bool> ShowDialogAsync(DialogViewModel dialog) => Task.FromResult(false);

        public Task<IReadOnlyList<string>> PickFilesAsync(string title) => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);

        public Task<string?> PickSaveFileAsync(string title, string suggestedName) => Task.FromResult<string?>(path);
    }

    /// <summary>Provedor que só informa o tipo (para regras que dependem dele).</summary>
    private sealed class FixedKindProvider(ProviderKind kind) : IStorageProvider
    {
        private readonly InMemoryStorageProvider _inner = new();

        public ProviderKind Kind => kind;

        public ProviderCapabilities Capabilities => _inner.Capabilities;

        public Task<IReadOnlyList<StorageContainer>> ListContainersAsync(CancellationToken cancellationToken = default) => _inner.ListContainersAsync(cancellationToken);

        public Task CreateContainerAsync(string name, CancellationToken cancellationToken = default) => _inner.CreateContainerAsync(name, cancellationToken);

        public Task DeleteContainerAsync(string name, CancellationToken cancellationToken = default) => _inner.DeleteContainerAsync(name, cancellationToken);

        public IAsyncEnumerable<IReadOnlyList<StorageItem>> ListAsync(string container, string prefix, ListOptions? options = null, CancellationToken cancellationToken = default) =>
            _inner.ListAsync(container, prefix, options, cancellationToken);

        public Task<ItemProperties> GetPropertiesAsync(ItemRef item, CancellationToken cancellationToken = default) => _inner.GetPropertiesAsync(item, cancellationToken);

        public Task CreateFolderAsync(ItemRef folder, CancellationToken cancellationToken = default) => _inner.CreateFolderAsync(folder, cancellationToken);

        public Task SetMetadataAsync(ItemRef item, ItemMetadata metadata, CancellationToken cancellationToken = default) => _inner.SetMetadataAsync(item, metadata, cancellationToken);

        public Task DeleteAsync(string container, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) => _inner.DeleteAsync(container, keys, cancellationToken);

        public Task CopyAsync(ItemRef source, ItemRef target, CopyOptions? options = null, CancellationToken cancellationToken = default) => _inner.CopyAsync(source, target, options, cancellationToken);

        public Task UploadAsync(ItemRef target, Stream content, long length, UploadOptions? options = null, CancellationToken cancellationToken = default) =>
            _inner.UploadAsync(target, content, length, options, cancellationToken);

        public Task<IUploadSession> ResumeUploadAsync(ItemRef target, string sessionId, CancellationToken cancellationToken = default) => _inner.ResumeUploadAsync(target, sessionId, cancellationToken);

        public Task<IUploadSession> BeginUploadAsync(ItemRef target, UploadOptions? options = null, CancellationToken cancellationToken = default) =>
            _inner.BeginUploadAsync(target, options, cancellationToken);

        public Task<Stream> OpenReadAsync(ItemRef item, long offset = 0, long? length = null, CancellationToken cancellationToken = default) =>
            _inner.OpenReadAsync(item, offset, length, cancellationToken);

        public Uri GetItemUrl(ItemRef item) => _inner.GetItemUrl(item);

        public Task<Uri> CreateShareUrlAsync(ItemRef item, TimeSpan expiresIn, SharePermissions permissions = SharePermissions.Read, CancellationToken cancellationToken = default) =>
            _inner.CreateShareUrlAsync(item, expiresIn, permissions, cancellationToken);

        public TFeature? GetFeature<TFeature>()
            where TFeature : class => null;
    }
}
