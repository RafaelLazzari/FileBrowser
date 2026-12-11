using FileBrowser.Core.Models;
using FileBrowser.Core.Transfers;
using FileBrowser.Providers.InMemory;

namespace FileBrowser.Core.Tests;

public sealed class FolderSyncTests : IDisposable
{
    private static readonly Guid Account = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "filebrowser-tests", Guid.NewGuid().ToString("N"));
    private readonly InMemoryStorageProvider _provider = new();

    public FolderSyncTests() => Directory.CreateDirectory(_root);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private void Local(string relative, string content, DateTimeOffset modified)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, modified.UtcDateTime);
    }

    private Task<SyncPlan> AnalyzeAsync(SyncOptions options) =>
        FolderSync.AnalyzeAsync(_root, _provider, new TransferLocation(Account, "b", "backup"), options, Ct);

    [Fact]
    public async Task Envio_detecta_novos_alterados_e_iguais()
    {
        var now = DateTimeOffset.UtcNow;
        _provider.Seed("b", "backup/igual.txt", 3, now);
        _provider.Seed("b", "backup/tamanho.txt", 1, now);
        _provider.Seed("b", "backup/sub/mais-novo.txt", 3, now.AddHours(-1));
        _provider.Seed("b", "backup/so-no-bucket.txt", 3, now);
        Local("igual.txt", "abc", now.AddMinutes(-5));
        Local("tamanho.txt", "abc", now.AddMinutes(-5));
        Local(Path.Combine("sub", "mais-novo.txt"), "abc", now);
        Local("novo.txt", "x", now);

        var plan = await AnalyzeAsync(new SyncOptions(SyncDirection.Upload));

        Assert.Equal(1, plan.Unchanged);
        Assert.Equal(["novo.txt"], plan.Actions.Where(a => a.Kind == SyncActionKind.New).Select(a => a.RelativePath));
        Assert.Equal(["sub/mais-novo.txt", "tamanho.txt"], plan.Actions.Where(a => a.Kind == SyncActionKind.Changed).Select(a => a.RelativePath));
        Assert.Empty(plan.RemoteDeletes); // sem espelhar, o que só existe no bucket fica
        Assert.All(plan.Jobs, j => Assert.StartsWith("backup/", j.Target!.Key, StringComparison.Ordinal));
        Assert.Equal(3, plan.Jobs.Count);
    }

    [Fact]
    public async Task Espelhar_lista_o_que_sera_apagado_no_destino()
    {
        _provider.Seed("b", "backup/velho.txt", 3, DateTimeOffset.UtcNow);
        Local("a.txt", "a", DateTimeOffset.UtcNow);

        var plan = await AnalyzeAsync(new SyncOptions(SyncDirection.Upload, DeleteExtra: true));

        Assert.Equal(["backup/velho.txt"], plan.RemoteDeletes);
        Assert.Equal(SyncActionKind.Extra, plan.Actions.Single(a => a.RelativePath == "velho.txt").Kind);
    }

    [Fact]
    public async Task Recebimento_baixa_o_que_mudou_no_bucket_e_respeita_filtro()
    {
        var now = DateTimeOffset.UtcNow;
        _provider.Seed("b", "backup/doc.pdf", 10, now);
        _provider.Seed("b", "backup/temp.tmp", 10, now);
        _provider.Seed("b", "backup/igual.txt", 1, now.AddDays(-1));
        Local("igual.txt", "x", now.AddDays(-1));
        Local("so-local.txt", "x", now);

        var plan = await AnalyzeAsync(new SyncOptions(SyncDirection.Download, DeleteExtra: true) { Filter = TransferFilter.Parse(null, "*.tmp") });

        var job = Assert.Single(plan.Jobs);
        Assert.Equal(Path.Combine(_root, "doc.pdf"), job.LocalPath);
        Assert.Equal([Path.Combine(_root, "so-local.txt")], plan.LocalDeletes);
        Assert.Equal(1, plan.Unchanged);
    }

    [Fact]
    public async Task Somente_tamanho_ignora_datas()
    {
        _provider.Seed("b", "backup/a.txt", 1, DateTimeOffset.UtcNow.AddDays(-10));
        Local("a.txt", "x", DateTimeOffset.UtcNow);

        Assert.Empty((await AnalyzeAsync(new SyncOptions(SyncDirection.Upload, SyncCompare.SizeOnly))).Jobs);
        Assert.Single((await AnalyzeAsync(new SyncOptions(SyncDirection.Upload))).Jobs);
    }
}
