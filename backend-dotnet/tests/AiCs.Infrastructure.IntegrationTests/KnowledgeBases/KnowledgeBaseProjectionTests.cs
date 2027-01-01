using System.Text.Json;
using AiCs.Application.KnowledgeBases;
using AiCs.Domain.KnowledgeBases;
using AiCs.Infrastructure.Persistence;
using Compendium.Abstractions.EventSourcing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiCs.Infrastructure.IntegrationTests.KnowledgeBases;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class KnowledgeBaseProjectionTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task CreateProjectsDefaultsAndWireFacingSummaryValues()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var commands = services.GetRequiredService<IKnowledgeBaseCommandService>();
        var queries = services.GetRequiredService<IKnowledgeBaseQueries>();

        var created = await commands.CreateAsync(
            new KnowledgeBaseCreateRequest("Manuals", "Reference documents"),
            CancellationToken.None);

        Assert.True(created.IsSuccess, created.Error?.Message);
        var projected = await queries.FindByIdAsync(created.Value.Id, CancellationToken.None);
        Assert.True(projected.IsSuccess, projected.Error?.Message);
        Assert.NotNull(projected.Value);
        Assert.Equal(created.Value, projected.Value);
        Assert.Equal("Manuals", created.Value.Name);
        Assert.Equal("Reference documents", created.Value.Description);
        Assert.Equal(0, created.Value.DocumentCount);
        Assert.True(created.Value.RagEnabled);
        Assert.Equal(created.Value.CreatedAt, created.Value.UpdatedAt);

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        };
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(created.Value, options));
        var summary = json.RootElement;
        Assert.Equal(created.Value.Id, summary.GetProperty("id").GetInt64());
        Assert.Equal("Manuals", summary.GetProperty("name").GetString());
        Assert.Equal("Reference documents", summary.GetProperty("description").GetString());
        Assert.Equal(0, summary.GetProperty("document_count").GetInt64());
        Assert.True(summary.GetProperty("rag_enabled").GetBoolean());
        Assert.Equal(created.Value.CreatedAt, summary.GetProperty("created_at").GetDateTimeOffset());
        Assert.Equal(created.Value.UpdatedAt, summary.GetProperty("updated_at").GetDateTimeOffset());
    }

    [Fact]
    public async Task UpdateAndDeleteReplayKeepProjectionConsistent()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var commands = services.GetRequiredService<IKnowledgeBaseCommandService>();
        var queries = services.GetRequiredService<IKnowledgeBaseQueries>();

        var created = await commands.CreateAsync(
            new KnowledgeBaseCreateRequest("Before", "Before description"),
            CancellationToken.None);
        Assert.True(created.IsSuccess, created.Error?.Message);

        var updated = await commands.UpdateAsync(
            created.Value.Id,
            new KnowledgeBaseUpdateRequest("After", "After description", false),
            CancellationToken.None);
        Assert.True(updated.IsSuccess, updated.Error?.Message);
        Assert.Equal("After", updated.Value.Name);
        Assert.Equal("After description", updated.Value.Description);
        Assert.False(updated.Value.RagEnabled);

        var worker = services.GetRequiredService<OrderedProjectionWorker>();
        await worker.RebuildStreamAsync(KnowledgeBaseAggregate.StreamId(created.Value.Id));

        var replayed = await queries.FindByIdAsync(created.Value.Id, CancellationToken.None);
        Assert.True(replayed.IsSuccess, replayed.Error?.Message);
        Assert.Equal(updated.Value, replayed.Value);

        var deleted = await commands.DeleteAsync(created.Value.Id, CancellationToken.None);
        Assert.True(deleted.IsSuccess, deleted.Error?.Message);

        await worker.RebuildStreamAsync(KnowledgeBaseAggregate.StreamId(created.Value.Id));

        var removed = await queries.FindByIdAsync(created.Value.Id, CancellationToken.None);
        Assert.True(removed.IsSuccess, removed.Error?.Message);
        Assert.Null(removed.Value);
    }

    [Fact]
    public async Task ListOrdersByCreationTimeDescending()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var commands = services.GetRequiredService<IKnowledgeBaseCommandService>();
        var queries = services.GetRequiredService<IKnowledgeBaseQueries>();

        var older = await commands.CreateAsync(
            new KnowledgeBaseCreateRequest("Older", string.Empty),
            CancellationToken.None);
        var newer = await commands.CreateAsync(
            new KnowledgeBaseCreateRequest("Newer", string.Empty),
            CancellationToken.None);
        Assert.True(older.IsSuccess, older.Error?.Message);
        Assert.True(newer.IsSuccess, newer.Error?.Message);
        Assert.True(older.Value.CreatedAt < newer.Value.CreatedAt);

        var listed = await queries.ListAsync(CancellationToken.None);

        Assert.True(listed.IsSuccess, listed.Error?.Message);
        Assert.Equal(
            [newer.Value.Id, older.Value.Id],
            listed.Value.Select(summary => summary.Id));
    }

    [Fact]
    public async Task DeleteWithProjectedDocumentsDoesNotAppendAnEvent()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var commands = services.GetRequiredService<IKnowledgeBaseCommandService>();
        var eventStore = services.GetRequiredService<IEventStore>();
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();

        var created = await commands.CreateAsync(
            new KnowledgeBaseCreateRequest("In use", string.Empty),
            CancellationToken.None);
        Assert.True(created.IsSuccess, created.Error?.Message);
        var streamId = KnowledgeBaseAggregate.StreamId(created.Value.Id);
        var before = await eventStore.GetVersionAsync(streamId);
        Assert.True(before.IsSuccess, before.Error?.Message);

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "UPDATE knowledge_bases SET document_count = 1 WHERE id = @id",
            connection))
        {
            command.Parameters.AddWithValue("id", created.Value.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var deleted = await commands.DeleteAsync(created.Value.Id, CancellationToken.None);
        var after = await eventStore.GetVersionAsync(streamId);

        Assert.True(deleted.IsFailure);
        Assert.Equal("knowledge_base.documents_not_empty", deleted.Error.Code);
        Assert.True(after.IsSuccess, after.Error?.Message);
        Assert.Equal(before.Value, after.Value);
    }
}
