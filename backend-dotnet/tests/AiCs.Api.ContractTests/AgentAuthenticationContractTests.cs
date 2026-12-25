using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiCs.Application.Users;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Api.ContractTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class AgentAuthenticationContractTests(PostgreSqlApiFixture fixture)
{
    [Fact]
    public async Task EndpointAuthenticationPreservesTokenSourcePrecedenceForBothPrefixes()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var admin = await CreateUserAsync(factory, "admin", []);
        var agent = await CreateUserAsync(factory, "agent", ["users"]);
        var adminToken = await LoginTokenAsync(client, admin.Username, "source-password");
        var agentToken = await LoginTokenAsync(client, agent.Username, "source-password");

        foreach (var prefix in new[] { string.Empty, "/api" })
        {
            using var forgedId = new HttpRequestMessage(HttpMethod.Get, $"{prefix}/admin/users");
            forgedId.Headers.Add("X-User-Id", admin.Id.ToString());
            using var forgedResponse = await client.SendAsync(forgedId);
            Assert.Equal(HttpStatusCode.Unauthorized, forgedResponse.StatusCode);

            using var bearerWins = CreateRequest(
                HttpMethod.Get,
                $"{prefix}/admin/users/{agent.Id}?ws_token={Uri.EscapeDataString(agentToken)}",
                adminToken,
                adminHeader: agentToken);
            using var bearerResponse = await client.SendAsync(bearerWins);
            Assert.Equal(HttpStatusCode.OK, bearerResponse.StatusCode);

            using var invalidBearer = new HttpRequestMessage(
                HttpMethod.Get,
                $"{prefix}/admin/users?ws_token={Uri.EscapeDataString(adminToken)}");
            invalidBearer.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "invalid-token");
            invalidBearer.Headers.Add("X-Agent-Token", adminToken);
            using var invalidBearerResponse = await client.SendAsync(invalidBearer);
            Assert.Equal(HttpStatusCode.Unauthorized, invalidBearerResponse.StatusCode);

            using var bearerDenialWins = CreateRequest(
                HttpMethod.Get,
                $"{prefix}/admin/users",
                agentToken,
                adminHeader: adminToken,
                queryToken: adminToken);
            using var bearerDenialResponse = await client.SendAsync(bearerDenialWins);
            Assert.Equal(HttpStatusCode.Forbidden, bearerDenialResponse.StatusCode);
            Assert.Equal(
                "权限不足，只有管理员才能执行此操作",
                await ErrorMessageAsync(bearerDenialResponse));

            using var headerWins = CreateRequest(
                HttpMethod.Get,
                $"{prefix}/admin/users/{agent.Id}?ws_token={Uri.EscapeDataString(agentToken)}",
                authorization: null,
                adminHeader: adminToken);
            using var headerResponse = await client.SendAsync(headerWins);
            Assert.Equal(HttpStatusCode.OK, headerResponse.StatusCode);

            using var emptyBearer = new HttpRequestMessage(
                HttpMethod.Get,
                $"{prefix}/admin/users?ws_token={Uri.EscapeDataString(agentToken)}");
            emptyBearer.Headers.TryAddWithoutValidation("Authorization", "Bearer   ");
            emptyBearer.Headers.Add("X-Agent-Token", adminToken);
            using var emptyBearerResponse = await client.SendAsync(emptyBearer);
            Assert.Equal(HttpStatusCode.OK, emptyBearerResponse.StatusCode);

            using var headerDenialWins = CreateRequest(
                HttpMethod.Get,
                $"{prefix}/admin/users",
                authorization: null,
                adminHeader: agentToken,
                queryToken: adminToken);
            using var headerDenialResponse = await client.SendAsync(headerDenialWins);
            Assert.Equal(HttpStatusCode.Forbidden, headerDenialResponse.StatusCode);

            using var queryOnly = CreateRequest(
                HttpMethod.Get,
                $"{prefix}/admin/users",
                authorization: null,
                queryToken: adminToken);
            using var queryResponse = await client.SendAsync(queryOnly);
            Assert.Equal(HttpStatusCode.OK, queryResponse.StatusCode);
        }
    }

    [Fact]
    public async Task DeletedAgentTokenGetsEndpointSpecificResponsesForBothPrefixes()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var admin = await CreateUserAsync(factory, "admin", []);
        var agent = await CreateUserAsync(factory, "agent", ["chat"]);
        var adminToken = await LoginTokenAsync(client, admin.Username, "source-password");
        var agentToken = await LoginTokenAsync(client, agent.Username, "source-password");

        using var deleteRequest = CreateRequest(
            HttpMethod.Delete,
            $"/api/admin/users/{agent.Id}",
            adminToken);
        using var deleteResponse = await client.SendAsync(deleteRequest);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);

        foreach (var prefix in new[] { string.Empty, "/api" })
        {
            using var adminRequest = CreateRequest(
                HttpMethod.Get,
                $"{prefix}/admin/users",
                agentToken);
            using var adminResponse = await client.SendAsync(adminRequest);
            Assert.Equal(HttpStatusCode.Unauthorized, adminResponse.StatusCode);
            Assert.Equal("用户不存在", await ErrorMessageAsync(adminResponse));

            using var profileRequest = CreateRequest(
                HttpMethod.Get,
                $"{prefix}/agent/profile/{agent.Id}",
                agentToken);
            using var profileResponse = await client.SendAsync(profileRequest);
            Assert.Equal(HttpStatusCode.InternalServerError, profileResponse.StatusCode);
            Assert.Equal("用户不存在", await ErrorMessageAsync(profileResponse));
        }
    }

    private static async Task<UserSummary> CreateUserAsync(
        ApiTestFactory factory,
        string role,
        IReadOnlyList<string> permissions)
    {
        var username = $"agent-auth-{role}-{Guid.NewGuid():N}";
        var result = await factory.Services.GetRequiredService<UserCommandService>()
            .CreateUserAsync(username, "source-password", role, permissions);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    private static async Task<string> LoginTokenAsync(
        HttpClient client,
        string username,
        string password)
    {
        using var response = await client.PostAsJsonAsync("/login", new { username, password });
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return body.RootElement.GetProperty("ws_token").GetString()!;
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string path,
        string? authorization = null,
        string? adminHeader = null,
        string? queryToken = null)
    {
        var separator = path.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var request = new HttpRequestMessage(
            method,
            queryToken is null
                ? path
                : path + separator + "ws_token=" + Uri.EscapeDataString(queryToken));
        if (authorization is not null)
        {
            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", authorization);
        }

        if (adminHeader is not null)
        {
            request.Headers.Add("X-Agent-Token", adminHeader);
        }

        return request;
    }

    private static async Task<string?> ErrorMessageAsync(HttpResponseMessage response)
    {
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        return body.RootElement.GetProperty("error").GetString();
    }
}
