using AiCs.Api.Controllers;
using AiCs.Application.Authentication;
using AiCs.Application.Users;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AiCs.Api.Controllers;

[ApiController]
[Route("")]
[Route("api")]
public sealed class AuthController(
    IUserQueries userQueries,
    AgentTokenService tokenService,
    ILogger<AuthController> logger) : ControllerBase
{
    [AllowAnonymous]
    [HttpPost("login")]
    public async Task<IActionResult> Login(CancellationToken cancellationToken)
    {
        var body = await ApiControllerSupport.ReadJsonAsync<LoginRequest>(
                Request,
                cancellationToken,
                static () => new LoginRequest(null, null))
            .ConfigureAwait(false);
        if (!body.IsValid
            || string.IsNullOrEmpty(body.Value!.Username)
            || string.IsNullOrEmpty(body.Value.Password))
        {
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "用户名和密码不能为空");
        }

        try
        {
            var credentials = await userQueries.FindCredentialsByUsernameAsync(
                    body.Value.Username,
                    cancellationToken)
                .ConfigureAwait(false);
            if (credentials.IsFailure)
            {
                if (string.Equals(credentials.Error.Code, "user.not_found", StringComparison.Ordinal))
                {
                    return InvalidCredentials();
                }

                logger.LogError(
                    "Login credential lookup failed with code {ErrorCode}.",
                    credentials.Error.Code);
                return ApiControllerSupport.Error(
                    this,
                    StatusCodes.Status500InternalServerError,
                    "登录失败");
            }

            if (!UserCommandService.VerifyPassword(body.Value.Password, credentials.Value.PasswordHash))
            {
                return InvalidCredentials();
            }

            var token = tokenService.Generate(credentials.Value.Id);
            return Ok(new
            {
                message = "登录成功",
                user_id = credentials.Value.Id,
                username = credentials.Value.Username,
                role = credentials.Value.Role,
                ws_token = token.Token,
                ws_token_exp = token.ExpiresAt,
                permissions = credentials.Value.Permissions
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Login failed unexpectedly.");
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status500InternalServerError,
                "登录失败");
        }
    }

    [AllowAnonymous]
    [HttpPost("logout")]
    public IActionResult Logout() => Ok(new { message = "退出成功" });

    private IActionResult InvalidCredentials() =>
        ApiControllerSupport.Error(
            this,
            StatusCodes.Status401Unauthorized,
            "用户名或密码错误");

    private sealed record LoginRequest(string? Username, string? Password);
}
