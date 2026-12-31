using AiCs.Application.Conversations;
using AiCs.Application.AiChat;
using AiCs.Domain.Conversations;
using AiCs.Domain.Conversations.Events;
using AiCs.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Text.Json;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class AiGenerationOutboxTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task AiVisitorMessageCreatesOneJobWithCapturedConfiguration()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        var messageId = await AppendConversationMessageAsync(
            services, ConversationAggregate.AiChatMode, ConversationAggregate.UserMessageType, 9101);
        var humanMessageId = await AppendConversationMessageAsync(
            services, ConversationAggregate.HumanChatMode, ConversationAggregate.UserMessageType, null);
        var systemMessageId = await AppendConversationMessageAsync(
            services, ConversationAggregate.AiChatMode, ConversationAggregate.SystemMessageType, 9101);

        Assert.Equal(1, await ReadJobCountAsync(dataSource, messageId));
        Assert.Equal(9101, await ReadJobConfigurationIdAsync(
            dataSource, messageId));
        Assert.Equal(0, await ReadJobCountAsync(dataSource, humanMessageId));
        Assert.Equal(0, await ReadJobCountAsync(dataSource, systemMessageId));
    }

    [Fact]
    public async Task ClaimReturnsCapturedJobOnceAndReclaimsItAfterLeaseExpiry()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var messageId = await AppendConversationMessageAsync(
            services, ConversationAggregate.AiChatMode, ConversationAggregate.UserMessageType, 9101);
        var store = services.GetRequiredService<IAiGenerationJobStore>();
        var leaseDuration = TimeSpan.FromMinutes(1);

        var first = await store.ClaimNextAsync(leaseDuration, default);

        Assert.True(first.IsSuccess, first.Error?.Message);
        Assert.NotNull(first.Value);
        Assert.Equal(messageId, first.Value.SourceMessageId);
        Assert.Equal(9101, first.Value.AiConfigurationId);
        Assert.Equal(1, first.Value.AttemptCount);
        Assert.NotNull(first.Value.LeaseExpiresAt);
        Assert.Null((await store.ClaimNextAsync(leaseDuration, default)).Value);
        await using (var expire = services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
            "UPDATE ai_generation_jobs SET lease_expires_at=now()-interval '1 second' WHERE source_message_id=$1"))
        {
            expire.Parameters.AddWithValue(messageId);
            Assert.Equal(1, await expire.ExecuteNonQueryAsync());
        }

        var reclaimed = await store.ClaimNextAsync(leaseDuration, default);

        Assert.True(reclaimed.IsSuccess, reclaimed.Error?.Message);
        Assert.NotNull(reclaimed.Value);
        Assert.Equal(messageId, reclaimed.Value.SourceMessageId);
        Assert.Equal(2, reclaimed.Value.AttemptCount);
    }

    [Fact]
    public async Task ConcurrentClaimsLeaseDifferentSourceMessages()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var messageIds = new[]
        {
            await AppendConversationMessageAsync(
                services, ConversationAggregate.AiChatMode, ConversationAggregate.UserMessageType, 9101),
            await AppendConversationMessageAsync(
                services, ConversationAggregate.AiChatMode, ConversationAggregate.UserMessageType, 9101),
            await AppendConversationMessageAsync(
                services, ConversationAggregate.AiChatMode, ConversationAggregate.UserMessageType, 9101)
        };
        var store = services.GetRequiredService<IAiGenerationJobStore>();

        var claims = await Task.WhenAll(
            store.ClaimNextAsync(TimeSpan.FromMinutes(1), default),
            store.ClaimNextAsync(TimeSpan.FromMinutes(1), default),
            store.ClaimNextAsync(TimeSpan.FromMinutes(1), default));

        Assert.All(claims, claim => Assert.True(claim.IsSuccess, claim.Error?.Message));
        var claimedIds = claims.Select(claim => Assert.IsType<AiGenerationJob>(claim.Value).SourceMessageId).ToArray();
        Assert.Equal(3, claimedIds.Distinct().Count());
        Assert.Equal(messageIds.Order(), claimedIds.Order());
    }

    [Fact]
    public async Task SourceMessageCannotCreateDuplicateGenerationJobs()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        var messageId = await AppendConversationMessageAsync(
            services, ConversationAggregate.AiChatMode, ConversationAggregate.UserMessageType, 9101);
        await using var duplicate = dataSource.CreateCommand("""
            INSERT INTO ai_generation_jobs(
                source_message_id,conversation_id,ai_configuration_id,created_at,updated_at)
            SELECT source_message_id,conversation_id,ai_configuration_id,now(),now()
            FROM ai_generation_jobs WHERE source_message_id=$1
            """);
        duplicate.Parameters.AddWithValue(messageId);

        var error = await Assert.ThrowsAsync<PostgresException>(() => duplicate.ExecuteNonQueryAsync());

        Assert.Equal("23505", error.SqlState);
        Assert.Equal(1, await ReadJobCountAsync(dataSource, messageId));
    }

    [Fact]
    public async Task FailedMessageProjectionRollsBackMessageAndJobTogether()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync(),
            failProjectionAfterApplyAtVersion: 2);
        var services = host.Services;
        var repository = services.GetRequiredService<IConversationEventRepository>();
        var ids = services.GetRequiredService<IConversationIdGenerator>();
        var conversationId = (await ids.NextConversationIdAsync(default)).Value;
        host.AllowConversationForProjection(conversationId);
        var creationId = Guid.NewGuid();
        var createdPayload = await repository.ProtectPayloadAsync(
            conversationId,
            creationId,
            1,
            ConversationCreatedEvent.EventName,
            JsonSerializer.SerializeToUtf8Bytes(new ConversationCreatedPayload(
                42, null, null, null, null, null, null, null, null, 9101)),
            default);
        var aggregate = ConversationAggregate.Create(
            conversationId,
            ConversationAggregate.AiChatMode,
            DateTimeOffset.UtcNow,
            creationId,
            createdPayload.Value,
            aiConfigId: 9101).Value;
        Assert.True((await repository.AppendAsync(aggregate, 0, default)).IsSuccess);
        var worker = services.GetRequiredService<OrderedProjectionWorker>();
        await worker.StopAsync(default);

        aggregate = (await repository.LoadAsync(conversationId, default)).Value;
        var messageId = (await ids.NextMessageIdAsync(default)).Value;
        var messageEventId = Guid.NewGuid();
        var messagePayload = await repository.ProtectPayloadAsync(
            conversationId,
            messageEventId,
            2,
            ConversationMessageCreatedEvent.EventName,
            JsonSerializer.SerializeToUtf8Bytes(new MessageCreatedPayload(
                messageId, "hello", null, null, null, null, null)),
            default);
        Assert.True(aggregate.CreateMessage(
            0,
            false,
            ConversationAggregate.UserMessageType,
            messageEventId,
            messagePayload.Value,
            DateTimeOffset.UtcNow).IsSuccess);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        Assert.True((await repository.AppendAsync(aggregate, 1, timeout.Token)).IsFailure);
        var persisted = await repository.LoadAsync(conversationId, default);
        Assert.True(persisted.IsSuccess, persisted.Error?.Message);
        Assert.Equal(2, persisted.Value.AggregateVersion);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.ProcessStreamAsync(ConversationAggregate.StreamId(conversationId)));
        Assert.Empty((await services.GetRequiredService<IConversationQueries>()
            .MessagesAsync(conversationId, includeAiMessages: true)).Value);
        Assert.Equal(0, await ReadJobCountAsync(services.GetRequiredService<NpgsqlDataSource>(), messageId));

        await worker.ProcessStreamAsync(ConversationAggregate.StreamId(conversationId));

        Assert.Single((await services.GetRequiredService<IConversationQueries>()
            .MessagesAsync(conversationId, includeAiMessages: true)).Value);
        Assert.Equal(1, await ReadJobCountAsync(services.GetRequiredService<NpgsqlDataSource>(), messageId));
    }

    private static async Task<long> AppendConversationMessageAsync(
        IServiceProvider services, string chatMode, string messageType, long? aiConfigId)
    {
        var repository = services.GetRequiredService<IConversationEventRepository>();
        var ids = services.GetRequiredService<IConversationIdGenerator>();
        var conversationId = (await ids.NextConversationIdAsync(default)).Value;
        var creationId = Guid.NewGuid();
        var createdPayload = await repository.ProtectPayloadAsync(
            conversationId,
            creationId,
            1,
            ConversationCreatedEvent.EventName,
            JsonSerializer.SerializeToUtf8Bytes(new ConversationCreatedPayload(
                42, null, null, null, null, null, null, null, null, aiConfigId)),
            default);
        Assert.True(createdPayload.IsSuccess, createdPayload.Error?.Message);
        var aggregate = ConversationAggregate.Create(
            conversationId,
            chatMode,
            DateTimeOffset.UtcNow,
            creationId,
            createdPayload.Value,
            aiConfigId: aiConfigId).Value;
        var messageId = (await ids.NextMessageIdAsync(default)).Value;
        var messageEventId = Guid.NewGuid();
        var messagePayload = await repository.ProtectPayloadAsync(
            conversationId,
            messageEventId,
            2,
            ConversationMessageCreatedEvent.EventName,
            JsonSerializer.SerializeToUtf8Bytes(new MessageCreatedPayload(
                messageId, "hello", null, null, null, null, null)),
            default);
        Assert.True(messagePayload.IsSuccess, messagePayload.Error?.Message);
        Assert.True(aggregate.CreateMessage(
            0, false, messageType, messageEventId, messagePayload.Value, DateTimeOffset.UtcNow).IsSuccess);
        var append = await repository.AppendAsync(aggregate, 0, default);
        Assert.True(append.IsSuccess, append.Error?.Message);
        return messageId;
    }

    private static async Task<long> ReadJobCountAsync(NpgsqlDataSource dataSource, long messageId)
    {
        await using var exists = dataSource.CreateCommand("""
            SELECT to_regclass('public.ai_generation_jobs') IS NOT NULL
            """);
        if (await exists.ExecuteScalarAsync() is not true)
        {
            return 0;
        }

        await using var command = dataSource.CreateCommand(
            "SELECT count(*) FROM ai_generation_jobs WHERE source_message_id=$1");
        command.Parameters.AddWithValue(messageId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long?> ReadJobConfigurationIdAsync(
        NpgsqlDataSource dataSource, long messageId)
    {
        await using var exists = dataSource.CreateCommand("""
            SELECT to_regclass('public.ai_generation_jobs') IS NOT NULL
            """);
        if (await exists.ExecuteScalarAsync() is not true)
        {
            return null;
        }

        await using var command = dataSource.CreateCommand(
            "SELECT ai_configuration_id FROM ai_generation_jobs WHERE source_message_id=$1");
        command.Parameters.AddWithValue(messageId);
        return await command.ExecuteScalarAsync() as long?;
    }
}
