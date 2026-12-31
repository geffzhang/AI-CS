using AiCs.Application.Conversations;
using AiCs.Application.Users;
using AiCs.Domain.Conversations;
using AiCs.Domain.Conversations.Events;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Security.Cryptography;
using System.Text.Json;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class ConversationProjectionTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task AiFilteringAndRebuildLeaveSameVersionIdentityStreamIntact()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var projection = services.GetServices<IOrderedProjection>().Single(p => p.Name == "conversations");
        foreach (var malformed in new[] { "identity", "conversation:0", "conversation:-2", "conversation:01",
                     "conversation: 1", "conversation:9223372036854775808", "conversation:abc" })
        {
            Assert.False(projection.HandlesStream(malformed));
        }

        var user = await services.GetRequiredService<UserCommandService>()
            .CreateUserAsync("projection-agent", Guid.NewGuid().ToString("N"), "agent", ["chat"]);
        Assert.True(user.IsSuccess, user.Error?.Message);
        var ids = services.GetRequiredService<IConversationIdGenerator>();
        var repo = services.GetRequiredService<IConversationEventRepository>();
        var queries = services.GetRequiredService<IConversationQueries>();
        var id = (await ids.NextConversationIdAsync(default)).Value;
        host.AllowConversationForProjection(id);
        Assert.Null((await queries.FindOpenAsync(22)).Value);
        var eid = Guid.NewGuid();
        var payload = await repo.ProtectPayloadAsync(id, eid, 1, ConversationCreatedEvent.EventName,
            JsonSerializer.SerializeToUtf8Bytes(new ConversationCreatedPayload(22, null, null, null,
                null, null, null, null, null, 9101)), default);
        var aggregate = ConversationAggregate.Create(
            id,
            "ai",
            DateTimeOffset.UtcNow,
            eid,
            payload.Value,
            aiConfigId: 9101).Value;
        Assert.True((await repo.AppendAsync(aggregate, 0, default)).IsSuccess);
        var worker = services.GetRequiredService<OrderedProjectionWorker>();
        await worker.RebuildStreamAsync(ConversationAggregate.StreamId(id));
        await using var cursor = services.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
            SELECT projection_name,stream_id,stream_version FROM projection_cursors
            WHERE projection_name IN ('users','conversations') ORDER BY projection_name
            """);
        await using (var reader = await cursor.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(("conversations", ConversationAggregate.StreamId(id), 1L),
                (reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
            Assert.True(await reader.ReadAsync());
            Assert.Equal(("users", "identity", 1L), (reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
            Assert.False(await reader.ReadAsync());
        }

        Assert.Equal("projection-agent", (await services.GetRequiredService<IUserQueries>()
            .GetByIdAsync(user.Value.Id, default)).Value.Username);
        aggregate = (await repo.LoadAsync(id, default)).Value;
        var mid = (await ids.NextMessageIdAsync(default)).Value;
        eid = Guid.NewGuid();
        payload = await repo.ProtectPayloadAsync(id, eid, 2, ConversationMessageCreatedEvent.EventName,
            JsonSerializer.SerializeToUtf8Bytes(new MessageCreatedPayload(mid, "hidden", null, null, null, null, null)), default);
        Assert.True(aggregate.CreateMessage(0, false, "user_message", eid, payload.Value, DateTimeOffset.UtcNow).IsSuccess);
        Assert.True((await repo.AppendAsync(aggregate, 1, default)).IsSuccess);
        Assert.Empty((await queries.MessagesAsync(id)).Value);
        Assert.Equal(mid, Assert.Single((await queries.MessagesAsync(id, true)).Value).Id);
        Assert.Empty((await queries.ListAsync(user.Value.Id)).Value.Items);
    }

    [Fact]
    public async Task MixedHistoryRebuildPreservesMessageIdsReadStateAndIdentityCursor()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var repo = services.GetRequiredService<IConversationEventRepository>();
        var ids = services.GetRequiredService<IConversationIdGenerator>();
        var queries = services.GetRequiredService<IConversationQueries>();
        var worker = services.GetRequiredService<OrderedProjectionWorker>();
        var db = services.GetRequiredService<NpgsqlDataSource>();
        var id = (await ids.NextConversationIdAsync(default)).Value;
        host.AllowConversationForProjection(id);
        var stream = ConversationAggregate.StreamId(id);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var now = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var identity = await Cursor("users", "identity");
        var initialUnread = (await queries.ListAsync(42)).Value.TotalUnread;

        async Task<long> Cursor(string name, string key)
        {
            await using var command = db.CreateCommand(
                "SELECT stream_version FROM projection_cursors WHERE projection_name=$1 AND stream_id=$2");
            command.Parameters.AddWithValue(name);
            command.Parameters.AddWithValue(key);
            return (long?)await command.ExecuteScalarAsync() ?? 0;
        }

        async Task<ProtectedPayload> Protect(Guid eid, long version, string type, object value)
        {
            var result = await repo.ProtectPayloadAsync(id, eid, version, type,
                JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web), default);
            Assert.True(result.IsSuccess, result.Error?.Message);
            return result.Value;
        }

        var created = Guid.NewGuid();
        var aggregate = ConversationAggregate.Create(id, null, now, created,
            await Protect(created, 1, ConversationCreatedEvent.EventName,
                new ConversationCreatedPayload(9101, token, "docs", null, null, null, null, null, "Shanghai", null))).Value;

        async Task<long> Message(long sender, string content, string type = "user_message")
        {
            var mid = (await ids.NextMessageIdAsync(default)).Value;
            var eid = Guid.NewGuid();
            var version = aggregate.AggregateVersion + 1;
            var payload = await Protect(eid, version, ConversationMessageCreatedEvent.EventName,
                new MessageCreatedPayload(mid, content, "/manual", "document", "manual.pdf", 12, "application/pdf"));
            // Clock skew: the agent's reply has a later timestamp but a smaller ID than the reopen message.
            var sentAt = now.AddSeconds(sender == 42 ? 10 : version);
            Assert.True(aggregate.CreateMessage(sender, sender != 0, type, eid, payload, sentAt).IsSuccess);
            return mid;
        }

        var contact = Guid.NewGuid();
        Assert.True(aggregate.UpdateContact([ConversationContactField.Email], contact,
            await Protect(contact, 2, ConversationContactUpdatedEvent.EventName,
                new ConversationContactUpdatedPayload("visitor@example.test", null, null)), now.AddSeconds(2)).IsSuccess);
        var metadata = Guid.NewGuid();
        Assert.True(aggregate.UpdateMetadata([ConversationMetadataField.Browser], metadata,
            await Protect(metadata, 3, ConversationMetadataUpdatedEvent.EventName,
                new ConversationMetadataUpdatedPayload(null, null, "Chrome", null, null, null, null)), now.AddSeconds(3)).IsSuccess);
        var system = await Message(0, "opened", "system_message");
        var visitor = await Message(0, "hello");
        var agent = await Message(42, "reply");
        Assert.True(aggregate.MarkMessagesRead([visitor], true, now.AddSeconds(7)).IsSuccess);
        Assert.True(aggregate.Close(now.AddSeconds(8)).IsSuccess);
        var append = await repo.AppendAsync(aggregate, 0, default);
        Assert.True(append.IsSuccess, append.Error?.Message);
        Assert.Equal("closed", (await queries.DetailAsync(id)).Value.Status);
        foreach (var searchStatus in new[] { "open", "closed", "all" })
        {
            Assert.DoesNotContain((await queries.SearchAsync("hello", 42, searchStatus)).Value, x => x.Id == id);
        }
        aggregate = (await repo.LoadAsync(id, default)).Value;
        var previous = aggregate.AggregateVersion;
        var reopened = await Message(0, "new question");
        Assert.True((await repo.AppendAsync(aggregate, previous, default)).IsSuccess);
        Assert.True((await repo.WaitForProjectionAsync(stream, previous + 1, default)).IsSuccess);
        var detail = (await queries.DetailAsync(id)).Value;
        Assert.Equal("open", detail.Status);
        Assert.Equal("Shanghai", detail.Location);
        Assert.Equal("Chrome", detail.Browser);
        Assert.Equal("visitor@example.test", detail.Email);
        Assert.Equal(42, detail.AgentId);
        Assert.Equal(1, detail.UnreadCount);
        Assert.Equal(agent, detail.LastMessage?.Id);
        Assert.Equal(id, (await queries.FindOpenAsync(9101)).Value?.Id);
        Assert.True((await queries.ValidateTokenAsync(id, token)).Value);
        Assert.False((await queries.ValidateTokenAsync(id, "invalid")).Value);
        Assert.Equal("conversation.not_found", (await queries.ValidateTokenAsync(long.MaxValue, token)).Error.Code);
        var messages = (await queries.MessagesAsync(id)).Value;
        Assert.Equal([system, visitor, reopened, agent], messages.Select(m => m.Id));
        Assert.True(messages[0].IsRead);
        Assert.Equal(now.AddSeconds(7), messages[1].ReadAt);
        Assert.Equal("manual.pdf", messages[1].FileName);
        Assert.Equal(12, messages[1].FileSize);
        Assert.Equal([agent], (await queries.UnreadIdsAsync(id, false)).Value);
        Assert.Equal([reopened], (await queries.UnreadIdsAsync(id, true)).Value);
        var read = (await queries.ReadResultAsync(id, true, [visitor], now.AddSeconds(7))).Value;
        Assert.Equal(1, read.UnreadCount);
        Assert.Equal(1, read.Updated);
        Assert.Equal([visitor], read.MessageIds);
        var page = (await queries.ListAsync(42)).Value;
        Assert.Equal(1, page.Page);
        Assert.Equal(50, page.PageSize);
        Assert.Equal(initialUnread + 1, page.TotalUnread);
        var summary = Assert.Single(page.Items, x => x.Id == id);
        Assert.True(summary.HasParticipated);
        Assert.Equal(reopened, summary.LastMessage?.Id);
        Assert.Equal(100, (await queries.ListAsync(42, pageSize: 101)).Value.PageSize);
        Assert.True((await queries.SearchAsync("", 42)).IsFailure);
        var match = Assert.Single((await queries.SearchAsync("HELLO", 43)).Value, x => x.Id == id);
        Assert.False(match.HasParticipated);
        Assert.Equal(reopened, match.LastMessage?.Id);
        Assert.Contains((await queries.SearchAsync("9101", 42)).Value, x => x.Id == id);
        await worker.RebuildStreamAsync(stream);
        Assert.Equal(detail, (await queries.DetailAsync(id)).Value);
        Assert.Equal(messages.ToArray(), (await queries.MessagesAsync(id)).Value.ToArray());
        Assert.Equal(previous + 1, await Cursor("conversations", stream));
        Assert.Equal(identity, await Cursor("users", "identity"));
    }
}
