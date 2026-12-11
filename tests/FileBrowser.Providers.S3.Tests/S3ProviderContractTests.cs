using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Testing;
using Testcontainers.Minio;

namespace FileBrowser.Providers.S3.Tests;

/// <summary>Sobe um MinIO uma vez por classe de teste. Se o Docker não estiver disponível, registra o motivo para pular.</summary>
public sealed class MinioFixture : IAsyncLifetime
{
    // Imagem fixada: a padrão do Testcontainers é de 2023, anterior aos checksums (CRC32) usados pelo AWS SDK v4.
    // A MinIO deixou de publicar imagens community no Docker Hub no fim de 2025: ver docs/03-fase0-decisoes.md.
    private const string Image = "minio/minio:RELEASE.2025-04-22T22-12-26Z";

    private MinioContainer? _container;

    public string? UnavailableReason { get; private set; }

    public S3ConnectionSettings? Settings { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            _container = new MinioBuilder(Image).Build();
            await _container.StartAsync();
            Settings = new S3ConnectionSettings
            {
                ServiceUrl = new Uri(_container.GetConnectionString()),
                ForcePathStyle = true,
                AccessKeyId = _container.GetAccessKey(),
                SecretAccessKey = _container.GetSecretKey(),
            };
        }
#pragma warning disable CA1031 // qualquer falha ao subir o container significa "ambiente sem Docker"
        catch (Exception ex) when (Environment.GetEnvironmentVariable("FILEBROWSER_REQUIRE_DOCKER") != "true")
#pragma warning restore CA1031
        {
            // Na CI (Linux) a variável é "true": sem Docker os testes falham em vez de serem pulados em silêncio.
            UnavailableReason = $"MinIO/Docker indisponível: {ex.GetType().Name}: {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

public sealed class S3ProviderContractTests(MinioFixture minio) : StorageProviderContractTests, IClassFixture<MinioFixture>
{
    protected override string? SkipReason => minio.UnavailableReason;

    protected override Task<IStorageProvider> CreateProviderAsync() =>
        Task.FromResult<IStorageProvider>(new S3StorageProvider(S3ClientFactory.Create(minio.Settings!), ProviderKind.S3Compatible));
}
