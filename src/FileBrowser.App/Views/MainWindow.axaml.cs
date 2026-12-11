using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using FileBrowser.Presentation.ViewModels;

namespace FileBrowser.App.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        ItemsGrid.AddHandler(DragDrop.DragOverEvent, OnGridDragOver);
        ItemsGrid.AddHandler(DragDrop.DropEvent, OnGridDrop);
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    private void OnExitClick(object? sender, RoutedEventArgs e) => Close();

    private void OnBreadcrumbClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string prefix })
        {
            ViewModel?.Explorer.NavigateCommand.Execute(prefix);
        }
    }

    private void OnExpanderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TreeRowViewModel row })
        {
            ViewModel?.Explorer.ToggleExpandCommand.Execute(row);
            e.Handled = true;
        }
    }

    private void OnLoadMoreClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TreeRowViewModel row })
        {
            ViewModel?.Explorer.OpenCommand.Execute(row);
            e.Handled = true;
        }
    }

    private void OnGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control { DataContext: TreeRowViewModel row })
        {
            ViewModel?.Explorer.OpenCommand.Execute(row);
        }
    }

    private void OnGridSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        ViewModel?.Explorer.SetSelection(ItemsGrid.SelectedItems.OfType<TreeRowViewModel>());

    /// <summary>A ordenação é feita pelo ViewModel por nível da árvore; a ordenação nativa do DataGrid quebraria a hierarquia.</summary>
    private void OnGridSorting(object? sender, DataGridColumnEventArgs e)
    {
        e.Handled = true;
        if (Enum.TryParse<SortColumn>(e.Column.SortMemberPath, out var column))
        {
            ViewModel?.Explorer.SortBy(column);
        }
    }

    /// <summary>Teclado estilo Explorer: → expande, ← recolhe (ou vai ao pai), Enter abre, Backspace sobe, F2 renomeia, Delete exclui.</summary>
    private void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        var explorer = ViewModel?.Explorer;
        if (explorer is null)
        {
            return;
        }

        var row = explorer.SelectedRow;
        switch (e.Key)
        {
            case Key.Right when row is { IsFolder: true, IsExpanded: false }:
                explorer.ToggleExpandCommand.Execute(row);
                e.Handled = true;
                break;
            case Key.Left when row is { IsExpanded: true }:
                explorer.Collapse(row);
                e.Handled = true;
                break;
            case Key.Left when row?.Parent is { Depth: >= 0 } parent:
                explorer.SelectedRow = parent;
                ItemsGrid.ScrollIntoView(parent, null);
                e.Handled = true;
                break;
            case Key.Enter when row is not null:
                explorer.OpenCommand.Execute(row);
                e.Handled = true;
                break;
            case Key.Back:
                explorer.UpCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F2:
                explorer.RenameCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Delete:
                explorer.DeleteCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.C when e.KeyModifiers == KeyModifiers.Control:
                ViewModel!.CopyItemsCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.X when e.KeyModifiers == KeyModifiers.Control:
                ViewModel!.CutItemsCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.V when e.KeyModifiers == KeyModifiers.Control:
                ViewModel!.PasteCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnVersionsSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        ViewModel?.Versions.SetSelection(VersionsGrid.SelectedItems.OfType<VersionRow>());

    private void OnPreviewModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            viewModel.Preview.Mode = (PreviewMode)Math.Max(0, PreviewModeBox.SelectedIndex);
        }
    }

    /// <summary>Colunas do CSV variam por arquivo: o DataGrid é montado aqui.</summary>
    private void OnPreviewPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PreviewViewModel.CsvRows) || sender is not PreviewViewModel preview)
        {
            return;
        }

        CsvGrid.Columns.Clear();
        CsvGrid.ItemsSource = null;
        if (preview.CsvHeader is not { } header || preview.CsvRows is not { } rows)
        {
            return;
        }

        var columns = Math.Max(header.Count, rows.Count == 0 ? 0 : rows.Max(r => r.Count));
        for (var i = 0; i < columns; i++)
        {
            var name = i < header.Count && !string.IsNullOrWhiteSpace(header[i]) ? header[i] : $"Coluna {i + 1}";
            CsvGrid.Columns.Add(new DataGridTextColumn
            {
                Header = name,
                Binding = new Avalonia.Data.Binding($"[{i}]"),
                Width = new DataGridLength(1, DataGridLengthUnitType.Auto),
                MaxWidth = 400,
            });
        }

        // Linhas curtas ganham células vazias para o índice não falhar.
        CsvGrid.ItemsSource = rows.Select(r => r.Count >= columns ? r : r.Concat(Enumerable.Repeat(string.Empty, columns - r.Count)).ToList()).ToList();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (ViewModel is { } viewModel)
        {
            viewModel.Preview.PropertyChanged -= OnPreviewPropertyChanged;
            viewModel.Preview.PropertyChanged += OnPreviewPropertyChanged;
        }
    }

    private void OnTransfersSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        ViewModel?.Transfers.SetSelection(TransfersGrid.SelectedItems.OfType<TransferItemViewModel>());

    // ------------------------------------------------------------------ arrastar e soltar (do sistema para o bucket)

    private void OnGridDragOver(object? sender, DragEventArgs e)
    {
        var canDrop = ViewModel?.UploadFilesCommand.CanExecute(null) == true && e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>Soltar sobre uma pasta envia para ela; em outro ponto, para a pasta atual.</summary>
    private async void OnGridDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (ViewModel is not { } viewModel || e.DataTransfer.TryGetFiles() is not { } items)
        {
            return;
        }

        var paths = items.Select(i => i.TryGetLocalPath()).OfType<string>().ToList();
        var folder = (e.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext as TreeRowViewModel;
        var prefix = folder is { IsFolder: true } ? folder.Item.Key : null;
        try
        {
            await viewModel.UploadPathsAsync(paths, prefix);
        }
#pragma warning disable CA1031 // handler de UI assíncrono: a falha vai para o log em vez de derrubar o app
        catch (Exception ex)
#pragma warning restore CA1031
        {
            viewModel.Log.Error($"Enviar: {ex.Message}");
        }
    }
}
