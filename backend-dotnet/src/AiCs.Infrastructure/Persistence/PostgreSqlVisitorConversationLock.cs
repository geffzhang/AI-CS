using AiCs.Application.Conversations;
using AiCs.Domain.Conversations;
using Npgsql;
using System.Globalization;

namespace AiCs.Infrastructure.Persistence;

public sealed class PostgreSqlVisitorConversationLock(string connectionString, OrderedProjectionWorker worker)
    : IVisitorConversationLock, IDisposable
{
    // Lock waiters must not consume the connections needed by the projection barrier.
    private readonly NpgsqlDataSource _sessions = CreateSessionPool(connectionString);

    private static NpgsqlDataSource CreateSessionPool(string connectionString)
    {
        var options = new NpgsqlConnectionStringBuilder(connectionString) { MinPoolSize = 0, Multiplexing = false };
        options.MaxPoolSize = Math.Min(options.MaxPoolSize, 8);
        return NpgsqlDataSource.Create(options.ConnectionString);
    }

    public void Dispose() => _sessions.Dispose();

    public async Task<IVisitorConversationLease> AcquireAsync(long visitorId, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(visitorId);
        var key = "visitor:" + visitorId.ToString(CultureInfo.InvariantCulture);
        var connection = await _sessions.OpenConnectionAsync(cancellationToken);
        Lease? lease = null;
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended($1,0))", connection);
            command.Parameters.AddWithValue(key);
            await command.ExecuteNonQueryAsync(cancellationToken);
            lease = new Lease(connection, key, visitorId);
            await using var pending = new NpgsqlCommand(
                "SELECT conversation_id FROM pending_visitor_initializations WHERE visitor_id=$1", connection);
            pending.Parameters.AddWithValue(visitorId);
            if (await pending.ExecuteScalarAsync(cancellationToken) is long id)
            {
                // A previous request may have committed but lost its projection acknowledgement.
                await worker.ProcessStreamAsync(ConversationAggregate.StreamId(id), cancellationToken);
                await lease.ConfirmCreationAsync(cancellationToken);
            }

            return lease;
        }
        catch
        {
            if (lease is null)
            {
                await connection.DisposeAsync();
            }
            else
            {
                await lease.DisposeAsync();
            }
            throw;
        }
    }

    private sealed class Lease(NpgsqlConnection connection, string key, long visitorId) : IVisitorConversationLease
    {
        public async Task TrackCreationAsync(long conversationId, CancellationToken cancellationToken)
        {
            await using var command = new NpgsqlCommand(
                "INSERT INTO pending_visitor_initializations(visitor_id,conversation_id) VALUES ($1,$2)", connection);
            command.Parameters.AddWithValue(visitorId);
            command.Parameters.AddWithValue(conversationId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        public async Task ConfirmCreationAsync(CancellationToken cancellationToken)
        {
            await using var command = new NpgsqlCommand(
                "DELETE FROM pending_visitor_initializations WHERE visitor_id=$1", connection);
            command.Parameters.AddWithValue(visitorId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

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
