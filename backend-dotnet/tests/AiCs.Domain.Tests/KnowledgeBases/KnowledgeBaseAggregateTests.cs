using AiCs.Domain.KnowledgeBases;
using AiCs.Domain.KnowledgeBases.Events;
using Compendium.Core.Domain.Events;

namespace AiCs.Domain.Tests.KnowledgeBases;

public sealed class KnowledgeBaseAggregateTests
{
    private static readonly DateTimeOffset Now =
        new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly Guid CreateEventId =
        Guid.Parse("0233598c-0ac0-474d-bba5-1f5c3ecb4435");

    private static readonly Guid UpdateEventId =
        Guid.Parse("04b3dcc4-9aa5-46a4-9526-2dcf82bd0c29");

    private static readonly Guid DeleteEventId =
        Guid.Parse("c4f6179f-b15b-42cb-b7a5-9d7de875bfde");

    [Fact]
    public void CreateDefaultsRagToEnabledAndDoesNotNormalizeName()
    {
        var result = KnowledgeBaseAggregate.Create(
            42,
            CreateEventId,
            Now,
            "  ",
            "fixture description");

        Assert.True(result.IsSuccess, result.Error?.Message);
        var aggregate = result.Value;
        var created = Assert.IsType<KnowledgeBaseCreatedEvent>(
            Assert.Single(aggregate.PendingEvents));

        Assert.Equal(42, aggregate.Id);
        Assert.Equal("  ", aggregate.Name);
        Assert.Equal("fixture description", aggregate.Description);
        Assert.True(aggregate.RagEnabled);
        Assert.Equal(Now, aggregate.CreatedAt);
        Assert.Equal(Now, aggregate.UpdatedAt);
        Assert.False(aggregate.IsDeleted);
        Assert.Equal(1, aggregate.AggregateVersion);
        Assert.Equal("knowledge-base:42", created.AggregateId);
        Assert.Equal("knowledge_base", created.AggregateType);
        Assert.Equal(CreateEventId, created.EventId);
    }

    [Fact]
    public void CreateRejectsEmptyNameAndInvalidIdentity()
    {
        Assert.True(KnowledgeBaseAggregate.Create(
            42, CreateEventId, Now, string.Empty, string.Empty).IsFailure);
        Assert.True(KnowledgeBaseAggregate.Create(
            0, CreateEventId, Now, "name", string.Empty).IsFailure);
        Assert.True(KnowledgeBaseAggregate.Create(
            42, Guid.Empty, Now, "name", string.Empty).IsFailure);
    }

    [Fact]
    public void UpdateEmitsFullStateAtNextVersionAndPreservesCreationTime()
    {
        var aggregate = CreateKnowledgeBase();
        var updatedAt = Now.AddMinutes(1);

        var result = aggregate.Update(
            UpdateEventId,
            updatedAt,
            "updated name",
            "updated description",
            false);

        Assert.True(result.IsSuccess, result.Error?.Message);
        var updated = Assert.IsType<KnowledgeBaseUpdatedEvent>(Assert.Single(result.Value));
        Assert.Equal(2, updated.AggregateVersion);
        Assert.Equal(UpdateEventId, updated.EventId);
        Assert.Equal("updated name", updated.Name);
        Assert.Equal("updated description", updated.Description);
        Assert.False(updated.RagEnabled);
        Assert.Equal("updated name", aggregate.Name);
        Assert.Equal("updated description", aggregate.Description);
        Assert.False(aggregate.RagEnabled);
        Assert.Equal(Now, aggregate.CreatedAt);
        Assert.Equal(updatedAt, aggregate.UpdatedAt);
    }

    [Fact]
    public void UpdateRejectsEmptyName()
    {
        var aggregate = CreateKnowledgeBase();

        var result = aggregate.Update(
            UpdateEventId,
            Now.AddMinutes(1),
            string.Empty,
            "description",
            true);

        Assert.True(result.IsFailure);
        Assert.Equal(1, aggregate.AggregateVersion);
    }

    [Fact]
    public void DeleteIsIdempotentAndPreventsLaterUpdates()
    {
        var aggregate = CreateKnowledgeBase();

        var deleted = aggregate.Delete(DeleteEventId, Now.AddMinutes(1));
        var repeatedDelete = aggregate.Delete(Guid.NewGuid(), Now.AddMinutes(2));
        var update = aggregate.Update(
            UpdateEventId,
            Now.AddMinutes(3),
            "name",
            "description",
            true);

        Assert.True(deleted.IsSuccess, deleted.Error?.Message);
        Assert.IsType<KnowledgeBaseDeletedEvent>(Assert.Single(deleted.Value));
        Assert.True(aggregate.IsDeleted);
        Assert.Equal(2, aggregate.AggregateVersion);
        Assert.True(repeatedDelete.IsSuccess);
        Assert.Empty(repeatedDelete.Value);
        Assert.True(update.IsFailure);
        Assert.Equal(2, aggregate.AggregateVersion);
    }

    [Fact]
    public void RestoreReplaysUpdatesAndDeletionWithoutPendingEvents()
    {
        var aggregate = CreateKnowledgeBase();
        Assert.True(aggregate.Update(
            UpdateEventId,
            Now.AddMinutes(1),
            "updated",
            "description",
            false).IsSuccess);
        Assert.True(aggregate.Delete(DeleteEventId, Now.AddMinutes(2)).IsSuccess);

        var restored = KnowledgeBaseAggregate.Restore(42, aggregate.PendingEvents);

        Assert.True(restored.IsSuccess, restored.Error?.Message);
        Assert.Equal("updated", restored.Value.Name);
        Assert.Equal("description", restored.Value.Description);
        Assert.False(restored.Value.RagEnabled);
        Assert.Equal(Now, restored.Value.CreatedAt);
        Assert.Equal(Now.AddMinutes(1), restored.Value.UpdatedAt);
        Assert.True(restored.Value.IsDeleted);
        Assert.Equal(3, restored.Value.AggregateVersion);
        Assert.Empty(restored.Value.PendingEvents);
    }

    [Fact]
    public void RestoreRejectsNonconsecutiveEventVersions()
    {
        var created = CreateKnowledgeBase().PendingEvents.Single();
        var skippedVersion = new KnowledgeBaseUpdatedEvent(
            Guid.NewGuid(),
            42,
            3,
            Now.AddMinutes(1),
            "name",
            "description",
            true);

        var restored = KnowledgeBaseAggregate.Restore(
            42,
            new DomainEventBase[] { created, skippedVersion });

        Assert.True(restored.IsFailure);
    }

    private static KnowledgeBaseAggregate CreateKnowledgeBase()
    {
        var result = KnowledgeBaseAggregate.Create(
            42,
            CreateEventId,
            Now,
            "initial",
            "description");

        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }
}
