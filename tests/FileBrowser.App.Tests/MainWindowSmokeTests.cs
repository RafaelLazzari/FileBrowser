using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FileBrowser.App.Views;
using FileBrowser.Core.Abstractions;
using FileBrowser.Infrastructure;
using FileBrowser.Presentation.ViewModels;
using FileBrowser.Providers.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace FileBrowser.App.Tests;

public static class HeadlessApp
{
    // O Avalonia só admite uma sessão headless por processo, e o Dispose dela trava no Avalonia 12.2:
    // a sessão é criada uma vez e vive até o fim do processo de teste.
    public static HeadlessUnitTestSession Session { get; } = HeadlessUnitTestSession.StartNew(typeof(HeadlessApp));

    /// <summary>Monta a tela com a mesma composição do app real (DI), usando uma pasta de dados temporária.</summary>
    public static (MainWindow Window, MainWindowViewModel ViewModel) CreateMainWindow()
    {
        MainWindow? window = null;
        var dataDir = Path.Combine(Path.GetTempPath(), "filebrowser-tests", Guid.NewGuid().ToString("N"));
        var services = App.ConfigureServices(() => window, new AppDataPaths(dataDir));
        var viewModel = services.GetRequiredService<MainWindowViewModel>();
        window = new MainWindow { DataContext = viewModel, Width = 1280, Height = 800 };
        return (window, viewModel);
    }

