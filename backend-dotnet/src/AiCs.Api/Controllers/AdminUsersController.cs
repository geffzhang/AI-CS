using System.Globalization;
using System.Security.Claims;
using AiCs.Api.Authorization;
using AiCs.Application.Users;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AiCs.Api.Controllers;

[ApiController]
[Authorize]
[ServiceFilter(typeof(AdminAccessFilter))]
[Route("")]
[Route("api")]
public sealed class AdminUsersController(
    IUserQueries userQueries,
    UserCommandService userCommands,
    ILogger<AdminUsersController> logger) : ControllerBase
{
    [HttpGet("admin/users")]
    public async Task<IActionResult> ListUsers(CancellationToken cancellationToken)
    {
        try
        {
            var result = await userQueries.ListAsync(cancellationToken).ConfigureAwait(false);
            if (result.IsFailure)
            {
                logger.LogError("User list query failed with code {ErrorCode}.", result.Error.Code);
                return ApiControllerSupport.Error(
                    this,
                    StatusCodes.Status500InternalServerError,
                    "获取用户列表失败");
            }

            var users = result.Value
                .OrderByDescending(user => user.CreatedAt)
                .ThenByDescending(user => user.Id)
                .ToArray();
            return Ok(users);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "User list query failed unexpectedly.");
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status500InternalServerError,
                "获取用户列表失败");
        }
    }

    [HttpGet("admin/users/{id}")]
    public async Task<IActionResult> GetUser(CancellationToken cancellationToken)
    {
        if (!ApiControllerSupport.TryParsePositiveLongRouteId(
                RouteValue("id"),
                out var id,
                out var exceedsLongRange))
        {
            return ApiControllerSupport.Error(this, StatusCodes.Status400BadRequest, "用户ID不合法");
        }

        if (exceedsLongRange)
        {
            return ApiControllerSupport.Error(this, StatusCodes.Status404NotFound, "用户不存在");
        }

        try
        {
            var result = await userQueries.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure)
            {
                return UserLookupFailure(result.Error.Code, "获取用户详情失败");
            }

            return Ok(result.Value);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "User detail query failed unexpectedly.");
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status500InternalServerError,
                "获取用户详情失败");
        }
    }

    [HttpPost("admin/users")]
    public async Task<IActionResult> CreateUser(CancellationToken cancellationToken)
    {
        var body = await ApiControllerSupport.ReadJsonAsync<CreateUserRequest>(
                Request,
                cancellationToken,
                static () => new CreateUserRequest(null, null, null, null, null, null))
            .ConfigureAwait(false);
        if (!body.IsValid)
        {
            return RequestParametersError();
        }

        try
        {
            var request = body.Value!;
            var permissions = string.Equals(
                    request.Role?.Trim(),
                    "admin",
                    StringComparison.Ordinal)
                ? null
                : request.Permissions;
            var result = await userCommands.CreateUserAsync(
                    request.Username ?? string.Empty,
                    request.Password ?? string.Empty,
                    request.Role ?? string.Empty,
                    permissions,
                    request.Nickname,
                    request.Email,
                    cancellationToken)
                .ConfigureAwait(false);
            if (result.IsFailure)
            {
                return CreateFailure(result.Error.Code, request.Permissions);
            }

            return Ok(new { message = "创建成功", user = result.Value });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "User creation failed unexpectedly.");
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status500InternalServerError,
                "创建用户失败");
        }
    }

    [HttpPut("admin/users/{id}")]
    public async Task<IActionResult> UpdateUser(CancellationToken cancellationToken)
    {
        if (!ApiControllerSupport.TryParsePositiveLongRouteId(
                RouteValue("id"),
                out var id,
                out var exceedsLongRange))
        {
            return ApiControllerSupport.Error(this, StatusCodes.Status400BadRequest, "用户ID不合法");
        }

        var body = await ApiControllerSupport.ReadJsonAsync<UpdateUserRequest>(
                Request,
                cancellationToken,
                static () => new UpdateUserRequest(null, null, null, null, null))
            .ConfigureAwait(false);
        if (!body.IsValid)
        {
            return RequestParametersError();
        }

        if (exceedsLongRange)
        {
            return ApiControllerSupport.Error(this, StatusCodes.Status404NotFound, "用户不存在");
        }

        try
        {
            var current = await userQueries.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
            if (current.IsFailure)
            {
                return UserLookupFailure(current.Error.Code, "更新用户失败");
            }

            var request = body.Value!;
            var effectiveRole = request.Role?.Trim() ?? current.Value.Role;
            var permissions = string.Equals(effectiveRole, "admin", StringComparison.Ordinal)
                ? null
                : request.Permissions;
            var updated = await userCommands.UpdateUserAsync(
                    id,
                    new UserUpdateRequest(
                        request.Role,
                        permissions,
                        request.Nickname,
                        request.Email,
                        request.ReceiveAiConversations),
                    cancellationToken)
                .ConfigureAwait(false);
            if (updated.IsFailure)
            {
                return UpdateFailure(updated.Error.Code, request.Permissions);
            }

            return Ok(new { message = "更新成功", user = updated.Value });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "User update failed unexpectedly.");
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status500InternalServerError,
                "更新用户失败");
        }
    }

    [HttpDelete("admin/users/{id}")]
    public async Task<IActionResult> DeleteUser(CancellationToken cancellationToken)
    {
        if (!ApiControllerSupport.TryParsePositiveLongRouteId(
                RouteValue("id"),
                out var id,
                out var exceedsLongRange))
        {
            return ApiControllerSupport.Error(this, StatusCodes.Status400BadRequest, "用户ID不合法");
        }

        if (exceedsLongRange)
        {
            return ApiControllerSupport.Error(this, StatusCodes.Status404NotFound, "用户不存在");
        }

        if (!TryGetCallerId(out var callerId))
        {
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status401Unauthorized,
                "未授权访问，请登录");
        }

        try
        {
            var result = await userCommands.DeleteUserAsync(id, callerId, cancellationToken)
                .ConfigureAwait(false);
            if (result.IsFailure)
            {
                return DeleteFailure(result.Error.Code);
            }

            return Ok(new
            {
                message = "删除成功",
                transferred_ai_configs = result.Value
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "User deletion failed unexpectedly.");
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status500InternalServerError,
                "删除用户失败");
        }
    }

    [HttpPut("admin/users/{id}/password")]
    public async Task<IActionResult> UpdatePassword(CancellationToken cancellationToken)
    {
        if (!ApiControllerSupport.TryParsePositiveLongRouteId(
                RouteValue("id"),
                out var id,
                out var exceedsLongRange))
        {
            return ApiControllerSupport.Error(this, StatusCodes.Status400BadRequest, "用户ID不合法");
        }

        var body = await ApiControllerSupport.ReadJsonAsync<UpdatePasswordRequest>(
                Request,
                cancellationToken,
                static () => new UpdatePasswordRequest(null, null))
            .ConfigureAwait(false);
        if (!body.IsValid)
        {
            return RequestParametersError();
        }

        if (exceedsLongRange)
        {
            return ApiControllerSupport.Error(this, StatusCodes.Status404NotFound, "用户不存在");
        }

        if (!TryGetCallerId(out var callerId))
        {
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status401Unauthorized,
                "未授权访问，请登录");
        }

        try
        {
            var target = await userQueries.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
            if (target.IsFailure)
            {
                return UserLookupFailure(target.Error.Code, "更新密码失败");
            }

            if (string.Equals(target.Value.Role, "admin", StringComparison.Ordinal))
            {
                return ApiControllerSupport.Error(
                    this,
                    StatusCodes.Status400BadRequest,
                    "管理员密码不允许通过前端修改，请使用数据库维护");
            }

            if (string.IsNullOrEmpty(body.Value!.NewPassword))
            {
                return ApiControllerSupport.Error(
                    this,
                    StatusCodes.Status400BadRequest,
                    "新密码不能为空");
            }

            var updated = await userCommands.UpdatePasswordAsync(
                    id,
                    callerId,
                    body.Value.OldPassword,
                    body.Value.NewPassword,
                    cancellationToken)
                .ConfigureAwait(false);
            if (updated.IsFailure)
            {
                return PasswordFailure(updated.Error.Code);
            }

            return Ok(new { message = "密码更新成功" });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "User password update failed unexpectedly.");
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status500InternalServerError,
                "更新密码失败");
        }
    }

    [HttpPost("admin/agents")]
    public async Task<IActionResult> CreateAgent(CancellationToken cancellationToken)
    {
        var body = await ApiControllerSupport.ReadJsonWithErrorMapperAsync(
                Request,
                cancellationToken,
                GoAgentJsonErrorMapper.Map,
                static () => new CreateAgentRequest(null, null, null, null))
            .ConfigureAwait(false);
        if (!body.IsValid)
        {
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                body.ErrorMessage ?? "unexpected EOF");
        }

        try
        {
            var request = body.Value!;
            var result = await userCommands.CreateAgentAsync(
                    request.Username ?? string.Empty,
                    request.Password ?? string.Empty,
                    request.Role,
                    cancellationToken)
                .ConfigureAwait(false);
            if (result.IsFailure)
            {
                return AgentCreationFailure(result.Error.Code);
            }

            return Ok(new
            {
                message = "创建成功",
                user_id = result.Value.Id,
                username = result.Value.Username,
                role = result.Value.Role
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Agent creation failed unexpectedly.");
            return ApiControllerSupport.Error(
                this,
                StatusCodes.Status500InternalServerError,
                "创建客服失败");
        }
    }

    private IActionResult AgentCreationFailure(string code) =>
        code switch
        {
            "user.create.required" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "username and password are required"),
            "user.username_exists" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "用户名已存在"),
            _ => CreateFailure(code, null)
        };

    private IActionResult UserLookupFailure(string code, string failureMessage)
    {
        if (string.Equals(code, "user.not_found", StringComparison.Ordinal))
        {
            return ApiControllerSupport.Error(this, StatusCodes.Status404NotFound, "用户不存在");
        }

        logger.LogError("User lookup failed with code {ErrorCode}.", code);
        return ApiControllerSupport.Error(this, StatusCodes.Status500InternalServerError, failureMessage);
    }

    private IActionResult CreateFailure(string code, IReadOnlyList<string>? permissions) =>
        code switch
        {
            "user.create.required" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "用户名和密码不能为空"),
            "user.username_exists" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "用户名已存在"),
            "user.role.invalid" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "角色只能是 admin 或 agent"),
            "user.permissions.invalid" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                InvalidPermissionsMessage(permissions)),
            "user.password.invalid" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "密码加密失败"),
            _ => UnexpectedFailure(code, "创建用户失败")
        };

    private IActionResult UpdateFailure(string code, IReadOnlyList<string>? permissions) =>
        code switch
        {
            "user.not_found" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status404NotFound,
                "用户不存在"),
            "user.role.invalid" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "角色只能是 admin 或 agent"),
            "user.permissions.invalid" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                InvalidPermissionsMessage(permissions)),
            _ => UnexpectedFailure(code, "更新用户失败")
        };

    private IActionResult DeleteFailure(string code) =>
        code switch
        {
            "user.not_found" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status404NotFound,
                "用户不存在"),
            "user.delete.self" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "不能删除当前登录用户"),
            "user.delete.admin" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "管理员账号不允许通过前端删除，请使用数据库维护"),
            _ => UnexpectedFailure(code, "删除用户失败")
        };

    private IActionResult PasswordFailure(string code) =>
        code switch
        {
            "user.not_found" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status404NotFound,
                "用户不存在"),
            "user.password.admin" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "管理员密码不允许通过前端修改，请使用数据库维护"),
            "user.password.invalid" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "密码加密失败"),
            "user.password.old_required" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "需要提供旧密码"),
            "user.password.old_invalid" => ApiControllerSupport.Error(
                this,
                StatusCodes.Status400BadRequest,
                "旧密码不正确"),
            _ => UnexpectedFailure(code, "更新密码失败")
        };

    private IActionResult UnexpectedFailure(string code, string message)
    {
        logger.LogError("Identity command failed with code {ErrorCode}.", code);
        return ApiControllerSupport.Error(this, StatusCodes.Status500InternalServerError, message);
    }

    private static string InvalidPermissionsMessage(IReadOnlyList<string>? permissions)
    {
        string[] allowed =
        [
            "analytics",
            "chat",
            "faqs",
            "kb_test",
            "knowledge",
            "logs",
            "prompts",
            "settings",
            "users"
        ];
        var known = new HashSet<string>(allowed, StringComparer.Ordinal);
        var invalid = permissions?
            .Where(permission => permission is not null)
            .Select(permission => permission.Trim())
            .Where(permission => permission.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault(permission => !known.Contains(permission));
        return invalid is null
            ? "存在不支持的权限键"
            : $"存在不支持的权限键: {invalid}";
    }

    private IActionResult RequestParametersError() =>
        ApiControllerSupport.Error(this, StatusCodes.Status400BadRequest, "请求参数错误");

    private string? RouteValue(string key) => RouteData.Values[key]?.ToString();

    private bool TryGetCallerId(out long id) =>
        long.TryParse(
            User.FindFirstValue(ClaimTypes.NameIdentifier),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out id)
        && id > 0;

    private sealed record CreateUserRequest(
        string? Username,
        string? Password,
        string? Role,
        IReadOnlyList<string>? Permissions,
        string? Nickname,
        string? Email);

    private sealed record UpdateUserRequest(
        string? Role,
        IReadOnlyList<string>? Permissions,
        string? Nickname,
        string? Email,
        bool? ReceiveAiConversations);

    private sealed record UpdatePasswordRequest(string? OldPassword, string? NewPassword);

    private sealed record CreateAgentRequest(
        string? Username,
        string? Password,
        string? Role,
        IReadOnlyList<string>? Permissions);
}
