using AiCs.Domain.KnowledgeBases;
using Compendium.Core.Results;

namespace AiCs.Application.KnowledgeBases;

public sealed class KnowledgeBaseCommandService(
    TimeProvider clock,
    IKnowledgeBaseQueries queries,
    IKnowledgeBaseEventRepository repository) : IKnowledgeBaseCommandService
{
    public async Task<Result<KnowledgeBaseSummary>> CreateAsync(
        KnowledgeBaseCreateRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.Name))
        {
            return Result.Failure<KnowledgeBaseSummary>(Error.Validation(
                "knowledge_base.create.name_required",
                "A knowledge base name is required."));
        }

        var nextId = await repository.NextIdAsync(cancellationToken).ConfigureAwait(false);
        if (nextId.IsFailure)
        {
            return Result.Failure<KnowledgeBaseSummary>(nextId.Error);
        }

        var aggregate = KnowledgeBaseAggregate.Create(
            nextId.Value,
            Guid.NewGuid(),
            clock.GetUtcNow(),
            request.Name,
            request.Description ?? string.Empty);
        if (aggregate.IsFailure)
        {
            return Result.Failure<KnowledgeBaseSummary>(aggregate.Error);
        }

        var append = await repository.AppendAsync(
                aggregate.Value,
                0,
                cancellationToken)
            .ConfigureAwait(false);
        if (append.IsFailure)
        {
            return Result.Failure<KnowledgeBaseSummary>(append.Error);
        }

        var projection = await repository.WaitForProjectionAsync(
                KnowledgeBaseAggregate.StreamId(nextId.Value),
                aggregate.Value.AggregateVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (projection.IsFailure)
        {
            return Result.Failure<KnowledgeBaseSummary>(projection.Error);
        }

        return await GetSummaryAsync(nextId.Value, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<KnowledgeBaseSummary>> UpdateAsync(
        long id,
        KnowledgeBaseUpdateRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (id <= 0)
        {
            return Invalid<KnowledgeBaseSummary>();
        }

        var loaded = await repository.LoadAsync(id, cancellationToken).ConfigureAwait(false);
        if (loaded.IsFailure)
        {
            return Result.Failure<KnowledgeBaseSummary>(loaded.Error);
        }

        var aggregate = loaded.Value;
        var expectedVersion = aggregate.AggregateVersion;
        var update = aggregate.Update(
            Guid.NewGuid(),
            clock.GetUtcNow(),
            request.Name ?? aggregate.Name,
            request.Description ?? aggregate.Description,
            request.RagEnabled ?? aggregate.RagEnabled);
        if (update.IsFailure)
        {
            return Result.Failure<KnowledgeBaseSummary>(update.Error);
        }

        var append = await repository.AppendAsync(
                aggregate,
                expectedVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (append.IsFailure)
        {
            return Result.Failure<KnowledgeBaseSummary>(append.Error);
        }

        var projection = await repository.WaitForProjectionAsync(
                KnowledgeBaseAggregate.StreamId(id),
                aggregate.AggregateVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (projection.IsFailure)
        {
            return Result.Failure<KnowledgeBaseSummary>(projection.Error);
        }

        return await GetSummaryAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result> DeleteAsync(long id, CancellationToken cancellationToken)
    {
        if (id <= 0)
        {
            return Invalid();
        }

        var current = await queries.FindByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (current.IsFailure)
        {
            return Result.Failure(current.Error);
        }

        if (current.Value is null)
        {
            return Result.Success();
        }

        if (current.Value.DocumentCount != 0)
        {
            return Result.Failure(Error.Validation(
                "knowledge_base.documents_not_empty",
                "知识库包含文档，无法删除"));
        }

        var loaded = await repository.LoadAsync(id, cancellationToken).ConfigureAwait(false);
        if (loaded.IsFailure)
        {
            return Result.Failure(loaded.Error);
        }

        var aggregate = loaded.Value;
        var expectedVersion = aggregate.AggregateVersion;
        var deletion = aggregate.Delete(Guid.NewGuid(), clock.GetUtcNow());
        if (deletion.IsFailure)
        {
            return Result.Failure(deletion.Error);
        }

        if (deletion.Value.Count == 0)
        {
            return Result.Success();
        }

        var append = await repository.AppendAsync(
                aggregate,
                expectedVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (append.IsFailure)
        {
            return append;
        }

        return await repository.WaitForProjectionAsync(
                KnowledgeBaseAggregate.StreamId(id),
                aggregate.AggregateVersion,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Result<KnowledgeBaseSummary>> GetSummaryAsync(
        long id,
        CancellationToken cancellationToken)
    {
        var result = await queries.FindByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result.Failure<KnowledgeBaseSummary>(result.Error);
        }

        return result.Value is null
            ? Result.Failure<KnowledgeBaseSummary>(Error.Failure(
                "knowledge_base.not_found",
                "The knowledge base does not exist."))
            : Result.Success(result.Value);
    }

    private static Result Invalid() =>
        Result.Failure(Error.Validation(
            "knowledge_base.request.invalid",
            "A positive knowledge base ID is required."));

    private static Result<T> Invalid<T>() =>
        Result.Failure<T>(Error.Validation(
            "knowledge_base.request.invalid",
            "A positive knowledge base ID is required."));
}
