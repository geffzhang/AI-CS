using System.Text.Json;
using AiCs.Application.Users;
using AiCs.Domain.Users;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Results;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class PostgreSqlUserQueries(
    NpgsqlDataSource dataSource,
    IEventStore eventStore,
    ProjectionBarrier projectionBarrier) : IUserQueries
{
    public async Task<Result<IReadOnlyList<UserSummary>>> ListAsync(CancellationToken cancellationToken)
    {
        var barrier = await WaitForCurrentProjectionAsync(cancellationToken).ConfigureAwait(false);
        if (barrier.IsFailure)
        {
            return Result.Failure<IReadOnlyList<UserSummary>>(barrier.Error);
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                SELECT id, username, role, permissions, avatar_url, nickname, email,
                    receive_ai_conversations, created_at, updated_at
                FROM users
                ORDER BY id
                """,
                connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var users = new List<UserSummary>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                users.Add(ReadSummary(reader));
            }

            return Result.Success<IReadOnlyList<UserSummary>>(users);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return QueryFailed<IReadOnlyList<UserSummary>>();
        }
    }

    public async Task<Result<UserSummary>> GetByIdAsync(long id, CancellationToken cancellationToken)
    {
        var barrier = await WaitForCurrentProjectionAsync(cancellationToken).ConfigureAwait(false);
        if (barrier.IsFailure)
        {
            return Result.Failure<UserSummary>(barrier.Error);
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = CreateUserByIdCommand(connection, id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? Result.Success(ReadSummary(reader))
                : NotFound<UserSummary>();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return QueryFailed<UserSummary>();
        }
    }

    public async Task<Result<AgentProfile>> GetProfileAsync(long id, CancellationToken cancellationToken)
    {
        var user = await GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (user.IsFailure)
        {
            return Result.Failure<AgentProfile>(user.Error);
        }

        var summary = user.Value;
        return Result.Success(new AgentProfile(
            summary.Id,
            summary.Username,
            summary.Role,
            summary.Permissions,
            summary.AvatarUrl,
            summary.Nickname,
            summary.Email,
            summary.ReceiveAiConversations));
    }

    public async Task<Result<UserCredential>> FindCredentialsByUsernameAsync(
        string username,
        CancellationToken cancellationToken)
    {
        var barrier = await WaitForCurrentProjectionAsync(cancellationToken).ConfigureAwait(false);
        if (barrier.IsFailure)
        {
            return Result.Failure<UserCredential>(barrier.Error);
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                SELECT id, username, role, password_hash, permissions
                FROM users
                WHERE username = @username
                """,
                connection);
            command.Parameters.AddWithValue("username", username);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return NotFound<UserCredential>();
            }

            var role = reader.GetString(2);
            return Result.Success(new UserCredential(
                reader.GetInt64(0),
                reader.GetString(1),
                role,
                reader.GetString(3),
                EffectivePermissions(role, reader.GetString(4))));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return QueryFailed<UserCredential>();
        }
    }

    public async Task<Result<AuthenticatedUser>> FindAuthenticatedUserByIdAsync(
        long id,
        CancellationToken cancellationToken)
    {
        var barrier = await WaitForCurrentProjectionAsync(cancellationToken).ConfigureAwait(false);
        if (barrier.IsFailure)
        {
            return Result.Failure<AuthenticatedUser>(barrier.Error);
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                "SELECT id, username, role, permissions FROM users WHERE id = @id",
                connection);
            command.Parameters.AddWithValue("id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? Result.Success(new AuthenticatedUser(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    EffectivePermissions(reader.GetString(2), reader.GetString(3))))
                : NotFound<AuthenticatedUser>();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return QueryFailed<AuthenticatedUser>();
        }
    }

    private async Task<Result> WaitForCurrentProjectionAsync(CancellationToken cancellationToken)
    {
        var version = await eventStore.GetVersionAsync(UserAggregate.IdentityStreamId, cancellationToken)
            .ConfigureAwait(false);
        if (version.IsFailure)
        {
            return Result.Failure(version.Error);
        }

        return await projectionBarrier.WaitAsync(
                UserAggregate.IdentityStreamId,
                version.Value,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static NpgsqlCommand CreateUserByIdCommand(NpgsqlConnection connection, long id)
    {
        var command = new NpgsqlCommand(
            """
            SELECT id, username, role, permissions, avatar_url, nickname, email,
                receive_ai_conversations, created_at, updated_at
            FROM users
            WHERE id = @id
            """,
            connection);
        command.Parameters.AddWithValue("id", id);
        return command;
    }

    private static UserSummary ReadSummary(NpgsqlDataReader reader)
    {
        var role = reader.GetString(2);
        return new UserSummary(
            reader.GetInt64(0),
            reader.GetString(1),
            role,
            EffectivePermissions(role, reader.GetString(3)),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetBoolean(7),
            reader.GetFieldValue<DateTimeOffset>(8),
            reader.GetFieldValue<DateTimeOffset>(9));
    }

    private static IReadOnlyList<string> EffectivePermissions(string role, string json)
    {
        if (string.Equals(role, "admin", StringComparison.Ordinal))
        {
            return PermissionSet.ForRole("admin", null).Value.Values;
        }

        try
        {
            return PermissionSet.ForLegacyAgent(JsonSerializer.Deserialize<string[]>(json)).Values;
        }
        catch (JsonException)
        {
            return PermissionSet.ForLegacyAgent(null).Values;
        }
    }

    private static Result<T> NotFound<T>() =>
        Result.Failure<T>(Error.Failure("user.not_found", "用户不存在"));

    private static Result<T> QueryFailed<T>() =>
        Result.Failure<T>(Error.Failure(
            "user.query.failed",
            "The user query could not be completed."));
}
