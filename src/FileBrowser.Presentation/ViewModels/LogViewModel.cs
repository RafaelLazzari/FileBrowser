using System.Collections.ObjectModel;

namespace FileBrowser.Presentation.ViewModels;

public enum LogLevel
{
    Info,
    Error,
}

public sealed record LogEntry(DateTimeOffset Time, LogLevel Level, string Message)
{
    public string TimeText => Time.ToLocalTime().ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.CurrentCulture);

    public string LevelText => Level == LogLevel.Error ? "Erro" : "Info";
}

/// <summary>Aba "Log". Na Fase 1 passa a ser alimentada pelo pipeline de logging (Serilog).</summary>
public sealed class LogViewModel
{
    private const int MaxEntries = 5_000;

    public ObservableCollection<LogEntry> Entries { get; } = [];

    public void Info(string message) => Add(LogLevel.Info, message);

    public void Error(string message) => Add(LogLevel.Error, message);

    private void Add(LogLevel level, string message)
    {
        Entries.Insert(0, new LogEntry(DateTimeOffset.Now, level, message));
        if (Entries.Count > MaxEntries)
        {
            Entries.RemoveAt(Entries.Count - 1);
        }
    }
}
