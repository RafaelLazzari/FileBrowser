using System.Collections.Concurrent;
using System.Diagnostics;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Transfers;
using FileBrowser.Providers.InMemory;

namespace FileBrowser.Core.Tests;

public sealed class TransferEngineTests : IAsyncDisposable
{
    private const int PartSize = 64 * 1024;
    private static readonly Guid AccountA = Guid.NewGuid();
    private static readonly Guid AccountB = Guid.NewGuid();

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "filebrowser-tests", Guid.NewGuid().ToString("N"));
    private readonly InMemoryStorageProvider _a = new();
    private readonly InMemoryStorageProvider _b = new();
    private readonly InMemoryTransferStore _store = new();
    private readonly List<TransferEngine> _engines = [];

    public TransferEngineTests()
    {
        Directory.CreateDirectory(_dir);
        _a.CreateContainerAsync("bucket").GetAwaiter().GetResult();
        _b.CreateContainerAsync("destino").GetAwaiter().GetResult();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var engine in _engines)
        {
            await engine.DisposeAsync();
        }

        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task<TransferEngine> StartEngineAsync(Action<TransferOptions>? _ = null, TransferOptions? options = null)
    {
        var engine = new TransferEngine(_store, id => id == AccountA ? _a : id == AccountB ? _b : null, options ?? new TransferOptions
        {
            PartSize = PartSize,
            PartConcurrency = 1,
            RetryBaseDelay = TimeSpan.FromMilliseconds(1),
        });
        _engines.Add(engine);
        await engine.StartAsync(Ct);
        return engine;
    }

    private string LocalFile(string name, int size, int seed = 1)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static async Task<byte[]> RemoteBytesAsync(InMemoryStorageProvider provider, string container, string key)
    {
        await using var stream = await provider.OpenReadAsync(new ItemRef(container, key), cancellationToken: Ct);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, Ct);
        return buffer.ToArray();
    }

    private static TransferJob Upload(string path, string key, ConflictPolicy conflict = ConflictPolicy.Overwrite) => new()
    {
        Kind = TransferKind.Upload,
        LocalPath = path,
        Target = new TransferLocation(AccountA, "bucket", key),
        Size = new FileInfo(path).Length,
        Conflict = conflict,
    };

    private static async Task<TransferJob> WaitForAsync(TransferEngine engine, Guid id, Func<TransferJob, bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            if (engine.Get(id) is { } job && condition(job))
            {
                return job;
            }

            await Task.Delay(10, Ct);
        }

        throw new TimeoutException($"Estado esperado não alcançado: {engine.Get(id)}");
    }

    [Theory]
    [InlineData(1000)] // uma requisição
    [InlineData((PartSize * 4) + 123)] // 5 partes
    [InlineData(0)] // arquivo vazio
    public async Task Upload_envia_o_conteudo_exato(int size)
    {
        var engine = await StartEngineAsync();
        var path = LocalFile("a.bin", size);

        var job = Upload(path, "pasta/a.bin");
        engine.Enqueue([job]);
        await engine.WhenIdleAsync(Ct);

        var done = engine.Get(job.Id)!;
        Assert.Equal(TransferState.Completed, done.State);
        Assert.Equal(size, done.BytesDone);
        Assert.Equal(File.ReadAllBytes(path), await RemoteBytesAsync(_a, "bucket", "pasta/a.bin"));
        Assert.Equal("application/octet-stream", (await _a.GetPropertiesAsync(new ItemRef("bucket", "pasta/a.bin"), Ct)).ContentType);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData((PartSize * 3) + 7)]
    public async Task Download_grava_o_arquivo_confere_md5_e_data(int size)
    {
        var engine = await StartEngineAsync();
        var source = LocalFile("origem.bin", size, seed: 7);
        await using (var s = File.OpenRead(source))
        {
            await _a.UploadAsync(new ItemRef("bucket", "dados/x.bin"), s, size, cancellationToken: Ct);
        }

        var target = Path.Combine(_dir, "baixados", "x.bin");
        var job = new TransferJob { Kind = TransferKind.Download, Source = new TransferLocation(AccountA, "bucket", "dados/x.bin"), LocalPath = target };
        engine.Enqueue([job]);
        await engine.WhenIdleAsync(Ct);

        Assert.Equal(TransferState.Completed, engine.Get(job.Id)!.State);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(target));
        Assert.False(File.Exists(target + TransferEngine.PartialSuffix));
        var remote = await _a.GetPropertiesAsync(new ItemRef("bucket", "dados/x.bin"), Ct);
        Assert.Equal(remote.LastModified!.Value.UtcDateTime, File.GetLastWriteTimeUtc(target), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Falha_de_rede_temporaria_e_repetida_e_a_parte_conclui()
    {
        var failures = 0;
        _a.OnUploadPart = (_, part) =>
        {
            if (part == 2 && Interlocked.Increment(ref failures) <= 2)
            {
                throw new StorageException("Conexão perdida");
            }
        };
        var engine = await StartEngineAsync();
        var path = LocalFile("grande.bin", PartSize * 3);

        var job = Upload(path, "grande.bin");
        engine.Enqueue([job]);
        await engine.WhenIdleAsync(Ct);

        var done = engine.Get(job.Id)!;
        Assert.Equal(TransferState.Completed, done.State);
        Assert.Null(done.Error);
        Assert.Equal(3, failures);
        Assert.Equal(File.ReadAllBytes(path), await RemoteBytesAsync(_a, "bucket", "grande.bin"));
    }

    [Fact]
    public async Task Falha_definitiva_marca_falhou_com_a_mensagem_sem_repetir()
    {
        var calls = 0;
        _a.OnUploadPart = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new StorageAccessDeniedException("AccessDenied: s3:PutObject");
        };
        var engine = await StartEngineAsync();

        var job = Upload(LocalFile("x.txt", 10), "x.txt");
        engine.Enqueue([job]);
        await engine.WhenIdleAsync(Ct);

        var failed = engine.Get(job.Id)!;
        Assert.Equal(TransferState.Failed, failed.State);
        Assert.Contains("s3:PutObject", failed.Error, StringComparison.Ordinal);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Arquivo_local_inexistente_falha_com_mensagem_clara()
    {
        var engine = await StartEngineAsync();
        var job = new TransferJob { Kind = TransferKind.Upload, LocalPath = Path.Combine(_dir, "sumiu.txt"), Target = new TransferLocation(AccountA, "bucket", "sumiu.txt") };

        engine.Enqueue([job]);
        await engine.WhenIdleAsync(Ct);

        Assert.Contains("não encontrado", engine.Get(job.Id)!.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pausar_e_retomar_upload_nao_reenvia_partes_concluidas()
    {
        var sent = new ConcurrentBag<int>();
        using var gate = new SemaphoreSlim(0);
        var reached = new TaskCompletionSource();
        var block = true;
        _a.OnUploadPart = (_, part) =>
        {
            if (part == 3 && block)
            {
                block = false;
                reached.TrySetResult();
                gate.Wait(TestContext.Current.CancellationToken);
                throw new OperationCanceledException();
            }

            sent.Add(part);
        };
        var engine = await StartEngineAsync();
        var path = LocalFile("pausa.bin", (PartSize * 4) + 1);
        var job = Upload(path, "pausa.bin");

        engine.Enqueue([job]);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        engine.Pause(job.Id);
        gate.Release();
        var paused = await WaitForAsync(engine, job.Id, j => j.State == TransferState.Paused);

        Assert.Equal([1, 2], paused.CompletedParts);
        Assert.NotNull(paused.SessionId);
        Assert.Single(await _a.ListIncompleteUploadsAsync("bucket", Ct)); // sessão mantida no servidor

        engine.Resume(job.Id);
        await engine.WhenIdleAsync(Ct);

        Assert.Equal(TransferState.Completed, engine.Get(job.Id)!.State);
        Assert.Equal([1, 2, 3, 4, 5], sent.Order());
        Assert.Equal(File.ReadAllBytes(path), await RemoteBytesAsync(_a, "bucket", "pausa.bin"));
        Assert.Empty(await _a.ListIncompleteUploadsAsync("bucket", Ct));
    }

    [Fact]
    public async Task Fechar_o_app_no_meio_do_upload_e_reabrir_continua_de_onde_parou()
    {
        var sent = new ConcurrentBag<int>();
        using var gate = new SemaphoreSlim(0);
        var reached = new TaskCompletionSource();
        var block = true;
        _a.OnUploadPart = (_, part) =>
        {
            if (part == 2 && block)
            {
                block = false;
                reached.TrySetResult();
                gate.Wait(TestContext.Current.CancellationToken);
                throw new OperationCanceledException();
            }

            sent.Add(part);
        };
        var first = await StartEngineAsync();
        var path = LocalFile("reinicio.bin", PartSize * 3);
        var job = Upload(path, "reinicio.bin");
        first.Enqueue([job]);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        var closing = first.DisposeAsync().AsTask();
        gate.Release();
        await closing;
        _engines.Remove(first);
        var saved = Assert.Single(await _store.LoadAsync(Ct));
        Assert.Equal(TransferState.Queued, saved.State);
        Assert.Equal([1], saved.CompletedParts);

        // O primeiro motor pode ter tentado a parte 2 de novo antes de fechar (o cancelamento do teste corre com o
        // do motor); o que importa é que, ao reabrir, só as partes não concluídas são enviadas.
        sent.Clear();
        var second = await StartEngineAsync();
        await second.WhenIdleAsync(Ct);

        Assert.Equal(TransferState.Completed, second.Get(job.Id)!.State);
        Assert.Equal([2, 3], sent.Order());
        Assert.Equal(File.ReadAllBytes(path), await RemoteBytesAsync(_a, "bucket", "reinicio.bin"));
    }

    [Fact]
    public async Task Download_interrompido_retoma_mantendo_o_arquivo_parcial()
    {
        var size = (PartSize * 3) + 5;
        var source = LocalFile("orig.bin", size, seed: 3);
        await using (var s = File.OpenRead(source))
        {
            await _a.UploadAsync(new ItemRef("bucket", "d.bin"), s, size, cancellationToken: Ct);
        }

        var reads = new ConcurrentBag<long>();
        using var gate = new SemaphoreSlim(0);
        var reached = new TaskCompletionSource();
        var block = true;
        _a.OnRead = (_, offset) =>
        {
            if (offset == PartSize * 2 && block)
            {
                block = false;
                reached.TrySetResult();
                gate.Wait(TestContext.Current.CancellationToken);
                throw new OperationCanceledException();
            }

            reads.Add(offset);
        };
        var first = await StartEngineAsync();
        var target = Path.Combine(_dir, "saida", "d.bin");
        var job = new TransferJob { Kind = TransferKind.Download, Source = new TransferLocation(AccountA, "bucket", "d.bin"), LocalPath = target };
        first.Enqueue([job]);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var closing = first.DisposeAsync().AsTask();
        gate.Release();
        await closing;
        _engines.Remove(first);
        Assert.True(File.Exists(target + TransferEngine.PartialSuffix));

        var second = await StartEngineAsync();
        await second.WhenIdleAsync(Ct);

        Assert.Equal(TransferState.Completed, second.Get(job.Id)!.State);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(target));
        Assert.Equal(1, reads.Count(o => o == 0)); // a 1ª parte não foi baixada de novo
    }

    [Fact]
    public async Task Cancelar_aborta_a_sessao_no_servidor()
    {
        using var gate = new SemaphoreSlim(0);
        var reached = new TaskCompletionSource();
        _a.OnUploadPart = (_, part) =>
        {
            if (part == 2)
            {
                reached.TrySetResult();
                gate.Wait(TestContext.Current.CancellationToken);
                throw new OperationCanceledException();
            }
        };
        var engine = await StartEngineAsync();
        var job = Upload(LocalFile("c.bin", PartSize * 3), "c.bin");
        engine.Enqueue([job]);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        engine.Cancel(job.Id);
        gate.Release();
        var canceled = await WaitForAsync(engine, job.Id, j => j.State == TransferState.Canceled);

        Assert.Null(canceled.SessionId);
        Assert.Empty(await _a.ListIncompleteUploadsAsync("bucket", Ct));
        await Assert.ThrowsAsync<StorageNotFoundException>(() => _a.GetPropertiesAsync(new ItemRef("bucket", "c.bin"), Ct));
    }

    [Fact]
    public async Task Conflito_ignora_existente_igual_e_substitui_diferente()
    {
        var engine = await StartEngineAsync();
        var same = LocalFile("igual.txt", 100);
        var different = LocalFile("diferente.txt", 100);
        await using (var s = File.OpenRead(same))
        {
            await _a.UploadAsync(new ItemRef("bucket", "igual.txt"), s, 100, cancellationToken: Ct);
        }

        await _a.UploadAsync(new ItemRef("bucket", "diferente.txt"), new MemoryStream(new byte[5]), 5, cancellationToken: Ct);
        var skip = Upload(same, "igual.txt", ConflictPolicy.OverwriteIfDifferent);
        var replace = Upload(different, "diferente.txt", ConflictPolicy.OverwriteIfDifferent);
        var keep = Upload(different, "igual.txt", ConflictPolicy.Skip);

        engine.Enqueue([skip, replace, keep]);
        await engine.WhenIdleAsync(Ct);

        Assert.Equal(TransferState.Skipped, engine.Get(skip.Id)!.State);
        Assert.Equal(TransferState.Completed, engine.Get(replace.Id)!.State);
        Assert.Equal(TransferState.Skipped, engine.Get(keep.Id)!.State);
        Assert.Equal(100, (await RemoteBytesAsync(_a, "bucket", "diferente.txt")).Length);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData((PartSize * 2) + 9)]
    public async Task Copiar_entre_contas_transfere_por_streaming(int size)
    {
        var engine = await StartEngineAsync();
        var data = new byte[size];
        new Random(5).NextBytes(data);
        await _a.UploadAsync(new ItemRef("bucket", "o.bin"), new MemoryStream(data), size, new UploadOptions("image/png"), Ct);

        var job = new TransferJob { Kind = TransferKind.Copy, Source = new TransferLocation(AccountA, "bucket", "o.bin"), Target = new TransferLocation(AccountB, "destino", "copia/o.bin") };
        engine.Enqueue([job]);
        await engine.WhenIdleAsync(Ct);

        Assert.Equal(TransferState.Completed, engine.Get(job.Id)!.State);
        Assert.Equal(data, await RemoteBytesAsync(_b, "destino", "copia/o.bin"));
        Assert.Equal("image/png", (await _b.GetPropertiesAsync(new ItemRef("destino", "copia/o.bin"), Ct)).ContentType);
        Assert.Equal(data, await RemoteBytesAsync(_a, "bucket", "o.bin")); // cópia mantém a origem
    }

    [Fact]
    public async Task Mover_na_mesma_conta_copia_no_servidor_e_exclui_a_origem()
    {
        var engine = await StartEngineAsync();
        await _a.UploadAsync(new ItemRef("bucket", "velho/a.txt"), new MemoryStream([1, 2, 3]), 3, cancellationToken: Ct);

        var job = new TransferJob { Kind = TransferKind.Move, Source = new TransferLocation(AccountA, "bucket", "velho/a.txt"), Target = new TransferLocation(AccountA, "bucket", "novo/a.txt") };
        engine.Enqueue([job]);
        await engine.WhenIdleAsync(Ct);

        Assert.Equal(TransferState.Completed, engine.Get(job.Id)!.State);
        Assert.Equal([1, 2, 3], await RemoteBytesAsync(_a, "bucket", "novo/a.txt"));
        await Assert.ThrowsAsync<StorageNotFoundException>(() => _a.GetPropertiesAsync(new ItemRef("bucket", "velho/a.txt"), Ct));
    }

    [Fact]
    public async Task Varios_arquivos_rodam_em_paralelo_respeitando_o_limite()
    {
        var current = 0;
        var max = 0;
        _a.OnUploadPart = (_, _) =>
        {
            var now = Interlocked.Increment(ref current);
            InterlockedMax(ref max, now);
            Thread.Sleep(30);
            Interlocked.Decrement(ref current);
        };
        var engine = await StartEngineAsync(options: new TransferOptions { MaxConcurrentJobs = 3, PartSize = PartSize, RetryBaseDelay = TimeSpan.FromMilliseconds(1) });

        var jobs = Enumerable.Range(0, 12).Select(i => Upload(LocalFile($"p{i}.txt", 10 + i), $"p{i}.txt")).ToList();
        engine.Enqueue(jobs);
        await engine.WhenIdleAsync(Ct);

        Assert.All(jobs, j => Assert.Equal(TransferState.Completed, engine.Get(j.Id)!.State));
        Assert.InRange(max, 2, 3);
    }

    [Fact]
    public async Task Limite_de_banda_desacelera_a_transferencia()
    {
        var engine = await StartEngineAsync(options: new TransferOptions { PartSize = 1024 * 1024, BandwidthLimit = 200_000, RetryBaseDelay = TimeSpan.FromMilliseconds(1) });
        var job = Upload(LocalFile("lento.bin", 400_000), "lento.bin");

        var watch = Stopwatch.StartNew();
        engine.Enqueue([job]);
        await engine.WhenIdleAsync(Ct);

        Assert.Equal(TransferState.Completed, engine.Get(job.Id)!.State);
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(1.2), $"levou {watch.Elapsed}");
    }

    [Fact]
    public async Task Limpar_concluidas_remove_da_lista_e_do_store()
    {
        var engine = await StartEngineAsync();
        var job = Upload(LocalFile("z.txt", 3), "z.txt");
        engine.Enqueue([job]);
        await engine.WhenIdleAsync(Ct);

        engine.RemoveFinished();
        await engine.FlushAsync(Ct);

        Assert.Empty(engine.Jobs);
        Assert.Empty(await _store.LoadAsync(Ct));
    }

    // ------------------------------------------------------------------ planejamento

    [Fact]
    public async Task Planejar_upload_de_pasta_mantem_estrutura_aplica_filtro_e_conta_conflitos()
    {
        LocalFile("projeto/a.txt", 1);
        LocalFile("projeto/sub/b.txt", 2);
        LocalFile("projeto/sub/c.log", 3);
        LocalFile("projeto/node_modules/x/y.js", 4);
        await _a.UploadAsync(new ItemRef("bucket", "destino/projeto/a.txt"), new MemoryStream([9]), 1, cancellationToken: Ct);

        var plan = await TransferPlanner.PlanUploadAsync(
            [Path.Combine(_dir, "projeto")],
            new TransferLocation(AccountA, "bucket", "destino"),
            _a,
            TransferFilter.Parse(null, "*.log; **/node_modules/**"),
            cancellationToken: Ct);

        Assert.Equal(["destino/projeto/a.txt", "destino/projeto/sub/b.txt"], plan.Jobs.Select(j => j.Target!.Key).Order());
        Assert.Equal(2, plan.Filtered);
        Assert.Equal(1, plan.Conflicts);
        Assert.Equal(3, plan.TotalBytes);
        Assert.Single(plan.Jobs.Select(j => j.BatchId).Distinct());
    }

    [Fact]
    public async Task Planejar_download_de_pasta_cria_caminhos_locais_seguros()
    {
        _a.Seed("bucket", "fotos/2024/a.jpg", 10, DateTimeOffset.UnixEpoch);
        _a.Seed("bucket", "fotos/../../fora.txt", 1, DateTimeOffset.UnixEpoch);
        _a.Seed("bucket", "fotos/nome:inválido?.txt", 1, DateTimeOffset.UnixEpoch);
        var root = Path.Combine(_dir, "baixar");

        var plan = await TransferPlanner.PlanDownloadAsync(_a, AccountA, [StorageItem.Folder("bucket", "fotos/")], root, cancellationToken: Ct);

        Assert.Equal(3, plan.Jobs.Count);
        Assert.All(plan.Jobs, j => Assert.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, j.LocalPath, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Jobs, j => j.LocalPath == Path.Combine(Path.GetFullPath(root), "fotos", "2024", "a.jpg"));
        Assert.Contains(plan.Jobs, j => j.LocalPath!.EndsWith("nome_inválido_.txt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Planejar_copia_de_pasta_para_dentro_dela_mesma_e_recusado()
    {
        _a.Seed("bucket", "docs/a.txt", 1, DateTimeOffset.UnixEpoch);

        await Assert.ThrowsAsync<InvalidOperationException>(() => TransferPlanner.PlanCopyAsync(
            _a, AccountA, [StorageItem.Folder("bucket", "docs/")], new TransferLocation(AccountA, "bucket", "docs/sub"), _a, move: false, cancellationToken: Ct));
    }

    [Theory]
    [InlineData("*.log", "a/b/c.log", true)]
    [InlineData("*.log", "a/b/c.txt", false)]
    [InlineData("tmp/*", "tmp/x.txt", true)]
    [InlineData("tmp/*", "tmp/sub/x.txt", false)]
    [InlineData("**/node_modules/**", "p/node_modules/a/b.js", true)]
    [InlineData("foto??.jpg", "album/foto01.jpg", true)]
    public void Filtro_glob(string pattern, string path, bool matches) =>
        Assert.Equal(matches, new TransferFilter(include: [pattern]).Matches(path));

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}

public class UploadRuleTests
{
    [Fact]
    public void Regras_que_casam_sao_aplicadas_em_ordem()
    {
        UploadRule[] rules =
        [
            new() { Pattern = "*", StorageClass = "STANDARD_IA", Metadata = new Dictionary<string, string> { ["origem"] = "fb" } },
            new() { Pattern = "*.html; *.css", CacheControl = "max-age=300", ContentType = "text/html; charset=utf-8" },
            new() { Pattern = "privado/**", Encryption = "aws:kms", EncryptionKeyId = "alias/app", StorageClass = "STANDARD" },
        ];

        var html = UploadRule.Apply(rules, "site/index.html", new UploadOptions("text/html"));
        var secret = UploadRule.Apply(rules, "privado/a/b.bin", new UploadOptions("application/octet-stream"));

        Assert.Equal("max-age=300", html.CacheControl);
        Assert.Equal("text/html; charset=utf-8", html.ContentType);
        Assert.Equal("STANDARD_IA", html.StorageClass);
        Assert.Equal("fb", html.UserMetadata!["origem"]);
        Assert.Null(html.Encryption);
        Assert.Equal("aws:kms", secret.Encryption);
        Assert.Equal("STANDARD", secret.StorageClass);
        Assert.Null(secret.CacheControl);
    }

    [Fact]
    public async Task Motor_aplica_regras_no_upload()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new InMemoryStorageProvider();
        await provider.CreateContainerAsync("b", ct);
        var file = Path.Combine(Path.GetTempPath(), $"fb-{Guid.NewGuid():N}.css");
        await File.WriteAllTextAsync(file, "body{}", ct);
        var accountId = Guid.NewGuid();
        await using var engine = new TransferEngine(new InMemoryTransferStore(), _ => provider, new TransferOptions
        {
            UploadRules = [new UploadRule { Pattern = "*.css", CacheControl = "max-age=60" }],
        });
        await engine.StartAsync(ct);
        var plan = await TransferPlanner.PlanUploadAsync([file], new TransferLocation(accountId, "b", "estilos/"), provider, TransferFilter.None, ConflictPolicy.Overwrite, ct);

        engine.Enqueue(plan.Jobs);
        await engine.WhenIdleAsync(ct);
        File.Delete(file);

        var properties = await provider.GetPropertiesAsync(new ItemRef("b", "estilos/" + Path.GetFileName(file)), ct);
        Assert.Equal("max-age=60", properties.Headers["Cache-Control"]);
        Assert.Equal("text/css", properties.ContentType);
    }
}
