using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiCs.Application.Authentication;
using AiCs.Application.Users;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Api.ContractTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class ConversationControllerContractTests(PostgreSqlApiFixture fixture)
{
    internal static async Task<long> SignInAsync(ApiTestFactory factory, HttpClient client, string permission)
    {
        var user = await factory.Services.GetRequiredService<UserCommandService>().CreateUserAsync(
            $"chat-{Guid.NewGuid():N}", Guid.NewGuid().ToString("N"), "agent", [permission]);
        Assert.True(user.IsSuccess, user.Error?.Message);
        var token = factory.Services.GetRequiredService<AgentTokenService>().Generate(user.Value.Id);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token.Token);
        return user.Value.Id;
    }

    internal static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        using (response)
        {
            Assert.Equal(status, response.StatusCode);
            Assert.Equal("application/json; charset=utf-8", response.Content.Headers.ContentType?.ToString());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task VisitorAccessMetadataAndAgentQueriesMatchGo(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var visitor = Random.Shared.NextInt64(1, long.MaxValue);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", " , 192.0.2.1, 192.0.2.2");
        client.DefaultRequestHeaders.Add("X-Real-IP", "192.0.2.3");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Chrome/101 Safari/101 Edg/101 (Windows NT 10.0)");
        var init = await JsonAsync(await client.PostAsJsonAsync(prefix + "/conversation/init",
            new { visitor_id = visitor, website = "docs", os = "provided" }));
        var id = init.GetProperty("conversation_id").GetInt64();
        var token = init.GetProperty("access_token").GetString()!;
        var path = $"{prefix}/conversations/{id}";
        client.DefaultRequestHeaders.Add("X-User-Id", "1");
        await JsonAsync(await client.GetAsync(path), HttpStatusCode.Forbidden);
        await JsonAsync(await client.GetAsync(prefix + "/conversations"), HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Add("X-Conversation-Token", "wrong");
        await JsonAsync(await client.GetAsync($"{path}?access_token={token}"), HttpStatusCode.Forbidden);
        client.DefaultRequestHeaders.Remove("X-Conversation-Token");
        var detail = await JsonAsync(await client.GetAsync($"{path}?access_token={token}"));
        Assert.Equal("provided", detail.GetProperty("os").GetString());
        Assert.Equal("Edge", detail.GetProperty("browser").GetString());
        Assert.Equal("192.0.2.1", detail.GetProperty("ip_address").GetString());
        Assert.Equal("", detail.GetProperty("location").GetString());
        Assert.False(detail.TryGetProperty("access_token", out _));
        Assert.Equal("Visitor opened the page [docs]", detail.GetProperty("last_message").GetProperty("content").GetString());
        client.DefaultRequestHeaders.Add("X-Conversation-Token", token);
        var otherPrefix = prefix == "" ? "/api" : "";
        var alias = await JsonAsync(await client.GetAsync($"{otherPrefix}/conversations/{id}"));
        Assert.True(JsonElement.DeepEquals(detail, alias));
        var contact = await JsonAsync(await client.PutAsJsonAsync(path + "/contact", new { email = " contact@test.example " }));
        Assert.Equal("contact@test.example", contact.GetProperty("email").GetString());
        Assert.Equal(3, contact.EnumerateObject().Count());
        await SignInAsync(factory, client, "chat");
        var page = await JsonAsync(await client.GetAsync(prefix + "/conversations"));
        Assert.Equal(50, page.GetProperty("page_size").GetInt32());
        Assert.Contains(page.GetProperty("items").EnumerateArray(), x => x.GetProperty("id").GetInt64() == id);
        var search = await JsonAsync(await client.GetAsync($"{prefix}/conversations/search?q={visitor}"));
        Assert.Equal(id, search[0].GetProperty("id").GetInt64());
        Assert.False(search[0].TryGetProperty("chat_mode", out _));
        var emptyStatus = await JsonAsync(await client.GetAsync($"{prefix}/conversations/search?q={visitor}&status="));
        Assert.True(JsonElement.DeepEquals(search, emptyStatus));
        var emptyPage = await JsonAsync(await client.GetAsync(prefix + "/conversations?status="));
        Assert.True(JsonElement.DeepEquals(page, emptyPage));
        var spaces = await JsonAsync(await client.GetAsync(prefix + "/conversations/search?q=%20"));
        Assert.Contains(spaces.EnumerateArray(), x => x.GetProperty("id").GetInt64() == id);
        Assert.True((await JsonAsync(await client.PostAsync(path + "/close", null))).GetProperty("ok").GetBoolean());
    }

    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task PermissionsAndUnsupportedOperationsHaveExplicitErrors(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        async Task Error(HttpResponseMessage response, HttpStatusCode status, string message) =>
            Assert.Equal(message, (await JsonAsync(response, status)).GetProperty("error").GetString());

        var models = await JsonAsync(await client.GetAsync(prefix + "/conversations/ai-models"));
        Assert.True(models.GetProperty("models").ValueKind == System.Text.Json.JsonValueKind.Array);
        await Error(await client.PostAsJsonAsync(prefix + "/conversation/init", new { visitor_id = 7, chat_mode = "ai" }),
            HttpStatusCode.InternalServerError, "AI 模式需要选择模型配置");
        await JsonAsync(await client.PostAsJsonAsync(prefix + "/conversation/init", new { visitor_id = 7, chat_mode = "other" }),
            HttpStatusCode.BadRequest);
        await Error(await client.GetAsync(prefix + "/conversations/0"), HttpStatusCode.BadRequest, "会话ID不合法");
        await Error(await client.GetAsync(prefix + "/conversations/9223372036854775807"), HttpStatusCode.NotFound, "会话不存在");
        await Error(await client.PostAsync(prefix + "/conversations/internal", null), HttpStatusCode.Unauthorized, "未授权访问，请登录");
        await SignInAsync(factory, client, "kb_test");
        await Error(await client.GetAsync(prefix + "/conversations"), HttpStatusCode.Forbidden, "权限不足：缺少功能权限 chat");
        const string unsupported = "内部知识库会话暂未实现";
        await Error(await client.GetAsync(prefix + "/conversations?type=internal"), HttpStatusCode.NotImplemented, unsupported);
        await Error(await client.PostAsync(prefix + "/conversations/internal", null), HttpStatusCode.NotImplemented, unsupported);
        await SignInAsync(factory, client, "chat");
        await Error(await client.GetAsync(prefix + "/conversations?type=internal"), HttpStatusCode.Forbidden, "权限不足：缺少功能权限 kb_test");
        await Error(await client.GetAsync(prefix + "/conversations/search?q=test&type=internal"), HttpStatusCode.NotImplemented, unsupported);
        await Error(await client.GetAsync(prefix + "/conversations/search?q=%20&type=internal"), HttpStatusCode.NotImplemented, unsupported);
        await Error(await client.GetAsync(prefix + "/conversations/search"), HttpStatusCode.BadRequest, "搜索关键词不能为空");
    }
}
