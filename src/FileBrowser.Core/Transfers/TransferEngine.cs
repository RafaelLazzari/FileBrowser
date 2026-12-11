using System.Buffers;
using System.Security.Cryptography;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;

namespace FileBrowser.Core.Transfers;

/// <summary>
/// Fila de transferências. Executa até <see cref="TransferOptions.MaxConcurrentJobs"/> jobs ao mesmo tempo. Arquivos
/// grandes vão em partes paralelas, e cada parte concluída é gravada no <see cref="ITransferStore"/>: depois de pausar,
/// cair a rede ou fechar o app, a transferência continua da última parte concluída. Eventos chegam de threads de
/// fundo; a UI deve repassá-los à thread dela.
/// </summary>
public sealed class TransferEngine : IAsyncDisposable
{
    /// <summary>Sufixo do arquivo temporário do download (renomeado ao concluir).</summary>
    public const string PartialSuffix = ".fbdownload";

    private const long MaxServerSideCopy = 5L * 1024 * 1024 * 1024;

    private readonly ITransferStore _store;
    private readonly Func<Guid, IStorageProvider?> _resolve;
    private int _disposed;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, TransferJob> _jobs = [];
    private readonly List<Guid> _order = [];
    private readonly Dictionary<Guid, RunningJob> _running = [];
    private readonly HashSet<Guid> _dirty = [];
    private readonly HashSet<Guid> _deleted = [];
    private readonly SemaphoreSlim _wake = new(0);
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private TransferOptions _options;
    private Task? _loop;
    private Timer? _timer;
    private int _scanFrom;

    public TransferEngine(ITransferStore store, Func<Guid, IStorageProvider?> resolveProvider, TransferOptions? options = null)
    {
        _store = store;
        _resolve = resolveProvider;
        _options = (options ?? new TransferOptions()).Normalize();
        Limiter.BytesPerSecond = _options.BandwidthLimit;
    }

    private enum StopReason
    {
        None,
        Pause,
        Cancel,
    }

    public event EventHandler<TransferJob>? JobUpdated;

    public event EventHandler<Guid>? JobRemoved;

    public BandwidthLimiter Limiter { get; } = new();

