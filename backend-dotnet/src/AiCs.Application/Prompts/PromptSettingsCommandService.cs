using AiCs.Application.Users;
using AiCs.Domain.Prompts;
using Compendium.Core.Results;

namespace AiCs.Application.Prompts;

public sealed class PromptSettingsCommandService(
    TimeProvider clock,
    IUserQueries users,
    IPromptSettingsQueries queries,
    IPromptSettingsEventRepository repository) : IPromptSettingsCommandService
{
    public async Task<Result<PromptSettingView>> UpdateAsync(
        long actorUserId,
        long userId,
        string key,
        string content,
        CancellationToken cancellationToken)
    {
        if (actorUserId <= 0 || userId <= 0 || key is null || content is null)
        {
            return Result.Failure<PromptSettingView>(Error.Validation(
                "prompt_setting.request.invalid",
                "A positive actor and user ID, prompt key, and content are required."));
        }

        var actor = await users.GetByIdAsync(actorUserId, cancellationToken).ConfigureAwait(false);
        if (actor.IsFailure)
        {
            return Result.Failure<PromptSettingView>(actor.Error);
        }

        if (!string.Equals(actor.Value.Role, "admin", StringComparison.Ordinal))
        {
            return Result.Failure<PromptSettingView>(Error.Failure(
                "prompt_setting.forbidden",
                "Only administrators can update prompt settings."));
        }

        var loaded = await repository.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (loaded.IsFailure)
        {
            return Result.Failure<PromptSettingView>(loaded.Error);
        }

        var aggregate = loaded.Value;
        var expectedVersion = aggregate.AggregateVersion;
        var updated = aggregate.Set(key, content, Guid.NewGuid(), clock.GetUtcNow());
        if (updated.IsFailure)
        {
            return Result.Failure<PromptSettingView>(updated.Error);
        }

        var append = await repository.AppendAsync(aggregate, expectedVersion, cancellationToken)
            .ConfigureAwait(false);
        if (append.IsFailure)
        {
            return Result.Failure<PromptSettingView>(append.Error);
        }

        var projection = await repository.WaitForProjectionAsync(
                aggregate.AggregateVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (projection.IsFailure)
        {
            return Result.Failure<PromptSettingView>(projection.Error);
        }

        var value = await queries.GetValueAsync(key, cancellationToken).ConfigureAwait(false);
        return value.IsFailure
            ? Result.Failure<PromptSettingView>(value.Error)
            : Result.Success(new PromptSettingView(key, value.Value));
    }
}
