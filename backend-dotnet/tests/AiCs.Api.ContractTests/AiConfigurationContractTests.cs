using System.Net;
using System.Net.Http.Json;
using AiCs.Application.Users;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Api.ContractTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class AiConfigurationContractTests(PostgreSqlApiFixture fixture)
{
    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task ConfigurationCrudUsesGoFieldsAndSettingsPermission(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var owner = await factory.Services.GetRequiredService<UserCommandService>()
            .CreateAgentAsync("config-api-owner-" + Guid.NewGuid().ToString("N"), "test-password");
        Assert.True(owner.IsSuccess, owner.Error?.Message);
        var actorId = await ConversationControllerContractTests.SignInAsync(factory, client, "settings");
        const string apiKey = "api-contract-secret";
        var createResponse = await client.PostAsJsonAsync(
            $"{prefix}/agent/ai-config/{owner.Value.Id}",
            new
            {
                provider = "openai",
                api_url = "https://api.example.test/v1/chat/completions",
                api_key = apiKey,
                model = "model-a",
                model_type = "text",
                is_active = true,
                is_public = true,
                description = "contract"
            });
        var created = await ConversationControllerContractTests.JsonAsync(createResponse);
        var configurationId = created.GetProperty("id").GetInt64();
        Assert.Equal(owner.Value.Id, created.GetProperty("user_id").GetInt64());
        Assert.Equal("openai", created.GetProperty("provider").GetString());
        Assert.Equal("https://api.example.test/v1/chat/completions", created.GetProperty("api_url").GetString());
        Assert.Equal("model-a", created.GetProperty("model").GetString());
        Assert.Equal("text", created.GetProperty("model_type").GetString());
        Assert.Equal(string.Empty, created.GetProperty("protocol").GetString());
        Assert.True(created.GetProperty("is_active").GetBoolean());
        Assert.True(created.GetProperty("is_public").GetBoolean());
        Assert.Equal("contract", created.GetProperty("description").GetString());
        Assert.DoesNotContain("api_key", created.EnumerateObject().Select(property => property.Name));
        Assert.DoesNotContain(apiKey, created.GetRawText(), StringComparison.Ordinal);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", created.GetProperty("created_at").GetString());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", created.GetProperty("updated_at").GetString());

        var listed = await ConversationControllerContractTests.JsonAsync(
            await client.GetAsync($"{prefix}/agent/ai-config/{owner.Value.Id}"));
        var listedItem = Assert.Single(listed.EnumerateArray());
        Assert.Equal(configurationId, listedItem.GetProperty("id").GetInt64());
        var zeroOwnerList = await ConversationControllerContractTests.JsonAsync(
            await client.GetAsync($"{prefix}/agent/ai-config/0"));
        Assert.Empty(zeroOwnerList.EnumerateArray());

        var otherUserPathRead = await ConversationControllerContractTests.JsonAsync(
            await client.GetAsync($"{prefix}/agent/ai-config/{actorId}/{configurationId}"));
        Assert.Equal(owner.Value.Id, otherUserPathRead.GetProperty("user_id").GetInt64());

        var updated = await ConversationControllerContractTests.JsonAsync(
            await client.PutAsJsonAsync(
                $"{prefix}/agent/ai-config/{actorId}/{configurationId}",
                new { model = "model-b", description = "updated", is_active = false }));
        Assert.Equal("model-b", updated.GetProperty("model").GetString());
        Assert.Equal("updated", updated.GetProperty("description").GetString());
        Assert.False(updated.GetProperty("is_active").GetBoolean());
        Assert.DoesNotContain("api_key", updated.EnumerateObject().Select(property => property.Name));

        var emptyKeyResponse = await client.PutAsJsonAsync(
            $"{prefix}/agent/ai-config/{actorId}/{configurationId}",
            new { api_key = string.Empty });
        var emptyKeyError = await ConversationControllerContractTests.JsonAsync(
            emptyKeyResponse,
            HttpStatusCode.InternalServerError);
        Assert.Equal("API Key 不能为空", emptyKeyError.GetProperty("error").GetString());

        var missingRequiredField = await client.PostAsJsonAsync(
            $"{prefix}/agent/ai-config/{owner.Value.Id}",
            new
            {
                provider = string.Empty,
                api_url = "https://api.example.test",
                api_key = apiKey,
                model = "model-c"
            });
        var invalidCreate = await ConversationControllerContractTests.JsonAsync(
            missingRequiredField,
            HttpStatusCode.BadRequest);
        Assert.Equal("请求参数错误", invalidCreate.GetProperty("error").GetString());
        var missingOwner = await ConversationControllerContractTests.JsonAsync(
            await client.PostAsJsonAsync(
                $"{prefix}/agent/ai-config/0",
                new
                {
                    provider = "openai",
                    api_url = "https://api.example.test",
                    api_key = apiKey,
                    model = "model-c"
                }),
            HttpStatusCode.InternalServerError);
        Assert.Equal("用户不存在", missingOwner.GetProperty("error").GetString());

        var otherPrefix = prefix.Length == 0 ? "/api" : string.Empty;
        var alias = await ConversationControllerContractTests.JsonAsync(
            await client.GetAsync($"{otherPrefix}/agent/ai-config/{owner.Value.Id}/{configurationId}"));
        Assert.True(System.Text.Json.JsonElement.DeepEquals(updated, alias));

        var deleted = await ConversationControllerContractTests.JsonAsync(
            await client.DeleteAsync($"{prefix}/agent/ai-config/{actorId}/{configurationId}"));
        Assert.Equal("删除成功", deleted.GetProperty("message").GetString());
        var missing = await ConversationControllerContractTests.JsonAsync(
            await client.GetAsync($"{prefix}/agent/ai-config/{owner.Value.Id}/{configurationId}"),
            HttpStatusCode.NotFound);
        Assert.Equal("AI 配置不存在", missing.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ConfigurationEndpointsRequireSettingsPermission()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();

        var unauthenticated = await ConversationControllerContractTests.JsonAsync(
            await client.GetAsync("/agent/ai-config/1"),
            HttpStatusCode.Unauthorized);
        Assert.Equal("未授权访问，请登录", unauthenticated.GetProperty("error").GetString());

        await ConversationControllerContractTests.SignInAsync(factory, client, "chat");
        var forbidden = await ConversationControllerContractTests.JsonAsync(
            await client.GetAsync("/agent/ai-config/1"),
            HttpStatusCode.Forbidden);
        Assert.Equal("权限不足：缺少功能权限 settings", forbidden.GetProperty("error").GetString());
    }
}
