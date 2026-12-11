using System.Diagnostics;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Search;
using FileBrowser.Core.Transfers;
using FileBrowser.Providers.InMemory;

namespace FileBrowser.Core.Tests;

/// <summary>
/// Fase 5 — testes de carga no provedor em memória: volumes grandes (listagem, busca, planejamento e fila de
/// transferências) com limites de tempo folgados para pegar regressões de complexidade (O(n²)), não micro-desempenho.
/// Filtro: <c>dotnet test --filter-trait "Category=Load"</c>.
/// </summary>
[Trait("Category", "Load")]
public sealed class LoadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "filebrowser-load", Guid.NewGuid().ToString("N"));

    public LoadTests() => Directory.CreateDirectory(_dir);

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

    private static InMemoryStorageProvider Seeded(int files, int folders)
    {
        var provider = new InMemoryStorageProvider();
        provider.CreateContainerAsync("carga").GetAwaiter().GetResult();
        var date = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < files; i++)
        {
            provider.Seed("carga", $"pasta-{i % folders:D3}/arquivo-{i:D6}.{(i % 10 == 0 ? "pdf" : "bin")}", 1024 + i, date.AddMinutes(i), i % 7 == 0 ? "GLACIER" : "STANDARD");
        }

        return provider;
    }

    [Fact(Timeout = 60_000)]
    public async Task Listagem_recursiva_de_200_mil_chaves()
    {
        var provider = Seeded(200_000, 500);
        var watch = Stopwatch.StartNew();
        var count = 0;
        await foreach (var page in provider.ListAsync("carga", "", new ListOptions { Recursive = true }, TestContext.Current.CancellationToken))
        {
            count += page.Count;
        }

        Assert.Equal(200_000, count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"Listagem levou {watch.Elapsed}");
        TestContext.Current.SendDiagnosticMessage($"200 mil chaves listadas em {watch.ElapsedMilliseconds} ms");
    }

    [Fact(Timeout = 60_000)]
    public async Task Busca_com_filtros_em_200_mil_chaves()
    {
        var provider = Seeded(200_000, 500);
        var watch = Stopwatch.StartNew();
        long scanned = 0;
        var found = 0;
        var criteria = new SearchCriteria { NamePattern = "*.pdf", StorageClass = "GLACIER", MinSize = 2048 };
        await foreach (var page in ItemSearch.SearchAsync(provider, "carga", "", criteria, s => scanned = s, TestContext.Current.CancellationToken))
        {
            found += page.Count;
        }

        // i % 10 == 0 (pdf) e i % 7 == 0 (glacier) → múltiplos de 70, com tamanho ≥ 2048 (i ≥ 1024).
        var expected = Enumerable.Range(0, 200_000).Count(i => i % 70 == 0 && 1024 + i >= 2048);
        Assert.Equal(expected, found);
        Assert.Equal(200_000, scanned);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"Busca levou {watch.Elapsed}");
    }

    [Fact(Timeout = 120_000)]
    public async Task Planejar_e_executar_download_de_5_mil_arquivos()
    {
        var provider = Seeded(5_000, 50);
        var account = Guid.NewGuid();
        var items = new List<StorageItem>();
        await foreach (var page in provider.ListAsync("carga", "", cancellationToken: TestContext.Current.CancellationToken))
        {
            items.AddRange(page);
        }

        var watch = Stopwatch.StartNew();
        var plan = await TransferPlanner.PlanDownloadAsync(provider, account, items, _dir, cancellationToken: TestContext.Current.CancellationToken);
        var planning = watch.Elapsed;
        Assert.Equal(5_000, plan.Jobs.Count);

        await using var engine = new TransferEngine(new InMemoryTransferStore(), _ => provider, new TransferOptions { MaxConcurrentJobs = 8 });
        await engine.StartAsync(TestContext.Current.CancellationToken);
        engine.Enqueue(plan.Jobs);
        await engine.WhenIdleAsync(TestContext.Current.CancellationToken);

        Assert.All(engine.Jobs, j => Assert.Equal(TransferState.Completed, j.State));
        Assert.Equal(5_000, Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories).Count());
        Assert.True(planning < TimeSpan.FromSeconds(10), $"Planejamento levou {planning}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(90), $"Download levou {watch.Elapsed}");
        TestContext.Current.SendDiagnosticMessage($"5 mil downloads: planejamento {planning.TotalMilliseconds:N0} ms, total {watch.ElapsedMilliseconds:N0} ms");
    }

    [Fact(Timeout = 60_000)]
    public async Task Fila_com_20_mil_jobs_enfileirados_pausados_e_cancelados()
    {
        var provider = Seeded(1, 1);
        var account = Guid.NewGuid();
        var jobs = Enumerable.Range(0, 20_000)
            .Select(i => new TransferJob
            {
                Kind = TransferKind.Download,
                Source = new TransferLocation(account, "carga", $"x/{i}"),
                LocalPath = Path.Combine(_dir, $"{i}.bin"),
                Size = 10,
            })
            .ToList();

        // Sem StartAsync: a fila só acumula (nada executa), o que mede o custo das operações sobre ela.
        await using var engine = new TransferEngine(new InMemoryTransferStore(), _ => provider);
        var watch = Stopwatch.StartNew();
        engine.Enqueue(jobs);
        engine.PauseAll();
        engine.ResumeAll();
        foreach (var job in jobs)
        {
            engine.Cancel(job.Id);
        }

        await engine.WhenIdleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(20_000, engine.Jobs.Count(j => j.State == TransferState.Canceled));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"Operações na fila levaram {watch.Elapsed}");
        TestContext.Current.SendDiagnosticMessage($"20 mil jobs: enfileirar/pausar/retomar/cancelar em {watch.ElapsedMilliseconds:N0} ms");
    }
}