    public static string SaveScreenshot(TopLevel topLevel, string name)
    {
        var frame = topLevel.CaptureRenderedFrame();
        var path = Path.Combine(AppContext.BaseDirectory, "screenshots", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
#pragma warning disable CS0618 // sobrecarga simples basta para um screenshot de teste
        frame?.Save(path);
#pragma warning restore CS0618
        return path;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public class MainWindowSmokeTests
{
    [Fact(Timeout = 60_000)]
    public async Task Janela_principal_carrega_e_renderiza_a_arvore_com_dados_de_demo()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await HeadlessApp.Session.Dispatch(
            async () =>
            {
                var (window, viewModel) = HeadlessApp.CreateMainWindow();
                window.Show();

                await viewModel.AddAccountAsync("Demonstração (em memória)", DemoData.CreateProvider());
                var containers = viewModel.Accounts[0].Containers;
                var hierarchy = containers.Single(c => c.Name == DemoData.HierarchyContainer);
                viewModel.SelectedNavigationItem = hierarchy;
                await viewModel.Explorer.OpenContainerAsync(hierarchy.Account.Provider, hierarchy.Name);

                var explorer = viewModel.Explorer;
                var first = explorer.Rows.First(r => r.IsFolder);
                await explorer.ExpandAsync(first);
                await explorer.ExpandAsync(explorer.Rows.First(r => r.Depth == 1 && r.IsFolder));
                explorer.SelectedRow = explorer.Rows.First(r => r.Depth == 2 && !r.IsFolder);

                Dispatcher.UIThread.RunJobs();
                var grid = window.FindControl<DataGrid>("ItemsGrid")!;
                var renderedRows = grid.GetVisualDescendants().OfType<DataGridRow>().Count();

                var path = HeadlessApp.SaveScreenshot(window, "main-window.png");

                window.Close();
                return (Containers: containers.Count, Rows: explorer.Rows.Count, Rendered: renderedRows, Properties: viewModel.SelectedProperties.Count, Path: path);
            },
            ct);

        TestContext.Current.SendDiagnosticMessage($"Screenshot: {result.Path}");
        Assert.Equal(3, result.Containers);
        Assert.True(result.Rows > 40, $"Linhas na árvore: {result.Rows}");
        Assert.InRange(result.Rendered, 5, result.Rows - 1); // virtualizado: só as linhas visíveis viram controles
        Assert.True(result.Properties >= 5);
        Assert.True(File.Exists(result.Path));
    }
}

public class DataGridPerformanceTests
{
    /// <summary>Spike da Fase 0: o DataGrid (MIT) aguenta uma pasta com 50 mil arquivos?</summary>
    [Fact(Timeout = 120_000)]
    public async Task DataGrid_expande_rola_e_recolhe_50_mil_linhas()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await HeadlessApp.Session.Dispatch(
            async () =>
            {
                var (window, viewModel) = HeadlessApp.CreateMainWindow();
                window.Show();
                var grid = window.FindControl<DataGrid>("ItemsGrid")!;

                await viewModel.AddAccountAsync("Demo", DemoData.CreateProvider(largeFolderFiles: 50_000));
                var explorer = viewModel.Explorer;
                explorer.MaxItemsPerLoad = int.MaxValue; // mede a pasta inteira, sem "Carregar mais…"
                await explorer.OpenContainerAsync(viewModel.Accounts[0].Provider, DemoData.LargeFolderContainer);
                Dispatcher.UIThread.RunJobs();

                var folder = explorer.Rows.Single(r => r.IsFolder);
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                await explorer.ExpandAsync(folder);
                Dispatcher.UIThread.RunJobs();
                var expand = stopwatch.Elapsed;

                stopwatch.Restart();
                var last = explorer.Rows[^1];
                grid.ScrollIntoView(last, null);
                Dispatcher.UIThread.RunJobs();
                var scroll = stopwatch.Elapsed;
                var renderedRows = grid.GetVisualDescendants().OfType<DataGridRow>().Count();

                stopwatch.Restart();
                explorer.Collapse(folder);
                Dispatcher.UIThread.RunJobs();
                var collapse = stopwatch.Elapsed;

                window.Close();
                return (Rows: 50_021, Rendered: renderedRows, Expand: expand, Scroll: scroll, Collapse: collapse, After: explorer.Rows.Count);
            },
            ct);

        TestContext.Current.SendDiagnosticMessage(
            $"DataGrid 50k: expandir {result.Expand.TotalMilliseconds:N0} ms, rolar ao fim {result.Scroll.TotalMilliseconds:N0} ms, recolher {result.Collapse.TotalMilliseconds:N0} ms, linhas materializadas {result.Rendered}");
        File.WriteAllText(
            Path.Combine(AppContext.BaseDirectory, "datagrid-50k.txt"),
            $"expand={result.Expand.TotalMilliseconds:N0}ms scroll={result.Scroll.TotalMilliseconds:N0}ms collapse={result.Collapse.TotalMilliseconds:N0}ms rendered={result.Rendered}");

        Assert.Equal(21, result.After);
        Assert.InRange(result.Rendered, 1, 200); // virtualização: só as linhas visíveis existem como controles
        Assert.True(result.Expand < TimeSpan.FromSeconds(10), $"Expandir: {result.Expand}");
        Assert.True(result.Collapse < TimeSpan.FromSeconds(2), $"Recolher: {result.Collapse}");
    }
}

public class AccountDialogTests
{
    [Fact(Timeout = 60_000)]
    public async Task Dialogo_de_conta_carrega_e_alterna_campos_por_tipo()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await HeadlessApp.Session.Dispatch(
            () =>
            {
                var registry = new StorageProviderRegistry([new InMemoryStorageProviderFactory()]);
                var editor = new AccountEditorViewModel(registry) { Name = "Produção" };
                var dialog = new AccountDialog { DataContext = editor };
                dialog.Show();
                Dispatcher.UIThread.RunJobs();
                var accessKeyVisible = editor.ShowAccessKey;

                editor.SelectedType = AccountEditorViewModel.AccountTypes.Single(t => t.Kind == Core.Models.ProviderKind.S3Compatible);
                editor.Endpoint = "http://localhost:9000";
                Dispatcher.UIThread.RunJobs();
                var path = HeadlessApp.SaveScreenshot(dialog, "account-dialog.png");
                var endpointVisible = editor.ShowEndpoint;
                dialog.Close();
                return Task.FromResult((accessKeyVisible, endpointVisible, path));
            },
            ct);

        Assert.True(result.accessKeyVisible);
        Assert.True(result.endpointVisible);
        Assert.True(File.Exists(result.path));
    }
}
