using System.Collections.Concurrent;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileBrowser.Core.Transfers;

namespace FileBrowser.Presentation.ViewModels;

/// <summary>Uma linha da aba Tarefas.</summary>
public sealed partial class TransferItemViewModel : ObservableObject
{
    private long _lastBytes;
    private long _lastTimestamp;

    public TransferItemViewModel(TransferJob job)
    {
        Job = job;
        _lastBytes = job.BytesDone;
        _lastTimestamp = Stopwatch.GetTimestamp();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(ProgressPercent), nameof(ProgressText), nameof(Error), nameof(SizeText), nameof(IsActive), nameof(CanPause), nameof(CanResume), nameof(CanRetry), nameof(CanCancel))]
    public partial TransferJob Job { get; private set; }

    /// <summary>Bytes por segundo (média suavizada) enquanto executa.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressText))]
    public partial double Speed { get; private set; }

    public Guid Id => Job.Id;

    public string Name => Job.Name;

    public string KindText => Job.Kind switch
    {
        TransferKind.Upload => "↑ Upload",
        TransferKind.Download => "↓ Download",
        TransferKind.Move => "⇄ Mover",
        _ => "⇉ Copiar",
    };

    public string SourceText => Job.SourceText;

    public string TargetText => Job.TargetText;

    public string SizeText => Format.Bytes(Job.Size);

    public double ProgressPercent => Job.Progress * 100;

    public string ProgressText => Job.State == TransferState.Running && Speed > 0
        ? $"{ProgressPercent:0}% · {Format.Bytes((long)Speed)}/s"
        : $"{ProgressPercent:0}%";

    public string StateText => Job.State switch
    {
        TransferState.Queued => "Na fila",
        TransferState.Running => Job.Error is null ? "Executando" : "Tentando de novo",
        TransferState.Paused => "Pausada",
        TransferState.Completed => "Concluída",
        TransferState.Skipped => "Ignorada (já existe)",
        TransferState.Failed => "Falhou",
        _ => "Cancelada",
    };

    public string? Error => Job.Error;

    public bool IsActive => Job.State is TransferState.Running or TransferState.Queued;

    public bool CanPause => IsActive;

    public bool CanResume => Job.State == TransferState.Paused;

    public bool CanRetry => Job.State is TransferState.Failed or TransferState.Canceled;

    public bool CanCancel => Job.State is TransferState.Running or TransferState.Queued or TransferState.Paused or TransferState.Failed;

    internal void Update(TransferJob job)
    {
        var now = Stopwatch.GetTimestamp();
        var seconds = Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds;
        if (job.State == TransferState.Running && seconds >= 0.2)
        {
            var instant = Math.Max(0, job.BytesDone - _lastBytes) / seconds;
            Speed = Speed <= 0 ? instant : (Speed * 0.7) + (instant * 0.3);
            _lastBytes = job.BytesDone;
            _lastTimestamp = now;
        }
        else if (job.State != TransferState.Running)
        {
            Speed = 0;
            _lastBytes = job.BytesDone;
            _lastTimestamp = now;
        }

        Job = job;
    }
}

/// <summary>
/// Aba Tarefas: espelha a fila do <see cref="TransferEngine"/>. Os eventos do motor são acumulados e aplicados em
/// lote na thread de UI (milhares de jobs não viram milhares de despachos).
/// </summary>
public sealed partial class TransfersViewModel : ObservableObject, IDisposable
{
    private readonly TransferEngine _engine;
    private readonly IUiDispatcher _ui;
    private readonly ConcurrentDictionary<Guid, TransferJob?> _pending = new();
    private readonly Dictionary<Guid, TransferItemViewModel> _byId = [];
    private List<TransferItemViewModel> _selected = [];
    private int _scheduled;

    public TransfersViewModel(TransferEngine engine, IUiDispatcher ui)
    {
        _engine = engine;
        _ui = ui;
        _engine.JobUpdated += OnJobUpdated;
        _engine.JobRemoved += OnJobRemoved;
        foreach (var job in engine.Jobs)
        {
            _pending[job.Id] = job;
        }

        Apply();
    }

    /// <summary>Um job terminou com sucesso (na thread de UI) — usado para atualizar a árvore.</summary>
    public event EventHandler<TransferJob>? JobCompleted;

    public TransferEngine Engine => _engine;

    public RangeObservableCollection<TransferItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial string Summary { get; private set; } = "Nenhuma transferência.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    public partial int ActiveCount { get; private set; }

    public bool IsBusy => ActiveCount > 0;

    [ObservableProperty]
    public partial string HeaderText { get; private set; } = Localization.Localizer.T("Tarefas");

    public void SetSelection(IEnumerable<TransferItemViewModel> items)
    {
        _selected = items.ToList();
        NotifySelectionCommands();
    }

    [RelayCommand(CanExecute = nameof(AnyCanPause))]
    private void Pause() => ForSelected(i => i.CanPause, _engine.Pause);

