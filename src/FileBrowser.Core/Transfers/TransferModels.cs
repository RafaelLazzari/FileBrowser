using System.Text.Json.Serialization;
using FileBrowser.Core.Models;

namespace FileBrowser.Core.Transfers;

public enum TransferKind
{
    Upload,
    Download,
    Copy,
    Move,
}

public enum TransferState
{
    Queued,
    Running,
    Paused,
    Completed,

    /// <summary>Não transferido por causa da política de conflito (destino já existia).</summary>
    Skipped,
    Failed,
    Canceled,
}

/// <summary>O que fazer quando o destino já existe.</summary>
public enum ConflictPolicy
{
    Overwrite,
    Skip,

    /// <summary>Substitui só se o tamanho for diferente; com o mesmo tamanho, o item é considerado igual e ignorado.</summary>
    OverwriteIfDifferent,
}

/// <summary>Item remoto de uma transferência: conta (pelo Id) + container + chave.</summary>
public sealed record TransferLocation(Guid AccountId, string Container, string Key)
{
    [JsonIgnore]
    public ItemRef Ref => new(Container, Key);

    public override string ToString() => $"{Container}/{Key}";
}

/// <summary>
/// Uma transferência de um arquivo. Pastas viram vários jobs com o mesmo <see cref="BatchId"/> (ver
/// <see cref="TransferPlanner"/>). Imutável: o motor publica uma nova cópia a cada mudança.
/// </summary>
public sealed record TransferJob
{
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Agrupa os jobs criados por uma mesma ação do usuário.</summary>
    public Guid BatchId { get; init; }

    public required TransferKind Kind { get; init; }

    /// <summary>Arquivo local: origem do upload ou destino do download.</summary>
    public string? LocalPath { get; init; }

    public TransferLocation? Source { get; init; }

    public TransferLocation? Target { get; init; }

    public long Size { get; init; }

    /// <summary>Data de modificação da origem quando o job começou (detecta arquivo alterado ao retomar).</summary>
    public DateTimeOffset? SourceModified { get; init; }

    /// <summary>ETag da origem remota quando o download começou (detecta objeto alterado ao retomar).</summary>
    public string? SourceETag { get; init; }

    public ConflictPolicy Conflict { get; init; } = ConflictPolicy.Overwrite;

    public TransferState State { get; init; } = TransferState.Queued;

    public long BytesDone { get; init; }

    /// <summary>Erro final (Failed) ou a falha da tentativa em andamento (Running com retry).</summary>
    public string? Error { get; init; }

    public int Attempts { get; init; }

    /// <summary>Sessão de upload em partes no provedor (UploadId no S3), para retomar.</summary>
    public string? SessionId { get; init; }

    public long PartSize { get; init; }

    /// <summary>Partes (base 1) já concluídas — upload, download e cópia em partes.</summary>
    public IReadOnlyList<int> CompletedParts { get; init; } = [];

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? FinishedAt { get; init; }

    [JsonIgnore]
    public bool IsFinished => State is TransferState.Completed or TransferState.Skipped or TransferState.Canceled;

    [JsonIgnore]
    public double Progress => Size <= 0 ? (State == TransferState.Completed ? 1 : 0) : Math.Clamp((double)BytesDone / Size, 0, 1);

    [JsonIgnore]
    public string Name => Kind switch
    {
        TransferKind.Upload => Path.GetFileName(LocalPath) ?? string.Empty,
        _ => StoragePath.GetName(Source?.Key ?? string.Empty),
    };

    [JsonIgnore]
    public string SourceText => Kind == TransferKind.Upload ? LocalPath ?? string.Empty : Source?.ToString() ?? string.Empty;

    [JsonIgnore]
    public string TargetText => Kind == TransferKind.Download ? LocalPath ?? string.Empty : Target?.ToString() ?? string.Empty;
}

/// <summary>Opções do motor (tela Opções). Valores padrão conservadores para conexões comuns.</summary>
public sealed record TransferOptions
{
    public const long MiB = 1024 * 1024;

    /// <summary>Arquivos transferidos ao mesmo tempo.</summary>
    public int MaxConcurrentJobs { get; init; } = 3;

    /// <summary>Partes enviadas/baixadas ao mesmo tempo dentro de um arquivo grande.</summary>
    public int PartConcurrency { get; init; } = 4;

    /// <summary>Tamanho de cada parte; arquivos até esse tamanho vão em uma requisição só.</summary>
    public long PartSize { get; init; } = 8 * MiB;

