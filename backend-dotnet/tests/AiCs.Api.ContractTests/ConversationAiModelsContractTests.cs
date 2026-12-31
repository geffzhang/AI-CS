using System.Net;
using AiCs.Application.AiConfigurations;
using AiCs.Application.Users;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Api.ContractTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class ConversationAiModelsContractTests(PostgreSqlApiFixture fixture)
{
    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task PublicModelRouteFiltersByTypeVisibilityAndActivity(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var owner = await factory.Services.GetRequiredService<UserCommandService>()
            .CreateAgentAsync("models-api-owner-" + Guid.NewGuid().ToString("N"), "test-password");
        Assert.True(owner.IsSuccess, owner.Error?.Message);
        var commands = factory.Services.GetRequiredService<AiConfigurationCommandService>();

        var publicText = await CreateAsync(commands, owner.Value.Id, "public-text", "text", true, true);
        var privateText = await CreateAsync(commands, owner.Value.Id, "private-text", "text", true, false);
        var inactiveText = await CreateAsync(commands, owner.Value.Id, "inactive-text", "text", true, true);
        var deactivated = await commands.UpdateAsync(
            owner.Value.Id,
            owner.Value.Id,
            inactiveText.Id,
            new AiConfigurationWrite(null, null, null, null, null, false, null, null),
            CancellationToken.None);
        Assert.True(deactivated.IsSuccess, deactivated.Error?.Message);
        var publicImage = await CreateAsync(commands, owner.Value.Id, "public-image", "image", true, true);

        var defaultType = await ConversationControllerContractTests.JsonAsync(
            await client.GetAsync($"{prefix}/conversations/ai-models"));
        Assert.Equal(["models"], defaultType.EnumerateObject().Select(property => property.Name));
        var textModels = defaultType.GetProperty("models").EnumerateArray().ToArray();
        var textModelIds = textModels.Select(item => item.GetProperty("id").GetInt64()).ToArray();
        Assert.Contains(publicText.Id, textModelIds);
        Assert.DoesNotContain(privateText.Id, textModelIds);
        Assert.DoesNotContain(inactiveText.Id, textModelIds);
        Assert.DoesNotContain(publicImage.Id, textModelIds);
        Assert.All(textModels, item =>
        {
            Assert.Equal("text", item.GetProperty("model_type").GetString());
            Assert.True(item.GetProperty("is_active").GetBoolean());
            Assert.True(item.GetProperty("is_public").GetBoolean());
        });
        Assert.DoesNotContain(
            defaultType.GetRawText(),
            "test-secret-",
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            defaultType.GetProperty("models").EnumerateArray(),
            item => item.TryGetProperty("api_key", out _));

        var imageType = await ConversationControllerContractTests.JsonAsync(
            await client.GetAsync($"{prefix}/conversations/ai-models?model_type=image"));
        var imageModels = imageType.GetProperty("models").EnumerateArray().ToArray();
        var imageModelIds = imageModels.Select(item => item.GetProperty("id").GetInt64()).ToArray();
        Assert.Contains(publicImage.Id, imageModelIds);
        Assert.All(imageModels, item =>
            Assert.Equal("image", item.GetProperty("model_type").GetString()));
    }

    private static async Task<AiCs.Application.AiConfigurations.AiConfigurationView> CreateAsync(
        AiConfigurationCommandService commands,
        long ownerId,
        string model,
        string modelType,
        bool isActive,
        bool isPublic)
    {
        var created = await commands.CreateAsync(
            ownerId,
            ownerId,
            new AiConfigurationWrite(
                "openai",
                "https://api.example.test/v1/chat/completions",
                "test-secret-" + model,
                model,
                modelType,
                isActive,
                isPublic,
                "fixture"),
            CancellationToken.None);
        Assert.True(created.IsSuccess, created.Error?.Message);
        return created.Value;
    }
}
