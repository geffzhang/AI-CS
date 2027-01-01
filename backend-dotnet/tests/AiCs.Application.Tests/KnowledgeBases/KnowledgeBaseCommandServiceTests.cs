using AiCs.Application.KnowledgeBases;
using AiCs.Domain.KnowledgeBases;
using AiCs.Domain.KnowledgeBases.Events;
using Compendium.Core.Domain.Events;
using Compendium.Core.Results;

namespace AiCs.Application.Tests.KnowledgeBases;

public sealed class KnowledgeBaseCommandServiceTests
{
    private static readonly DateTimeOffset Now =
        new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CreateDefaultsDescriptionAndRagAndAppendsAtVersionZero()
    {
        var queries = new FakeQueries
        {
            FindResult = Result.Success<KnowledgeBaseSummary?>(Summary())
        };
        var repository = new FakeRepository();
        var service = CreateService(queries, repository);

        var result = await service.CreateAsync(
            new KnowledgeBaseCreateRequest("new knowledge base", null),
            CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, repository.AppendCalls);
        Assert.Equal(0, repository.LastExpectedVersion);
        Assert.Equal(KnowledgeBaseAggregate.StreamId(12), repository.LastWaitStreamId);
        var aggregate = Assert.IsType<KnowledgeBaseAggregate>(repository.AppendedAggregate);
        var created = Assert.IsType<KnowledgeBaseCreatedEvent>(Assert.Single(aggregate.PendingEvents));
        Assert.Equal(string.Empty, created.Description);
        Assert.True(created.RagEnabled);
    }

    [Fact]
    public async Task UpdateMergesOnlyProvidedFields()
    {
        var aggregate = CreateKnowledgeBase();
        var queries = new FakeQueries
        {
            FindResult = Result.Success<KnowledgeBaseSummary?>(Summary(name: "changed"))
        };
        var repository = new FakeRepository(aggregate);
        var service = CreateService(queries, repository);

        var result = await service.UpdateAsync(
            12,
            new KnowledgeBaseUpdateRequest("changed", null, null),
            CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, repository.AppendCalls);
        Assert.Equal(1, repository.LastExpectedVersion);
        var updated = Assert.IsType<KnowledgeBaseUpdatedEvent>(aggregate.PendingEvents[^1]);
        Assert.Equal("changed", updated.Name);
        Assert.Equal("original description", updated.Description);
        Assert.True(updated.RagEnabled);
    }

    [Fact]
    public async Task EmptyUpdateStillAppendsAnUpdateEvent()
    {
        var aggregate = CreateKnowledgeBase();
        var queries = new FakeQueries
        {
            FindResult = Result.Success<KnowledgeBaseSummary?>(Summary())
        };
        var repository = new FakeRepository(aggregate);
        var service = CreateService(queries, repository);

        var result = await service.UpdateAsync(
            12,
            new KnowledgeBaseUpdateRequest(null, null, null),
            CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, repository.AppendCalls);
        Assert.IsType<KnowledgeBaseUpdatedEvent>(aggregate.PendingEvents[^1]);
        Assert.Equal(2, aggregate.AggregateVersion);
    }

