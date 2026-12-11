using System.Reflection;
using FileBrowser.Presentation.ViewModels;
using Velopack;
using Velopack.Sources;

namespace FileBrowser.App.Services;

/// <summary>Atualização pelo Velopack: só funciona no app instalado pelo Setup gerado em build/package.ps1.</summary>
public sealed class VelopackUpdateService : IUpdateService
{
    private readonly string? _url = typeof(VelopackUpdateService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "UpdateUrl")?.Value is { Length: > 0 } url ? url : null;

    private UpdateManager? _manager;
    private UpdateInfo? _pending;

    public string CurrentVersion =>
        typeof(VelopackUpdateService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(VelopackUpdateService).Assembly.GetName().Version?.ToString(3)
        ?? "?";

    private UpdateManager Manager()
    {
        if (_url is null)
        {
            throw new InvalidOperationException("Esta compilação não tem endereço de atualização (FileBrowserUpdateUrl).");
        }

        _manager ??= new UpdateManager(_url.Contains("github.com", StringComparison.OrdinalIgnoreCase)
            ? new GithubSource(_url, accessToken: null, prerelease: false)
            : new SimpleWebSource(_url));
        if (!_manager.IsInstalled)
        {
            throw new InvalidOperationException("O FileBrowser não foi instalado pelo instalador (está rodando de uma pasta de build): a atualização automática não se aplica.");
        }

        return _manager;
    }

    public async Task<string?> FindUpdateAsync(CancellationToken cancellationToken = default)
    {
        _pending = await Manager().CheckForUpdatesAsync().WaitAsync(cancellationToken);
        return _pending?.TargetFullRelease.Version.ToString();
    }

    public async Task DownloadAndRestartAsync(CancellationToken cancellationToken = default)
    {
        var manager = Manager();
        var update = _pending ?? throw new InvalidOperationException("Nenhuma atualização encontrada.");
        await manager.DownloadUpdatesAsync(update, cancelToken: cancellationToken);
        manager.ApplyUpdatesAndRestart(update);
    }
}
