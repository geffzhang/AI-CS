using AiCs.Application.AiChat;
using AiCs.Application.Conversations;
using AiCs.Domain.Conversations;
using AiCs.Domain.Conversations.Events;
using AiCs.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Text.Json;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class AiReplyProjectionTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task CorrelatedAiReplyCompletesJobAndRebuildReplaysCompletion()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var (conversationId, sourceMessageId) = await CreateAiConversationWithVisitorMessageAsync(host);
        var repository = services.GetRequiredService<IConversationEventRepository>();
        var store = services.GetRequiredService<IAiGenerationJobStore>();
        var claimed = await store.ClaimNextAsync(TimeSpan.FromMinutes(1), default);
        Assert.True(claimed.IsSuccess, claimed.Error?.Message);
        Assert.Equal(sourceMessageId, claimed.Value?.SourceMessageId);

        var aggregate = (await repository.LoadAsync(conversationId, default)).Value;
        Assert.True(aggregate.ChangeChatMode(
            ConversationAggregate.HumanChatMode,
            null,
            Guid.NewGuid(),
            DateTimeOffset.UtcNow).IsSuccess);
        Assert.True((await repository.AppendAsync(aggregate, 2, default)).IsSuccess);
        aggregate = (await repository.LoadAsync(conversationId, default)).Value;
        var replyMessageId = (await services.GetRequiredService<IConversationIdGenerator>()
            .NextMessageIdAsync(default)).Value;
        var replyEventId = Guid.NewGuid();
        var payload = await repository.ProtectPayloadAsync(
            conversationId,
            replyEventId,
            4,
            ConversationMessageCreatedEvent.EventName,
            JsonSerializer.SerializeToUtf8Bytes(new MessageCreatedPayload(
                replyMessageId,
                "AI response",
                null,
                null,
                null,
                null,
                null,
                SourcesUsed: "",
                IsAiGenerationFailed: true,
                ReplyToMessageId: sourceMessageId)),
            default);
        var reply = aggregate.CreateAiReply(
            sourceMessageId, replyEventId, payload.Value, DateTimeOffset.UtcNow);
        Assert.True(reply.IsSuccess, reply.Error?.Message);
        var append = await repository.AppendAsync(aggregate, 3, default);
        Assert.True(append.IsSuccess, append.Error?.Message);

        await AssertReplyAndCompletedJobAsync(
            services.GetRequiredService<NpgsqlDataSource>(),
            conversationId,
            replyMessageId,
            sourceMessageId);
        var hasReply = await repository.HasAiReplyAsync(conversationId, sourceMessageId, default);
        Assert.True(hasReply.IsSuccess, hasReply.Error?.Message);
        Assert.True(hasReply.Value);
        var unrelatedReply = await repository.HasAiReplyAsync(conversationId, sourceMessageId + 100, default);
        Assert.True(unrelatedReply.IsSuccess, unrelatedReply.Error?.Message);
        Assert.False(unrelatedReply.Value);

        await using (var deleteProjection = services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
            "DELETE FROM messages WHERE id=$1"))
        {
            deleteProjection.Parameters.AddWithValue(replyMessageId);
            Assert.Equal(1, await deleteProjection.ExecuteNonQueryAsync());
        }

        Assert.True((await repository.HasAiReplyAsync(conversationId, sourceMessageId, default)).Value);
        await services.GetRequiredService<OrderedProjectionWorker>()
            .RebuildStreamAsync(ConversationAggregate.StreamId(conversationId));
        await AssertReplyAndCompletedJobAsync(
            services.GetRequiredService<NpgsqlDataSource>(),
            conversationId,
            replyMessageId,
            sourceMessageId);
    }

    [Fact]
    public async Task LegacyMessagePayloadDefaultsNewReplyFields()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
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
                42, null, null, null, null, null, null, null, null, null)),
            default);
        var aggregate = ConversationAggregate.Create(
            conversationId,
            ConversationAggregate.HumanChatMode,
            DateTimeOffset.UtcNow,
            creationId,
            createdPayload.Value).Value;
        var messageId = (await ids.NextMessageIdAsync(default)).Value;
        var eventId = Guid.NewGuid();
        var legacyPayload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            MessageId = messageId,
            Content = "legacy",
            FileUrl = (string?)null,
            FileType = (string?)null,
            FileName = (string?)null,
            FileSize = (long?)null,
            MimeType = (string?)null
        });
        var protectedPayload = await repository.ProtectPayloadAsync(
            conversationId,
            eventId,
            2,
            ConversationMessageCreatedEvent.EventName,
            legacyPayload,
            default);
        Assert.True(aggregate.CreateMessage(
            0,
            false,
            ConversationAggregate.UserMessageType,
            eventId,
            protectedPayload.Value,
            DateTimeOffset.UtcNow).IsSuccess);
        Assert.True((await repository.AppendAsync(aggregate, 0, default)).IsSuccess);

        await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
            SELECT sources_used,is_ai_generation_failed,reply_to_message_id
            FROM messages WHERE id=$1
            """);
        command.Parameters.AddWithValue(messageId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("", reader.GetString(0));
        Assert.False(reader.GetBoolean(1));
        Assert.True(reader.IsDBNull(2));
    }

    private static async Task<(long ConversationId, long MessageId)> CreateAiConversationWithVisitorMessageAsync(
        ConversationIntegrationTestHost host)
    {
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
        var sourceMessageId = (await ids.NextMessageIdAsync(default)).Value;
        var messageEventId = Guid.NewGuid();
        var messagePayload = await repository.ProtectPayloadAsync(
            conversationId,
            messageEventId,
            2,
            ConversationMessageCreatedEvent.EventName,
            JsonSerializer.SerializeToUtf8Bytes(new MessageCreatedPayload(
                sourceMessageId, "question", null, null, null, null, null)),
            default);
        Assert.True(aggregate.CreateMessage(
            0,
            false,
            ConversationAggregate.UserMessageType,
            messageEventId,
            messagePayload.Value,
            DateTimeOffset.UtcNow).IsSuccess);
        Assert.True((await repository.AppendAsync(aggregate, 0, default)).IsSuccess);
        return (conversationId, sourceMessageId);
    }

    private static async Task AssertReplyAndCompletedJobAsync(
        NpgsqlDataSource dataSource, long conversationId, long replyMessageId, long sourceMessageId)
    {
        await using (var message = dataSource.CreateCommand("""
            SELECT sender_id,sender_is_agent,message_type,chat_mode,sources_used,
                is_ai_generation_failed,reply_to_message_id
            FROM messages WHERE id=$1
            """))
        {
            message.Parameters.AddWithValue(replyMessageId);
            await using var reader = await message.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(0, reader.GetInt64(0));
            Assert.True(reader.GetBoolean(1));
            Assert.Equal(ConversationAggregate.UserMessageType, reader.GetString(2));
            Assert.Equal(ConversationAggregate.AiChatMode, reader.GetString(3));
            Assert.Equal("", reader.GetString(4));
            Assert.True(reader.GetBoolean(5));
            Assert.Equal(sourceMessageId, reader.GetInt64(6));
        }

        await using var job = dataSource.CreateCommand("""
            SELECT status,lease_expires_at FROM ai_generation_jobs WHERE source_message_id=$1
            """);
        job.Parameters.AddWithValue(sourceMessageId);
        await using var jobReader = await job.ExecuteReaderAsync();
        Assert.True(await jobReader.ReadAsync());
        Assert.Equal("completed", jobReader.GetString(0));
        Assert.True(jobReader.IsDBNull(1));

        await using var count = dataSource.CreateCommand(
            "SELECT count(*) FROM ai_generation_jobs WHERE conversation_id=$1");
        count.Parameters.AddWithValue(conversationId);
        Assert.Equal(1L, await count.ExecuteScalarAsync());
    }
}
