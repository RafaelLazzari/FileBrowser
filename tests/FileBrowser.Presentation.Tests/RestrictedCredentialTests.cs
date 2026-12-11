using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Presentation.ViewModels;
using FileBrowser.Providers.InMemory;

namespace FileBrowser.Presentation.Tests;

/// <summary>Fábrica de teste: toda conta usa o mesmo provedor.</summary>
internal sealed class FixedProviderFactory(IStorageProvider provider) : IStorageProviderFactory
{
    public bool CanCreate(ProviderKind kind) => true;

    public IStorageProvider Create(AccountDefinition account, string? secret) => provider;
}

/// <summary>Credencial IAM sem s3:ListAllMyBuckets: só acessa buckets cujo nome o usuário informa.</summary>
public sealed class RestrictedCredentialTests : IDisposable
{
    private readonly InMemoryStorageProvider _provider = new() { DenyListContainers = true };
    private readonly InMemoryAccountStore _store = new();
    private readonly FakeDialogs _dialogs = new();
    private readonly StorageProviderRegistry _registry;
    private readonly MainWindowViewModel _main;

    public RestrictedCredentialTests()
    {
        _provider.Seed("meu-bucket", "a.txt", 1, DateTimeOffset.UnixEpoch);
        _provider.Seed("outro-bucket", "b.txt", 1, DateTimeOffset.UnixEpoch);
        _registry = new StorageProviderRegistry([new FixedProviderFactory(_provider)]);
        _main = new MainWindowViewModel(_store, _registry, _dialogs, new FakeClipboard());
    }

    public void Dispose() => _main.Dispose();

    private static AccountDefinition Account(params string[] pinned) =>
        new AccountDefinition { Name = "Restrita", Kind = ProviderKind.AmazonS3 }.WithPinnedContainers(pinned);

