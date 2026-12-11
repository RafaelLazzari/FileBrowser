using System.Globalization;
using System.Text.Json;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Transfers;

namespace FileBrowser.Infrastructure;

/// <summary>Fila de transferências no SQLite (um JSON por job), para retomar depois de fechar o app.</summary>
public sealed class SqliteTransferStore(string databasePath) : ITransferStore, IDisposable
{
    private readonly SqliteDatabase _database = new(databasePath);

    public async Task<IReadOnlyList<TransferJob>> LoadAsync(CancellationToken cancellationToken = default)
    {
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT data FROM transfers ORDER BY created_at";
            var result = new List<TransferJob>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    if (JsonSerializer.Deserialize<TransferJob>(reader.GetString(0)) is { } job)
                    {
                        result.Add(job);
                    }
                }
                catch (JsonException)
                {
                    // Registro de versão incompatível: ignora em vez de impedir o app de abrir.
                }
            }

            return result;
        }
    }

    public async Task SaveAsync(IReadOnlyCollection<TransferJob> jobs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO transfers (id, created_at, data) VALUES ($id, $created, $data)
                ON CONFLICT(id) DO UPDATE SET data = excluded.data
                """;
            var id = command.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
            var created = command.Parameters.Add("$created", Microsoft.Data.Sqlite.SqliteType.Text);
            var data = command.Parameters.Add("$data", Microsoft.Data.Sqlite.SqliteType.Text);
            foreach (var job in jobs)
            {
                id.Value = job.Id.ToString();
                created.Value = job.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
                data.Value = JsonSerializer.Serialize(job);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task DeleteAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM transfers WHERE id = $id";
            var id = command.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
            foreach (var value in ids)
            {
                id.Value = value.ToString();
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose() => _database.Dispose();
}

/// <summary>Configurações do app (tela Opções, preferências) como JSON por chave.</summary>
public sealed class SqliteSettingsStore(string databasePath) : ISettingsStore, IDisposable
{
    private readonly SqliteDatabase _database = new(databasePath);

    public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM settings WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string json)
            {
                return default;
            }

            try
            {
                return JsonSerializer.Deserialize<T>(json);
            }
            catch (JsonException)
            {
                return default;
            }
        }
    }

    public async Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        var connection = await _database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(value));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose() => _database.Dispose();
}
