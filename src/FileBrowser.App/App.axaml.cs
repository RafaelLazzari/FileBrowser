using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using FileBrowser.App.Services;
using FileBrowser.App.Views;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Transfers;
using FileBrowser.Infrastructure;
using FileBrowser.Presentation;
using FileBrowser.Presentation.Localization;
using FileBrowser.Presentation.ViewModels;
using FileBrowser.Providers.InMemory;
using FileBrowser.Providers.S3;
using Microsoft.Extensions.DependencyInjection;

namespace FileBrowser.App;

public sealed class App : Application
{
    private ServiceProvider? _services;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _services = ConfigureServices(() => desktop.MainWindow);

            // O idioma vale para a janela inteira: é lido antes de ela ser criada.
            try
            {
                Localizer.SetLanguage(_services.GetRequiredService<ISettingsStore>().GetAsync<string>(MainWindowViewModel.LanguageKey).GetAwaiter().GetResult());
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                Localizer.SetLanguage(null);
            }

            var viewModel = _services.GetRequiredService<MainWindowViewModel>();
            desktop.MainWindow = new MainWindow { DataContext = viewModel };
            desktop.ShutdownRequested += OnShutdownRequested;
            desktop.Exit += (_, _) => _services.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
            _ = InitializeAsync(viewModel, _services);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Composição da aplicação. Testes de UI usam a mesma função para montar a tela real.</summary>
    public static ServiceProvider ConfigureServices(Func<Window?> ownerWindow, AppDataPaths? paths = null)
    {
        paths ??= AppDataPaths.Default();
        paths.EnsureCreated();

        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddSingleton(_ => SecretProtectors.ForCurrentPlatform());
        services.AddSingleton<IAccountStore>(sp => new SqliteAccountStore(paths.DatabasePath, sp.GetRequiredService<ISecretProtector>()));

        services.AddSingleton<IStorageProviderFactory>(sp => new S3StorageProviderFactory(async (serial, _) =>
        {
            // O SDK pode pedir o código em qualquer thread: o diálogo roda na thread de UI.
            var dialogs = sp.GetRequiredService<IDialogService>();
            return await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => dialogs.PromptAsync("Código MFA", $"Código do dispositivo MFA {serial}:"));
        }));
        services.AddSingleton<IStorageProviderFactory, FileBrowser.Providers.Azure.AzureStorageProviderFactory>();
        services.AddSingleton(new InMemoryStorageProviderFactory { PageLatency = TimeSpan.FromMilliseconds(40) });
        services.AddSingleton<IStorageProviderFactory>(sp => sp.GetRequiredService<InMemoryStorageProviderFactory>());
        services.AddSingleton<StorageProviderRegistry>();

        services.AddSingleton<IDialogService>(_ => new AvaloniaDialogService(ownerWindow));
        services.AddSingleton<IClipboardService>(_ => new AvaloniaClipboardService(ownerWindow));
        services.AddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();

        // Fila de transferências persistente: sobrevive ao fechamento do app e é retomada na próxima abertura.
        services.AddSingleton<ConnectedAccounts>();
        services.AddSingleton<ITransferStore>(_ => new SqliteTransferStore(paths.DatabasePath));
        services.AddSingleton<ISettingsStore>(_ => new SqliteSettingsStore(paths.DatabasePath));
        services.AddSingleton(sp => new TransferEngine(sp.GetRequiredService<ITransferStore>(), sp.GetRequiredService<ConnectedAccounts>().Get));
        services.AddSingleton(sp => WithTheme(new MainWindowViewModel(
            sp.GetRequiredService<IAccountStore>(),
            sp.GetRequiredService<StorageProviderRegistry>(),
            sp.GetRequiredService<IDialogService>(),
            sp.GetRequiredService<IClipboardService>(),
            sp.GetRequiredService<TransferEngine>(),
            sp.GetRequiredService<ConnectedAccounts>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IUiDispatcher>())
        {
            Updates = new VelopackUpdateService(),
        }));
        return services.BuildServiceProvider();
    }

    /// <summary>Aplica o tema escolhido (Ferramentas → Tema) ao aplicativo inteiro, inclusive diálogos abertos.</summary>
    private static MainWindowViewModel WithTheme(MainWindowViewModel viewModel)
    {
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.Theme) && Current is { } app)
            {
                app.RequestedThemeVariant = viewModel.Theme switch
                {
                    AppTheme.Light => Avalonia.Styling.ThemeVariant.Light,
                    AppTheme.Dark => Avalonia.Styling.ThemeVariant.Dark,
                    _ => Avalonia.Styling.ThemeVariant.Default,
                };
            }
        };
        return viewModel;
    }

    private static Task InitializeAsync(MainWindowViewModel viewModel, IServiceProvider services) =>
        viewModel.InitializeAsync(async () =>
        {
            // Conta de demonstração (não salva): sempre em Debug; em Release só com FILEBROWSER_DEMO=1.
            if (IsDemoEnabled())
            {
                var demo = services.GetRequiredService<InMemoryStorageProviderFactory>().Create(
                    new Core.Models.AccountDefinition { Name = "Demonstração", Kind = Core.Models.ProviderKind.InMemory },
                    secret: null);
                await viewModel.AddAccountAsync("Demonstração (em memória)", demo);
            }
        });

    /// <summary>Ao fechar: interrompe as transferências em andamento e grava a fila (retomada na próxima abertura).</summary>
    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (_services?.GetService<TransferEngine>() is { } engine)
        {
            engine.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        }
    }

    private static bool IsDemoEnabled()
    {
#if DEBUG
        return true;
#else
        return Environment.GetEnvironmentVariable("FILEBROWSER_DEMO") == "1";
#endif
    }
}
