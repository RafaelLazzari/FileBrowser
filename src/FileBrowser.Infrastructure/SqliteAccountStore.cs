using System.Globalization;
using System.Text;
using System.Text.Json;
using FileBrowser.Core.Abstractions;
using FileBrowser.Core.Models;
using Microsoft.Data.Sqlite;

namespace FileBrowser.Infrastructure;

/// <summary>
/// Contas em SQLite. Configurações vão em JSON; o segredo vai cifrado pelo <see cref="ISecretProtector"/>
/// e nunca em texto plano.
/// </summary>
public sealed class SqliteAccountStore(string databasePath, ISecretProtector protector) : IAccountStore, IDisposable
{
    private readonly SqliteDatabase _database = new(databasePath);

    public async Task<IReadOnlyList<AccountDefinition>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, kind, settings FROM accounts ORDER BY sort_order, name COLLATE NOCASE";

        var result = new List<AccountDefinition>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new AccountDefinition
            {
                Id = Guid.Parse(reader.GetString(0)),
                Name = reader.GetString(1),
                Kind = Enum.Parse<ProviderKind>(reader.GetString(2)),
                Settings = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(3)) ?? [],
            });
        }

        return result;
    }

    public async Task SaveAsync(AccountDefinition account, string? secret, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO accounts (id, name, kind, settings, secret, sort_order, created_at)
            VALUES ($id, $name, $kind, $settings, $secret, (SELECT COALESCE(MAX(sort_order), 0) + 1 FROM accounts), $now)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                kind = excluded.kind,
                settings = excluded.settings,
                secret = CASE WHEN $keepSecret THEN accounts.secret ELSE excluded.secret END
            """;
        command.Parameters.AddWithValue("$id", account.Id.ToString());
        command.Parameters.AddWithValue("$name", account.Name);
        command.Parameters.AddWithValue("$kind", account.Kind.ToString());
        command.Parameters.AddWithValue("$settings", JsonSerializer.Serialize(account.Settings));
        command.Parameters.AddWithValue("$secret", string.IsNullOrEmpty(secret) ? DBNull.Value : protector.Protect(Encoding.UTF8.GetBytes(secret)));
        command.Parameters.AddWithValue("$keepSecret", secret is null);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM accounts WHERE id = $id";
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> GetSecretAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT secret FROM accounts WHERE id = $id";
        command.Parameters.AddWithValue("$id", id.ToString());
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is byte[] blob
            ? Encoding.UTF8.GetString(protector.Unprotect(blob))
            : null;
    }

    public void Dispose() => _database.Dispose();

    private Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken) => _database.OpenAsync(cancellationToken);
}