    [RelayCommand(CanExecute = nameof(AnyCanResume))]
    private void Resume() => ForSelected(i => i.CanResume, _engine.Resume);

    [RelayCommand(CanExecute = nameof(AnyCanRetry))]
    private void Retry() => ForSelected(i => i.CanRetry, _engine.Retry);

    [RelayCommand(CanExecute = nameof(AnyCanCancel))]
    private void Cancel() => ForSelected(i => i.CanCancel, _engine.Cancel);

    [RelayCommand]
    private void PauseAll() => _engine.PauseAll();

    [RelayCommand]
    private void ResumeAll() => _engine.ResumeAll();

    [RelayCommand]
    private void RetryFailed() => _engine.RetryFailed();

    [RelayCommand]
    private void ClearFinished() => _engine.RemoveFinished();

    private bool AnyCanPause() => _selected.Any(i => i.CanPause);

    private bool AnyCanResume() => _selected.Any(i => i.CanResume);

    private bool AnyCanRetry() => _selected.Any(i => i.CanRetry);

    private bool AnyCanCancel() => _selected.Any(i => i.CanCancel);

    private void ForSelected(Func<TransferItemViewModel, bool> filter, Action<Guid> action)
    {
        foreach (var item in _selected.Where(filter).ToList())
        {
            action(item.Id);
        }
    }

    private void NotifySelectionCommands()
    {
        PauseCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
        RetryCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private void OnJobUpdated(object? sender, TransferJob job)
    {
        _pending[job.Id] = job;
        Schedule();
    }

    private void OnJobRemoved(object? sender, Guid id)
    {
        _pending[id] = null;
        Schedule();
    }

    private void Schedule()
    {
        if (Interlocked.Exchange(ref _scheduled, 1) == 0)
        {
            _ui.Post(Apply);
        }
    }

    private void Apply()
    {
        Interlocked.Exchange(ref _scheduled, 0);
        var added = new List<TransferItemViewModel>();
        var removed = new List<TransferItemViewModel>();
        var completed = new List<TransferJob>();
        foreach (var id in _pending.Keys.ToList())
        {
            if (!_pending.TryRemove(id, out var job))
            {
                continue;
            }

            if (job is null)
            {
                if (_byId.Remove(id, out var gone))
                {
                    removed.Add(gone);
                }
            }
            else if (_byId.TryGetValue(id, out var item))
            {
                if (item.Job.State != TransferState.Completed && job.State == TransferState.Completed)
                {
                    completed.Add(job);
                }

                item.Update(job);
            }
            else
            {
                var created = new TransferItemViewModel(job);
                _byId[id] = created;
                added.Add(created);
            }
        }

        if (removed.Count > 0)
        {
            var keep = Items.Where(i => _byId.ContainsKey(i.Id)).ToList();
            Items.ReplaceAll(keep);
        }

        if (added.Count > 0)
        {
            Items.InsertRange(Items.Count, added.OrderBy(i => i.Job.CreatedAt).ToList());
        }

        UpdateSummary();
        NotifySelectionCommands();
        foreach (var job in completed)
        {
            JobCompleted?.Invoke(this, job);
        }
    }

    private void UpdateSummary()
    {
        int running = 0, queued = 0, paused = 0, failed = 0, done = 0;
        double speed = 0;
        long remaining = 0;
        foreach (var item in _byId.Values)
        {
            switch (item.Job.State)
            {
                case TransferState.Running:
                    running++;
                    speed += item.Speed;
                    remaining += Math.Max(0, item.Job.Size - item.Job.BytesDone);
                    break;
                case TransferState.Queued:
                    queued++;
                    remaining += item.Job.Size;
                    break;
                case TransferState.Paused:
                    paused++;
                    break;
                case TransferState.Failed:
                    failed++;
                    break;
                case TransferState.Completed or TransferState.Skipped:
                    done++;
                    break;
            }
        }

        ActiveCount = running + queued;
        var title = Localization.Localizer.T("Tarefas");
        HeaderText = ActiveCount > 0 ? $"{title} ({ActiveCount})" : failed > 0 ? $"{title} (⚠ {failed})" : title;
        if (_byId.Count == 0)
        {
            Summary = "Nenhuma transferência.";
            return;
        }

        var parts = new List<string>();
        if (running > 0)
        {
            parts.Add($"{running} executando · {Format.Bytes((long)speed)}/s");
        }

        if (queued > 0)
        {
            parts.Add($"{Format.Count(queued)} na fila");
        }

        if (remaining > 0)
        {
            parts.Add($"{Format.Bytes(remaining)} restantes");
        }

        if (paused > 0)
        {
            parts.Add($"{paused} pausadas");
        }

        if (failed > 0)
        {
            parts.Add($"{failed} com falha");
        }

        parts.Add($"{Format.Count(done)} concluídas");
        Summary = string.Join(" · ", parts);
    }

    public void Dispose()
    {
        _engine.JobUpdated -= OnJobUpdated;
        _engine.JobRemoved -= OnJobRemoved;
    }
}
