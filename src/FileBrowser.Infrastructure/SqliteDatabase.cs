using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FileBrowser.Infrastructure;

/// <summary>Abre conexões com o banco do app e aplica as migrações (versão em <c>PRAGMA user_version</c>).</summary>
internal sealed class SqliteDatabase(string databasePath) : IDisposable
{
    private static readonly string[] Migrations =
    [
        // 1 — contas (Fase 1)
        """
        CREATE TABLE IF NOT EXISTS accounts (
            id          TEXT PRIMARY KEY,
            name        TEXT NOT NULL,
            kind        TEXT NOT NULL,
            settings    TEXT NOT NULL,
            secret      BLOB NULL,
            sort_order  INTEGER NOT NULL,
            created_at  TEXT NOT NULL
        );
        """,

        // 2 — fila de transferências e configurações (Fase 2)
        """
        CREATE TABLE IF NOT EXISTS transfers (
            id          TEXT PRIMARY KEY,
            created_at  TEXT NOT NULL,
            data        TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS settings (
            key         TEXT PRIMARY KEY,
            value       TEXT NOT NULL
        );
        """,
    ];

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var pragma = connection.CreateCommand())
            {
                // Vários stores e o motor de transferências gravam ao mesmo tempo: espera em vez de falhar com "database is locked".
                pragma.CommandText = "PRAGMA busy_timeout = 5000";
                await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!_initialized)
            {
                await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (!_initialized)
                    {
                        await MigrateAsync(connection, cancellationToken).ConfigureAwait(false);
                        _initialized = true;
                    }
                }
                finally
                {
                    _initLock.Release();
                }
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public void Dispose() => _initLock.Dispose();

    private static async Task MigrateAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        for (var next = version; next < Migrations.Length; next++)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            command.Transaction = transaction;
            command.CommandText = Migrations[next] + $"PRAGMA user_version = {next + 1};";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
