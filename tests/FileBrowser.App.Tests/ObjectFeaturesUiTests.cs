using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FileBrowser.App.Views;
using FileBrowser.App.Views.Dialogs;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using FileBrowser.Core.Transfers;
using FileBrowser.Presentation;
using FileBrowser.Presentation.ViewModels;
using FileBrowser.Providers.InMemory;

namespace FileBrowser.App.Tests;

/// <summary>Fases 3 e 4: abas de detalhe e diálogos renderizados de verdade (headless), com screenshots.</summary>
public class ObjectFeaturesUiTests
{
    private const string Bucket = "dados";

    private static async Task PutAsync(InMemoryStorageProvider provider, string key, byte[] content, string? contentType = null) =>
        await provider.UploadAsync(new ItemRef(Bucket, key), new MemoryStream(content), content.Length, new UploadOptions(contentType));

    private static async Task<(Window Window, MainWindowViewModel ViewModel, InMemoryStorageProvider Provider)> OpenAsync()
    {
        var (window, viewModel) = HeadlessApp.CreateMainWindow();
        window.Show();
        var provider = new InMemoryStorageProvider();
        await provider.CreateContainerAsync(Bucket);
        provider.EnableVersioning(Bucket);
        await PutAsync(provider, "relatorio.csv", Encoding.UTF8.GetBytes("produto;quantidade;preço\nCaneta;10;2,50\nCaderno;3;18,90\nMochila;1;149,00\n"), "text/csv");
        await PutAsync(provider, "notas.txt", Encoding.UTF8.GetBytes("Reunião de planejamento\n- revisar orçamento\n- enviar relatório"), "text/plain");
        await PutAsync(provider, "notas.txt", Encoding.UTF8.GetBytes("Reunião de planejamento (v2)"), "text/plain");
        await viewModel.InitializeAsync(() => viewModel.AddAccountAsync("Demonstração", provider));
        viewModel.SelectedNavigationItem = viewModel.Accounts[0].Containers.Single();
        await viewModel.Explorer.RefreshCommand.ExecuteAsync(null);
        return (window, viewModel, provider);
    }

    private static async Task SettleAsync(Func<bool> condition, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && !condition())
        {
            await Task.Delay(20, ct);
            Dispatcher.UIThread.RunJobs();
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static void Select(MainWindowViewModel viewModel, string key)
    {
        var row = viewModel.Explorer.Rows.Single(r => r.Item.Key == key);
        viewModel.Explorer.SetSelection([row]);
        viewModel.Explorer.SelectedRow = row;
    }

    [Fact(Timeout = 60_000)]
    public async Task Abas_de_detalhe_renderizam_metadados_preview_csv_e_versoes()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await HeadlessApp.Session.Dispatch(
            async () =>
            {
                var (window, viewModel, _) = await OpenAsync();

                Select(viewModel, "relatorio.csv");
                viewModel.SelectedDetailTab = MainWindowViewModel.TabPreview;
                await SettleAsync(() => viewModel.Preview.Kind == "csv", ct);
                var csvGrid = window.FindControl<DataGrid>("CsvGrid")!;
                var csvColumns = csvGrid.Columns.Select(c => c.Header?.ToString()).ToList();
                var csvRows = csvGrid.GetVisualDescendants().OfType<DataGridRow>().Count();
                var previewPath = HeadlessApp.SaveScreenshot(window, "detail-preview-csv.png");

                Select(viewModel, "notas.txt");
                viewModel.SelectedDetailTab = MainWindowViewModel.TabMetadata;
                await SettleAsync(() => viewModel.Metadata.ContentType == "text/plain", ct);
                viewModel.Metadata.AddMetadataCommand.Execute(null);
                viewModel.Metadata.UserMetadata[0].Key = "projeto";
                viewModel.Metadata.UserMetadata[0].Value = "filebrowser";
                Dispatcher.UIThread.RunJobs();
                var metadataPath = HeadlessApp.SaveScreenshot(window, "detail-metadata.png");

                viewModel.SelectedDetailTab = MainWindowViewModel.TabVersions;
                await SettleAsync(() => viewModel.Versions.Versions.Count == 2, ct);
                var versionRows = window.FindControl<DataGrid>("VersionsGrid")!.GetVisualDescendants().OfType<DataGridRow>().Count();
                var versionsPath = HeadlessApp.SaveScreenshot(window, "detail-versions.png");

                window.Close();
                return (csvColumns, csvRows, versionRows, previewPath, metadataPath, versionsPath);
            },
            ct);

        TestContext.Current.SendDiagnosticMessage($"Screenshots: {result.previewPath}, {result.metadataPath}, {result.versionsPath}");
        Assert.Equal(["produto", "quantidade", "preço"], result.csvColumns);
        Assert.Equal(3, result.csvRows);
        Assert.Equal(2, result.versionRows);
        Assert.True(File.Exists(result.versionsPath));
    }

