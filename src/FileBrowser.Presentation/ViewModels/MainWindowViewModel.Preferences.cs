using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileBrowser.Presentation.Localization;

namespace FileBrowser.Presentation.ViewModels;

public enum AppTheme
{
    System,
    Light,
    Dark,
}

/// <summary>Preferências de aparência e o menu Ajuda.</summary>
public sealed partial class MainWindowViewModel
{
    public const string ThemeKey = "ui.theme";
    public const string LanguageKey = "ui.language";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSystemTheme), nameof(IsLightTheme), nameof(IsDarkTheme))]
    public partial AppTheme Theme { get; set; }

    public bool IsSystemTheme => Theme == AppTheme.System;

    public bool IsLightTheme => Theme == AppTheme.Light;

    public bool IsDarkTheme => Theme == AppTheme.Dark;

    public static bool IsPortuguese => Localizer.Language == Localizer.Portuguese;

    public static bool IsEnglish => Localizer.Language == Localizer.English;

    /// <summary>Atualização automática; null quando o app não oferece (testes, execução pelo código-fonte).</summary>
    public IUpdateService? Updates { get; init; }

    private async Task LoadPreferencesAsync()
    {
        try
        {
            Theme = await _settings.GetAsync<AppTheme?>(ThemeKey) ?? AppTheme.System;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        {
            Theme = AppTheme.System;
        }
    }

    [RelayCommand]
    private async Task SetThemeAsync(string? name)
    {
        if (Enum.TryParse<AppTheme>(name, ignoreCase: true, out var theme))
        {
            Theme = theme;
            await _settings.SetAsync(ThemeKey, theme);
        }
    }

    [RelayCommand]
    private async Task SetLanguageAsync(string? code)
    {
        code = code == Localizer.English ? Localizer.English : Localizer.Portuguese;
        await _settings.SetAsync(LanguageKey, code);
        if (code != Localizer.Language)
        {
            var message = code == Localizer.English
                ? "The language will change the next time FileBrowser starts."
                : "O idioma será trocado na próxima vez que o FileBrowser for aberto.";
            await _dialogs.ShowDialogAsync(new MessageViewModel(code == Localizer.English ? "Language" : "Idioma", message));
        }
    }

    [RelayCommand]
    private Task<bool> ShortcutsAsync() => _dialogs.ShowDialogAsync(new ShortcutsViewModel());

    [RelayCommand]
    private Task<bool> AboutAsync()
    {
        var version = Updates?.CurrentVersion ?? typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3) ?? "?";
        return _dialogs.ShowDialogAsync(new MessageViewModel(
            Localizer.T("Sobre o FileBrowser"),
            $"FileBrowser {version}\n\nNavegador de armazenamento em nuvem para Amazon S3, S3 compatíveis e Azure Blob Storage.\n\n.NET {Environment.Version} · {System.Runtime.InteropServices.RuntimeInformation.OSDescription}"));
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        if (Updates is null)
        {
            await _dialogs.ShowDialogAsync(new MessageViewModel("Atualizações", "Esta execução do FileBrowser não foi instalada pelo instalador: atualize pelo código-fonte."));
            return;
        }

        IsWorking = true;
        try
        {
            if (await Updates.FindUpdateAsync() is not { } version)
            {
                await _dialogs.ShowDialogAsync(new MessageViewModel("Atualizações", $"O FileBrowser {Updates.CurrentVersion} já é a versão mais recente."));
                return;
            }

            if (await _dialogs.ConfirmAsync("Atualizações", $"A versão {version} está disponível (atual: {Updates.CurrentVersion}).\n\nBaixar e reiniciar agora? Transferências em andamento continuam depois.", "Atualizar"))
            {
                Log.Info($"Baixando a versão {version}…");
                await Updates.DownloadAndRestartAsync();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException)
        {
            await _dialogs.ShowErrorAsync("Atualizações", ex.Message);
        }
        finally
        {
            IsWorking = false;
        }
    }
}
