using System.Text.Json;
using AiCs.Application.AiConfigurations;
using AiCs.Application.Users;
using AiCs.Domain.AiConfigurations;
using AiCs.Infrastructure.Persistence;
using Compendium.Abstractions.EventSourcing;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class AiConfigurationProjectionTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task CreateProjectsPublicFieldsWithoutPersistingPlaintextApiKey()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var configurations = services.GetRequiredService<AiConfigurationCommandService>();
        var queries = services.GetRequiredService<IAiConfigurationQueries>();
        var owner = await services.GetRequiredService<UserCommandService>()
            .CreateAgentAsync("config-owner-" + Guid.NewGuid().ToString("N"), "test-password");
        Assert.True(owner.IsSuccess, owner.Error?.Message);
        var ownerUserId = owner.Value.Id;
        const string apiKey = "test-secret-never-persisted-in-plaintext";

        var created = await configurations.CreateAsync(
            ownerUserId,
            ownerUserId,
            new AiConfigurationWrite(
                "openai",
                "https://api.example.test/v1/chat/completions",
                apiKey,
                "model-a",
                "text",
                true,
                true,
                "fixture"),
            CancellationToken.None);

        Assert.True(created.IsSuccess, created.Error?.Message);
        Assert.DoesNotContain(
            typeof(AiConfigurationView).GetProperties(),
            property => property.Name.Contains("ApiKey", StringComparison.OrdinalIgnoreCase));
        var view = await queries.FindAsync(ownerUserId, created.Value.Id, CancellationToken.None);
        Assert.True(view.IsSuccess, view.Error?.Message);
        Assert.Equal("openai", view.Value?.Provider);
        Assert.Equal("model-a", view.Value?.Model);
        Assert.Equal(string.Empty, view.Value?.Protocol);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", view.Value?.CreatedAt);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", view.Value?.UpdatedAt);
        var updated = await configurations.UpdateAsync(
            ownerUserId,
            ownerUserId,
            created.Value.Id,
            new AiConfigurationWrite(null, null, null, null, null, null, null, "updated fixture"),
            CancellationToken.None);
        Assert.True(updated.IsSuccess, updated.Error?.Message);
        Assert.Equal("updated fixture", updated.Value.Description);

        var events = await services.GetRequiredService<IEventStore>().GetEventsInRangeAsync(
            AiConfigurationAggregate.StreamId(created.Value.Id),
            1,
            2,
            CancellationToken.None);
        Assert.True(events.IsSuccess, events.Error?.Message);
        var serializedEvents = JsonSerializer.Serialize(events.Value);
        Assert.False(serializedEvents.Contains(apiKey, StringComparison.Ordinal));

        var worker = services.GetRequiredService<OrderedProjectionWorker>();
        await worker.RebuildStreamAsync(AiConfigurationAggregate.StreamId(created.Value.Id));

        var rebuilt = await queries.FindAsync(ownerUserId, created.Value.Id, CancellationToken.None);
        Assert.True(rebuilt.IsSuccess, rebuilt.Error?.Message);
        Assert.Equal(updated.Value, rebuilt.Value);
    }

    [Fact]
    public async Task CreateUsesGoDefaultsForModelTypeAndVisibility()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var owner = await services.GetRequiredService<UserCommandService>()
            .CreateAgentAsync("config-defaults-" + Guid.NewGuid().ToString("N"), "test-password");
        Assert.True(owner.IsSuccess, owner.Error?.Message);

        var created = await services.GetRequiredService<AiConfigurationCommandService>().CreateAsync(
            owner.Value.Id,
            owner.Value.Id,
            new AiConfigurationWrite(null, null, "test-secret-defaults", null, null, null, null, null),
            CancellationToken.None);

        Assert.True(created.IsSuccess, created.Error?.Message);
        Assert.Equal("text", created.Value.ModelType);
        Assert.True(created.Value.IsActive);
        Assert.False(created.Value.IsPublic);
    }

    [Fact]
    public async Task DeleteRemovesConfigurationAndReplayKeepsItDeleted()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var owner = await services.GetRequiredService<UserCommandService>()
            .CreateAgentAsync("config-delete-" + Guid.NewGuid().ToString("N"), "test-password");
        Assert.True(owner.IsSuccess, owner.Error?.Message);
        var configurations = services.GetRequiredService<AiConfigurationCommandService>();
        var created = await configurations.CreateAsync(
            owner.Value.Id,
            owner.Value.Id,
            Configuration("delete-me", isActive: true, isPublic: false, modelType: "text"),
            CancellationToken.None);
        Assert.True(created.IsSuccess, created.Error?.Message);

        var deleted = await configurations.DeleteAsync(
            owner.Value.Id,
            owner.Value.Id,
            created.Value.Id,
            CancellationToken.None);
        Assert.True(deleted.IsSuccess, deleted.Error?.Message);
        var queries = services.GetRequiredService<IAiConfigurationQueries>();
        var removed = await queries.FindAsync(owner.Value.Id, created.Value.Id, CancellationToken.None);
        Assert.True(removed.IsSuccess, removed.Error?.Message);
        Assert.Null(removed.Value);

        await services.GetRequiredService<OrderedProjectionWorker>()
            .RebuildStreamAsync(AiConfigurationAggregate.StreamId(created.Value.Id));

        var rebuilt = await queries.FindAsync(owner.Value.Id, created.Value.Id, CancellationToken.None);
        Assert.True(rebuilt.IsSuccess, rebuilt.Error?.Message);
        Assert.Null(rebuilt.Value);
    }

    [Fact]
    public async Task PublicConfigurationQueryFiltersActivePublicModelType()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var configurations = host.Services.GetRequiredService<AiConfigurationCommandService>();
        var queries = host.Services.GetRequiredService<IAiConfigurationQueries>();
        var owner = await host.Services.GetRequiredService<UserCommandService>()
            .CreateAgentAsync("config-public-" + Guid.NewGuid().ToString("N"), "test-password");
        Assert.True(owner.IsSuccess, owner.Error?.Message);
        var ownerUserId = owner.Value.Id;

        var publicText = await configurations.CreateAsync(
            ownerUserId,
            ownerUserId,
            Configuration("public-text", isActive: true, isPublic: true, modelType: "text"),
            CancellationToken.None);
        var privateText = await configurations.CreateAsync(
            ownerUserId,
            ownerUserId,
            Configuration("private-text", isActive: true, isPublic: false, modelType: "text"),
            CancellationToken.None);
        var inactiveText = await configurations.CreateAsync(
            ownerUserId,
            ownerUserId,
            Configuration("inactive-text", isActive: false, isPublic: true, modelType: "text"),
            CancellationToken.None);
        Assert.True(inactiveText.IsSuccess, inactiveText.Error?.Message);
        var deactivated = await configurations.UpdateAsync(
            ownerUserId,
            ownerUserId,
            inactiveText.Value.Id,
            new AiConfigurationWrite(null, null, null, null, null, false, null, null),
            CancellationToken.None);
        Assert.True(deactivated.IsSuccess, deactivated.Error?.Message);
        var publicImage = await configurations.CreateAsync(
            ownerUserId,
            ownerUserId,
            Configuration("public-image", isActive: true, isPublic: true, modelType: "image"),
            CancellationToken.None);
        Assert.All([publicText, privateText, inactiveText, publicImage], result =>
            Assert.True(result.IsSuccess, result.Error?.Message));

        var models = await queries.ListPublicAsync("text", CancellationToken.None);

        Assert.True(models.IsSuccess, models.Error?.Message);
        Assert.Equal([publicText.Value.Id], models.Value.Select(item => item.Id));
    }

    private static AiConfigurationWrite Configuration(
        string model,
        bool isActive,
        bool isPublic,
        string modelType) =>
        new(
            "openai",
            "https://api.example.test/v1/chat/completions",
            "test-secret-" + model,
            model,
            modelType,
            isActive,
            isPublic,
            "fixture");
}
