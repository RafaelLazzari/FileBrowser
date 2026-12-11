using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FileBrowser.App.Views;
using FileBrowser.App.Views.Dialogs;
using FileBrowser.Presentation.Localization;
using FileBrowser.Presentation.ViewModels;
using FileBrowser.Providers.InMemory;

namespace FileBrowser.App.Tests;

/// <summary>Fase 5: tema escuro, interface em inglês, ajuda de atalhos e nomes acessíveis.</summary>
public class AppearanceUiTests
{
    [Fact(Timeout = 60_000)]
    public async Task Janela_em_ingles_e_tema_escuro()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await HeadlessApp.Session.Dispatch(
            async () =>
            {
                // O idioma é lido ao carregar o XAML: troca e volta sem ceder a thread (outros testes usam pt-BR).
                MainWindow window;
                MainWindowViewModel viewModel;
                Localizer.SetLanguage(Localizer.English);
                try
                {
                    (window, viewModel) = HeadlessApp.CreateMainWindow();
                }
                finally
                {
                    Localizer.SetLanguage(Localizer.Portuguese);
                }

                window.RequestedThemeVariant = ThemeVariant.Dark;
                window.Show();
                await viewModel.AddAccountAsync("Demo", DemoData.CreateProvider(largeFolderFiles: 20));
                var container = viewModel.Accounts[0].Containers.Single(c => c.Name == DemoData.HierarchyContainer);
                viewModel.SelectedNavigationItem = container;
                await viewModel.Explorer.OpenContainerAsync(container.Account.Provider, container.Name, container.Account.Id);
                viewModel.SelectedDetailTab = MainWindowViewModel.TabProperties;
                Dispatcher.UIThread.RunJobs();
                var path = HeadlessApp.SaveScreenshot(window, "main-dark-english.png");

                var menus = window.GetVisualDescendants().OfType<Menu>().Single().Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
                var tabs = window.GetVisualDescendants().OfType<TabItem>().Select(t => t.Header?.ToString()).ToList();
                var unnamedIconButtons = window.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Content is string { Length: <= 2 } && string.IsNullOrEmpty(Avalonia.Automation.AutomationProperties.GetName(b)))
                    .Select(b => b.Content as string)
                    .ToList();

                // O tema escolhido no menu vale para o app inteiro.
                var before = Application.Current!.RequestedThemeVariant;
                viewModel.Theme = AppTheme.Dark;
                var applied = Application.Current.RequestedThemeVariant;
                Application.Current.RequestedThemeVariant = before;

                window.Close();
                return (menus, tabs, unnamedIconButtons, applied, path);
            },
            ct);

        TestContext.Current.SendDiagnosticMessage($"Screenshot: {result.path}");
        Assert.Equal(["_Accounts", "_Buckets", "_Files", "_Tools", "_Help"], result.menus);
        Assert.Contains("Properties", result.tabs);
        Assert.Contains("Versions", result.tabs);
        Assert.Empty(result.unnamedIconButtons);
        Assert.Equal(ThemeVariant.Dark, result.applied);
    }

    [Fact(Timeout = 60_000)]
    public async Task Editor_de_conta_Azure_mostra_so_os_campos_do_tipo()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await HeadlessApp.Session.Dispatch(
            () =>
            {
                var editor = new AccountEditorViewModel(new Core.Abstractions.StorageProviderRegistry([]))
                {
                    Name = "Armazenamento de produção",
                    AzureAccountName = "minhaconta",
                };
                editor.SelectedType = AccountEditorViewModel.AccountTypes.Single(t => t.Azure == Providers.Azure.AzureAuthMode.SharedKey);
                var dialog = new AccountDialog { DataContext = editor };
                dialog.Show();
                Dispatcher.UIThread.RunJobs();
                var labels = dialog.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
                var path = HeadlessApp.SaveScreenshot(dialog, "account-azure.png");
                dialog.Close();
                return Task.FromResult((labels, path));
            },
            ct);

        Assert.Contains("Nome da conta de armazenamento", result.labels);
        Assert.Contains("Chave de acesso", result.labels);
        Assert.DoesNotContain("Região", result.labels);
        Assert.DoesNotContain("Access Key ID", result.labels);
    }

    [Fact(Timeout = 60_000)]
    public async Task Ajuda_de_atalhos_lista_os_atalhos_da_janela()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await HeadlessApp.Session.Dispatch(
            () =>
            {
                var (main, _) = HeadlessApp.CreateMainWindow();
                var gestures = main.KeyBindings.Select(k => k.Gesture.ToString()).ToList();
                var shortcuts = new ShortcutsViewModel();
                var window = new DialogWindow(shortcuts);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var hasView = window.GetVisualDescendants().OfType<ShortcutsView>().Any();
                var path = HeadlessApp.SaveScreenshot(window, "dialog-shortcuts.png");
                window.Close();
                return Task.FromResult((gestures, Listed: shortcuts.Shortcuts.Select(s => s.Keys).ToList(), hasView, path));
            },
            ct);

        Assert.True(result.hasView);
        // Todo atalho global da janela aparece na ajuda.
        Assert.All(result.gestures, g => Assert.Contains(result.Listed, k => k.Contains(g, StringComparison.Ordinal)));
    }
}
