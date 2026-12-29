using System.Security.Claims;
using System.Text;
using AiCs.Api.Authentication;
using AiCs.Application.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Api.ContractTests;

public sealed class AgentTokenAuthenticationHandlerTests
{
    private const string Secret =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const long FixedNow = 4_102_358_400;

    [Fact]
    public async Task AuthenticateUsesBearerTokenBeforeHeaderAndQueryTokens()
    {
        using var services = CreateServices();
        var context = CreateContext(services);
        context.Request.Headers.Authorization = $"  bEaReR {TokenFor(42)}  ";
        context.Request.Headers["X-Agent-Token"] = TokenFor(43);
        context.Request.QueryString = new QueryString($"?ws_token={Uri.EscapeDataString(TokenFor(44))}");

        var result = await AuthenticateAsync(services, context);

        Assert.True(result.Succeeded);
        Assert.Equal("42", result.Principal!.FindFirstValue(ClaimTypes.NameIdentifier));
    }

    [Fact]
    public async Task InvalidNonEmptyBearerDoesNotFallBackToValidOtherSources()
    {
        using var services = CreateServices();
        var context = CreateContext(services);
        context.Request.Headers.Authorization = "Bearer invalid";
        context.Request.Headers["X-Agent-Token"] = TokenFor(42);
        context.Request.QueryString = new QueryString($"?ws_token={Uri.EscapeDataString(TokenFor(43))}");

        var result = await AuthenticateAsync(services, context);

        Assert.False(result.Succeeded);
        Assert.False(result.None);
    }

    [Fact]
    public async Task EmptyBearerFallsBackToAgentHeader()
    {
        using var services = CreateServices();
        var context = CreateContext(services);
        context.Request.Headers.Authorization = "Bearer   ";
        context.Request.Headers["X-Agent-Token"] = $"  {TokenFor(42)}  ";

        var result = await AuthenticateAsync(services, context);

        Assert.True(result.Succeeded);
        Assert.Equal("42", result.Principal!.FindFirstValue(ClaimTypes.NameIdentifier));
    }

    [Fact]
    public async Task AgentHeaderWinsOverQueryAndQueryIsUsedAsLastSource()
    {
        using var services = CreateServices();
        var context = CreateContext(services);
        context.Request.Headers["X-Agent-Token"] = $"  {TokenFor(42)}  ";
        context.Request.QueryString = new QueryString($"?ws_token={Uri.EscapeDataString(TokenFor(43))}");

        var headerResult = await AuthenticateAsync(services, context);
        Assert.True(headerResult.Succeeded);
        Assert.Equal("42", headerResult.Principal!.FindFirstValue(ClaimTypes.NameIdentifier));

        using var queryServices = CreateServices();
        var queryContext = CreateContext(queryServices);
        queryContext.Request.QueryString =
            new QueryString($"?ws_token={Uri.EscapeDataString(TokenFor(43))}");
        var queryResult = await AuthenticateAsync(queryServices, queryContext);

        Assert.True(queryResult.Succeeded);
        Assert.Equal("43", queryResult.Principal!.FindFirstValue(ClaimTypes.NameIdentifier));
    }

    [Fact]
    public async Task XUserIdIsIgnoredAndSuccessfulIdentityContainsOnlyNameIdentifier()
    {
        using var services = CreateServices();
        var context = CreateContext(services);
        context.Request.Headers["X-User-Id"] = "999";

        var noTokenResult = await AuthenticateAsync(services, context);

        Assert.True(noTokenResult.None);

        using var tokenServices = CreateServices();
        var tokenContext = CreateContext(tokenServices);
        tokenContext.Request.Headers["X-User-Id"] = "999";
        tokenContext.Request.Headers["X-Agent-Token"] = TokenFor(42);
        var tokenResult = await AuthenticateAsync(tokenServices, tokenContext);

        Assert.True(tokenResult.Succeeded);
        Assert.Equal(
            [ClaimTypes.NameIdentifier],
            tokenResult.Principal!.Claims.Select(claim => claim.Type));
        Assert.Equal("42", tokenResult.Principal.FindFirstValue(ClaimTypes.NameIdentifier));
    }

    [Fact]
    public async Task ExpiredTokenFailsAuthentication()
    {
        using var services = CreateServices(4_102_444_801);
        var context = CreateContext(services);
        context.Request.Headers["X-Agent-Token"] = TokenFor(42);

        var result = await AuthenticateAsync(services, context);

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task ChallengeReturnsExactUnauthorizedJsonWithoutRedirect()
    {
        using var services = CreateServices();
        var context = CreateContext(services);

        await services.GetRequiredService<IAuthenticationService>()
            .ChallengeAsync(context, AgentTokenAuthenticationHandler.SchemeName, null);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.Equal("application/json; charset=utf-8", context.Response.ContentType);
        context.Response.Body.Position = 0;
        Assert.Equal(
            "{\"error\":\"未授权访问，请登录\"}",
            await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync());
        Assert.Equal(0, context.Response.Headers.Location.Count);
    }

    private static ServiceProvider CreateServices(long unixTimeSeconds = FixedNow)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = AgentTokenAuthenticationHandler.SchemeName;
                options.DefaultChallengeScheme = AgentTokenAuthenticationHandler.SchemeName;
            })
            .AddScheme<AuthenticationSchemeOptions, AgentTokenAuthenticationHandler>(
                AgentTokenAuthenticationHandler.SchemeName,
                _ => { });
        services.AddSingleton(CreateTokenService(unixTimeSeconds));
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateContext(IServiceProvider services)
    {
        var context = new DefaultHttpContext();
        context.RequestServices = services;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static Task<AuthenticateResult> AuthenticateAsync(
        IServiceProvider services,
        HttpContext context) =>
        services.GetRequiredService<IAuthenticationService>()
            .AuthenticateAsync(context, AgentTokenAuthenticationHandler.SchemeName);

    private static string TokenFor(long userId) =>
        CreateTokenService(FixedNow).Generate(userId).Token;

    private static AgentTokenService CreateTokenService(long unixTimeSeconds) =>
        new(new FixedTimeProvider(DateTimeOffset.FromUnixTimeSeconds(unixTimeSeconds)), Encoding.UTF8.GetBytes(Secret));

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
