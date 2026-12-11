using Avalonia.Controls;
using FileBrowser.Presentation.ViewModels;

namespace FileBrowser.App.Views.Dialogs;

public sealed partial class IncompleteUploadsView : UserControl
{
    public IncompleteUploadsView() => InitializeComponent();

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        (DataContext as IncompleteUploadsViewModel)?.SetSelection(Grid.SelectedItems.OfType<IncompleteUploadRow>());
}
