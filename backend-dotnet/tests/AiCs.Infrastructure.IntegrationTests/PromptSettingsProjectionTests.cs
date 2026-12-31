using AiCs.Application.Prompts;
using AiCs.Application.Users;
using AiCs.Domain.Prompts;
using AiCs.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class PromptSettingsProjectionTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task MissingAndEmptyFailurePromptUseThePinnedDefault()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var queries = services.GetRequiredService<IPromptSettingsQueries>();
        const string defaultFailure =
            "AI客服好像出了点差错，请联系人工客服解决";
        const string defaultNoKb =
            "你是一个智能客服助手。当前未使用知识库，请仅基于你的知识回答用户问题。\n\n用户问题：\n{{user_message}}\n\n请简洁、友好地回答。若无法回答，可建议用户联系人工客服。";

        var missing = await queries.GetValueAsync("ai_fail_reply", CancellationToken.None);
        Assert.True(missing.IsSuccess, missing.Error?.Message);
        Assert.Equal(defaultFailure, missing.Value);
        var missingNoKb = await queries.GetValueAsync("no_kb_prompt", CancellationToken.None);
        Assert.True(missingNoKb.IsSuccess, missingNoKb.Error?.Message);
        Assert.Equal(defaultNoKb, missingNoKb.Value);

        var admin = await services.GetRequiredService<UserCommandService>()
            .CreateUserAsync("prompt-admin-" + Guid.NewGuid().ToString("N"), "test-password", "admin", []);
        Assert.True(admin.IsSuccess, admin.Error?.Message);
        var command = services.GetRequiredService<PromptSettingsCommandService>();
        var updated = await command.UpdateAsync(
            admin.Value.Id,
            admin.Value.Id,
            "ai_fail_reply",
            string.Empty,
            CancellationToken.None);
        Assert.True(updated.IsSuccess, updated.Error?.Message);
        var clearedNoKb = await command.UpdateAsync(
            admin.Value.Id,
            admin.Value.Id,
            "no_kb_prompt",
            string.Empty,
            CancellationToken.None);
        Assert.True(clearedNoKb.IsSuccess, clearedNoKb.Error?.Message);

        var empty = await queries.GetValueAsync("ai_fail_reply", CancellationToken.None);
        Assert.True(empty.IsSuccess, empty.Error?.Message);
        Assert.Equal(defaultFailure, empty.Value);
        var emptyNoKb = await queries.GetValueAsync("no_kb_prompt", CancellationToken.None);
        Assert.True(emptyNoKb.IsSuccess, emptyNoKb.Error?.Message);
        Assert.Equal(defaultNoKb, emptyNoKb.Value);
    }

    [Fact]
    public async Task PromptChangesReplayAndUnsupportedKeysAreRejected()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var admin = await services.GetRequiredService<UserCommandService>()
            .CreateUserAsync("prompt-admin-" + Guid.NewGuid().ToString("N"), "test-password", "admin", []);
        Assert.True(admin.IsSuccess, admin.Error?.Message);
        var command = services.GetRequiredService<PromptSettingsCommandService>();
        var queries = services.GetRequiredService<IPromptSettingsQueries>();

        var updated = await command.UpdateAsync(
            admin.Value.Id,
            admin.Value.Id,
            "no_kb_prompt",
            "Answer {{user_message}}",
            CancellationToken.None);
        Assert.True(updated.IsSuccess, updated.Error?.Message);

        var rejected = await command.UpdateAsync(
            admin.Value.Id,
            admin.Value.Id,
            "rag_prompt",
            "ignored",
            CancellationToken.None);
        Assert.True(rejected.IsFailure);

        var worker = services.GetRequiredService<OrderedProjectionWorker>();
        await worker.RebuildStreamAsync(PromptSettingsAggregate.StreamId);

        var prompt = await queries.GetValueAsync("no_kb_prompt", CancellationToken.None);
        Assert.True(prompt.IsSuccess, prompt.Error?.Message);
        Assert.Equal("Answer {{user_message}}", prompt.Value);
        var prompts = await queries.ListAsync(CancellationToken.None);
        Assert.True(prompts.IsSuccess, prompts.Error?.Message);
        Assert.Contains(prompts.Value, item => item.Key == "no_kb_prompt");
        Assert.Contains(prompts.Value, item => item.Key == "ai_fail_reply");
    }
}
