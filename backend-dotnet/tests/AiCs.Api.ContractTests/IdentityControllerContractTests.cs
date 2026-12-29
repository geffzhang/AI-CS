using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using System.Text.Json;
using AiCs.Api.Serialization;
using AiCs.Application.Users;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Api.ContractTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class IdentityControllerContractTests(PostgreSqlApiFixture fixture)
{
    [Fact]
    public async Task LoginRouteIsMappedAtRootAndApiPrefix()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(global::Program).Assembly);
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var rootResponse = await client.GetAsync("/login");
        using var apiResponse = await client.GetAsync("/api/login");

        Assert.Equal(System.Net.HttpStatusCode.MethodNotAllowed, rootResponse.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.MethodNotAllowed, apiResponse.StatusCode);
    }

    public sealed class GoTimestampJsonConverterContractTests
    {
        [Fact]
        public void DateTimeTypesUseLocalRfc3339OffsetAndTrimOnlyTrailingFractionZeros()
        {
            var options = new JsonSerializerOptions();
            options.Converters.Add(new GoTimestampJsonConverter());
            var value = new DateTimeOffset(2026, 12, 25, 12, 34, 56, TimeSpan.Zero)
                .AddTicks(1_234_000);
            var local = value.ToLocalTime();
            var expected = $"\"{local:yyyy-MM-dd'T'HH:mm:ss}.1234{Offset(local.Offset)}\"";

            if (local.Offset == TimeSpan.FromHours(8))
            {
                Assert.Equal("\"2026-12-25T20:34:56.1234+08:00\"", expected);
            }

            Assert.Equal(expected, JsonSerializer.Serialize(value, options));
            Assert.Equal(expected, JsonSerializer.Serialize(value.UtcDateTime, options));
        }

        private static string Offset(TimeSpan offset) =>
            offset == TimeSpan.Zero
                ? "Z"
                : string.Concat(
                    offset < TimeSpan.Zero ? "-" : "+",
                    offset.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task LoginMapsRequiredAndCredentialErrorsForBothPrefixes()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();

        foreach (var prefix in new[] { string.Empty, "/api" })
        {
            using var missing = await client.PostAsJsonAsync($"{prefix}/login", new { username = "missing" });
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal(
                "用户名和密码不能为空",
                await ErrorMessageAsync(missing));

            using var wrong = await client.PostAsJsonAsync(
                $"{prefix}/login",
                new { username = "unknown-user", password = "wrong-password" });
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            Assert.Equal("用户名或密码错误", await ErrorMessageAsync(wrong));
        }
    }

    [Fact]
    public async Task LoginAndLogoutHaveTheExpectedWireFieldsAndLogoutKeepsTheTokenValid()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        const string username = "identity-login-agent";
        const string password = "identity-login-password";
        await CreateUserAsync(factory, username, password, "agent", ["users"]);

        using var login = await client.PostAsJsonAsync(
            "/api/login",
            new { username, password });
        using var loginBody = await JsonDocument.ParseAsync(await login.Content.ReadAsStreamAsync());

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var properties = loginBody.RootElement.EnumerateObject()
            .Select(property => property.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            new[] { "message", "permissions", "role", "user_id", "username", "ws_token", "ws_token_exp" }
                .Order(StringComparer.Ordinal),
            properties);
        Assert.Equal("登录成功", loginBody.RootElement.GetProperty("message").GetString());
        Assert.Equal(username, loginBody.RootElement.GetProperty("username").GetString());
        Assert.Equal("agent", loginBody.RootElement.GetProperty("role").GetString());
        Assert.Equal("users", Assert.Single(loginBody.RootElement.GetProperty("permissions").EnumerateArray()).GetString());
        Assert.True(loginBody.RootElement.GetProperty("user_id").GetInt64() > 0);
        Assert.True(loginBody.RootElement.GetProperty("ws_token_exp").GetInt64() > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var token = loginBody.RootElement.GetProperty("ws_token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));

        using var trailingLoginRequest = new HttpRequestMessage(HttpMethod.Post, "/api/login")
        {
            Content = new StringContent(
                $"{{\"username\":\"{username}\",\"password\":\"{password}\"}}garbage")
        };
        using var trailingLogin = await client.SendAsync(trailingLoginRequest);
        using var trailingLoginBody = await JsonDocument.ParseAsync(
            await trailingLogin.Content.ReadAsStreamAsync());
        Assert.Equal(HttpStatusCode.OK, trailingLogin.StatusCode);
        Assert.Equal(username, trailingLoginBody.RootElement.GetProperty("username").GetString());

        using var rootLogin = await client.PostAsJsonAsync("/login", new { username, password });
        using var rootLoginBody = await JsonDocument.ParseAsync(await rootLogin.Content.ReadAsStreamAsync());
        Assert.Equal(HttpStatusCode.OK, rootLogin.StatusCode);
        foreach (var property in new[] { "message", "user_id", "username", "role", "permissions" })
        {
            Assert.Equal(
                loginBody.RootElement.GetProperty(property).ToString(),
                rootLoginBody.RootElement.GetProperty(property).ToString());
        }

        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/logout");
        logoutRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var logout = await client.SendAsync(logoutRequest);
        using var logoutBody = await JsonDocument.ParseAsync(await logout.Content.ReadAsStreamAsync());
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Equal("退出成功", logoutBody.RootElement.GetProperty("message").GetString());

        using var apiLogoutRequest = new HttpRequestMessage(HttpMethod.Post, "/api/logout");
        apiLogoutRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var apiLogout = await client.SendAsync(apiLogoutRequest);
        Assert.Equal(HttpStatusCode.OK, apiLogout.StatusCode);

        using var protectedRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/users");
        protectedRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var protectedResponse = await client.SendAsync(protectedRequest);
        Assert.Equal(HttpStatusCode.Forbidden, protectedResponse.StatusCode);
    }

    [Fact]
    public async Task SummaryAndProfileUseGoFieldNamesAndTimestampShape()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var admin = await CreateUserAsync(
            factory,
            $"identity-admin-{Guid.NewGuid():N}",
            "identity-admin-password",
            "admin",
            []);
        var user = await CreateUserAsync(
            factory,
            $"identity-profile-{Guid.NewGuid():N}",
            "identity-profile-password",
            "agent",
            ["chat"]);
        var adminToken = await LoginTokenAsync(client, admin.Username, "identity-admin-password");
        var profileToken = await LoginTokenAsync(client, user.Username, "identity-profile-password");

        using var summaryRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/users");
        summaryRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        using var summaries = await client.SendAsync(summaryRequest);
        using var summariesBody = await JsonDocument.ParseAsync(await summaries.Content.ReadAsStreamAsync());
        var summary = Assert.Single(
            summariesBody.RootElement.EnumerateArray(),
            entry => entry.GetProperty("id").GetInt64() == user.Id);
        Assert.Equal(
            new[]
            {
                "avatar_url", "created_at", "email", "id", "nickname", "permissions",
                "receive_ai_conversations", "role", "updated_at", "username"
            }.Order(StringComparer.Ordinal),
            summary.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        AssertTimestamp(summary.GetProperty("created_at").GetString());
        AssertTimestamp(summary.GetProperty("updated_at").GetString());

        using var profileRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/agent/profile/{user.Id}");
        profileRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", profileToken);
        using var profileResponse = await client.SendAsync(profileRequest);
        using var profileBody = await JsonDocument.ParseAsync(await profileResponse.Content.ReadAsStreamAsync());
        Assert.Equal(HttpStatusCode.OK, profileResponse.StatusCode);
        Assert.Equal(
            new[]
            {
                "avatar_url", "email", "id", "nickname", "permissions",
                "receive_ai_conversations", "role", "username"
            }.Order(StringComparer.Ordinal),
            profileBody.RootElement.EnumerateObject()
                .Select(property => property.Name)
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AuthorizationAndSelfChecksPrecedeRouteTargetAndBodyParsing()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var admin = await CreateUserAsync(
            factory,
            $"identity-order-admin-{Guid.NewGuid():N}",
            "identity-order-admin-password",
            "admin",
            []);
        var agent = await CreateUserAsync(
            factory,
            $"identity-order-agent-{Guid.NewGuid():N}",
            "identity-order-agent-password",
            "agent",
            ["users"]);
        var adminToken = await LoginTokenAsync(client, admin.Username, "identity-order-admin-password");
        var agentToken = await LoginTokenAsync(client, agent.Username, "identity-order-agent-password");

        using var unauthenticated = await client.GetAsync("/admin/users");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal("未授权访问，请登录", await ErrorMessageAsync(unauthenticated));

        using var forbiddenAdminRequest = new HttpRequestMessage(
            HttpMethod.Put,
            "/admin/users/not-a-number")
        {
            Content = new StringContent("{")
        };
        forbiddenAdminRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", agentToken);
        using var forbiddenAdmin = await client.SendAsync(forbiddenAdminRequest);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenAdmin.StatusCode);
        Assert.Equal(
            "权限不足，只有管理员才能执行此操作",
            await ErrorMessageAsync(forbiddenAdmin));

        using var malformedCrossProfileRequest = new HttpRequestMessage(
            HttpMethod.Put,
            $"/agent/profile/{admin.Id}")
        {
            Content = new StringContent("{")
        };
        malformedCrossProfileRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", agentToken);
        using var crossProfile = await client.SendAsync(malformedCrossProfileRequest);
        Assert.Equal(HttpStatusCode.Forbidden, crossProfile.StatusCode);
        Assert.Equal("无权访问其他用户的资料", await ErrorMessageAsync(crossProfile));

        using var malformedSelfProfileRequest = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/agent/profile/{agent.Id}")
        {
            Content = new StringContent("{")
        };
        malformedSelfProfileRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", agentToken);
        using var malformedSelfProfile = await client.SendAsync(malformedSelfProfileRequest);
        Assert.Equal(HttpStatusCode.BadRequest, malformedSelfProfile.StatusCode);
        Assert.Equal("请求参数错误", await ErrorMessageAsync(malformedSelfProfile));

        using var malformedAdminRequest = new HttpRequestMessage(
            HttpMethod.Put,
            "/api/admin/users/not-a-number")
        {
            Content = new StringContent("{")
        };
        malformedAdminRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        using var malformedAdmin = await client.SendAsync(malformedAdminRequest);
        Assert.Equal(HttpStatusCode.BadRequest, malformedAdmin.StatusCode);
        Assert.Equal("用户ID不合法", await ErrorMessageAsync(malformedAdmin));
    }

    [Fact]
    public async Task AdminUserEndpointsReturnGoCompatibleBodies()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var admin = await CreateUserAsync(
            factory,
            $"identity-crud-admin-{Guid.NewGuid():N}",
            "identity-crud-admin-password",
            "admin",
            []);
        var adminToken = await LoginTokenAsync(client, admin.Username, "identity-crud-admin-password");

        using var nullUserRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/users")
        {
            Content = new StringContent("null")
        };
        nullUserRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        using var nullUserResponse = await client.SendAsync(nullUserRequest);
        Assert.Equal(HttpStatusCode.BadRequest, nullUserResponse.StatusCode);
        Assert.Equal("用户名和密码不能为空", await ErrorMessageAsync(nullUserResponse));

        using var duplicateAgentRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/agents")
        {
            Content = JsonContent.Create(new { username = admin.Username, password = "duplicate-agent-password" })
        };
        duplicateAgentRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        using var duplicateAgentResponse = await client.SendAsync(duplicateAgentRequest);
        Assert.Equal(HttpStatusCode.BadRequest, duplicateAgentResponse.StatusCode);
        Assert.Equal("用户名已存在", await ErrorMessageAsync(duplicateAgentResponse));

        using var anonymous = await client.GetAsync("/admin/users");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var malformedAgentCases = new[]
        {
            ("{", "unexpected EOF"),
            ("not-json", "invalid character 'o' in literal null (expecting 'u')"),
            ("{\"username\":}", "invalid character '}' looking for beginning of value"),
            (
                "{\"username\":1}",
                "json: cannot unmarshal number into Go struct field createAgentRequest.username of type string"),
            ("[]", "json: cannot unmarshal array into Go value of type controller.createAgentRequest"),
            ("", "EOF")
        };
        foreach (var (json, expectedError) in malformedAgentCases)
        {
            using var malformedAgentRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/agents")
            {
                Content = new StringContent(json)
            };
            malformedAgentRequest.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
            using var malformedAgentResponse = await client.SendAsync(malformedAgentRequest);
            Assert.Equal(HttpStatusCode.BadRequest, malformedAgentResponse.StatusCode);
            Assert.Equal(expectedError, await ErrorMessageAsync(malformedAgentResponse));
        }

        using var nullAgentRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/agents")
        {
            Content = new StringContent("null")
        };
        nullAgentRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        using var nullAgentResponse = await client.SendAsync(nullAgentRequest);
        Assert.Equal(HttpStatusCode.BadRequest, nullAgentResponse.StatusCode);
        Assert.Equal("username and password are required", await ErrorMessageAsync(nullAgentResponse));

        using var createRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/users")
        {
            Content = JsonContent.Create(new
            {
                username = $"identity-crud-agent-{Guid.NewGuid():N}",
                password = "identity-crud-agent-password",
                role = "agent",
                permissions = new[] { "chat" }
            })
        };
        createRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        using var createResponse = await client.SendAsync(createRequest);
        using var createBody = await JsonDocument.ParseAsync(await createResponse.Content.ReadAsStreamAsync());
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        Assert.Equal("创建成功", createBody.RootElement.GetProperty("message").GetString());
        var createdUser = createBody.RootElement.GetProperty("user");
        Assert.Equal(
            new[]
            {
                "avatar_url", "created_at", "email", "id", "nickname", "permissions",
                "receive_ai_conversations", "role", "updated_at", "username"
            }.Order(StringComparer.Ordinal),
            createdUser.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        var userId = createdUser.GetProperty("id").GetInt64();

        using var getRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/admin/users/{userId}");
        getRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        using var getResponse = await client.SendAsync(getRequest);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);

        using var updateRequest = new HttpRequestMessage(HttpMethod.Put, $"/admin/users/{userId}")
        {
            Content = JsonContent.Create(new
            {
                nickname = "updated",
                email = "updated@example.invalid",
                permissions = new[] { "settings", "chat", "settings" },
                receive_ai_conversations = false
            })
        };
        updateRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        using var updateResponse = await client.SendAsync(updateRequest);
        using var updateBody = await JsonDocument.ParseAsync(await updateResponse.Content.ReadAsStreamAsync());
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        Assert.Equal("更新成功", updateBody.RootElement.GetProperty("message").GetString());
        Assert.Equal(
            new[] { "chat", "settings" },
            updateBody.RootElement.GetProperty("user").GetProperty("permissions")
                .EnumerateArray().Select(permission => permission.GetString()));

        using var passwordRequest = new HttpRequestMessage(
            HttpMethod.Put,
            $"/admin/users/{userId}/password")
        {
            Content = JsonContent.Create(new
            {
                old_password = "ignored-for-admin-reset",
                new_password = "identity-crud-replacement-password"
            })
        };
        passwordRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        using var passwordResponse = await client.SendAsync(passwordRequest);
        using var passwordBody = await JsonDocument.ParseAsync(await passwordResponse.Content.ReadAsStreamAsync());
        Assert.Equal(HttpStatusCode.OK, passwordResponse.StatusCode);
        Assert.Equal("密码更新成功", passwordBody.RootElement.GetProperty("message").GetString());

        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, $"/admin/users/{userId}");
        deleteRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        using var deleteResponse = await client.SendAsync(deleteRequest);
        using var deleteBody = await JsonDocument.ParseAsync(await deleteResponse.Content.ReadAsStreamAsync());
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        Assert.Equal("删除成功", deleteBody.RootElement.GetProperty("message").GetString());
        Assert.Equal(0, deleteBody.RootElement.GetProperty("transferred_ai_configs").GetInt64());

        using var agentRequest = new HttpRequestMessage(HttpMethod.Post, "/api/admin/agents")
        {
            Content = JsonContent.Create(new
            {
                username = $"identity-crud-created-agent-{Guid.NewGuid():N}",
                password = "identity-crud-agent-password",
                permissions = new[] { "invalid" }
            })
        };
        agentRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
        using var agentResponse = await client.SendAsync(agentRequest);
        using var agentBody = await JsonDocument.ParseAsync(await agentResponse.Content.ReadAsStreamAsync());
        Assert.Equal(HttpStatusCode.OK, agentResponse.StatusCode);
        Assert.Equal(
            new[] { "message", "role", "user_id", "username" }.Order(StringComparer.Ordinal),
            agentBody.RootElement.EnumerateObject()
                .Select(property => property.Name)
                .Order(StringComparer.Ordinal));
        Assert.Equal("agent", agentBody.RootElement.GetProperty("role").GetString());
    }

    [Fact]
    public async Task ProfilePutUpdatesTheAuthenticatedUsersOwnProfile()
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        var user = await CreateUserAsync(
            factory,
            $"identity-profile-put-{Guid.NewGuid():N}",
            "identity-profile-put-password",
            "agent",
            ["chat"]);
        var token = await LoginTokenAsync(client, user.Username, "identity-profile-put-password");

        using var request = new HttpRequestMessage(HttpMethod.Put, $"/agent/profile/{user.Id}")
        {
            Content = JsonContent.Create(new
            {
                nickname = "night shift",
                email = string.Empty,
                receive_ai_conversations = true
            })
        };
        request.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("night shift", body.RootElement.GetProperty("nickname").GetString());
        Assert.Equal(string.Empty, body.RootElement.GetProperty("email").GetString());
        Assert.True(body.RootElement.GetProperty("receive_ai_conversations").GetBoolean());
        Assert.Equal(8, body.RootElement.EnumerateObject().Count());
    }

    private static async Task<UserSummary> CreateUserAsync(
        ApiTestFactory factory,
        string username,
        string password,
        string role,
        IReadOnlyList<string> permissions)
    {
        var result = await factory.Services.GetRequiredService<UserCommandService>()
            .CreateUserAsync(username, password, role, permissions);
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

    private static async Task<string?> ErrorMessageAsync(HttpResponseMessage response)
    {
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        return body.RootElement.GetProperty("error").GetString();
    }

    private static void AssertTimestamp(string? value)
    {
        Assert.NotNull(value);
        Assert.True(DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var timestamp));
        Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(timestamp), timestamp.Offset);

        var dot = value.IndexOf('.');
        if (dot >= 0)
        {
            var offsetStart = value.EndsWith('Z')
                ? value.Length - 1
                : Math.Max(value.LastIndexOf('+'), value.LastIndexOf('-'));
            var fractionalDigits = offsetStart - dot - 1;
            Assert.InRange(fractionalDigits, 1, 7);
            Assert.NotEqual('0', value[offsetStart - 1]);
        }
    }
}
