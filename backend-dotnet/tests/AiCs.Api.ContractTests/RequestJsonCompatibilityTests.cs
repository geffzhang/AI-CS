using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AiCs.Api.Controllers;
using AiCs.Application.Users;
using Compendium.Core.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiCs.Api.ContractTests;

public sealed class RequestJsonCompatibilityTests
{
    [Theory]
    [InlineData("{\"username\":\"first\",\"password\":\"secret\"}garbage")]
    [InlineData("{\"username\":\"first\",\"password\":\"secret\"} {\"username\":\"second\"}")]
    public async Task LoginReadsFirstJsonValueAndIgnoresTrailingData(string json)
    {
        var userQueries = new FakeUserQueries();
        var controller = new AuthController(
            userQueries,
            null!,
            NullLogger<AuthController>.Instance);
        SetRequest(controller, json);

        var result = await controller.Login(CancellationToken.None);

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, response.StatusCode);
        Assert.Equal("用户名或密码错误", ErrorMessage(response.Value));
        Assert.Equal("first", userQueries.QueriedUsername);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("null 1")]
    [InlineData("nullx")]
    [InlineData("{\"username\":\"\",\"password\":\"\"}garbage")]
    public async Task CreateUserUsesDecodedFirstValueForRequiredFieldValidation(string json)
    {
        var controller = CreateAdminController();
        SetRequest(controller, json);

        var result = await controller.CreateUser(CancellationToken.None);

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal("用户名和密码不能为空", ErrorMessage(response.Value));
    }

    [Fact]
    public async Task CreateUserRejectsMalformedFirstJsonValue()
    {
        var controller = CreateAdminController();
        SetRequest(controller, "{\"username\":}");

        var result = await controller.CreateUser(CancellationToken.None);

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal("请求参数错误", ErrorMessage(response.Value));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("null 2")]
    public async Task UpdateUserTreatsNullFirstValueAsZeroValueRequest(string json)
    {
        var controller = CreateAdminController(new FakeUserQueries());
        SetRequest(controller, json, ("id", "1"));

        var result = await controller.UpdateUser(CancellationToken.None);

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status404NotFound, response.StatusCode);
        Assert.Equal("用户不存在", ErrorMessage(response.Value));
    }

    [Fact]
    public async Task UpdatePasswordTreatsNullFirstValueAsZeroValueRequest()
    {
        var controller = CreateAdminController();
        SetRequest(controller, "null 1", ("id", "1"));

        var result = await controller.UpdatePassword(CancellationToken.None);

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, response.StatusCode);
        Assert.Equal("未授权访问，请登录", ErrorMessage(response.Value));
    }

    [Fact]
    public async Task AdminUpdateChecksTargetIdBeforeParsingRequestBody()
    {
        var controller = CreateAdminController();
        SetRequest(controller, "{", ("id", "not-a-number"));

        var result = await controller.UpdateUser(CancellationToken.None);

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal("用户ID不合法", ErrorMessage(response.Value));
    }

    [Fact]
    public async Task ProfileUpdateChecksSelfAuthorizationBeforeParsingRequestBody()
    {
        var controller = new ProfileController(
            new UserCommandService(null!, null!, null!, null!),
            NullLogger<ProfileController>.Instance);
        SetRequest(
            controller,
            "{",
            ("user_id", "2"),
            new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "1")],
                "test")));

        var result = await controller.UpdateProfile(CancellationToken.None);

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, response.StatusCode);
        Assert.Equal("无权访问其他用户的资料", ErrorMessage(response.Value));
    }

    [Fact]
    public async Task ProfileRejectsPlusSignInRouteIdLikeGoParseUint()
    {
        var controller = new ProfileController(
            new UserCommandService(null!, null!, null!, null!),
            NullLogger<ProfileController>.Instance);
        SetRequest(
            controller,
            string.Empty,
            ("user_id", "+1"),
            new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "1")],
                "test")));

        var result = await controller.GetProfile(CancellationToken.None);

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal("user_id 不合法", ErrorMessage(response.Value));
    }

    [Fact]
    public async Task ProfileUpdateReadsJsonOnlyAfterSelfCheckAndAcceptsNullFirstValue()
    {
        var controller = new ProfileController(
            new UserCommandService(null!, null!, null!, null!),
            NullLogger<ProfileController>.Instance);
        SetRequest(
            controller,
            "null 1",
            ("user_id", "0"),
            new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "0")],
                "test")));

        var result = await controller.UpdateProfile(CancellationToken.None);

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status500InternalServerError, response.StatusCode);
        Assert.Equal("用户不存在", ErrorMessage(response.Value));
    }

    private static AdminUsersController CreateAdminController(IUserQueries? userQueries = null) =>
        new(
            userQueries!,
            new UserCommandService(null!, null!, null!, null!),
            NullLogger<AdminUsersController>.Instance);

    private static void SetRequest(
        ControllerBase controller,
        string json,
        (string Key, string Value)? routeValue = null,
        ClaimsPrincipal? user = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var routeData = new RouteData();
        if (routeValue is { } route)
        {
            routeData.Values[route.Key] = route.Value;
        }

        context.User = user ?? new ClaimsPrincipal(new ClaimsIdentity());
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = context,
            RouteData = routeData
        };
    }

    private static string? ErrorMessage(object? response) =>
        JsonSerializer.SerializeToElement(response).GetProperty("Error").GetString();

    private sealed class FakeUserQueries : IUserQueries
    {
        public string? QueriedUsername { get; private set; }

        public Task<Result<IReadOnlyList<UserSummary>>> ListAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<UserSummary>> GetByIdAsync(long id, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Failure<UserSummary>(Error.Failure("user.not_found", "not found")));

        public Task<Result<AgentProfile>> GetProfileAsync(long id, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<UserCredential>> FindCredentialsByUsernameAsync(
            string username,
            CancellationToken cancellationToken)
        {
            QueriedUsername = username;
            return Task.FromResult(Result.Failure<UserCredential>(Error.Failure("user.not_found", "not found")));
        }

        public Task<Result<AuthenticatedUser>> FindAuthenticatedUserByIdAsync(
            long id,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