    /// <summary>Limite de banda total em bytes/s (0 = sem limite).</summary>
    public long BandwidthLimit { get; init; }

    /// <summary>Novas tentativas por operação em falhas transitórias (rede, 5xx, throttling).</summary>
    public int MaxRetries { get; init; } = 5;

    /// <summary>Espera da primeira nova tentativa; dobra a cada falha (até 30 s).</summary>
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Confere tamanho no destino e, quando o ETag é um MD5 simples, o MD5 do arquivo baixado.</summary>
    public bool VerifyChecksum { get; init; } = true;

    public ConflictPolicy DefaultConflict { get; init; } = ConflictPolicy.OverwriteIfDifferent;

    /// <summary>Regras padrão de upload (cabeçalhos, classe, criptografia e metadados por padrão de arquivo).</summary>
    public IReadOnlyList<UploadRule> UploadRules { get; init; } = [];

    /// <summary>Opções saneadas (limites mínimos e máximos).</summary>
    public TransferOptions Normalize() => this with
    {
        MaxConcurrentJobs = Math.Clamp(MaxConcurrentJobs, 1, 32),
        PartConcurrency = Math.Clamp(PartConcurrency, 1, 32),
        PartSize = Math.Clamp(PartSize, 1, 5L * 1024 * MiB),
        BandwidthLimit = Math.Max(0, BandwidthLimit),
        MaxRetries = Math.Clamp(MaxRetries, 0, 20),
        RetryBaseDelay = RetryBaseDelay < TimeSpan.Zero ? TimeSpan.Zero : RetryBaseDelay,
    };
}

/// <summary>Persistência da fila, para retomar transferências depois de fechar o app.</summary>
public interface ITransferStore
{
    Task<IReadOnlyList<TransferJob>> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(IReadOnlyCollection<TransferJob> jobs, CancellationToken cancellationToken = default);

    Task DeleteAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);
}

/// <summary>Fila só em memória (testes e modo sem banco).</summary>
public sealed class InMemoryTransferStore : ITransferStore
{
    private readonly Dictionary<Guid, TransferJob> _jobs = [];
    private readonly Lock _gate = new();

    public Task<IReadOnlyList<TransferJob>> LoadAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<TransferJob>>(_jobs.Values.OrderBy(j => j.CreatedAt).ToList());
        }
    }

    public Task SaveAsync(IReadOnlyCollection<TransferJob> jobs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        lock (_gate)
        {
            foreach (var job in jobs)
            {
                _jobs[job.Id] = job;
            }
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        lock (_gate)
        {
            foreach (var id in ids)
            {
                _jobs.Remove(id);
            }
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Regra padrão de upload: quando <see cref="Pattern"/> casa com a chave de destino, os campos preenchidos são aplicados.
/// Todas as regras que casam são aplicadas em ordem; uma regra posterior sobrepõe campos de uma anterior.
/// </summary>
public sealed record UploadRule
{
    /// <summary>Padrões separados por ";" (mesma sintaxe dos filtros: <c>*.html; site/**</c>).</summary>
    public string Pattern { get; init; } = "*";

    public string? ContentType { get; init; }

    public string? CacheControl { get; init; }

    public string? ContentDisposition { get; init; }

    public string? StorageClass { get; init; }

    /// <summary>"AES256" (SSE-S3) ou "aws:kms" (SSE-KMS).</summary>
    public string? Encryption { get; init; }

    public string? EncryptionKeyId { get; init; }

    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    public bool Matches(string key) => TransferFilter.Parse(Pattern, null).Matches(key);

    public static UploadOptions Apply(IEnumerable<UploadRule>? rules, string key, UploadOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        foreach (var rule in rules ?? [])
        {
            if (!rule.Matches(key))
            {
                continue;
            }

            var metadata = options.UserMetadata is null ? new Dictionary<string, string>() : new Dictionary<string, string>(options.UserMetadata);
            foreach (var (name, value) in rule.Metadata ?? new Dictionary<string, string>())
            {
                metadata[name] = value;
            }

            options = options with
            {
                ContentType = rule.ContentType ?? options.ContentType,
                CacheControl = rule.CacheControl ?? options.CacheControl,
                ContentDisposition = rule.ContentDisposition ?? options.ContentDisposition,
                StorageClass = rule.StorageClass ?? options.StorageClass,
                Encryption = rule.Encryption ?? options.Encryption,
                EncryptionKeyId = rule.EncryptionKeyId ?? options.EncryptionKeyId,
                UserMetadata = metadata.Count == 0 ? null : metadata,
            };
        }

        return options;
    }
}
