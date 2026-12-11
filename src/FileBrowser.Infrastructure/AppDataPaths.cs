namespace FileBrowser.Infrastructure;

/// <summary>Onde o app guarda seus dados locais (contas, fila de tarefas, cache...).</summary>
public sealed class AppDataPaths(string root)
{
    public string Root { get; } = root;

    public string DatabasePath => Path.Combine(Root, "filebrowser.db");

    /// <summary>%LOCALAPPDATA%\FileBrowser no Windows; ~/.local/share/FileBrowser no Linux; ~/Library/Application Support no macOS.</summary>
    /// <summary>
    /// %LOCALAPPDATA%\FileBrowser. Não pode ser a pasta de instalação do Velopack (%LOCALAPPDATA%\FileBrowserApp), que é
    /// apagada ao desinstalar.
    /// </summary>
    public static AppDataPaths Default() =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileBrowser"));

    public void EnsureCreated() => Directory.CreateDirectory(Root);
}
