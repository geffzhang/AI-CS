using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AiCs.Application.Authentication;
using AiCs.Application.Users;
using AiCs.Domain.KnowledgeBases;
using Compendium.Abstractions.EventSourcing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiCs.Api.ContractTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class KnowledgeBaseControllerContractTests(PostgreSqlApiFixture fixture)
{
    private static readonly string[] SummaryFields =
    [
        "created_at",
        "description",
        "document_count",
        "id",
        "name",
        "rag_enabled",
        "updated_at"
    ];

    [Fact]
    public async Task NormalRoutesRejectAnonymousRequestsBeforeParsingIdsOrBodiesAtBothPrefixes()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();

        foreach (var prefix in new[] { string.Empty, "/api" })
        {
            var requests = new Func<string, HttpRequestMessage>[]
            {
                path => new(HttpMethod.Get, $"{path}/knowledge-bases"),
                path => new(HttpMethod.Get, $"{path}/knowledge-bases/not-an-id"),
                path => JsonRequest(HttpMethod.Post, $"{path}/knowledge-bases", "{"),
                path => JsonRequest(HttpMethod.Put, $"{path}/knowledge-bases/not-an-id", "{"),
                path => JsonRequest(
                    HttpMethod.Patch,
                    $"{path}/knowledge-bases/not-an-id/rag-enabled",
                    "{"),
                path => new(HttpMethod.Delete, $"{path}/knowledge-bases/not-an-id")
            };

            foreach (var createRequest in requests)
            {
                using var request = createRequest(prefix);
                var error = await JsonAsync(
                    await client.SendAsync(request),
                    HttpStatusCode.Unauthorized);
                Assert.Equal("未授权访问，请登录", error.GetProperty("error").GetString());
            }

            var legacyError = await JsonAsync(
                await client.GetAsync($"{prefix}/knowledge-bases/not-an-id/documents"),
                HttpStatusCode.Unauthorized);
            Assert.Equal("未授权访问，请登录", legacyError.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task NormalRoutesRequireKnowledgePermissionButLegacyPlaceholderOnlyRequiresAuthentication()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        await AuthenticateAsync(factory, client, "agent", ["chat"]);

        foreach (var prefix in new[] { string.Empty, "/api" })
        {
            var forbidden = await JsonAsync(
                await client.GetAsync($"{prefix}/knowledge-bases"),
                HttpStatusCode.Forbidden);
            Assert.Equal("权限不足：缺少功能权限 knowledge", forbidden.GetProperty("error").GetString());

            var invalidIdForbidden = await JsonAsync(
                await client.GetAsync($"{prefix}/knowledge-bases/not-an-id"),
                HttpStatusCode.Forbidden);
            Assert.Equal(
                "权限不足：缺少功能权限 knowledge",
                invalidIdForbidden.GetProperty("error").GetString());

            var legacy = await JsonAsync(
                await client.GetAsync($"{prefix}/knowledge-bases/not-an-id/documents"));
            Assert.Equal(
                new[] { "message" },
                legacy.EnumerateObject().Select(property => property.Name));
            Assert.Equal(
                "请使用 /documents?knowledge_base_id=:id",
                legacy.GetProperty("message").GetString());
        }
    }

    [Theory]
    [InlineData("", "admin")]
    [InlineData("", "agent")]
    [InlineData("/api", "admin")]
    [InlineData("/api", "agent")]
    public async Task CrudUsesGoFieldsAndDefaultsForAdministratorsAndKnowledgeAgents(
        string prefix,
        string role)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        await AuthenticateAsync(
            factory,
            client,
            role,
            role == "admin" ? [] : ["knowledge"]);

        var name = $"knowledge-base-contract-{Guid.NewGuid():N}";
        var created = await JsonAsync(
            await client.PostAsJsonAsync(
                $"{prefix}/knowledge-bases",
                new { name, description = "initial description" }));
        AssertSummaryFields(created);
        var id = created.GetProperty("id").GetInt64();
        Assert.True(id > 0);
        Assert.Equal(name, created.GetProperty("name").GetString());
        Assert.Equal("initial description", created.GetProperty("description").GetString());
        Assert.Equal(0, created.GetProperty("document_count").GetInt64());
        Assert.True(created.GetProperty("rag_enabled").GetBoolean());
        var initialCreatedAt = Timestamp(created, "created_at");
        var initialUpdatedAt = Timestamp(created, "updated_at");
        Assert.Equal(initialCreatedAt, initialUpdatedAt);

        var listed = await JsonAsync(await client.GetAsync($"{prefix}/knowledge-bases"));
        Assert.Equal(new[] { "knowledge_bases" }, listed.EnumerateObject().Select(property => property.Name));
        var listedSummary = Assert.Single(
            listed.GetProperty("knowledge_bases").EnumerateArray(),
            item => item.GetProperty("id").GetInt64() == id);
        AssertSummaryFields(listedSummary);

        var details = await JsonAsync(await client.GetAsync($"{prefix}/knowledge-bases/{id}"));
        AssertSummaryFields(details);
        Assert.Equal(name, details.GetProperty("name").GetString());

        var partialUpdate = await JsonAsync(
            await client.PutAsJsonAsync(
                $"{prefix}/knowledge-bases/{id}",
                new { description = "updated description" }));
        AssertSummaryFields(partialUpdate);
        Assert.Equal(name, partialUpdate.GetProperty("name").GetString());
        Assert.Equal("updated description", partialUpdate.GetProperty("description").GetString());
        Assert.True(partialUpdate.GetProperty("rag_enabled").GetBoolean());

        await Task.Delay(10);
        var emptyUpdate = await JsonAsync(
            await client.PutAsJsonAsync($"{prefix}/knowledge-bases/{id}", new { }));
        AssertSummaryFields(emptyUpdate);
        Assert.Equal(name, emptyUpdate.GetProperty("name").GetString());
        Assert.Equal("updated description", emptyUpdate.GetProperty("description").GetString());
        Assert.True(
            Timestamp(emptyUpdate, "updated_at") > Timestamp(partialUpdate, "updated_at"),
            "PUT with an empty object must still emit an update.");

        var emptyNameUpdate = await JsonAsync(
            await client.PutAsJsonAsync($"{prefix}/knowledge-bases/{id}", new { name = string.Empty }),
            HttpStatusCode.InternalServerError);
        Assert.Equal("知识库名称不能为空", emptyNameUpdate.GetProperty("error").GetString());

        var whitespaceName = "  ";
        var whitespaceUpdate = await JsonAsync(
            await client.PutAsJsonAsync($"{prefix}/knowledge-bases/{id}", new { name = whitespaceName }));
        Assert.Equal(whitespaceName, whitespaceUpdate.GetProperty("name").GetString());

        var missingRagEnabled = await JsonAsync(
            await client.PatchAsJsonAsync($"{prefix}/knowledge-bases/{id}/rag-enabled", new { }));
        Assert.False(missingRagEnabled.GetProperty("rag_enabled").GetBoolean());
        var enabled = await JsonAsync(
            await client.PatchAsJsonAsync(
                $"{prefix}/knowledge-bases/{id}/rag-enabled",
                new { rag_enabled = true }));
        Assert.True(enabled.GetProperty("rag_enabled").GetBoolean());

        var nullRagEnabled = await JsonAsync(
            await client.SendAsync(JsonRequest(
                HttpMethod.Patch,
                $"{prefix}/knowledge-bases/{id}/rag-enabled",
                """{"rag_enabled":null}""")));
        Assert.False(nullRagEnabled.GetProperty("rag_enabled").GetBoolean());

        var otherPrefix = prefix.Length == 0 ? "/api" : string.Empty;
        var alias = await JsonAsync(
            await client.GetAsync($"{otherPrefix}/knowledge-bases/{id}"));
        Assert.False(alias.GetProperty("rag_enabled").GetBoolean());
        Assert.True(JsonElement.DeepEquals(nullRagEnabled, alias));

        var legacy = await JsonAsync(
            await client.GetAsync($"{prefix}/knowledge-bases/not-an-id/documents"));
        Assert.Equal("请使用 /documents?knowledge_base_id=:id", legacy.GetProperty("message").GetString());

        var deleted = await JsonAsync(
            await client.DeleteAsync($"{prefix}/knowledge-bases/{id}"));
        Assert.Equal(new[] { "message" }, deleted.EnumerateObject().Select(property => property.Name));
        Assert.Equal("删除成功", deleted.GetProperty("message").GetString());

        var missingAfterDelete = await JsonAsync(
            await client.GetAsync($"{prefix}/knowledge-bases/{id}"),
            HttpStatusCode.NotFound);
        Assert.Equal("record not found", missingAfterDelete.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task CreateRejectsAnEmptyNameButPreservesWhitespace(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        await AuthenticateAsync(factory, client, "agent", ["knowledge"]);

        var emptyName = await JsonAsync(
            await client.PostAsJsonAsync(
                $"{prefix}/knowledge-bases",
                new { name = string.Empty, description = "empty name" }),
            HttpStatusCode.BadRequest);
        Assert.Equal(
            "Key: 'Name' Error:Field validation for 'Name' failed on the 'required' tag",
            emptyName.GetProperty("error").GetString());

        const string whitespaceName = "  ";
        var whitespace = await JsonAsync(
            await client.PostAsJsonAsync(
                $"{prefix}/knowledge-bases",
                new { name = whitespaceName }));
        Assert.Equal(whitespaceName, whitespace.GetProperty("name").GetString());
        Assert.Equal(string.Empty, whitespace.GetProperty("description").GetString());
        Assert.True(whitespace.GetProperty("rag_enabled").GetBoolean());
    }

    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task InvalidAndMissingIdsRetainLegacyStatusAndErrorBehavior(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        await AuthenticateAsync(factory, client, "agent", ["knowledge"]);
        const string invalidId = "not-an-id";
        const string missingId = "999999999999";

        foreach (var response in new[]
        {
            await client.GetAsync($"{prefix}/knowledge-bases/{invalidId}"),
            await client.PutAsJsonAsync($"{prefix}/knowledge-bases/0", new { }),
            await client.PatchAsJsonAsync($"{prefix}/knowledge-bases/{invalidId}/rag-enabled", new { }),
            await client.DeleteAsync($"{prefix}/knowledge-bases/0")
        })
        {
            var invalid = await JsonAsync(response, HttpStatusCode.BadRequest);
            Assert.Equal("知识库 ID 不合法", invalid.GetProperty("error").GetString());
        }

        var missing = await JsonAsync(
            await client.GetAsync($"{prefix}/knowledge-bases/{missingId}"),
            HttpStatusCode.NotFound);
        Assert.Equal("record not found", missing.GetProperty("error").GetString());

        var missingUpdate = await JsonAsync(
            await client.PutAsJsonAsync($"{prefix}/knowledge-bases/{missingId}", new { }),
            HttpStatusCode.InternalServerError);
        Assert.Equal("record not found", missingUpdate.GetProperty("error").GetString());

        var missingPatch = await JsonAsync(
            await client.PatchAsJsonAsync(
                $"{prefix}/knowledge-bases/{missingId}/rag-enabled",
                new { rag_enabled = true }),
            HttpStatusCode.InternalServerError);
        Assert.Equal("record not found", missingPatch.GetProperty("error").GetString());

        var missingDelete = await JsonAsync(
            await client.DeleteAsync($"{prefix}/knowledge-bases/{missingId}"));
        Assert.Equal("删除成功", missingDelete.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task DeleteOfAbsentUnsignedIdAboveInt64MaxReturnsSuccessLikePinnedGo(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        await AuthenticateAsync(factory, client, "agent", ["knowledge"]);

        // The pinned Go model uses uint and its MySQL GORM delete treats zero affected rows as success.
        var response = await JsonAsync(
            await client.DeleteAsync($"{prefix}/knowledge-bases/{ulong.MaxValue}"));
        Assert.Equal(new[] { "message" }, response.EnumerateObject().Select(property => property.Name));
        Assert.Equal("删除成功", response.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task DeleteMapsTheProjectedDocumentCountErrorWithoutDeletingTheKnowledgeBase(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        await AuthenticateAsync(factory, client, "agent", ["knowledge"]);
        var created = await JsonAsync(
            await client.PostAsJsonAsync(
                $"{prefix}/knowledge-bases",
                new { name = $"nonempty-{Guid.NewGuid():N}" }));
        var id = created.GetProperty("id").GetInt64();

        var dataSource = factory.Services.GetRequiredService<NpgsqlDataSource>();
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "UPDATE knowledge_bases SET document_count = 1 WHERE id = @id",
            connection))
        {
            command.Parameters.AddWithValue("id", id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var error = await JsonAsync(
            await client.DeleteAsync($"{prefix}/knowledge-bases/{id}"),
            HttpStatusCode.InternalServerError);
        Assert.Equal("知识库包含文档，无法删除", error.GetProperty("error").GetString());

        var stillPresent = await JsonAsync(
            await client.GetAsync($"{prefix}/knowledge-bases/{id}"));
        Assert.Equal(id, stillPresent.GetProperty("id").GetInt64());
        Assert.Equal(1, stillPresent.GetProperty("document_count").GetInt64());
        var version = await factory.Services.GetRequiredService<IEventStore>()
            .GetVersionAsync(KnowledgeBaseAggregate.StreamId(id));
        Assert.True(version.IsSuccess, version.Error?.Message);
        Assert.Equal(1, version.Value);
    }

    private static async Task AuthenticateAsync(
        ApiTestFactory factory,
        HttpClient client,
        string role,
        string[] permissions)
    {
        var result = await factory.Services.GetRequiredService<UserCommandService>()
            .CreateUserAsync(
                $"knowledge-base-{role}-{Guid.NewGuid():N}",
                "knowledge-base-contract-password",
                role,
                permissions);
        Assert.True(result.IsSuccess, result.Error?.Message);
        var token = factory.Services.GetRequiredService<AgentTokenService>()
            .Generate(result.Value.Id);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token.Token);
    }

    private static HttpRequestMessage JsonRequest(HttpMethod method, string path, string body) =>
        new(method, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private static async Task<JsonElement> JsonAsync(
        HttpResponseMessage response,
        HttpStatusCode expectedStatus = HttpStatusCode.OK)
    {
        using (response)
        {
            Assert.Equal(expectedStatus, response.StatusCode);
            Assert.Equal("application/json; charset=utf-8", response.Content.Headers.ContentType?.ToString());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }

    private static void AssertSummaryFields(JsonElement summary)
    {
        Assert.Equal(
            SummaryFields,
            summary.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        _ = Timestamp(summary, "created_at");
        _ = Timestamp(summary, "updated_at");
    }

    private static DateTimeOffset Timestamp(JsonElement summary, string field)
    {
        var value = summary.GetProperty(field).GetString();
        Assert.NotNull(value);
        Assert.Matches(
            @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$",
            value);
        return DateTimeOffset.Parse(value);
    }
}