    [Fact]
    public async Task Teste_de_conexao_sem_buckets_aprova_a_credencial_com_aviso()
    {
        var result = await _registry.TestConnectionAsync(Account(), "s", TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.True(result.Warning);
        Assert.Contains("s3:ListAllMyBuckets", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Editor_mostra_aviso_e_nao_erro_quando_so_falta_listar_buckets()
    {
        var editor = new AccountEditorViewModel(_registry) { Name = "x", AccessKeyId = "AKIA", SecretAccessKey = "s" };

        await editor.TestConnectionCommand.ExecuteAsync(null);

        Assert.True(editor.TestWarning);
        Assert.False(editor.TestFailed);
        Assert.False(editor.TestOk);
    }

    [Fact]
    public async Task Teste_de_conexao_com_permissao_de_listar_nao_tem_aviso()
    {
        _provider.DenyListContainers = false;

        var result = await _registry.TestConnectionAsync(Account(), "s", TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.False(result.Warning);
    }

    [Fact]
    public async Task Teste_de_conexao_passa_quando_os_buckets_informados_estao_acessiveis()
    {
        var result = await _registry.TestConnectionAsync(Account("meu-bucket"), "s", TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
    }

    [Fact]
    public async Task Teste_de_conexao_aponta_o_bucket_inacessivel()
    {
        var result = await _registry.TestConnectionAsync(Account("meu-bucket", "nao-existe"), "s", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("nao-existe", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Conta_restrita_exibe_os_buckets_informados_e_abre_o_conteudo()
    {
        await _store.SaveAsync(Account("meu-bucket"), "s", TestContext.Current.CancellationToken);

        await _main.LoadAccountsAsync();

        var account = Assert.Single(_main.Accounts);
        Assert.Null(account.ErrorText);
        var container = Assert.Single(account.Containers);
        Assert.True(container.IsPinned);

        _main.SelectedNavigationItem = container;
        await _main.Explorer.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("a.txt", Assert.Single(_main.Explorer.Rows).Item.Key);
    }

    [Fact]
    public async Task Conta_restrita_sem_buckets_mostra_orientacao_e_permite_adicionar_bucket_existente()
    {
        await _store.SaveAsync(Account(), "s", TestContext.Current.CancellationToken);
        await _main.LoadAccountsAsync();
        var account = Assert.Single(_main.Accounts);
        Assert.Contains("Adicionar bucket", account.ErrorText, StringComparison.Ordinal);

        _main.SelectedNavigationItem = account;
        _dialogs.PromptAnswers.Enqueue("outro-bucket");
        await _main.AddExistingContainerCommand.ExecuteAsync(null);

        Assert.Equal(["outro-bucket"], account.Containers.Select(c => c.Name));
        Assert.Equal(["outro-bucket"], (await _store.ListAsync(TestContext.Current.CancellationToken)).Single().PinnedContainers);
        Assert.Null(account.ErrorText);
    }

    [Fact]
    public async Task Remover_da_lista_tira_o_bucket_da_conta_sem_exclui_lo()
    {
        await _store.SaveAsync(Account("meu-bucket", "outro-bucket"), "s", TestContext.Current.CancellationToken);
        await _main.LoadAccountsAsync();
        var account = _main.Accounts.Single();

        _main.SelectedNavigationItem = account.Containers.Single(c => c.Name == "meu-bucket");
        await _main.RemovePinnedContainerCommand.ExecuteAsync(null);

        Assert.Equal(["outro-bucket"], account.Containers.Select(c => c.Name));
        Assert.Equal(["outro-bucket"], (await _store.ListAsync(TestContext.Current.CancellationToken)).Single().PinnedContainers);
        _provider.DenyListContainers = false;
        Assert.Contains("meu-bucket", (await _provider.ListContainersAsync(TestContext.Current.CancellationToken)).Select(c => c.Name));
    }

    [Fact]
    public async Task Com_permissao_de_listar_buckets_informados_de_outra_conta_somam_aos_listados()
    {
        _provider.DenyListContainers = false;
        await _store.SaveAsync(Account("bucket-de-terceiro"), "s", TestContext.Current.CancellationToken);

        await _main.LoadAccountsAsync();

        Assert.Equal(["bucket-de-terceiro", "meu-bucket", "outro-bucket"], _main.Accounts.Single().Containers.Select(c => c.Name));
    }

    [Fact]
    public void Editor_salva_buckets_um_por_linha_e_recusa_nome_invalido()
    {
        var editor = new AccountEditorViewModel(_registry)
        {
            Name = "x",
            AccessKeyId = "AKIA",
            SecretAccessKey = "s",
            Buckets = "meu-bucket\r\n  outro-bucket \n\nmeu-bucket",
        };

        Assert.Null(editor.Validate());
        Assert.Equal(["meu-bucket", "outro-bucket"], editor.Build().Account.PinnedContainers);

        editor.Buckets = "Bucket_Invalido";
        Assert.Contains("Bucket_Invalido", editor.Validate(), StringComparison.Ordinal);
    }

    [Fact]
    public void App_nao_cria_nem_exclui_buckets()
    {
        // Decisão do produto: o app só exibe buckets existentes; nunca cria nem exclui buckets na nuvem.
        var names = typeof(MainWindowViewModel).GetProperties().Select(p => p.Name).ToList();
        Assert.DoesNotContain(names, n => n.Contains("CreateContainer", StringComparison.Ordinal));
        Assert.DoesNotContain(names, n => n.Contains("DeleteContainer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Adicionar_bucket_inexistente_mostra_erro_e_nao_entra_na_lista()
    {
        await _store.SaveAsync(Account(), "s", TestContext.Current.CancellationToken);
        await _main.LoadAccountsAsync();
        var account = _main.Accounts.Single();
        _main.SelectedNavigationItem = account;
        _dialogs.PromptAnswers.Enqueue("nao-existe");

        await _main.AddExistingContainerCommand.ExecuteAsync(null);

        Assert.Contains("não existe", Assert.Single(_dialogs.Errors), StringComparison.Ordinal);
        Assert.Empty(_dialogs.Confirmations);
        Assert.Empty(account.Containers);
        Assert.Empty((await _store.ListAsync(TestContext.Current.CancellationToken)).Single().PinnedContainers);
    }

    [Fact]
    public async Task Salvar_conta_com_bucket_inexistente_no_campo_e_bloqueado()
    {
        var editor = new AccountEditorViewModel(_registry) { Name = "x", AccessKeyId = "AKIA", SecretAccessKey = "s", Buckets = "meu-bucket\nnao-existe" };

        var error = await editor.ValidateForSaveAsync();

        Assert.NotNull(error);
        Assert.Contains("nao-existe", error, StringComparison.Ordinal);
        Assert.DoesNotContain("meu-bucket:", error, StringComparison.Ordinal);

        editor.Buckets = "meu-bucket";
        Assert.Null(await editor.ValidateForSaveAsync());
    }

    [Fact]
    public async Task Salvar_conta_sem_buckets_nao_exige_permissao_de_listar()
    {
        var editor = new AccountEditorViewModel(_registry) { Name = "x", AccessKeyId = "AKIA", SecretAccessKey = "s" };

        Assert.Null(await editor.ValidateForSaveAsync());
    }
}
