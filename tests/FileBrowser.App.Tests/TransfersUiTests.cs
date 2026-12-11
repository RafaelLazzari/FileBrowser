using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FileBrowser.App.Views;
using FileBrowser.App.Views.Dialogs;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Transfers;
using FileBrowser.Presentation.ViewModels;
using FileBrowser.Providers.InMemory;

namespace FileBrowser.App.Tests;

public class TransfersUiTests
{
    [Fact(Timeout = 60_000)]
    public async Task Aba_Tarefas_mostra_a_fila_com_progresso_e_estados()
    {
        var ct = TestContext.Current.CancellationToken;
        var localDir = Path.Combine(Path.GetTempPath(), "filebrowser-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(localDir);

        var result = await HeadlessApp.Session.Dispatch(
            async () =>
            {
                var (window, viewModel) = HeadlessApp.CreateMainWindow();
                window.Show();
                var provider = DemoData.CreateProvider(largeFolderFiles: 10);
                await viewModel.InitializeAsync(() => viewModel.AddAccountAsync("Demonstração (em memória)", provider));
                var engine = viewModel.Transfers.Engine;
                engine.Options = engine.Options with { PartSize = 256 * 1024, MaxConcurrentJobs = 2 };

                var account = viewModel.Accounts[0];
                var container = account.Containers.Single(c => c.Name == DemoData.HierarchyContainer);
                viewModel.SelectedNavigationItem = container;
                await viewModel.Explorer.OpenContainerAsync(account.Provider, container.Name, account.Id);

                // Um arquivo grande fica "preso" na 3ª parte para aparecer em andamento no screenshot.
                using var gate = new ManualResetEventSlim();
                provider.OnUploadPart = (item, part) =>
                {
                    if (item.Key.EndsWith("video.mp4", StringComparison.Ordinal) && part >= 3)
                    {
                        gate.Wait(TimeSpan.FromSeconds(20));
                    }
                };

                var files = new List<string>();
                foreach (var (name, size) in new[] { ("video.mp4", 1_200_000), ("relatorio.pdf", 40_000), ("planilha.xlsx", 12_000), ("foto.jpg", 300_000) })
                {
                    var path = Path.Combine(localDir, name);
                    await File.WriteAllBytesAsync(path, new byte[size], ct);
                    files.Add(path);
                }

                var target = new TransferLocation(account.Id, container.Name, "uploads/");
                var plan = await TransferPlanner.PlanUploadAsync(files, target, provider, TransferFilter.None, ConflictPolicy.Overwrite, ct);
                engine.Enqueue(plan.Jobs);
                // Um job cujo arquivo local sumiu depois de enfileirado: deve falhar sem novas tentativas.
                engine.Enqueue([plan.Jobs[0] with { Id = Guid.NewGuid(), LocalPath = Path.Combine(localDir, "removido.bin"), Size = 10 }]);

                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (DateTime.UtcNow < deadline && !(engine.Jobs.Count(j => j.State is TransferState.Completed or TransferState.Failed) >= 4 && engine.Jobs.Any(j => j.State == TransferState.Running && j.BytesDone > 0)))
                {
                    await Task.Delay(50, ct);
                    Dispatcher.UIThread.RunJobs();
                }

                await Task.Delay(400, ct); // a velocidade é calculada em janelas de 200 ms
                Dispatcher.UIThread.RunJobs();
                viewModel.SelectedDetailTab = 0;
                Dispatcher.UIThread.RunJobs();
                var grid = window.FindControl<DataGrid>("TransfersGrid")!;
                var rendered = grid.GetVisualDescendants().OfType<DataGridRow>().Count();
                var path2 = HeadlessApp.SaveScreenshot(window, "transfers-tab.png");
                var states = viewModel.Transfers.Items.Select(i => i.StateText).ToList();
                var header = viewModel.Transfers.HeaderText;

                gate.Set();
                engine.PauseAll();
                await engine.WhenIdleAsync(ct);
                window.Close();
                return (States: states, Rendered: rendered, Header: header, Path: path2);
            },
            ct);

        TestContext.Current.SendDiagnosticMessage($"Screenshot: {result.Path}");
        Assert.Equal(5, result.States.Count);
        Assert.True(result.States.Contains("Executando"), string.Join(" | ", result.States));
        Assert.Contains("Falhou", result.States);
        Assert.Equal(3, result.States.Count(s => s == "Concluída"));
        Assert.Equal(5, result.Rendered);
        Assert.Equal("Tarefas (1)", result.Header);
        Assert.True(File.Exists(result.Path));
    }

    [Fact(Timeout = 60_000)]
    public async Task Dialogos_da_Fase_2_usam_o_template_do_ViewModel()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await HeadlessApp.Session.Dispatch(
            () =>
            {
                var request = new TransferRequestViewModel("Enviar — confirmar", "Enviar 1.234 arquivos (2,5 GB) para dados/fotos/", 12, ConflictPolicy.OverwriteIfDifferent)
                {
                    ExcludeFilter = "*.tmp; **/node_modules/**",
                };
                var requestWindow = new DialogWindow(request);
                requestWindow.Show();
                Dispatcher.UIThread.RunJobs();
                var requestPath = HeadlessApp.SaveScreenshot(requestWindow, "transfer-request.png");
                var hasRequestView = requestWindow.GetVisualDescendants().OfType<TransferRequestView>().Any();
                requestWindow.Close();

                var options = new DialogWindow(new OptionsViewModel(new TransferOptions()));
                options.Show();
                Dispatcher.UIThread.RunJobs();
                var optionsPath = HeadlessApp.SaveScreenshot(options, "options.png");
                var hasOptionsView = options.GetVisualDescendants().OfType<OptionsView>().Any();
                options.Close();

                var incomplete = new DialogWindow(new IncompleteUploadsViewModel(new InMemoryStorageProvider(), "dados", new NoDialogs()));
                incomplete.Show();
                Dispatcher.UIThread.RunJobs();
                var hasIncompleteView = incomplete.GetVisualDescendants().OfType<IncompleteUploadsView>().Any();
                incomplete.Close();
                return Task.FromResult((hasRequestView, hasOptionsView, hasIncompleteView, requestPath, optionsPath));
            },
            ct);

        Assert.True(result.hasRequestView);
        Assert.True(result.hasOptionsView);
        Assert.True(result.hasIncompleteView);
        Assert.True(File.Exists(result.requestPath));
        Assert.True(File.Exists(result.optionsPath));
    }

    private sealed class NoDialogs : Presentation.IDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK") => Task.FromResult(false);

        public Task<string?> PromptAsync(string title, string label, string initialValue = "") => Task.FromResult<string?>(null);

        public Task<bool> EditAccountAsync(AccountEditorViewModel editor) => Task.FromResult(false);

        public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;

        public Task<bool> ShowDialogAsync(Presentation.DialogViewModel dialog) => Task.FromResult(false);

        public Task<IReadOnlyList<string>> PickFilesAsync(string title) => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);

        public Task<string?> PickSaveFileAsync(string title, string suggestedName) => Task.FromResult<string?>(null);
    }
}
