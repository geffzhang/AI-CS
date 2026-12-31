using System.Net;
using System.Net.Http.Json;
using AiCs.Application.Conversations;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Api.ContractTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class MessageWebSearchContractTests(PostgreSqlApiFixture fixture)
{
    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task UnsupportedWebSearchDoesNotPersistMessageOrEvent(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var initialized = await ConversationControllerContractTests.JsonAsync(
            await client.PostAsJsonAsync(prefix + "/conversation/init", new
            {
                visitor_id = Random.Shared.NextInt64(1, long.MaxValue)
            }));
        var conversationId = initialized.GetProperty("conversation_id").GetInt64();
        var token = initialized.GetProperty("access_token").GetString()!;
        var messages = factory.Services.GetRequiredService<IConversationQueries>();
        var events = factory.Services.GetRequiredService<IConversationEventRepository>();
        var beforeAggregate = await events.LoadAsync(conversationId, CancellationToken.None);
        var beforeMessages = await messages.MessagesAsync(conversationId, includeAiMessages: true);
        Assert.True(beforeAggregate.IsSuccess, beforeAggregate.Error?.Message);
        Assert.True(beforeMessages.IsSuccess, beforeMessages.Error?.Message);

        var unauthorized = await ConversationControllerContractTests.JsonAsync(
            await client.PostAsJsonAsync(prefix + "/messages", new
            {
                conversation_id = conversationId,
                content = "search this",
                need_web_search = true
            }),
            HttpStatusCode.Forbidden);
        Assert.Equal("无权限访问该会话", unauthorized.GetProperty("error").GetString());

        client.DefaultRequestHeaders.Add("X-Conversation-Token", token);
        var invalid = await ConversationControllerContractTests.JsonAsync(
            await client.PostAsJsonAsync(prefix + "/messages", new
            {
                conversation_id = conversationId,
                content = "",
                need_web_search = true
            }),
            HttpStatusCode.BadRequest);
        Assert.Equal("消息内容或文件不能同时为空", invalid.GetProperty("error").GetString());

        var unsupported = await ConversationControllerContractTests.JsonAsync(
            await client.PostAsJsonAsync(prefix + "/messages", new
            {
                conversation_id = conversationId,
                content = "search this",
                need_web_search = true
            }),
            HttpStatusCode.NotImplemented);
        Assert.Equal("联网搜索暂未实现", unsupported.GetProperty("error").GetString());

        var afterAggregate = await events.LoadAsync(conversationId, CancellationToken.None);
        var afterMessages = await messages.MessagesAsync(conversationId, includeAiMessages: true);
        Assert.True(afterAggregate.IsSuccess, afterAggregate.Error?.Message);
        Assert.True(afterMessages.IsSuccess, afterMessages.Error?.Message);
        Assert.Equal(beforeAggregate.Value.AggregateVersion, afterAggregate.Value.AggregateVersion);
        Assert.Equal(beforeMessages.Value.Select(message => message.Id), afterMessages.Value.Select(message => message.Id));
    }
}