    [Fact]
    public async Task ProjectionBarrierFailureIsPropagatedWithoutQueryingProjection()
    {
        var queries = new FakeQueries
        {
            FindResult = Result.Success<KnowledgeBaseSummary?>(Summary())
        };
        var repository = new FakeRepository
        {
            WaitResult = Result.Failure(Error.Failure("projection.timeout", "projection timeout"))
        };
        var service = CreateService(queries, repository);

        var result = await service.CreateAsync(
            new KnowledgeBaseCreateRequest("new", null),
            CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal("projection.timeout", result.Error.Code);
        Assert.Equal(0, queries.FindCalls);
    }

    [Fact]
    public async Task DeleteOfMissingKnowledgeBaseIsSuccessfulWithoutLoadingOrAppending()
    {
        var queries = new FakeQueries
        {
            FindResult = Result.Success<KnowledgeBaseSummary?>(null)
        };
        var repository = new FakeRepository();
        var service = CreateService(queries, repository);

        var result = await service.DeleteAsync(12, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(0, repository.LoadCalls);
        Assert.Equal(0, repository.AppendCalls);
    }

    [Fact]
    public async Task DeleteWithProjectedDocumentsDoesNotAppendDeleteEvent()
    {
        var queries = new FakeQueries
        {
            FindResult = Result.Success<KnowledgeBaseSummary?>(Summary(documentCount: 1))
        };
        var repository = new FakeRepository();
        var service = CreateService(queries, repository);

        var result = await service.DeleteAsync(12, CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal("知识库包含文档，无法删除", result.Error.Message);
        Assert.Equal(0, repository.LoadCalls);
        Assert.Equal(0, repository.AppendCalls);
    }

    [Fact]
    public async Task DeleteWithoutProjectedDocumentsAppendsAndWaitsForTombstone()
    {
        var aggregate = CreateKnowledgeBase();
        var queries = new FakeQueries
        {
            FindResult = Result.Success<KnowledgeBaseSummary?>(Summary(documentCount: 0))
        };
        var repository = new FakeRepository(aggregate);
        var service = CreateService(queries, repository);

        var result = await service.DeleteAsync(12, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, repository.AppendCalls);
        Assert.Equal(1, repository.LastExpectedVersion);
        Assert.Equal(KnowledgeBaseAggregate.StreamId(12), repository.LastWaitStreamId);
        Assert.IsType<KnowledgeBaseDeletedEvent>(aggregate.PendingEvents[^1]);
    }

    private static KnowledgeBaseCommandService CreateService(
        FakeQueries queries,
        FakeRepository repository) =>
        new(new FixedTimeProvider(Now), queries, repository);

    private static KnowledgeBaseAggregate CreateKnowledgeBase()
    {
        var result = KnowledgeBaseAggregate.Create(
            12,
            Guid.NewGuid(),
            Now,
            "original",
            "original description");
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    private static KnowledgeBaseSummary Summary(
        string name = "knowledge base",
        long documentCount = 0) =>
        new(12, name, "description", documentCount, true, Now, Now);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeQueries : IKnowledgeBaseQueries
    {
        public Result<KnowledgeBaseSummary?> FindResult { get; set; } =
            Result.Success<KnowledgeBaseSummary?>(null);

        public int FindCalls { get; private set; }

        public Task<Result<KnowledgeBaseSummary?>> FindByIdAsync(
            long id,
            CancellationToken cancellationToken)
        {
            FindCalls++;
            return Task.FromResult(FindResult);
        }

        public Task<Result<IReadOnlyList<KnowledgeBaseSummary>>> ListAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeRepository(KnowledgeBaseAggregate? aggregate = null)
        : IKnowledgeBaseEventRepository
    {
        public Result<long> NextIdResult { get; set; } = Result.Success(12L);

        public Result AppendResult { get; set; } = Result.Success();

        public Result WaitResult { get; set; } = Result.Success();

        public KnowledgeBaseAggregate? AppendedAggregate { get; private set; }

        public long LastExpectedVersion { get; private set; } = -1;

        public string? LastWaitStreamId { get; private set; }

        public int LoadCalls { get; private set; }

        public int AppendCalls { get; private set; }

        public Task<Result<long>> NextIdAsync(CancellationToken cancellationToken) =>
            Task.FromResult(NextIdResult);

        public Task<Result<KnowledgeBaseAggregate>> LoadAsync(
            long id,
            CancellationToken cancellationToken)
        {
            LoadCalls++;
            return Task.FromResult(aggregate is null
                ? Result.Failure<KnowledgeBaseAggregate>(
                    Error.Failure("knowledge_base.not_found", "not found"))
                : Result.Success(aggregate));
        }

        public Task<Result> AppendAsync(
            KnowledgeBaseAggregate updatedAggregate,
            long expectedVersion,
            CancellationToken cancellationToken)
        {
            AppendCalls++;
            AppendedAggregate = updatedAggregate;
            LastExpectedVersion = expectedVersion;
            return Task.FromResult(AppendResult);
        }

        public Task<Result> WaitForProjectionAsync(
            string streamId,
            long version,
            CancellationToken cancellationToken)
        {
            LastWaitStreamId = streamId;
            return Task.FromResult(WaitResult);
        }
    }
}
