using System.Net;
using System.Net.Http.Json;
using AiCs.Application.AiConfigurations;
using AiCs.Application.Conversations;
using AiCs.Application.Users;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiCs.Api.ContractTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class ConversationAiSelectionContractTests(PostgreSqlApiFixture fixture)
{
    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task InitializesAiConversationWithPublicActiveTextConfiguration(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var ownerId = await CreateOwnerAsync(factory);
        var model = await CreateModelAsync(factory, ownerId, "initial-ai-model");
        var visitorId = Random.Shared.NextInt64(1, long.MaxValue);

        var initialized = await ConversationControllerContractTests.JsonAsync(
            await client.PostAsJsonAsync(prefix + "/conversation/init", new
            {
                visitor_id = visitorId,
                chat_mode = "ai",
                ai_config_id = model.Id
            }));
        var conversationId = initialized.GetProperty("conversation_id").GetInt64();

        Assert.Equal(("ai", (long?)model.Id), await ReadSelectionAsync(factory, conversationId));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task RecoveryCanSwitchModesAndChangeSelectedModel(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var ownerId = await CreateOwnerAsync(factory);
        var firstModel = await CreateModelAsync(factory, ownerId, "first-ai-model");
        var secondModel = await CreateModelAsync(factory, ownerId, "second-ai-model");
        var visitorId = Random.Shared.NextInt64(1, long.MaxValue);
        var path = prefix + "/conversation/init";

        var created = await ConversationControllerContractTests.JsonAsync(
            await client.PostAsJsonAsync(path, new { visitor_id = visitorId }));
        var conversationId = created.GetProperty("conversation_id").GetInt64();
        Assert.Equal(("human", (long?)null), await ReadSelectionAsync(factory, conversationId));

        var selected = await ConversationControllerContractTests.JsonAsync(
            await client.PostAsJsonAsync(path, new
            {
                visitor_id = visitorId,
                chat_mode = "ai",
                ai_config_id = firstModel.Id
            }));
        Assert.Equal(conversationId, selected.GetProperty("conversation_id").GetInt64());
        Assert.Equal(("ai", (long?)firstModel.Id), await ReadSelectionAsync(factory, conversationId));

        await ConversationControllerContractTests.JsonAsync(
            await client.PostAsJsonAsync(path, new
            {
                visitor_id = visitorId,
                chat_mode = "ai",
                ai_config_id = secondModel.Id
            }));
        Assert.Equal(("ai", (long?)secondModel.Id), await ReadSelectionAsync(factory, conversationId));

        await ConversationControllerContractTests.JsonAsync(
            await client.PostAsJsonAsync(path, new { visitor_id = visitorId, chat_mode = "human" }));
        Assert.Equal(("human", (long?)null), await ReadSelectionAsync(factory, conversationId));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task AiModeRejectsMissingUnavailableAndNonTextConfigurations(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var ownerId = await CreateOwnerAsync(factory);
        var privateModel = await CreateModelAsync(factory, ownerId, "private-model", isPublic: false);
        var inactiveModel = await CreateModelAsync(factory, ownerId, "inactive-model", isActive: false);
        var imageModel = await CreateModelAsync(factory, ownerId, "image-model", modelType: "image");

        await AssertInitializationFailureAsync(
            factory, client, prefix, Random.Shared.NextInt64(1, long.MaxValue), null,
            "AI 模式需要选择模型配置");
        await AssertInitializationFailureAsync(
            factory, client, prefix, Random.Shared.NextInt64(1, long.MaxValue), long.MaxValue,
            "模型配置不存在");
        await AssertInitializationFailureAsync(
            factory, client, prefix, Random.Shared.NextInt64(1, long.MaxValue), privateModel.Id,
            "该模型未开放给访客使用");
        await AssertInitializationFailureAsync(
            factory, client, prefix, Random.Shared.NextInt64(1, long.MaxValue), inactiveModel.Id,
            "该模型配置已禁用");
        await AssertInitializationFailureAsync(
            factory, client, prefix, Random.Shared.NextInt64(1, long.MaxValue), imageModel.Id,
            "该模型配置不支持文本对话");
    }

    private static async Task AssertInitializationFailureAsync(
        ApiTestFactory factory,
        HttpClient client,
        string prefix,
        long visitorId,
        long? configurationId,
        string expectedMessage)
    {
        var body = new Dictionary<string, object?>
        {
            ["visitor_id"] = visitorId,
            ["chat_mode"] = "ai"
        };
        if (configurationId.HasValue)
        {
            body["ai_config_id"] = configurationId.Value;
        }

        var error = await ConversationControllerContractTests.JsonAsync(
            await client.PostAsJsonAsync(prefix + "/conversation/init", body),
            HttpStatusCode.InternalServerError);
        Assert.Equal(expectedMessage, error.GetProperty("error").GetString());

        var open = await factory.Services.GetRequiredService<IConversationQueries>()
            .FindOpenAsync(visitorId);
        Assert.True(open.IsSuccess, open.Error?.Message);
        Assert.Null(open.Value);
    }

    private static async Task<long> CreateOwnerAsync(ApiTestFactory factory)
    {
        var owner = await factory.Services.GetRequiredService<UserCommandService>()
            .CreateAgentAsync("selection-owner-" + Guid.NewGuid().ToString("N"), "test-password");
        Assert.True(owner.IsSuccess, owner.Error?.Message);
        return owner.Value.Id;
    }

    private static async Task<AiConfigurationView> CreateModelAsync(
        ApiTestFactory factory,
        long ownerId,
        string model,
        string modelType = "text",
        bool isActive = true,
        bool isPublic = true)
    {
        var commands = factory.Services.GetRequiredService<AiConfigurationCommandService>();
        var created = await commands.CreateAsync(
            ownerId,
            ownerId,
            new AiConfigurationWrite(
                "openai",
                "https://api.example.test/v1/chat/completions",
                "selection-secret-" + model,
                model,
                modelType,
                true,
                isPublic,
                "fixture"),
            CancellationToken.None);
        Assert.True(created.IsSuccess, created.Error?.Message);
        if (isActive)
        {
            return created.Value;
        }

        var deactivated = await commands.UpdateAsync(
            ownerId,
            ownerId,
            created.Value.Id,
            new AiConfigurationWrite(null, null, null, null, null, false, null, null),
            CancellationToken.None);
        Assert.True(deactivated.IsSuccess, deactivated.Error?.Message);
        return deactivated.Value;
    }

    private static async Task<(string ChatMode, long? AiConfigId)> ReadSelectionAsync(
        ApiTestFactory factory,
        long conversationId)
    {
        var dataSource = factory.Services.GetRequiredService<NpgsqlDataSource>();
        await using var command = dataSource.CreateCommand(
            "SELECT chat_mode, ai_config_id FROM conversations WHERE id=$1");
        command.Parameters.AddWithValue(conversationId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt64(1));
    }
}
