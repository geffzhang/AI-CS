using AiCs.Application.Prompts;
using AiCs.Domain.Prompts;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Results;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class PostgreSqlPromptSettingsQueries(
    NpgsqlDataSource dataSource,
    IEventStore eventStore,
    ProjectionBarrier projectionBarrier) : IPromptSettingsQueries
{
    public async Task<Result<IReadOnlyList<PromptSettingView>>> ListAsync(
        CancellationToken cancellationToken)
    {
        var values = await ReadValuesAsync(cancellationToken).ConfigureAwait(false);
        return values.IsFailure
            ? Result.Failure<IReadOnlyList<PromptSettingView>>(values.Error)
            : Result.Success<IReadOnlyList<PromptSettingView>>(PromptSettingsDefaults.All
                .Select(item => new PromptSettingView(
                    item.Key,
                    GetValueOrDefault(values.Value, item.Key)))
                .ToArray());
    }

    public async Task<Result<string>> GetValueAsync(string key, CancellationToken cancellationToken)
    {
        if (!PromptSettingsDefaults.All.Any(item => item.Key == key))
        {
            return Result.Failure<string>(Error.Validation(
                "prompt_setting.key.unsupported",
                "The requested prompt setting key is not supported."));
        }

        var values = await ReadValuesAsync(cancellationToken).ConfigureAwait(false);
        return values.IsFailure
            ? Result.Failure<string>(values.Error)
            : Result.Success(GetValueOrDefault(values.Value, key));
    }

    private async Task<Result<Dictionary<string, string>>> ReadValuesAsync(
        CancellationToken cancellationToken)
    {
        var version = await eventStore.GetVersionAsync(PromptSettingsAggregate.StreamId, cancellationToken)
            .ConfigureAwait(false);
        if (version.IsFailure)
        {
            return Result.Failure<Dictionary<string, string>>(version.Error);
        }

        var barrier = await projectionBarrier.WaitAsync(
                PromptSettingsAggregate.StreamId,
                version.Value,
                cancellationToken)
            .ConfigureAwait(false);
        if (barrier.IsFailure)
        {
            return Result.Failure<Dictionary<string, string>>(barrier.Error);
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                "SELECT key, content FROM prompt_settings",
                connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                values[reader.GetString(0)] = reader.GetString(1);
            }

            return Result.Success(values);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure<Dictionary<string, string>>(Error.Failure(
                "prompt_setting.query.failed",
                "Prompt setting data could not be queried."));
        }
    }

    private static string GetValueOrDefault(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) && value.Length > 0
            ? value
            : PromptSettingsDefaults.Get(key);
}
