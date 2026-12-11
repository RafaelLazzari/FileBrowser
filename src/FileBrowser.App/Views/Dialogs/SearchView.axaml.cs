using Avalonia.Controls;
using Avalonia.Input;
using FileBrowser.Presentation.ViewModels;

namespace FileBrowser.App.Views.Dialogs;

public sealed partial class SearchView : UserControl
{
    public SearchView() => InitializeComponent();

    private void OnResultDoubleTapped(object? sender, TappedEventArgs e) =>
        (DataContext as SearchViewModel)?.GoToItemCommand.Execute(null);
}
