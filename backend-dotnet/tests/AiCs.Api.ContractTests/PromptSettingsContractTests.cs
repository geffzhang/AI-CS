using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiCs.Application.Users;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Api.ContractTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class PromptSettingsContractTests(PostgreSqlApiFixture fixture)
{
    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task PromptRoutesPreserveWrapperDefaultsAndAdministratorUpdates(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var admin = await factory.Services.GetRequiredService<UserCommandService>().CreateUserAsync(
            "prompt-api-admin-" + Guid.NewGuid().ToString("N"),
            "test-password",
            "admin",
            []);
        Assert.True(admin.IsSuccess, admin.Error?.Message);
        SignIn(factory, client, admin.Value.Id);

        const string defaultNoKb =
            "你是一个智能客服助手。当前未使用知识库，请仅基于你的知识回答用户问题。\n\n用户问题：\n{{user_message}}\n\n请简洁、友好地回答。若无法回答，可建议用户联系人工客服。";
        const string defaultFailure = "AI客服好像出了点差错，请联系人工客服解决";
        var initial = await ConversationControllerContractTests.JsonAsync(
            await client.GetAsync($"{prefix}/agent/prompts?user_id={admin.Value.Id}"));
        Assert.Equal(["prompts"], initial.EnumerateObject().Select(property => property.Name));
        var prompts = initial.GetProperty("prompts");
        Assert.Equal(2, prompts.GetArrayLength());
        Assert.Equal(defaultNoKb, Assert.Single(prompts.EnumerateArray(),
            item => item.GetProperty("key").GetString() == "no_kb_prompt")
            .GetProperty("content").GetString());
        Assert.Equal(defaultFailure, Assert.Single(prompts.EnumerateArray(),
            item => item.GetProperty("key").GetString() == "ai_fail_reply")
            .GetProperty("content").GetString());

        var saved = await ConversationControllerContractTests.JsonAsync(
            await client.PutAsJsonAsync(
                $"{prefix}/agent/prompts",
                new { user_id = admin.Value.Id, key = "no_kb_prompt", content = "Answer {{user_message}}" }));
        Assert.Equal(["message"], saved.EnumerateObject().Select(property => property.Name));
        Assert.Equal("保存成功", saved.GetProperty("message").GetString());

        var cleared = await ConversationControllerContractTests.JsonAsync(
            await client.PutAsJsonAsync(
                $"{prefix}/agent/prompts",
                new { user_id = admin.Value.Id, key = "no_kb_prompt", content = string.Empty }));
        Assert.Equal("保存成功", cleared.GetProperty("message").GetString());
        var afterClear = await ConversationControllerContractTests.JsonAsync(
            await client.GetAsync($"{prefix}/agent/prompts?user_id={admin.Value.Id}"));
        Assert.Equal(defaultNoKb, Assert.Single(afterClear.GetProperty("prompts").EnumerateArray(),
            item => item.GetProperty("key").GetString() == "no_kb_prompt")
            .GetProperty("content").GetString());

        var unsupported = await ConversationControllerContractTests.JsonAsync(
            await client.PutAsJsonAsync(
                $"{prefix}/agent/prompts",
                new { user_id = admin.Value.Id, key = "rag_prompt", content = "not supported" }),
            HttpStatusCode.BadRequest);
        Assert.Equal("不支持的提示词 key", unsupported.GetProperty("error").GetString());

        var invalidUser = await ConversationControllerContractTests.JsonAsync(
            await client.GetAsync($"{prefix}/agent/prompts?user_id=invalid"),
            HttpStatusCode.BadRequest);
        Assert.Equal("user_id 不合法", invalidUser.GetProperty("error").GetString());
    }

    [Fact]
    public async Task PromptWritesRequireAnAdministratorEvenWithPromptsPermission()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var userId = await ConversationControllerContractTests.SignInAsync(factory, client, "prompts");

        var denied = await ConversationControllerContractTests.JsonAsync(
            await client.PutAsJsonAsync(
                "/agent/prompts",
                new { user_id = userId, key = "ai_fail_reply", content = "custom" }),
            HttpStatusCode.Forbidden);
        Assert.Equal("权限不足，只有管理员才能执行此操作", denied.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task PromptWritesWithoutPromptsPermissionReturnFeaturePermissionError(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var userId = await ConversationControllerContractTests.SignInAsync(factory, client, "chat");

        var denied = await ConversationControllerContractTests.JsonAsync(
            await client.PutAsJsonAsync(
                $"{prefix}/agent/prompts",
                new { user_id = userId, key = "ai_fail_reply", content = "custom" }),
            HttpStatusCode.Forbidden);
        Assert.Equal("权限不足：缺少功能权限 prompts", denied.GetProperty("error").GetString());
    }

    private static void SignIn(ApiTestFactory factory, HttpClient client, long userId)
    {
        var token = factory.Services.GetRequiredService<AiCs.Application.Authentication.AgentTokenService>()
            .Generate(userId);
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.Token);
    }
}
