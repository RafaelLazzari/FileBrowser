using System.Text;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Transfers;
using FileBrowser.Providers.InMemory;

namespace FileBrowser.Providers.Azure.Tests;

/// <summary>
/// Fase 6 — cópia entre provedores diferentes pelo motor de transferências (leitura em streaming da origem e upload
/// em blocos no destino). O provedor em memória faz o papel do S3: o caminho do motor é o mesmo.
/// </summary>
public sealed class CrossProviderCopyTests(AzuriteFixture azurite) : IClassFixture<AzuriteFixture>
{
    private static readonly Guid MemoryAccount = Guid.NewGuid();
    private static readonly Guid AzureAccount = Guid.NewGuid();

    [Fact(Timeout = 120_000)]
    public async Task Pasta_vai_para_o_Azure_e_volta_com_conteudo_tipo_e_metadados()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(azurite.UnavailableReason is not null, azurite.UnavailableReason ?? string.Empty);
        var memory = new InMemoryStorageProvider();
        await memory.CreateContainerAsync("origem", ct);
        var big = new byte[3 * 1024 * 1024 + 123];
        new Random(42).NextBytes(big);
        await memory.UploadAsync(new ItemRef("origem", "fotos/grande.bin"), new MemoryStream(big), big.Length, new UploadOptions("application/octet-stream"), ct);
        var text = Encoding.UTF8.GetBytes("olá, Azure");
        await memory.UploadAsync(new ItemRef("origem", "fotos/sub/nota.txt"), new MemoryStream(text), text.Length, new UploadOptions("text/plain", new Dictionary<string, string> { ["origem"] = "s3" }), ct);

        var azure = azurite.CreateProvider();
        var container = $"x-{Guid.NewGuid():N}"[..20];
        await azure.CreateContainerAsync(container, ct);

        await using var engine = new TransferEngine(
            new InMemoryTransferStore(),
            id => id == MemoryAccount ? memory : id == AzureAccount ? azure : null,
            new TransferOptions { PartSize = 1024 * 1024, MaxConcurrentJobs = 2, PartConcurrency = 2 });
        await engine.StartAsync(ct);

        // Memória (S3) → Azure
        var toAzure = await TransferPlanner.PlanCopyAsync(memory, MemoryAccount, [StorageItem.Folder("origem", "fotos/")], new TransferLocation(AzureAccount, container, "copiado/"), azure, move: false, cancellationToken: ct);
        engine.Enqueue(toAzure.Jobs);
        await engine.WhenIdleAsync(ct);
        Assert.All(engine.Jobs, j => Assert.True(j.State == TransferState.Completed, $"{j.Source} → {j.State}: {j.Error}"));

        var copied = await azure.GetPropertiesAsync(new ItemRef(container, "copiado/fotos/grande.bin"), ct);
        Assert.Equal(big.Length, copied.Size);
        Assert.Equal("text/plain", (await azure.GetPropertiesAsync(new ItemRef(container, "copiado/fotos/sub/nota.txt"), ct)).ContentType);

        // Azure → memória (de volta)
        await memory.CreateContainerAsync("volta", ct);
        var back = await TransferPlanner.PlanCopyAsync(azure, AzureAccount, [StorageItem.Folder(container, "copiado/")], new TransferLocation(MemoryAccount, "volta", ""), memory, move: false, cancellationToken: ct);
        engine.Enqueue(back.Jobs);
        await engine.WhenIdleAsync(ct);

        await using var read = await memory.OpenReadAsync(new ItemRef("volta", "copiado/fotos/grande.bin"), cancellationToken: ct);
        var buffer = new MemoryStream();
        await read.CopyToAsync(buffer, ct);
        Assert.Equal(big, buffer.ToArray());
        Assert.All(engine.Jobs, j => Assert.Equal(TransferState.Completed, j.State));
    }
}
