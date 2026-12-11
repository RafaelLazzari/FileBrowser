using Avalonia.Controls;
using Avalonia.Interactivity;
using FileBrowser.Presentation.ViewModels;

namespace FileBrowser.App.Views;

public sealed partial class AccountDialog : Window
{
    public AccountDialog()
    {
        InitializeComponent();
        Opened += (_, _) => NameBox.Focus();
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AccountEditorViewModel editor || sender is not Button save)
        {
            return;
        }

        ErrorText.IsVisible = false;
        save.IsEnabled = false;
        try
        {
            // Inclui a verificação dos buckets informados: bucket inexistente não é salvo.
            if (await editor.ValidateForSaveAsync() is { } error)
            {
                ErrorText.Text = error;
                ErrorText.IsVisible = true;
                return;
            }
        }
#pragma warning disable CA1031 // handler de UI: qualquer falha vira mensagem no diálogo, não encerra o app
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ErrorText.Text = ex.Message;
            ErrorText.IsVisible = true;
            return;
        }
        finally
        {
            save.IsEnabled = true;
        }

        Close(true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
}