    [Fact(Timeout = 60_000)]
    public async Task Dialogos_das_Fases_3_e_4_usam_o_template_do_ViewModel()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await HeadlessApp.Session.Dispatch(
            async () =>
            {
                var provider = new InMemoryStorageProvider();
                await provider.CreateContainerAsync(Bucket, ct);
                await PutAsync(provider, "fotos/praia.jpg", new byte[2048]);
                await PutAsync(provider, "fotos/2026/serra.jpg", new byte[4096]);
                provider.ContainerPolicy = "{\"Version\":\"2012-10-17\",\"Statement\":[]}";
                var files = new List<StorageItem>();
                await foreach (var page in provider.ListAsync(Bucket, "fotos/", new ListOptions { Recursive = true }, ct))
                {
                    files.AddRange(page);
                }

                var dialogs = new NoDialogs();
                var paths = new List<string>();
                var views = new List<bool>();

                async Task ShowAsync<TView>(DialogViewModel dialog, string screenshot, Func<Task>? prepare = null)
                {
                    if (prepare is not null)
                    {
                        await prepare();
                    }

                    var window = new DialogWindow(dialog);
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    views.Add(window.GetVisualDescendants().OfType<TView>().Any());
                    paths.Add(HeadlessApp.SaveScreenshot(window, screenshot));
                    window.Close();
                }

                var share = new ShareUrlsViewModel(provider, files, dialogs, new NoClipboard());
                await ShowAsync<ShareUrlsView>(share, "dialog-share-urls.png", share.GenerateAsync);
                await ShowAsync<StorageClassView>(new StorageClassDialogViewModel(["STANDARD", "STANDARD_IA", "GLACIER"], "STANDARD", 2), "dialog-storage-class.png");
                await ShowAsync<EncryptionView>(new EncryptionDialogViewModel(["Nenhuma", "AES256", "aws:kms"], 2) { Algorithm = "aws:kms" }, "dialog-encryption.png");
                await ShowAsync<RestoreView>(new RestoreDialogViewModel(3), "dialog-restore.png");
                var config = new ContainerConfigurationViewModel(provider.GetFeature<IContainerConfigurationFeature>()!, Bucket);
                await ShowAsync<ContainerConfigurationView>(config, "dialog-bucket-config.png", config.LoadAsync);
                var search = new SearchViewModel(provider, Bucket, "", dialogs) { NamePattern = "*.jpg" };
                await ShowAsync<SearchView>(search, "dialog-search.png", () => search.SearchCommand.ExecuteAsync(null));
                var sync = new FolderSyncViewModel(provider, new TransferLocation(Guid.NewGuid(), Bucket, "fotos/"), dialogs) { LocalFolder = Path.GetTempPath() };
                await ShowAsync<FolderSyncView>(sync, "dialog-folder-sync.png");
                return (views, paths, Results: search.Results.Count, Urls: share.Urls.Count);
            },
            ct);

        TestContext.Current.SendDiagnosticMessage($"Screenshots: {string.Join(", ", result.paths)}");
        Assert.All(result.views, Assert.True);
        Assert.Equal(7, result.views.Count);
        Assert.Equal(2, result.Results);
        Assert.Equal(2, result.Urls);
    }

    private sealed class NoClipboard : IClipboardService
    {
        public Task SetTextAsync(string text) => Task.CompletedTask;
    }

    private sealed class NoDialogs : IDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK") => Task.FromResult(false);

        public Task<string?> PromptAsync(string title, string label, string initialValue = "") => Task.FromResult<string?>(null);

        public Task<bool> EditAccountAsync(AccountEditorViewModel editor) => Task.FromResult(false);

        public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;

        public Task<bool> ShowDialogAsync(DialogViewModel dialog) => Task.FromResult(false);

        public Task<IReadOnlyList<string>> PickFilesAsync(string title) => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);

        public Task<string?> PickSaveFileAsync(string title, string suggestedName) => Task.FromResult<string?>(null);
    }
}
