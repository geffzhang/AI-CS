using System.Globalization;
using System.Security.Claims;
using AiCs.Application.Users;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AiCs.Api.Controllers;

[ApiController]
[Authorize]
[Route("")]
[Route("api")]
public sealed class ProfileController(
    UserCommandService userCommands,
    ILogger<ProfileController> logger) : ControllerBase
{
    [HttpGet("agent/profile/{user_id}")]
    public async Task<IActionResult> GetProfile(CancellationToken cancellationToken)
    {
        if (!TryParseProfileId(out var userId, out var error))
        {
            return ApiControllerSupport.Error(this, StatusCodes.Status400BadRequest, error);
        }

        if (!IsSelf(userId))
        {
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status403Forbidden,
                "无权访问其他用户的资料");
        }

        try
        {
            var result = await userCommands.GetProfileAsync((long)userId, cancellationToken)
                .ConfigureAwait(false);
            if (result.IsFailure)
            {
                return ProfileFailure(result.Error.Code, "获取用户资料失败");
            }

            return Ok(result.Value);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Profile lookup failed unexpectedly.");
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status500InternalServerError,
                "获取用户资料失败");
        }
    }

    [HttpPut("agent/profile/{user_id}")]
    public async Task<IActionResult> UpdateProfile(CancellationToken cancellationToken)
    {
        if (!TryParseProfileId(out var userId, out var error))
        {
            return ApiControllerSupport.Error(this, StatusCodes.Status400BadRequest, error);
        }

        if (!IsSelf(userId))
        {
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status403Forbidden,
                "无权访问其他用户的资料");
        }

        var body = await ApiControllerSupport.ReadJsonAsync<UpdateProfileRequest>(
                Request,
                cancellationToken,
                static () => new UpdateProfileRequest(null, null, null))
            .ConfigureAwait(false);
        if (!body.IsValid)
        {
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "请求参数错误");
        }

        try
        {
            var request = body.Value!;
            var result = await userCommands.UpdateProfileAsync(
                    (long)userId,
                    new UserProfileUpdateRequest(
                        request.Nickname,
                        request.Email,
                        request.ReceiveAiConversations),
                    cancellationToken)
                .ConfigureAwait(false);
            if (result.IsFailure)
            {
                return ProfileFailure(result.Error.Code, "更新用户资料失败");
            }

            return Ok(result.Value);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Profile update failed unexpectedly.");
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status500InternalServerError,
                "更新用户资料失败");
        }
    }

    private IActionResult ProfileFailure(string code, string failureMessage)
    {
        if (string.Equals(code, "user.not_found", StringComparison.Ordinal))
        {
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status500InternalServerError,
                "用户不存在");
        }

        logger.LogError("Profile operation failed with code {ErrorCode}.", code);
        return ApiControllerSupport.Error(
            this,
            StatusCodes.Status500InternalServerError,
            failureMessage);
    }

    private bool TryParseProfileId(out ulong userId, out string error)
    {
        var value = RouteData.Values["user_id"]?.ToString();
        if (!ApiControllerSupport.TryParseUnsignedRouteId(value, out userId))
        {
            error = "user_id 不合法";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private bool IsSelf(ulong userId) =>
        ulong.TryParse(
            User.FindFirstValue(ClaimTypes.NameIdentifier),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var authenticatedId)
        && authenticatedId == userId;

    private sealed record UpdateProfileRequest(
        string? Nickname,
        string? Email,
        bool? ReceiveAiConversations);
}
