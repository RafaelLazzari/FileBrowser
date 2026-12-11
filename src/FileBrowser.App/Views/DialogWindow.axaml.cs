using Avalonia.Controls;
using Avalonia.Interactivity;
using FileBrowser.Presentation;

namespace FileBrowser.App.Views;

/// <summary>
/// Janela de diálogo genérica: o conteúdo vem do DataTemplate do ViewModel (App.axaml). OK valida com
/// <see cref="DialogViewModel.ValidateAsync"/> antes de fechar.
/// </summary>
public sealed partial class DialogWindow : Window
{
    public DialogWindow() => InitializeComponent();

    public DialogWindow(DialogViewModel dialog)
        : this()
    {
        DataContext = dialog;
        if (dialog.ConfirmText is null)
        {
            ConfirmButton.IsVisible = false;
            CancelButton.Content = "Fechar";
            CancelButton.IsDefault = true;
        }
    }

    private async void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DialogViewModel dialog)
        {
            return;
        }

        ConfirmButton.IsEnabled = false;
        ErrorText.IsVisible = false;
        try
        {
            if (await dialog.ValidateAsync() is { } error)
            {
                ErrorText.Text = error;
                ErrorText.IsVisible = true;
                return;
            }
        }
#pragma warning disable CA1031 // handler de UI: a falha vira mensagem no diálogo
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ErrorText.Text = ex.Message;
            ErrorText.IsVisible = true;
            return;
        }
        finally
        {
            ConfirmButton.IsEnabled = true;
        }

        Close(true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
}
