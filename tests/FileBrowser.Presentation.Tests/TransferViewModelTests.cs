using System.Text;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Transfers;
using FileBrowser.Presentation.ViewModels;
using FileBrowser.Providers.InMemory;

namespace FileBrowser.Presentation.Tests;

public sealed class TransferViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "filebrowser-tests", Guid.NewGuid().ToString("N"));
    private readonly InMemoryStorageProvider _source = new();
    private readonly InMemoryStorageProvider _other = new();
    private readonly FakeDialogs _dialogs = new();
    private readonly InMemorySettingsStore _settings = new();
    private readonly MainWindowViewModel _main;
    private bool _started;

    public TransferViewModelTests()
    {
        Directory.CreateDirectory(_dir);
        var registry = new StorageProviderRegistry([new FixedProviderFactory(_source)]);
        _main = new MainWindowViewModel(new InMemoryAccountStore(), registry, _dialogs, new FakeClipboard(), settings: _settings);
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

    private async Task OpenAsync(string accountName, InMemoryStorageProvider provider, string container)
    {
        if (!_started)
        {
            _started = true;
            await _main.InitializeAsync();
        }

        if (_main.Accounts.FirstOrDefault(a => a.Name == accountName) is null)
        {
            await provider.CreateContainerAsync(container, Ct);
            await _main.AddAccountAsync(accountName, provider);
        }

        var account = _main.Accounts.Single(a => a.Name == accountName);
        _main.SelectedNavigationItem = account.Containers.Single(c => c.Name == container);
        await _main.Explorer.RefreshCommand.ExecuteAsync(null);
    }

    private string LocalFile(string relative, string content)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static async Task<string> ReadAsync(InMemoryStorageProvider provider, string container, string key)
    {
        await using var stream = await provider.OpenReadAsync(new ItemRef(container, key), cancellationToken: Ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(Ct);
    }

    [Fact]
    public async Task Enviar_pasta_para_o_bucket_aberto_enfileira_e_conclui()
    {
        await OpenAsync("Conta", _source, "dados");
        LocalFile(Path.Combine("fotos", "a.txt"), "aaa");
        LocalFile(Path.Combine("fotos", "sub", "b.txt"), "bb");
        _dialogs.PickedFolders.Enqueue(Path.Combine(_dir, "fotos"));

        await _main.UploadFolderCommand.ExecuteAsync(null);
        await _main.Transfers.Engine.WhenIdleAsync(Ct);

        var request = Assert.IsType<TransferRequestViewModel>(Assert.Single(_dialogs.Dialogs));
        Assert.Contains("2 arquivos", request.Summary, StringComparison.Ordinal);
        Assert.Equal("aaa", await ReadAsync(_source, "dados", "fotos/a.txt"));
        Assert.Equal("bb", await ReadAsync(_source, "dados", "fotos/sub/b.txt"));
        Assert.Equal(0, _main.SelectedDetailTab); // a aba Tarefas é mostrada
        Assert.Equal(2, _main.Transfers.Items.Count);
        Assert.All(_main.Transfers.Items, i => Assert.Equal("Concluída", i.StateText));
        Assert.Contains("2 concluídas", _main.Transfers.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Filtro_do_dialogo_limita_o_que_e_enviado()
    {
        await OpenAsync("Conta", _source, "dados");
        LocalFile(Path.Combine("src", "a.cs"), "1");
        LocalFile(Path.Combine("src", "b.tmp"), "2");
        LocalFile(Path.Combine("src", "obj", "c.cs"), "3");
        _dialogs.PickedFolders.Enqueue(Path.Combine(_dir, "src"));
        _dialogs.OnDialog = d =>
        {
            var request = (TransferRequestViewModel)d;
            request.IncludeFilter = "*.cs";
            request.ExcludeFilter = "**/obj/**"; // caminhos relativos incluem a pasta escolhida ("src/obj/c.cs")
            return true;
        };

        await _main.UploadFolderCommand.ExecuteAsync(null);
        await _main.Transfers.Engine.WhenIdleAsync(Ct);

        var keys = new List<string>();
        await foreach (var page in _source.ListAsync("dados", "", new ListOptions { Recursive = true }, Ct))
        {
            keys.AddRange(page.Select(i => i.Key));
        }

        Assert.Equal(["src/a.cs"], keys);
    }

    [Fact]
    public async Task Conflito_e_informado_e_a_escolha_do_usuario_vale()
    {
        await OpenAsync("Conta", _source, "dados");
        await _source.UploadAsync(new ItemRef("dados", "a.txt"), new MemoryStream("antigo"u8.ToArray()), 6, cancellationToken: Ct);
        _dialogs.PickedFiles.Enqueue([LocalFile("a.txt", "novo")]);
        _dialogs.OnDialog = d =>
        {
            var request = (TransferRequestViewModel)d;
            Assert.True(request.HasConflicts);
            request.SelectedConflict = TransferRequestViewModel.ConflictOptions.Single(o => o.Policy == ConflictPolicy.Skip);
            return true;
        };

        await _main.UploadFilesCommand.ExecuteAsync(null);
        await _main.Transfers.Engine.WhenIdleAsync(Ct);

        Assert.Equal("antigo", await ReadAsync(_source, "dados", "a.txt"));
        Assert.Equal("Ignorada (já existe)", Assert.Single(_main.Transfers.Items).StateText);
    }

    [Fact]
    public async Task Cancelar_o_dialogo_nao_enfileira()
    {
        await OpenAsync("Conta", _source, "dados");
        _dialogs.PickedFiles.Enqueue([LocalFile("a.txt", "x")]);
        _dialogs.OnDialog = _ => false;

        await _main.UploadFilesCommand.ExecuteAsync(null);

        Assert.Empty(_main.Transfers.Engine.Jobs);
    }

    [Fact]
    public async Task Baixar_selecao_para_pasta_local()
    {
        await OpenAsync("Conta", _source, "dados");
        await _source.UploadAsync(new ItemRef("dados", "docs/r.txt"), new MemoryStream("relatorio"u8.ToArray()), 9, cancellationToken: Ct);
        await _main.Explorer.RefreshCommand.ExecuteAsync(null);
        _main.Explorer.SetSelection(_main.Explorer.Rows.Where(r => r.IsFolder));
        var target = Path.Combine(_dir, "baixados");
        Directory.CreateDirectory(target);
        _dialogs.PickedFolders.Enqueue(target);

        await _main.DownloadCommand.ExecuteAsync(null);
        await _main.Transfers.Engine.WhenIdleAsync(Ct);

        Assert.Equal("relatorio", await File.ReadAllTextAsync(Path.Combine(target, "docs", "r.txt"), Ct));
    }

    [Fact]
    public async Task Recortar_e_colar_em_outra_conta_move_os_arquivos()
    {
        await OpenAsync("Origem", _source, "a");
        await _source.UploadAsync(new ItemRef("a", "x.txt"), new MemoryStream("conteudo"u8.ToArray()), 8, cancellationToken: Ct);
        await _main.Explorer.RefreshCommand.ExecuteAsync(null);
        _main.Explorer.SetSelection(_main.Explorer.Rows);
        _main.CutItemsCommand.Execute(null);
        Assert.False(_main.PasteCommand.CanExecute(null) && _main.Clipboard is null);

        await OpenAsync("Destino", _other, "b");
        Assert.True(_main.PasteCommand.CanExecute(null));
        await _main.PasteCommand.ExecuteAsync(null);
        await _main.Transfers.Engine.WhenIdleAsync(Ct);

        Assert.Equal("conteudo", await ReadAsync(_other, "b", "x.txt"));
        await Assert.ThrowsAsync<StorageNotFoundException>(() => _source.GetPropertiesAsync(new ItemRef("a", "x.txt"), Ct));
        Assert.Null(_main.Clipboard); // recortado só cola uma vez
        Assert.Equal(TransferKind.Move, Assert.Single(_main.Transfers.Engine.Jobs).Kind);
    }

    [Fact]
    public async Task Opcoes_salvas_valem_para_o_motor_e_sao_persistidas()
    {
        _dialogs.OnDialog = d =>
        {
            var options = (OptionsViewModel)d;
            options.MaxConcurrentJobs = 6;
            options.PartSizeMiB = 16;
            options.BandwidthLimitKiBps = 512;
            return true;
        };

        await _main.OptionsCommand.ExecuteAsync(null);

        Assert.Equal(6, _main.Transfers.Engine.Options.MaxConcurrentJobs);
        Assert.Equal(16 * TransferOptions.MiB, _main.Transfers.Engine.Options.PartSize);
        Assert.Equal(512 * 1024, _main.Transfers.Engine.Limiter.BytesPerSecond);
        var saved = await _settings.GetAsync<TransferOptions>(MainWindowViewModel.TransferOptionsKey, Ct);
        Assert.Equal(6, saved!.MaxConcurrentJobs);
    }

    [Fact]
    public async Task Opcoes_invalidas_nao_fecham_o_dialogo()
    {
        var options = new OptionsViewModel(new TransferOptions()) { PartSizeMiB = 1 };

        Assert.Contains("5 MiB", await options.ValidateAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Uploads_incompletos_sao_listados_e_descartados()
    {
        await OpenAsync("Conta", _source, "dados");
        var session = await _source.BeginUploadAsync(new ItemRef("dados", "grande.bin"), cancellationToken: Ct);
        await session.UploadPartAsync(1, new MemoryStream([1, 2, 3]), 3, Ct);
        session.Detach();
        await session.DisposeAsync();
        _dialogs.OnDialog = d =>
        {
            var dialog = (IncompleteUploadsViewModel)d;
            Assert.Equal("grande.bin", Assert.Single(dialog.Items).Key);
            dialog.AbortAllCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Assert.Empty(dialog.Items);
            return false;
        };

        await _main.IncompleteUploadsCommand.ExecuteAsync(null);

        Assert.Empty(await _source.ListIncompleteUploadsAsync("dados", Ct));
    }

    [Fact]
    public async Task Pausar_e_retomar_pela_aba_Tarefas()
    {
        await OpenAsync("Conta", _source, "dados");
        var gate = new ManualResetEventSlim();
        _source.OnUploadPart = (_, _) => gate.Wait(TimeSpan.FromSeconds(10));
        _dialogs.PickedFiles.Enqueue([LocalFile("a.txt", "abc")]);
        await _main.UploadFilesCommand.ExecuteAsync(null);
        var item = Assert.Single(_main.Transfers.Items);

        _main.Transfers.SetSelection([item]);
        Assert.True(_main.Transfers.PauseCommand.CanExecute(null));
        _main.Transfers.PauseCommand.Execute(null);
        gate.Set();
        await _main.Transfers.Engine.WhenIdleAsync(Ct);
        Assert.Equal("Pausada", item.StateText);
        Assert.True(_main.Transfers.ResumeCommand.CanExecute(null));

        _source.OnUploadPart = null;
        _main.Transfers.ResumeCommand.Execute(null);
        await _main.Transfers.Engine.WhenIdleAsync(Ct);
        Assert.Equal("Concluída", item.StateText);

        _main.Transfers.ClearFinishedCommand.Execute(null);
        Assert.Empty(_main.Transfers.Items);
    }
}
