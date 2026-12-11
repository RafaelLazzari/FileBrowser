using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FileBrowser.App.Views;
using FileBrowser.Presentation;
using FileBrowser.Presentation.ViewModels;

namespace FileBrowser.App.Services;

public sealed class AvaloniaDialogService(Func<Window?> owner) : IDialogService
{
    public async Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK")
    {
        var dialog = new MessageDialog(title, message, confirmText, showCancel: true);
        return await ShowAsync<bool>(dialog);
    }

    public async Task<string?> PromptAsync(string title, string label, string initialValue = "")
    {
        var dialog = new PromptDialog(title, label, initialValue);
        return await ShowAsync<string?>(dialog);
    }

    public async Task<bool> EditAccountAsync(AccountEditorViewModel editor)
    {
        var dialog = new AccountDialog { DataContext = editor };
        return await ShowAsync<bool>(dialog);
    }

    public Task ShowErrorAsync(string title, string message) =>
        ShowAsync<bool>(new MessageDialog(title, message, "OK", showCancel: false));

    public Task<bool> ShowDialogAsync(DialogViewModel dialog) => ShowAsync<bool>(new DialogWindow(dialog));

    public async Task<IReadOnlyList<string>> PickFilesAsync(string title)
    {
        if (StorageOf() is not { } storage)
        {
            return [];
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = true });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        if (StorageOf() is not { } storage)
        {
            return null;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickSaveFileAsync(string title, string suggestedName)
    {
        if (StorageOf() is not { } storage)
        {
            return null;
        }

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions { Title = title, SuggestedFileName = suggestedName, ShowOverwritePrompt = true });
        return file?.TryGetLocalPath();
    }

    private IStorageProvider? StorageOf() => owner() is { } window ? TopLevel.GetTopLevel(window)?.StorageProvider : null;

    private Task<T> ShowAsync<T>(Window dialog) =>
        owner() is { } window ? dialog.ShowDialog<T>(window) : Task.FromResult(default(T)!);
}

/// <summary>Despacha para a thread de UI do Avalonia.</summary>
public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public void Post(Action action) => Dispatcher.UIThread.Post(action, DispatcherPriority.Background);
}

public sealed class AvaloniaClipboardService(Func<Window?> owner) : IClipboardService
{
    public async Task SetTextAsync(string text)
    {
        if (owner() is { } window && TopLevel.GetTopLevel(window)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }
}

/// <summary>Mensagem simples com OK (e opcionalmente Cancelar). Devolve true se confirmado.</summary>
internal sealed class MessageDialog : Window
{
    public MessageDialog(string title, string message, string confirmText, bool showCancel)
    {
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var confirm = new Button { Content = confirmText, IsDefault = true, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        confirm.Click += (_, _) => Close(true);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(confirm);
        if (showCancel)
        {
            var cancel = new Button { Content = "Cancelar", IsCancel = true, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
            cancel.Click += (_, _) => Close(false);
            buttons.Children.Add(cancel);
        }

        Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(20),
            Spacing = 16,
            Children =
            {
                new SelectableTextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                buttons,
            },
        };
    }
}

/// <summary>Pede um texto. Devolve null se cancelado.</summary>
internal sealed class PromptDialog : Window
{
    public PromptDialog(string title, string label, string initialValue)
    {
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var input = new TextBox { Text = initialValue };
        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => Close(input.Text ?? string.Empty);
        var cancel = new Button { Content = "Cancelar", IsCancel = true, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => Close(null);

        Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(20),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = label, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                input,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Avalonia.Thickness(0, 6, 0, 0), Children = { ok, cancel } },
            },
        };

        Opened += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };
    }
}
