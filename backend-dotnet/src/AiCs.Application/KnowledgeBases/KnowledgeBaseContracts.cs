using AiCs.Domain.KnowledgeBases;
using Compendium.Core.Results;

namespace AiCs.Application.KnowledgeBases;

public sealed record KnowledgeBaseSummary(
    long Id,
    string Name,
    string Description,
    long DocumentCount,
    bool RagEnabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record KnowledgeBaseCreateRequest(string? Name, string? Description);

public sealed record KnowledgeBaseUpdateRequest(
    string? Name,
    string? Description,
    bool? RagEnabled);

public interface IKnowledgeBaseQueries
{
    Task<Result<KnowledgeBaseSummary?>> FindByIdAsync(
        long id,
        CancellationToken cancellationToken);

    Task<Result<IReadOnlyList<KnowledgeBaseSummary>>> ListAsync(
        CancellationToken cancellationToken);
}

public interface IKnowledgeBaseCommandService
{
    Task<Result<KnowledgeBaseSummary>> CreateAsync(
        KnowledgeBaseCreateRequest request,
        CancellationToken cancellationToken);

    Task<Result<KnowledgeBaseSummary>> UpdateAsync(
        long id,
        KnowledgeBaseUpdateRequest request,
        CancellationToken cancellationToken);

    Task<Result> DeleteAsync(long id, CancellationToken cancellationToken);
}

public interface IKnowledgeBaseEventRepository
{
    Task<Result<long>> NextIdAsync(CancellationToken cancellationToken);

    Task<Result<KnowledgeBaseAggregate>> LoadAsync(
        long id,
        CancellationToken cancellationToken);

    Task<Result> AppendAsync(
        KnowledgeBaseAggregate aggregate,
        long expectedVersion,
        CancellationToken cancellationToken);

    Task<Result> WaitForProjectionAsync(
        string streamId,
        long version,
        CancellationToken cancellationToken);
}
