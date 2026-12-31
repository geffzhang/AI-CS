using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiCs.Api.Realtime;
using AiCs.Application.Authentication;
using AiCs.Application.Users;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Api.ContractTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class ConversationWebSocketContractTests(PostgreSqlApiFixture fixture)
{
    [Fact]
    public async Task HandshakesRejectMalformedAndUnauthorizedRequestsBeforeUpgrade()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();

        await AssertErrorAsync(client, "/ws", HttpStatusCode.BadRequest, "conversation_id 不能为空");
        await AssertErrorAsync(client, "/api/ws?conversation_id=invalid",
            HttpStatusCode.BadRequest, "无效的 conversation_id");
        await AssertErrorAsync(client, "/ws?conversation_id=4294967296",
            HttpStatusCode.BadRequest, "无效的 conversation_id");

        var conversation = await CreateConversationAsync(client);
        var id = conversation.Id.ToString(CultureInfo.InvariantCulture);
        await AssertErrorAsync(client, $"/ws?conversation_id={id}",
            HttpStatusCode.Unauthorized, "access_token 无效或缺失");
        await AssertErrorAsync(client, $"/api/ws?conversation_id={id}&is_visitor=false",
            HttpStatusCode.BadRequest, "agent_id 不能为空");
        await AssertErrorAsync(client, $"/ws?conversation_id={id}&is_visitor=false&agent_id=0",
            HttpStatusCode.BadRequest, "无效的 agent_id");
        await AssertErrorAsync(client, $"/api/ws?conversation_id={id}&is_visitor=false&agent_id=1",
            HttpStatusCode.Unauthorized, "ws_token 无效或已过期");
    }

    [Fact]
    public async Task VisitorSocketUsesTokenHeaderFallbackAndServerBoundTypingIdentity()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var conversation = await CreateConversationAsync(client);
        var id = conversation.Id.ToString(CultureInfo.InvariantCulture);

        await AssertErrorAsync(
            client,
            $"/ws?conversation_id={id}&access_token=invalid",
            HttpStatusCode.Unauthorized,
            "access_token 无效或缺失",
            request => request.Headers.TryAddWithoutValidation("X-Conversation-Token", conversation.Token));

        using var socket = await ConnectSocketAsync(
            factory,
            "/api/ws",
            $"conversation_id={id}&is_visitor=1",
            visitorToken: conversation.Token,
            origin: "https://embedded-widget.example");
        await SendTextAsync(socket,
            """{"type":"typing_draft","conversation_id":999,"data":{"sender_id":987,"sender_is_agent":true,"text":" hello ","seq":{"n":3}}}""");

        using var frame = await ReceiveFrameAsync(socket);
        var root = frame.RootElement;
        AssertPropertyNames(root, "conversation_id", "data", "type");
        Assert.Equal("typing_draft", root.GetProperty("type").GetString());
        Assert.Equal(conversation.Id, root.GetProperty("conversation_id").GetInt64());

        var data = root.GetProperty("data");
        AssertPropertyNames(data, "sender_id", "sender_is_agent", "text", "seq");
        Assert.Equal(0, data.GetProperty("sender_id").GetInt64());
        Assert.False(data.GetProperty("sender_is_agent").GetBoolean());
        Assert.Equal("hello", data.GetProperty("text").GetString());
        Assert.Equal(3, data.GetProperty("seq").GetProperty("n").GetInt32());
        await CloseSocketAsync(socket);
    }

    [Fact]
    public async Task AgentSocketRequiresChatPermissionAndOnlineAgentsAreDistinct()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var conversation = await CreateConversationAsync(client);
        var agent = await CreateUserAsync(factory, "agent", ["chat"]);
        var otherAgent = await CreateUserAsync(factory, "agent", ["chat"]);
        var noChatAgent = await CreateUserAsync(factory, "agent", ["kb_test"]);
        var admin = await CreateUserAsync(factory, "admin", []);
        var id = conversation.Id.ToString(CultureInfo.InvariantCulture);

        await AssertErrorAsync(
            client,
            $"/ws?conversation_id={id}&is_visitor=false&agent_id={otherAgent.User.Id}&ws_token={Uri.EscapeDataString(agent.Token)}",
            HttpStatusCode.Unauthorized,
            "ws_token 无效或已过期");
        await AssertErrorAsync(
            client,
            $"/api/ws?conversation_id={id}&is_visitor=false&agent_id=4000000000&ws_token={Uri.EscapeDataString(
                factory.Services.GetRequiredService<AgentTokenService>().Generate(4_000_000_000).Token)}",
            HttpStatusCode.Unauthorized,
            "客服身份无效");
        await AssertErrorAsync(
            client,
            $"/ws?conversation_id={id}&is_visitor=false&agent_id={noChatAgent.User.Id}&ws_token={Uri.EscapeDataString(noChatAgent.Token)}",
            HttpStatusCode.Forbidden,
            "权限不足：缺少功能权限 chat");

        using var firstTab = await ConnectSocketAsync(
            factory,
            "/ws",
            AgentQuery(conversation.Id, agent.User.Id, agent.Token),
            userIdHeader: otherAgent.User.Id.ToString(CultureInfo.InvariantCulture));
        using var joinFrame = await ReceiveFrameAsync(firstTab);
        Assert.Equal("new_message", joinFrame.RootElement.GetProperty("type").GetString());
        Assert.Equal(agent.User.Id, joinFrame.RootElement.GetProperty("data").GetProperty("sender_id").GetInt64());
        Assert.True(joinFrame.RootElement.GetProperty("data").GetProperty("sender_is_agent").GetBoolean());
        Assert.Equal("system_message", joinFrame.RootElement.GetProperty("data").GetProperty("message_type").GetString());

        using var secondTab = await ConnectSocketAsync(
            factory,
            "/api/ws",
            AgentQuery(conversation.Id, agent.User.Id, agent.Token));
        var hub = factory.Services.GetRequiredService<ConversationWebSocketHub>();
        await WaitUntilAsync(() => hub.GetOnlineAgentIds().Count == 1);

        foreach (var path in new[] { "/visitor/online-agents", "/api/visitor/online-agents" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            var onlineAgents = body.GetProperty("agents");
            Assert.Equal(1, onlineAgents.GetArrayLength());
            var onlineAgent = onlineAgents[0];
            AssertPropertyNames(onlineAgent, "id", "nickname", "avatar_url");
            Assert.Equal(agent.User.Id, onlineAgent.GetProperty("id").GetInt64());
            Assert.Equal(agent.User.Nickname, onlineAgent.GetProperty("nickname").GetString());
            Assert.Equal(agent.User.AvatarUrl, onlineAgent.GetProperty("avatar_url").GetString());
        }

        using var authenticatedClient = CreateAuthenticatedClient(factory, agent.Token);
        using var messagesResponse = await authenticatedClient.GetAsync($"/messages?conversation_id={id}");
        Assert.Equal(HttpStatusCode.OK, messagesResponse.StatusCode);
        var messages = await messagesResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, messages.EnumerateArray().Count(message =>
            message.GetProperty("sender_id").GetInt64() == agent.User.Id
            && message.GetProperty("message_type").GetString() == "system_message"));

        using var adminSocket = await ConnectSocketAsync(
            factory,
            "/ws",
            AgentQuery(conversation.Id, admin.User.Id, admin.Token));
        using var adminJoin = await ReceiveFrameAsync(adminSocket);
        Assert.Equal(admin.User.Id, adminJoin.RootElement.GetProperty("data").GetProperty("sender_id").GetInt64());

        await CloseSocketAsync(secondTab);
        await CloseSocketAsync(firstTab);
        await CloseSocketAsync(adminSocket);
        await WaitUntilAsync(() => hub.GetOnlineAgentIds().Count == 0);

        using var emptyResponse = await client.GetAsync("/visitor/online-agents");
        var emptyBody = await emptyResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(emptyBody.GetProperty("agents").EnumerateArray());
    }

    [Fact]
    public async Task VisitorPresenceAndMessageReadEventsFollowConnectionLifecycle()
    {
        await using var factory = fixture.CreateFactory();
        using var visitorClient = factory.CreateClient();
        var conversation = await CreateConversationAsync(visitorClient);
        visitorClient.DefaultRequestHeaders.Add("X-Conversation-Token", conversation.Token);
        var agent = await CreateUserAsync(factory, "agent", ["chat"]);
        using var agentClient = CreateAuthenticatedClient(factory, agent.Token);

        using var agentSocket = await ConnectSocketAsync(
            factory,
            "/ws",
            AgentQuery(conversation.Id, agent.User.Id, agent.Token));
        using var joinFrame = await ReceiveFrameAsync(agentSocket);
        Assert.Equal("new_message", joinFrame.RootElement.GetProperty("type").GetString());

        var lastSeenBefore = await GetLastSeenAtAsync(visitorClient, conversation.Id);
        using var visitorOne = await ConnectSocketAsync(
            factory, "/api/ws", $"conversation_id={conversation.Id}", visitorToken: conversation.Token);
        using var onlineOne = await ReceiveFrameAsync(agentSocket);
        AssertVisitorStatus(onlineOne.RootElement, conversation.Id, isOnline: true, visitorCount: 1);

        using var visitorTwo = await ConnectSocketAsync(
            factory, "/ws", $"conversation_id={conversation.Id}", visitorToken: conversation.Token);
        using var onlineTwo = await ReceiveFrameAsync(agentSocket);
        AssertVisitorStatus(onlineTwo.RootElement, conversation.Id, isOnline: true, visitorCount: 2);
        var lastSeenWhileOnline = await GetLastSeenAtAsync(visitorClient, conversation.Id);
        Assert.NotNull(lastSeenWhileOnline);
        if (lastSeenBefore is not null)
        {
            Assert.True(lastSeenWhileOnline > lastSeenBefore);
        }

        using var messageResponse = await visitorClient.PostAsJsonAsync("/messages", new
        {
            conversation_id = conversation.Id,
            content = "hello from visitor",
            sender_is_agent = false
        });
        Assert.Equal(HttpStatusCode.OK, messageResponse.StatusCode);
        var createdMessage = await messageResponse.Content.ReadFromJsonAsync<JsonElement>();
        var messageId = createdMessage.GetProperty("id").GetInt64();

        using var visitorMessageOne = await ReceiveFrameAsync(visitorOne);
        using var visitorMessageTwo = await ReceiveFrameAsync(visitorTwo);
        using var agentMessageRoom = await ReceiveFrameAsync(agentSocket);
        using var agentMessageGlobal = await ReceiveFrameAsync(agentSocket);
        foreach (var frame in new[] { visitorMessageOne, visitorMessageTwo, agentMessageRoom, agentMessageGlobal })
        {
            Assert.Equal("new_message", frame.RootElement.GetProperty("type").GetString());
            Assert.Equal(messageId, frame.RootElement.GetProperty("data").GetProperty("id").GetInt64());
        }

        using var readResponse = await agentClient.PutAsJsonAsync("/messages/read", new
        {
            conversation_id = conversation.Id,
            reader_is_agent = true
        });
        Assert.Equal(HttpStatusCode.OK, readResponse.StatusCode);
        using var visitorReadOne = await ReceiveFrameAsync(visitorOne);
        using var visitorReadTwo = await ReceiveFrameAsync(visitorTwo);
        using var agentRead = await ReceiveFrameAsync(agentSocket);
        foreach (var frame in new[] { visitorReadOne, visitorReadTwo, agentRead })
        {
            Assert.Equal("messages_read", frame.RootElement.GetProperty("type").GetString());
            var data = frame.RootElement.GetProperty("data");
            Assert.Contains(messageId, data.GetProperty("message_ids").EnumerateArray().Select(value => value.GetInt64()));
            Assert.True(data.GetProperty("reader_is_agent").GetBoolean());
            Assert.Equal(conversation.Id, data.GetProperty("conversation_id").GetInt64());
            Assert.True(data.TryGetProperty("read_at", out _));
            Assert.True(data.TryGetProperty("unread_count", out _));
        }

        var hub = factory.Services.GetRequiredService<ConversationWebSocketHub>();
        await CloseSocketAsync(visitorOne);
        await WaitUntilAsync(() => hub.VisitorConnectionCount(conversation.Id) == 1);
        await CloseSocketAsync(visitorTwo);
        using var offline = await ReceiveFrameAsync(agentSocket);
        AssertVisitorStatus(offline.RootElement, conversation.Id, isOnline: false, visitorCount: 0);
        var lastSeenAfterDisconnect = await GetLastSeenAtAsync(visitorClient, conversation.Id);
        Assert.NotNull(lastSeenAfterDisconnect);
        Assert.True(lastSeenAfterDisconnect > lastSeenWhileOnline);
    }

    private static async Task<(long Id, string Token)> CreateConversationAsync(HttpClient client)
    {
        var body = await ConversationControllerContractTests.JsonAsync(
            await client.PostAsJsonAsync("/conversation/init", new
            {
                visitor_id = Random.Shared.NextInt64(1, long.MaxValue)
            }));
        return (body.GetProperty("conversation_id").GetInt64(), body.GetProperty("access_token").GetString()!);
    }

    private static async Task<(UserSummary User, string Token)> CreateUserAsync(
        ApiTestFactory factory,
        string role,
        IReadOnlyList<string> permissions)
    {
        var result = await factory.Services.GetRequiredService<UserCommandService>().CreateUserAsync(
            $"ws-{Guid.NewGuid():N}",
            "test-password",
            role,
            permissions);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return (result.Value, factory.Services.GetRequiredService<AgentTokenService>().Generate(result.Value.Id).Token);
    }

    private static HttpClient CreateAuthenticatedClient(ApiTestFactory factory, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string AgentQuery(long conversationId, long agentId, string token) =>
        $"conversation_id={conversationId}&is_visitor=false&agent_id={agentId}&ws_token={Uri.EscapeDataString(token)}";

    private static async Task AssertErrorAsync(
        HttpClient client,
        string path,
        HttpStatusCode status,
        string error,
        Action<HttpRequestMessage>? configure = null)
    {
        using var response = await SendHandshakeAsync(client, path, configure);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/json; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(error, body.GetProperty("error").GetString());
    }

    private static async Task<HttpResponseMessage> SendHandshakeAsync(
        HttpClient client,
        string path,
        Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Connection", "Upgrade");
        request.Headers.TryAddWithoutValidation("Upgrade", "websocket");
        request.Headers.TryAddWithoutValidation("Sec-WebSocket-Version", "13");
        request.Headers.TryAddWithoutValidation(
            "Sec-WebSocket-Key",
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
        request.Headers.TryAddWithoutValidation("Origin", "https://embedded-widget.example");
        configure?.Invoke(request);
        return await client.SendAsync(request);
    }

    private static async Task<WebSocket> ConnectSocketAsync(
        ApiTestFactory factory,
        string path,
        string query,
        string? visitorToken = null,
        string? userIdHeader = null,
        string origin = "https://embedded-widget.example")
    {
        var client = factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers["Origin"] = origin;
            if (visitorToken is not null)
            {
                request.Headers["X-Conversation-Token"] = visitorToken;
            }

            if (userIdHeader is not null)
            {
                request.Headers["X-User-Id"] = userIdHeader;
            }
        };

        var uri = new UriBuilder(factory.Server.BaseAddress)
        {
            Scheme = "ws",
            Path = path,
            Query = query
        }.Uri;
        return await client.ConnectAsync(uri, CancellationToken.None);
    }

    private static async Task SendTextAsync(WebSocket socket, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static async Task<JsonDocument> ReceiveFrameAsync(WebSocket socket)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var message = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellation.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw new InvalidOperationException("The WebSocket closed before the expected frame arrived.");
            }

            message.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        Assert.Equal(WebSocketMessageType.Text, result.MessageType);
        return JsonDocument.Parse(message.ToArray());
    }

    private static Task CloseSocketAsync(WebSocket socket) =>
        socket.State == WebSocketState.Open
            ? socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "test complete", CancellationToken.None)
            : Task.CompletedTask;

    private static async Task<DateTimeOffset?> GetLastSeenAtAsync(HttpClient client, long conversationId)
    {
        using var response = await client.GetAsync($"/conversations/{conversationId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var lastSeenAt = body.GetProperty("last_seen_at");
        return lastSeenAt.ValueKind == JsonValueKind.Null
            ? null
            : DateTimeOffset.Parse(lastSeenAt.GetString()!, CultureInfo.InvariantCulture);
    }

    private static void AssertVisitorStatus(
        JsonElement root,
        long conversationId,
        bool isOnline,
        int visitorCount)
    {
        Assert.Equal("visitor_status_update", root.GetProperty("type").GetString());
        Assert.Equal(conversationId, root.GetProperty("conversation_id").GetInt64());
        var data = root.GetProperty("data");
        Assert.Equal(conversationId, data.GetProperty("conversation_id").GetInt64());
        Assert.Equal(isOnline, data.GetProperty("is_online").GetBoolean());
        Assert.Equal(visitorCount, data.GetProperty("visitor_count").GetInt32());
    }

    private static void AssertPropertyNames(JsonElement element, params string[] expected)
    {
        Assert.Equal(
            expected.Order(StringComparer.Ordinal),
            element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }
    }
}
