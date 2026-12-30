using AiCs.Application.Conversations;
using Npgsql;
using System.Globalization;

namespace AiCs.Infrastructure.Persistence;

public sealed class PostgreSqlVisitorConversationLock(NpgsqlDataSource db) : IVisitorConversationLock
{
    public async Task<IAsyncDisposable> AcquireAsync(long visitorId, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(visitorId);
        var key = "visitor:" + visitorId.ToString(CultureInfo.InvariantCulture);
        var connection = await db.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended($1,0))", connection);
            command.Parameters.AddWithValue(key);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return new Lease(connection, key);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private sealed class Lease(NpgsqlConnection connection, string key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await using var session = connection;
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended($1,0))", session);
            command.Parameters.AddWithValue(key);
            if (await command.ExecuteScalarAsync(CancellationToken.None) is not true)
            {
                throw new InvalidOperationException("Visitor initialization lock was not held.");
            }
        }
    }
}
