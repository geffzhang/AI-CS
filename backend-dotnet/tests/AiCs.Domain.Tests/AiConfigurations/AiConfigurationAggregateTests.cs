using AiCs.Domain.AiConfigurations;
using AiCs.Domain.AiConfigurations.Events;
using AiCs.Domain.Users.Events;

namespace AiCs.Domain.Tests.AiConfigurations;

public sealed class AiConfigurationAggregateTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);

    private static readonly Guid CreateEventId =
        Guid.Parse("0233598c-0ac0-474d-bba5-1f5c3ecb4435");

    private static readonly Guid UpdateEventId =
        Guid.Parse("04b3dcc4-9aa5-46a4-9526-2dcf82bd0c29");

    private static readonly Guid TransferEventId =
        Guid.Parse("a8863f9e-4736-41e1-a0df-efbb168e9545");

    private static readonly Guid DeleteEventId =
        Guid.Parse("c4f6179f-b15b-42cb-b7a5-9d7de875bfde");

    [Theory]
    [InlineData(0, 12)]
    [InlineData(-1, 12)]
    [InlineData(12, 0)]
    [InlineData(12, -1)]
    public void CreateRequiresPositiveConfigurationAndOwnerIds(long id, long ownerUserId)
    {
        var result = AiConfigurationAggregate.Create(
            id,
            ownerUserId,
            CreateEventId,
            Now,
            Payload);

        Assert.True(result.IsFailure);
    }

    [Fact]
    public void CreateEmitsProtectedEventWithConfigurationStreamMetadata()
    {
        var result = AiConfigurationAggregate.Create(
            42,
            12,
            CreateEventId,
            Now,
            Payload);

        Assert.True(result.IsSuccess, result.Error?.Message);
        var aggregate = result.Value;
        var created = Assert.IsType<AiConfigurationCreatedEvent>(
            Assert.Single(aggregate.PendingEvents));

        Assert.Equal(42, aggregate.Id);
        Assert.Equal(12, aggregate.OwnerUserId);
        Assert.False(aggregate.IsDeleted);
        Assert.Equal(1, aggregate.AggregateVersion);
        Assert.Equal("ai-configuration:42", created.AggregateId);
        Assert.Equal("ai_configuration", created.AggregateType);
        Assert.Equal(CreateEventId, created.EventId);
        Assert.Equal(Payload, created.ProtectedPayload);
        Assert.DoesNotContain(
            "ApiKey",
            created.GetType().GetProperties().Select(property => property.Name));
    }

    [Fact]
    public void UpdateRequiresProtectedPayloadAndEmitsNextVersion()
    {
        var aggregate = CreateConfiguration();

        var updated = aggregate.Update(
            UpdateEventId,
            Now.AddMinutes(1),
            Payload);

        Assert.True(updated.IsSuccess, updated.Error?.Message);
        var updateEvent = Assert.IsType<AiConfigurationUpdatedEvent>(
            Assert.Single(updated.Value));
        Assert.Equal(2, updateEvent.AggregateVersion);
        Assert.Equal(UpdateEventId, updateEvent.EventId);
        Assert.Equal(Payload, updateEvent.ProtectedPayload);
    }

    [Fact]
    public void TransferOwnershipChangesOwnerAndEmitsOneEvent()
    {
        var aggregate = CreateConfiguration();

        var transferred = aggregate.TransferOwnership(
            99,
            TransferEventId,
            Now.AddMinutes(1));

        Assert.True(transferred.IsSuccess, transferred.Error?.Message);
        var transferEvent = Assert.IsType<AiConfigurationOwnershipTransferredEvent>(
            Assert.Single(transferred.Value));
        Assert.Equal(12, transferEvent.PreviousOwnerUserId);
        Assert.Equal(99, transferEvent.NewOwnerUserId);
        Assert.Equal(99, aggregate.OwnerUserId);
        Assert.Equal(2, aggregate.AggregateVersion);
    }

    [Fact]
    public void TransferToCurrentOwnerIsIdempotent()
    {
        var aggregate = CreateConfiguration();

        var transferred = aggregate.TransferOwnership(
            12,
            TransferEventId,
            Now.AddMinutes(1));

        Assert.True(transferred.IsSuccess, transferred.Error?.Message);
        Assert.Empty(transferred.Value);
        Assert.Equal(1, aggregate.AggregateVersion);
    }

    [Fact]
    public void DeletePreventsLaterUpdates()
    {
        var aggregate = CreateConfiguration();

        var deleted = aggregate.Delete(DeleteEventId, Now.AddMinutes(1));
        var updated = aggregate.Update(
            UpdateEventId,
            Now.AddMinutes(2),
            Payload);

        Assert.True(deleted.IsSuccess, deleted.Error?.Message);
        Assert.True(aggregate.IsDeleted);
        Assert.IsType<AiConfigurationDeletedEvent>(Assert.Single(deleted.Value));
        Assert.True(updated.IsFailure);
        Assert.Equal(2, aggregate.AggregateVersion);
    }

    [Fact]
    public void RestoreReplaysOwnershipAndDeletionStateWithoutPendingEvents()
    {
        var aggregate = CreateConfiguration();
        Assert.True(aggregate.TransferOwnership(99, TransferEventId, Now.AddMinutes(1)).IsSuccess);
        Assert.True(aggregate.Delete(DeleteEventId, Now.AddMinutes(2)).IsSuccess);

        var restored = AiConfigurationAggregate.Restore(42, aggregate.PendingEvents);

        Assert.True(restored.IsSuccess, restored.Error?.Message);
        Assert.Equal(99, restored.Value.OwnerUserId);
        Assert.True(restored.Value.IsDeleted);
        Assert.Equal(3, restored.Value.AggregateVersion);
        Assert.Empty(restored.Value.PendingEvents);
    }

    private static AiConfigurationAggregate CreateConfiguration()
    {
        var result = AiConfigurationAggregate.Create(
            42,
            12,
            CreateEventId,
            Now,
            Payload);

        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    private static ProtectedPayload Payload => new(1, "nonce", "ciphertext", "tag");
}
