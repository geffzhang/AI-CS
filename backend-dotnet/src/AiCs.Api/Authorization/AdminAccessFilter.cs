using System.Globalization;
using System.Security.Claims;
using AiCs.Application.Users;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AiCs.Api.Authorization;

public sealed class AdminAccessFilter(
    IUserQueries userQueries,
    ILogger<AdminAccessFilter> logger) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(
        ActionExecutingContext context,
        ActionExecutionDelegate next)
    {
        var claim = context.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!long.TryParse(claim, NumberStyles.None, CultureInfo.InvariantCulture, out var callerId)
            || callerId <= 0)
        {
            context.Result = Error(StatusCodes.Status401Unauthorized, "未授权访问，请登录");
            return;
        }

        Compendium.Core.Results.Result<AuthenticatedUser> caller;
        try
        {
            caller = await userQueries.FindAuthenticatedUserByIdAsync(
                    callerId,
                    context.HttpContext.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Admin identity verification failed unexpectedly.");
            context.Result = Error(StatusCodes.Status500InternalServerError, "权限检查失败");
            return;
        }

        if (caller.IsFailure)
        {
            if (string.Equals(caller.Error.Code, "user.not_found", StringComparison.Ordinal))
            {
                context.Result = Error(StatusCodes.Status401Unauthorized, "用户不存在");
                return;
            }

            logger.LogError(
                "Admin identity lookup failed with code {ErrorCode}.",
                caller.Error.Code);
            context.Result = Error(StatusCodes.Status500InternalServerError, "权限检查失败");
            return;
        }

        if (!string.Equals(caller.Value.Role, "admin", StringComparison.Ordinal))
        {
            var requiredPermission = context.ActionDescriptor.EndpointMetadata
                .OfType<AdminAccessPermissionAttribute>()
                .SingleOrDefault()
                ?.Permission;
            var denialMessage = requiredPermission is not null &&
                                !caller.Value.Permissions.Contains(requiredPermission, StringComparer.Ordinal)
                ? $"权限不足：缺少功能权限 {requiredPermission}"
                : "权限不足，只有管理员才能执行此操作";
            context.Result = Error(
                StatusCodes.Status403Forbidden,
                denialMessage);
            return;
        }

        await next().ConfigureAwait(false);
    }

    private static ObjectResult Error(int statusCode, string message) =>
        new(new { error = message }) { StatusCode = statusCode };
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class AdminAccessPermissionAttribute(string permission) : Attribute
{
    public string Permission { get; } = permission;
}
