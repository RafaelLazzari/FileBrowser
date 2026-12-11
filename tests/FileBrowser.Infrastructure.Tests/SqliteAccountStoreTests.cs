using System.Text;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Transfers;

namespace FileBrowser.Infrastructure.Tests;

/// <summary>Protetor de teste: inverte os bytes e marca o blob, para provar que o banco nunca guarda o texto puro.</summary>
internal sealed class ReversingProtector : ISecretProtector
{
    public byte[] Protect(byte[] plaintext) => [0xFF, .. plaintext.Reverse()];

    public byte[] Unprotect(byte[] protectedData) => protectedData[0] == 0xFF ? [.. protectedData.Skip(1).Reverse()] : throw new InvalidOperationException();
}

public sealed class SqliteAccountStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "filebrowser-tests", Guid.NewGuid().ToString("N"));
    private readonly SqliteAccountStore _store;

    public SqliteAccountStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new SqliteAccountStore(Path.Combine(_dir, "test.db"), new ReversingProtector());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static AccountDefinition Account(string name) => new()
    {
        Name = name,
        Kind = ProviderKind.AmazonS3,
        Settings = new Dictionary<string, string> { ["region"] = "sa-east-1", ["accessKeyId"] = "AKIA" + name },
    };

    [Fact]
    public async Task Salva_lista_e_le_segredo()
    {
        var account = Account("prod");
        await _store.SaveAsync(account, "segredo-123", Ct);

        var listed = Assert.Single(await _store.ListAsync(Ct));
        Assert.Equal(account.Id, listed.Id);
        Assert.Equal("prod", listed.Name);
        Assert.Equal(ProviderKind.AmazonS3, listed.Kind);
        Assert.Equal("sa-east-1", listed.Get("region"));
        Assert.Equal("segredo-123", await _store.GetSecretAsync(account.Id, Ct));
    }

    [Fact]
    public async Task Segredo_nao_fica_em_texto_plano_no_arquivo()
    {
        await _store.SaveAsync(Account("prod"), "segredo-super-secreto", Ct);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        var bytes = await File.ReadAllBytesAsync(Path.Combine(_dir, "test.db"), Ct);

        Assert.DoesNotContain("segredo-super-secreto", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Atualizar_com_segredo_nulo_mantem_o_anterior_e_vazio_remove()
    {
        var account = Account("prod");
        await _store.SaveAsync(account, "s1", Ct);

        await _store.SaveAsync(account with { Name = "producao" }, secret: null, Ct);
        Assert.Equal("producao", (await _store.ListAsync(Ct)).Single().Name);
        Assert.Equal("s1", await _store.GetSecretAsync(account.Id, Ct));

        await _store.SaveAsync(account, secret: string.Empty, Ct);
        Assert.Null(await _store.GetSecretAsync(account.Id, Ct));
    }

    [Fact]
    public async Task Excluir_remove_conta_e_segredo_e_ordem_de_cadastro_e_mantida()
    {
        var first = Account("b-primeira");
        var second = Account("a-segunda");
        await _store.SaveAsync(first, "x", Ct);
        await _store.SaveAsync(second, "y", Ct);
        Assert.Equal(["b-primeira", "a-segunda"], (await _store.ListAsync(Ct)).Select(a => a.Name));

        await _store.DeleteAsync(first.Id, Ct);

        Assert.Equal(["a-segunda"], (await _store.ListAsync(Ct)).Select(a => a.Name));
        Assert.Null(await _store.GetSecretAsync(first.Id, Ct));
    }

    [Fact]
    public async Task Dados_persistem_entre_instancias()
    {
        var account = Account("prod");
        await _store.SaveAsync(account, "s", Ct);

        using var reopened = new SqliteAccountStore(Path.Combine(_dir, "test.db"), new ReversingProtector());

        Assert.Equal(account.Id, (await reopened.ListAsync(Ct)).Single().Id);
        Assert.Equal("s", await reopened.GetSecretAsync(account.Id, Ct));
    }
}

public sealed class SqliteTransferAndSettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "filebrowser-tests", Guid.NewGuid().ToString("N"));

    public SqliteTransferAndSettingsStoreTests() => Directory.CreateDirectory(_dir);

    private string Db => Path.Combine(_dir, "app.db");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Fila_de_transferencias_persiste_e_atualiza_por_id()
    {
        var job = new TransferJob
        {
            Kind = TransferKind.Upload,
            LocalPath = @"C:\dados\a.bin",
            Target = new TransferLocation(Guid.NewGuid(), "bucket", "a.bin"),
            Size = 100,
            SessionId = "upload-1",
            CompletedParts = [1, 2],
            State = TransferState.Paused,
        };
        using (var store = new SqliteTransferStore(Db))
        {
            await store.SaveAsync([job], Ct);
            await store.SaveAsync([job with { CompletedParts = [1, 2, 3] }], Ct);
        }

        using var reopened = new SqliteTransferStore(Db);
        var loaded = Assert.Single(await reopened.LoadAsync(Ct));
        Assert.Equal(job.Id, loaded.Id);
        Assert.Equal([1, 2, 3], loaded.CompletedParts);
        Assert.Equal("upload-1", loaded.SessionId);
        Assert.Equal(job.Target, loaded.Target);
        Assert.Equal(TransferState.Paused, loaded.State);

        await reopened.DeleteAsync([job.Id], Ct);
        Assert.Empty(await reopened.LoadAsync(Ct));
    }

    [Fact]
    public async Task Configuracoes_persistem_por_chave()
    {
        using (var settings = new SqliteSettingsStore(Db))
        {
            await settings.SetAsync("transfer.options", new TransferOptions { MaxConcurrentJobs = 7, BandwidthLimit = 1000 }, Ct);
        }

        using var reopened = new SqliteSettingsStore(Db);
        var options = await reopened.GetAsync<TransferOptions>("transfer.options", Ct);
        Assert.Equal(7, options!.MaxConcurrentJobs);
        Assert.Equal(1000, options.BandwidthLimit);
        Assert.Null(await reopened.GetAsync<TransferOptions>("nao-existe", Ct));
    }

    [Fact]
    public async Task Banco_da_fase_1_migra_sem_perder_contas()
    {
        using (var accounts = new SqliteAccountStore(Db, new ReversingProtector()))
        {
            await accounts.SaveAsync(new AccountDefinition { Name = "antiga", Kind = ProviderKind.AmazonS3 }, "s", Ct);
        }

        using var transfers = new SqliteTransferStore(Db);
        Assert.Empty(await transfers.LoadAsync(Ct));
        using var reopened = new SqliteAccountStore(Db, new ReversingProtector());
        Assert.Equal("antiga", Assert.Single(await reopened.ListAsync(Ct)).Name);
    }
}

public class DpapiSecretProtectorTests
{
    [Fact]
    public void Protege_e_recupera_somente_no_windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI existe só no Windows.");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var protector = new DpapiSecretProtector();
        var secret = "chave-secreta"u8.ToArray();

        var blob = protector.Protect(secret);

        Assert.NotEqual(secret, blob);
        Assert.Equal(secret, protector.Unprotect(blob));
    }

    [Fact]
    public void Plataforma_sem_cofre_recusa_em_vez_de_gravar_texto_plano()
    {
        Assert.Throws<PlatformNotSupportedException>(() => new UnsupportedSecretProtector().Protect([1, 2, 3]));
    }
}
