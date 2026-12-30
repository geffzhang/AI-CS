using System.Globalization;
using AiCs.Application.Conversations;
using Compendium.Core.Results;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class PostgreSqlConversationIdGenerator(NpgsqlDataSource dataSource) : IConversationIdGenerator
{
    public Task<Result<long>> NextConversationIdAsync(CancellationToken cancellationToken) =>
        NextIdAsync("conversation_id_seq", cancellationToken);

    public Task<Result<long>> NextMessageIdAsync(CancellationToken cancellationToken) =>
        NextIdAsync("message_id_seq", cancellationToken);

    private async Task<Result<long>> NextIdAsync(string sequenceName, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand($"SELECT nextval('{sequenceName}')", connection);
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            var id = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            return id > 0
                ? Result.Success(id)
                : Result.Failure<long>(Error.Failure(
                    "conversation.id.invalid",
                    "A conversation ID sequence returned an invalid ID."));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure<long>(Error.Failure(
                "conversation.id.unavailable",
                "The next conversation or message ID could not be allocated."));
        }
    }
}