    public TransferOptions Options
    {
        get => _options;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _options = value.Normalize();
            Limiter.BytesPerSecond = _options.BandwidthLimit;
            Wake();
        }
    }

    public IReadOnlyList<TransferJob> Jobs
    {
        get
        {
            lock (_gate)
            {
                return _order.Select(id => _jobs[id]).ToList();
            }
        }
    }

    /// <summary>Carrega a fila salva (o que estava executando volta para a fila) e começa a processar.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var saved = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        List<TransferJob> loaded;
        lock (_gate)
        {
            foreach (var job in saved.OrderBy(j => j.CreatedAt))
            {
                if (_jobs.ContainsKey(job.Id))
                {
                    continue;
                }

                _jobs[job.Id] = job.State == TransferState.Running ? job with { State = TransferState.Queued } : job;
                _order.Add(job.Id);
            }

            loaded = _order.Select(id => _jobs[id]).ToList();
        }

        loaded.ForEach(Publish);

        _timer = new Timer(_ => OnTick(), null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
        _loop = Task.Run(SchedulerLoopAsync, CancellationToken.None);
    }

    public void Enqueue(IEnumerable<TransferJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var added = new List<TransferJob>();
        lock (_gate)
        {
            foreach (var job in jobs)
            {
                var queued = job with { State = TransferState.Queued, Error = null };
                if (_jobs.TryAdd(queued.Id, queued))
                {
                    _order.Add(queued.Id);
                    _dirty.Add(queued.Id);
                    added.Add(queued);
                }
            }
        }

        added.ForEach(Publish);
        Wake();
    }

    public void Pause(Guid id)
    {
        TransferJob? changed = null;
        lock (_gate)
        {
            if (_running.TryGetValue(id, out var running))
            {
                running.Stop(StopReason.Pause);
            }
            else if (_jobs.TryGetValue(id, out var job) && job.State == TransferState.Queued)
            {
                changed = SetUnlocked(job with { State = TransferState.Paused });
            }
        }

        Publish(changed);
    }

    public void Resume(Guid id) => Requeue(id, TransferState.Paused);

    /// <summary>Tenta de novo um job que falhou, continuando das partes já concluídas.</summary>
    public void Retry(Guid id) => Requeue(id, TransferState.Failed, TransferState.Canceled);

    public void PauseAll()
    {
        foreach (var job in Jobs.Where(j => j.State is TransferState.Queued or TransferState.Running))
        {
            Pause(job.Id);
        }
    }

    public void ResumeAll()
    {
        foreach (var job in Jobs.Where(j => j.State == TransferState.Paused))
        {
            Resume(job.Id);
        }
    }

    public void RetryFailed()
    {
        foreach (var job in Jobs.Where(j => j.State == TransferState.Failed))
        {
            Retry(job.Id);
        }
    }

    /// <summary>Cancela: aborta o upload em partes no servidor e apaga o download parcial.</summary>
    public void Cancel(Guid id)
    {
        TransferJob? toClean = null;
        lock (_gate)
        {
            if (_running.TryGetValue(id, out var running))
            {
                running.Stop(StopReason.Cancel);
                return;
            }

            if (_jobs.TryGetValue(id, out var job) && job.State is TransferState.Queued or TransferState.Paused or TransferState.Failed)
            {
                toClean = job;
                SetUnlocked(Canceled(job));
            }
        }

        if (toClean is not null)
        {
            Publish(Get(id));
            _ = CleanupQuietlyAsync(toClean);
        }
    }

    /// <summary>Tira da lista os concluídos, ignorados e cancelados.</summary>
    public void RemoveFinished() => RemoveWhere(j => j.IsFinished);

    /// <summary>Tira um job da lista (cancela antes, se necessário).</summary>
    public void Remove(Guid id)
    {
        if (Get(id) is { State: TransferState.Running or TransferState.Queued or TransferState.Paused or TransferState.Failed } job)
        {
            if (job.State == TransferState.Running)
            {
                Cancel(id);
                return;
            }

            _ = CleanupQuietlyAsync(job);
        }

        RemoveWhere(j => j.Id == id);
    }

    public TransferJob? Get(Guid id)
    {
        lock (_gate)
        {
            return _jobs.GetValueOrDefault(id);
        }
    }

    /// <summary>Espera não haver nada na fila nem executando (testes e encerramento).</summary>
    public async Task WhenIdleAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            lock (_gate)
            {
                if (_running.Count == 0 && !_jobs.Values.Any(j => j.State == TransferState.Queued))
                {
                    break;
                }
            }

            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }

        await FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Grava no store as mudanças pendentes.</summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        await _flushLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<TransferJob> save;
            List<Guid> delete;
            lock (_gate)
            {
                save = _dirty.Where(_jobs.ContainsKey).Select(id => _jobs[id]).ToList();
                _dirty.Clear();
                delete = [.. _deleted];
                _deleted.Clear();
            }

            if (save.Count > 0)
            {
                await _store.SaveAsync(save, cancellationToken).ConfigureAwait(false);
            }

            if (delete.Count > 0)
            {
                await _store.DeleteAsync(delete, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _flushLock.Release();
        }
    }

    /// <summary>Encerra: o que está executando para e volta à fila (retomado no próximo início), e a fila é gravada.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _shutdown.CancelAsync().ConfigureAwait(false);
        Task[] running;
        lock (_gate)
        {
            running = _running.Values.Select(r => r.Task).Where(t => t is not null).ToArray()!;
        }

        await Task.WhenAll(running).ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(false);
        }

        if (_timer is not null)
        {
            await _timer.DisposeAsync().ConfigureAwait(false);
        }

        await FlushAsync(CancellationToken.None).ConfigureAwait(false);
        _shutdown.Dispose();
        _wake.Dispose();
        _flushLock.Dispose();
    }

    // ------------------------------------------------------------------ agendamento

    private void Wake() => _wake.Release();

    private void Requeue(Guid id, params TransferState[] from)
    {
        TransferJob? changed = null;
        lock (_gate)
        {
            if (_jobs.TryGetValue(id, out var job) && from.Contains(job.State))
            {
                changed = SetUnlocked(job with { State = TransferState.Queued, Error = null, FinishedAt = null });
                _scanFrom = 0;
            }
        }

        Publish(changed);
        Wake();
    }

    private async Task SchedulerLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            StartEligible();
            try
            {
                await _wake.WaitAsync(_shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void StartEligible()
    {
        var started = new List<RunningJob>();
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested)
            {
                return;
            }

            for (var i = _scanFrom; i < _order.Count && _running.Count < _options.MaxConcurrentJobs; i++)
            {
                var job = _jobs[_order[i]];
                if (job.State != TransferState.Queued)
                {
                    if (i == _scanFrom && job.State != TransferState.Running)
                    {
                        _scanFrom++;
                    }

                    continue;
                }

                var running = new RunningJob(_shutdown.Token);
                running.Job = SetUnlocked(job with { State = TransferState.Running, Error = null, Attempts = job.Attempts + 1 });
                _running[job.Id] = running;
                started.Add(running);
            }
        }

        foreach (var running in started)
        {
            Publish(running.Job);
            running.Task = Task.Run(() => RunAsync(running), CancellationToken.None);
        }
    }

    private async Task RunAsync(RunningJob ctx)
    {
        TransferState final;
        string? error = null;
        try
        {
            final = ctx.Job.Kind switch
            {
                TransferKind.Upload => await UploadAsync(ctx).ConfigureAwait(false),
                TransferKind.Download => await DownloadAsync(ctx).ConfigureAwait(false),
                _ => await CopyAsync(ctx).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException) when (ctx.Token.IsCancellationRequested)
        {
            final = ctx.Reason switch
            {
                StopReason.Pause => TransferState.Paused,
                StopReason.Cancel => TransferState.Canceled,
                _ => TransferState.Queued, // app fechando: retoma no próximo início
            };
        }
#pragma warning disable CA1031 // qualquer falha do job vira estado Failed com a mensagem; o motor continua
        catch (Exception ex)
#pragma warning restore CA1031
        {
            final = TransferState.Failed;
            error = Describe(ex);
        }

        if (final == TransferState.Canceled)
        {
            await CleanupQuietlyAsync(ctx.Job).ConfigureAwait(false);
        }

        TransferJob job;
        lock (_gate)
        {
            job = ctx.Job with
            {
                State = final,
                Error = error,
                BytesDone = final is TransferState.Completed ? ctx.Job.Size : ctx.Committed,
                FinishedAt = final is TransferState.Queued or TransferState.Paused ? null : DateTimeOffset.UtcNow,
            };
            job = SetUnlocked(final == TransferState.Canceled ? Canceled(job) : job);
            _running.Remove(job.Id);
            ctx.Dispose();
        }

        Publish(job);
        Wake();
    }

    // ------------------------------------------------------------------ upload

    private async Task<TransferState> UploadAsync(RunningJob ctx)
    {
        var target = ctx.Job.Target ?? throw new InvalidOperationException("Upload sem destino.");
        var provider = Resolve(target.AccountId);
        var file = new FileInfo(ctx.Job.LocalPath ?? throw new InvalidOperationException("Upload sem arquivo local."));
        if (!file.Exists)
        {
            throw new FileNotFoundException("Arquivo local não encontrado.", file.FullName);
        }

        var modified = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
        if (ctx.Job.SessionId is not null && (file.Length != ctx.Job.Size || ctx.Job.SourceModified != modified))
        {
            // O arquivo mudou desde a parte enviada antes: as partes antigas não servem mais.
            await AbortSessionQuietlyAsync(provider, target, ctx.Job.SessionId).ConfigureAwait(false);
            Update(ctx, j => j with { SessionId = null, CompletedParts = [] });
        }

        Update(ctx, j => j with { Size = file.Length, SourceModified = modified });
        if (ctx.Job.SessionId is null && await ShouldSkipRemoteAsync(ctx, provider, target, file.Length).ConfigureAwait(false))
        {
            return TransferState.Skipped;
        }

        var options = UploadRule.Apply(_options.UploadRules, target.Key, new UploadOptions(ContentType: MimeTypes.Get(file.Name)));
        using (var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous))
        {
            if (file.Length <= _options.PartSize)
            {
                await WithRetryAsync(ctx, ct => TrackedAsync(ctx, new FileSegmentStream(handle, 0, file.Length), s => provider.UploadAsync(target.Ref, s, file.Length, options, ct))).ConfigureAwait(false);
                Commit(ctx, file.Length);
            }
            else
            {
                await MultipartAsync(ctx, provider, target, file.Length, options, (offset, length, _) => Task.FromResult<Stream>(new FileSegmentStream(handle, offset, length))).ConfigureAwait(false);
            }
        }

        await VerifyRemoteSizeAsync(ctx, provider, target, file.Length).ConfigureAwait(false);
        return TransferState.Completed;
    }

    /// <summary>Upload em partes paralelas, retomável: as partes já no servidor (pela sessão salva) não são reenviadas.</summary>
    private async Task MultipartAsync(RunningJob ctx, IStorageProvider provider, TransferLocation target, long size, UploadOptions options, Func<long, long, CancellationToken, Task<Stream>> openPart)
    {
        IUploadSession? session = null;
        if (ctx.Job.SessionId is { } sessionId)
        {
            try
            {
                session = await WithRetryAsync(ctx, ct => provider.ResumeUploadAsync(target.Ref, sessionId, ct)).ConfigureAwait(false);
            }
            catch (StorageNotFoundException)
            {
                session = null; // expirou ou foi abortado no servidor: recomeça
            }
        }

        if (session is null)
        {
            session = await WithRetryAsync(ctx, ct => provider.BeginUploadAsync(target.Ref, options, ct)).ConfigureAwait(false);
            var newSession = session;
            Update(ctx, j => j with { SessionId = newSession.SessionId, PartSize = ComputePartSize(size, newSession), CompletedParts = [] });
            await FlushAsync(ctx.Token).ConfigureAwait(false); // sessão gravada antes da 1ª parte: dá para retomar ou abortar
        }

        var partSize = ctx.Job.PartSize > 0 ? ctx.Job.PartSize : ComputePartSize(size, session);
        var partCount = (int)((size + partSize - 1) / partSize);
        var done = session.CompletedParts.Where(p => p >= 1 && p <= partCount).ToHashSet();
        lock (_gate)
        {
            ctx.Committed = done.Sum(p => PartLength(p, partSize, size));
            ctx.Job = SetUnlocked(ctx.Job with { PartSize = partSize, CompletedParts = [.. done.Order()] });
        }

        var completed = false;
        try
        {
            var pending = Enumerable.Range(1, partCount).Where(p => !done.Contains(p));
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = _options.PartConcurrency, CancellationToken = ctx.Token };
            var activeSession = session;
            await Parallel.ForEachAsync(pending, parallel, async (part, _) =>
            {
                var offset = (part - 1) * partSize;
                var length = PartLength(part, partSize, size);
                await WithRetryAsync(ctx, async ct =>
                {
                    var raw = await openPart(offset, length, ct).ConfigureAwait(false);
                    await TrackedAsync(ctx, raw, s => activeSession.UploadPartAsync(part, s, length, ct)).ConfigureAwait(false);
                }).ConfigureAwait(false);
                CompletePart(ctx, part, length);
            }).ConfigureAwait(false);

            await WithRetryAsync(ctx, activeSession.CompleteAsync).ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            if (!completed)
            {
                if (ctx.Reason == StopReason.Cancel)
                {
                    await AbortQuietlyAsync(session).ConfigureAwait(false);
                }
                else
                {
                    session.Detach(); // pausa, falha ou app fechando: mantém as partes para retomar
                }
            }

            await session.DisposeAsync().ConfigureAwait(false);
        }

        Update(ctx, j => j with { SessionId = null, CompletedParts = [] });
    }

    private long ComputePartSize(long size, IUploadSession session) =>
        Math.Max(Math.Max(_options.PartSize, session.MinPartSize), (size + session.MaxParts - 1) / session.MaxParts);

    private static long PartLength(int part, long partSize, long size) => Math.Min(partSize, size - ((part - 1) * partSize));

    // ------------------------------------------------------------------ download

    private async Task<TransferState> DownloadAsync(RunningJob ctx)
    {
        var source = ctx.Job.Source ?? throw new InvalidOperationException("Download sem origem.");
        var provider = Resolve(source.AccountId);
        var final = ctx.Job.LocalPath ?? throw new InvalidOperationException("Download sem destino local.");
        var temp = final + PartialSuffix;

        var props = await WithRetryAsync(ctx, ct => provider.GetPropertiesAsync(source.Ref, ct)).ConfigureAwait(false);
        var resuming = ctx.Job.CompletedParts.Count > 0 && File.Exists(temp) && ctx.Job.SourceETag == props.ETag && ctx.Job.Size == props.Size;
        if (!resuming)
        {
            if (File.Exists(final) && ShouldSkip(ctx.Job.Conflict, new FileInfo(final).Length, props.Size))
            {
                return TransferState.Skipped;
            }

            DeleteQuietly(temp);
            Update(ctx, j => j with { SourceETag = props.ETag, SourceModified = props.LastModified, Size = props.Size, PartSize = _options.PartSize, CompletedParts = [] });
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(final))!);
        var size = props.Size;
        var partSize = Math.Max(1, ctx.Job.PartSize);
        var partCount = (int)((size + partSize - 1) / partSize);
        using (var handle = File.OpenHandle(temp, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous))
        {
            if (RandomAccess.GetLength(handle) != size)
            {
                RandomAccess.SetLength(handle, size);
            }

            var done = ctx.Job.CompletedParts.ToHashSet();
            lock (_gate)
            {
                ctx.Committed = done.Sum(p => PartLength(p, partSize, size));
            }

            var parallel = new ParallelOptions { MaxDegreeOfParallelism = _options.PartConcurrency, CancellationToken = ctx.Token };
            await Parallel.ForEachAsync(Enumerable.Range(1, partCount).Where(p => !done.Contains(p)), parallel, async (part, _) =>
            {
                var offset = (part - 1) * partSize;
                var length = PartLength(part, partSize, size);
                await WithRetryAsync(ctx, ct => DownloadRangeAsync(ctx, provider, source, handle, offset, length, ct)).ConfigureAwait(false);
                CompletePart(ctx, part, length);
            }).ConfigureAwait(false);
        }

        if (_options.VerifyChecksum && IsSimpleMd5(props.ETag) && !await Md5MatchesAsync(temp, props.ETag!, ctx.Token).ConfigureAwait(false))
        {
            DeleteQuietly(temp);
            Update(ctx, j => j with { CompletedParts = [] });
            throw new StorageException("O conteúdo baixado não confere com o MD5 (ETag) do objeto. O arquivo parcial foi descartado; tente de novo.");
        }

        File.Move(temp, final, overwrite: true);
        if (props.LastModified is { } lastModified)
        {
            try
            {
                File.SetLastWriteTimeUtc(final, lastModified.UtcDateTime);
            }
            catch (IOException)
            {
            }
        }

        Update(ctx, j => j with { CompletedParts = [] });
        return TransferState.Completed;
    }

    private async Task DownloadRangeAsync(RunningJob ctx, IStorageProvider provider, TransferLocation source, Microsoft.Win32.SafeHandles.SafeFileHandle handle, long offset, long length, CancellationToken cancellationToken)
    {
        long counted = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            var stream = await provider.OpenReadAsync(source.Ref, offset, length, cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                long written = 0;
                while (written < length)
                {
                    var want = (int)Math.Min(buffer.Length, length - written);
                    await Limiter.WaitAsync(want, cancellationToken).ConfigureAwait(false);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, want), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), offset + written, cancellationToken).ConfigureAwait(false);
                    written += read;
                    counted += read;
                    Interlocked.Add(ref ctx.Inflight, read);
                }

                if (written != length)
                {
                    throw new StorageException($"Download incompleto: {written} de {length} bytes recebidos.");
                }
            }
        }
        finally
        {
            Interlocked.Add(ref ctx.Inflight, -counted);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ------------------------------------------------------------------ cópia / mover

    private async Task<TransferState> CopyAsync(RunningJob ctx)
    {
        var source = ctx.Job.Source ?? throw new InvalidOperationException("Cópia sem origem.");
        var target = ctx.Job.Target ?? throw new InvalidOperationException("Cópia sem destino.");
        var sourceProvider = Resolve(source.AccountId);
        var targetProvider = Resolve(target.AccountId);
        if (source.AccountId == target.AccountId && source.Ref == target.Ref)
        {
            return TransferState.Skipped; // origem e destino iguais
        }

        var props = await WithRetryAsync(ctx, ct => sourceProvider.GetPropertiesAsync(source.Ref, ct)).ConfigureAwait(false);
        Update(ctx, j => j with { Size = props.Size, SourceETag = props.ETag });
        if (ctx.Job.SessionId is null && await ShouldSkipRemoteAsync(ctx, targetProvider, target, props.Size).ConfigureAwait(false))
        {
            return TransferState.Skipped;
        }

        if (ReferenceEquals(sourceProvider, targetProvider) && props.Size <= MaxServerSideCopy)
        {
            // Mesma conta: cópia no servidor, sem trafegar os dados.
            await WithRetryAsync(ctx, ct => sourceProvider.CopyAsync(source.Ref, target.Ref, new CopyOptions(Overwrite: true), ct)).ConfigureAwait(false);
            Commit(ctx, props.Size);
        }
        else
        {
            // Contas ou provedores diferentes: lê da origem e envia ao destino, parte a parte.
            var options = new UploadOptions(props.ContentType, props.Metadata);
            if (props.Size <= _options.PartSize)
            {
                await WithRetryAsync(ctx, async ct =>
                {
                    var buffered = await BufferRangeAsync(sourceProvider, source, 0, props.Size, ct).ConfigureAwait(false);
                    await TrackedAsync(ctx, buffered, s => targetProvider.UploadAsync(target.Ref, s, props.Size, options, ct)).ConfigureAwait(false);
                }).ConfigureAwait(false);
                Commit(ctx, props.Size);
            }
            else
            {
                await MultipartAsync(ctx, targetProvider, target, props.Size, options, (offset, length, ct) => BufferRangeAsync(sourceProvider, source, offset, length, ct)).ConfigureAwait(false);
            }
        }

        if (ctx.Job.Kind == TransferKind.Move)
        {
            await WithRetryAsync(ctx, ct => sourceProvider.DeleteAsync(source.Container, [source.Key], ct)).ConfigureAwait(false);
        }

        return TransferState.Completed;
    }

    private static async Task<Stream> BufferRangeAsync(IStorageProvider provider, TransferLocation source, long offset, long length, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream(checked((int)length));
        var stream = await provider.OpenReadAsync(source.Ref, offset, length, cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        if (buffer.Length != length)
        {
            throw new StorageException($"Leitura incompleta da origem: {buffer.Length} de {length} bytes.");
        }

        buffer.Position = 0;
        return buffer;
    }

    // ------------------------------------------------------------------ apoio

    private IStorageProvider Resolve(Guid accountId) =>
        _resolve(accountId) ?? throw new InvalidOperationException("A conta desta transferência não está mais cadastrada.");

    private async Task<bool> ShouldSkipRemoteAsync(RunningJob ctx, IStorageProvider provider, TransferLocation target, long size)
    {
        if (ctx.Job.Conflict == ConflictPolicy.Overwrite)
        {
            return false;
        }

        try
        {
            var existing = await WithRetryAsync(ctx, ct => provider.GetPropertiesAsync(target.Ref, ct)).ConfigureAwait(false);
            return ShouldSkip(ctx.Job.Conflict, existing.Size, size);
        }
        catch (Exception ex) when (ex is StorageNotFoundException or StorageAccessDeniedException)
        {
            return false; // não existe (ou não dá para ver): envia
        }
    }

    private static bool ShouldSkip(ConflictPolicy policy, long existingSize, long newSize) => policy switch
    {
        ConflictPolicy.Skip => true,
        ConflictPolicy.OverwriteIfDifferent => existingSize == newSize,
        _ => false,
    };

    private async Task VerifyRemoteSizeAsync(RunningJob ctx, IStorageProvider provider, TransferLocation target, long size)
    {
        if (!_options.VerifyChecksum)
        {
            return;
        }

        try
        {
            var props = await WithRetryAsync(ctx, ct => provider.GetPropertiesAsync(target.Ref, ct)).ConfigureAwait(false);
            if (props.Size != size)
            {
                throw new StorageException($"Verificação falhou: o destino tem {props.Size} bytes, o arquivo tem {size}.");
            }
        }
        catch (StorageAccessDeniedException)
        {
            // Credencial só de escrita: não dá para conferir, mas o envio foi aceito pelo servidor.
        }
    }

    /// <summary>ETag de objeto enviado em uma parte só é o MD5 do conteúdo (32 hex); em partes tem "-N".</summary>
    private static bool IsSimpleMd5(string? etag)
    {
        var value = etag?.Trim('"');
        return value is { Length: 32 } && value.All(Uri.IsHexDigit);
    }

    private static async Task<bool> Md5MatchesAsync(string path, string etag, CancellationToken cancellationToken)
    {
        var stream = File.OpenRead(path);
        await using (stream.ConfigureAwait(false))
        {
#pragma warning disable CA5351 // MD5 aqui só confere integridade contra o ETag do S3, não é uso criptográfico
            var hash = await MD5.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
#pragma warning restore CA5351
            return string.Equals(Convert.ToHexStringLower(hash), etag.Trim('"'), StringComparison.OrdinalIgnoreCase);
        }
    }

    private async Task WithRetryAsync(RunningJob ctx, Func<CancellationToken, Task> action) =>
        await WithRetryAsync(ctx, async ct =>
        {
            await action(ct).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);

    /// <summary>Repete falhas transitórias com espera crescente (1 s, 2 s, 4 s… até 30 s, com variação aleatória).</summary>
    private async Task<T> WithRetryAsync<T>(RunningJob ctx, Func<CancellationToken, Task<T>> action)
    {
        for (var attempt = 0; ; attempt++)
        {
            ctx.Token.ThrowIfCancellationRequested();
            try
            {
                var result = await action(ctx.Token).ConfigureAwait(false);
                if (ctx.Job.Error is not null)
                {
                    Update(ctx, j => j with { Error = null }, persist: false);
                }

                return result;
            }
            catch (Exception ex) when (attempt < _options.MaxRetries && !ctx.Token.IsCancellationRequested && IsTransient(ex))
            {
                Update(ctx, j => j with { Error = $"Nova tentativa ({attempt + 1}/{_options.MaxRetries}): {ex.Message}" }, persist: false);
                var delay = _options.RetryBaseDelay * Math.Pow(2, Math.Min(attempt, 10));
                if (delay > TimeSpan.FromSeconds(30))
                {
                    delay = TimeSpan.FromSeconds(30);
                }

#pragma warning disable CA5394 // variação aleatória da espera, sem uso de segurança
                await Task.Delay(delay * (0.8 + (Random.Shared.NextDouble() * 0.4)), ctx.Token).ConfigureAwait(false);
#pragma warning restore CA5394
            }
        }
    }

    private static bool IsTransient(Exception ex) => ex switch
    {
        StorageNotFoundException or StorageAccessDeniedException or StorageConflictException => false,
        StorageException or HttpRequestException or TimeoutException or OperationCanceledException => true,
        FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException => false,
        IOException => true,
        _ => false,
    };

    private static string Describe(Exception ex) => ex switch
    {
        FileNotFoundException f => $"Arquivo local não encontrado: {f.FileName}",
        DirectoryNotFoundException => $"Pasta local não encontrada: {ex.Message}",
        UnauthorizedAccessException => $"Sem permissão no arquivo local: {ex.Message}",
        StorageNotFoundException => $"Origem não encontrada: {ex.Message}",
        StorageAccessDeniedException => $"Sem permissão: {ex.Message}",
        _ => ex.Message,
    };

    private async Task<TResult> TrackedAsync<TResult>(RunningJob ctx, Stream raw, Func<Stream, Task<TResult>> use)
    {
        var stream = new TransferReadStream(raw, Limiter, n => Interlocked.Add(ref ctx.Inflight, n));
        try
        {
            return await use(stream).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Add(ref ctx.Inflight, -stream.Reported);
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private Task<bool> TrackedAsync(RunningJob ctx, Stream raw, Func<Stream, Task> use) =>
        TrackedAsync(ctx, raw, async s =>
        {
            await use(s).ConfigureAwait(false);
            return true;
        });

    private void Commit(RunningJob ctx, long bytes)
    {
        lock (_gate)
        {
            ctx.Committed += bytes;
        }
    }

    private void CompletePart(RunningJob ctx, int part, long length)
    {
        lock (_gate)
        {
            ctx.Committed += length;
            ctx.Job = SetUnlocked(ctx.Job with { CompletedParts = [.. ctx.Job.CompletedParts.Append(part).Order()], BytesDone = ctx.Committed + Interlocked.Read(ref ctx.Inflight) });
        }
    }

    private void Update(RunningJob ctx, Func<TransferJob, TransferJob> change, bool persist = true)
    {
        TransferJob job;
        lock (_gate)
        {
            job = change(ctx.Job);
            ctx.Job = job;
            _jobs[job.Id] = job;
            if (persist)
            {
                _dirty.Add(job.Id);
            }
        }

        Publish(job);
    }

    private TransferJob SetUnlocked(TransferJob job)
    {
        _jobs[job.Id] = job;
        _dirty.Add(job.Id);
        return job;
    }

    private static TransferJob Canceled(TransferJob job) =>
        job with { State = TransferState.Canceled, SessionId = null, CompletedParts = [], BytesDone = 0, Error = null, FinishedAt = DateTimeOffset.UtcNow };

    private void RemoveWhere(Func<TransferJob, bool> predicate)
    {
        List<Guid> removed;
        lock (_gate)
        {
            removed = _order.Where(id => !_running.ContainsKey(id) && predicate(_jobs[id])).ToList();
            foreach (var id in removed)
            {
                _jobs.Remove(id);
                _dirty.Remove(id);
                _deleted.Add(id);
            }

            _order.RemoveAll(id => !_jobs.ContainsKey(id));
            _scanFrom = 0;
        }

        foreach (var id in removed)
        {
            JobRemoved?.Invoke(this, id);
        }
    }

    private void OnTick()
    {
        var changed = new List<TransferJob>();
        lock (_gate)
        {
            foreach (var ctx in _running.Values)
            {
                // Compara com o último valor publicado: partes concluídas atualizam o job sem publicar (CompletePart).
                var bytes = ctx.Committed + Interlocked.Read(ref ctx.Inflight);
                if (bytes != ctx.PublishedBytes)
                {
                    ctx.PublishedBytes = bytes;
                    ctx.Job = ctx.Job with { BytesDone = bytes };
                    _jobs[ctx.Job.Id] = ctx.Job;
                    changed.Add(ctx.Job);
                }
            }
        }

        changed.ForEach(Publish);
        _ = FlushQuietlyAsync();
    }

    private async Task FlushQuietlyAsync()
    {
        if (_flushLock.CurrentCount == 0 || _shutdown.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // falha ao gravar a fila não pode derrubar as transferências; tenta de novo no próximo ciclo
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private async Task CleanupQuietlyAsync(TransferJob job)
    {
        if (job.Kind == TransferKind.Download && job.LocalPath is { } path)
        {
            DeleteQuietly(path + PartialSuffix);
        }

        if (job.SessionId is { } sessionId && job.Target is { } target && _resolve(target.AccountId) is { } provider)
        {
            await AbortSessionQuietlyAsync(provider, target, sessionId).ConfigureAwait(false);
        }
    }

    private static async Task AbortSessionQuietlyAsync(IStorageProvider provider, TransferLocation target, string sessionId)
    {
        try
        {
            var session = await provider.ResumeUploadAsync(target.Ref, sessionId).ConfigureAwait(false);
            await AbortQuietlyAsync(session).ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (StorageException)
        {
        }
    }

    private static async Task AbortQuietlyAsync(IUploadSession session)
    {
        try
        {
            await session.AbortAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (StorageException)
        {
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void Publish(TransferJob? job)
    {
        if (job is not null)
        {
            JobUpdated?.Invoke(this, job);
        }
    }

    private sealed class RunningJob(CancellationToken shutdown) : IDisposable
    {
        private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);

#pragma warning disable SA1401, CA1051 // campos usados com Interlocked
        public long Inflight;
#pragma warning restore SA1401, CA1051

        public TransferJob Job { get; set; } = null!;

        public long Committed { get; set; }

        /// <summary>Progresso enviado aos ouvintes no último tick.</summary>
        public long PublishedBytes { get; set; }

        public StopReason Reason { get; private set; }

        public Task? Task { get; set; }

        public CancellationToken Token => _cts.Token;

        public void Stop(StopReason reason)
        {
            Reason = reason;
            _cts.Cancel();
        }

        public void Dispose() => _cts.Dispose();
    }
}
