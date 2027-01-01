using System.Globalization;
using System.Security.Claims;
using AiCs.Application.Conversations;
using AiCs.Application.Users;
using Microsoft.AspNetCore.Mvc;

namespace AiCs.Api.Authorization;

public sealed class AgentPermissionSupport(IUserQueries users, IConversationQueries conversations)
{
    public static string VisitorToken(HttpRequest request)
    {
        var header = request.Headers["X-Conversation-Token"].FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(header) ? request.Query["access_token"].FirstOrDefault()?.Trim() ?? "" : header;
    }

    public Task<ActionResult<ConversationActor>> RequireAsync(ClaimsPrincipal principal, string permission,
        CancellationToken cancellationToken) => ResolveAsync(principal, permission, null, cancellationToken);

    public Task<ActionResult<ConversationActor>> RequireAuthenticatedAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken) =>
        ResolveAsync(principal, null, null, cancellationToken);

    public Task<ActionResult<ConversationActor>> MessageSenderAsync(ClaimsPrincipal principal,
        CreateMessageRequest request, CancellationToken cancellationToken) =>
        ResolveAsync(principal, "chat", request.SenderIsAgent ? null : request.ConversationId, cancellationToken);

    private async Task<ActionResult<ConversationActor>> ResolveAsync(ClaimsPrincipal principal, string? permission,
        long? visitorConversationId, CancellationToken cancellationToken)
    {
        if (principal.Identity?.IsAuthenticated != true ||
            !long.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), NumberStyles.None,
                CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            return new UnauthorizedObjectResult(new { error = "未授权访问，请登录" });
        }

        var caller = await users.FindAuthenticatedUserByIdAsync(id, cancellationToken);
        if (caller.IsFailure)
        {
            return caller.Error.Code == "user.not_found"
                ? Denied("用户不存在")
                : new ObjectResult(new { error = "权限检查失败" }) { StatusCode = 500 };
        }

        if (permission is not null
            && caller.Value.Role != "admin"
            && !caller.Value.Permissions.Contains(permission, StringComparer.Ordinal))
        {
            // The command validates the conversation token for every visitor actor.
            if (visitorConversationId is long conversationId) return ConversationActor.Visitor(conversationId);
            return Denied($"权限不足：缺少功能权限 {permission}");
        }

        return ConversationActor.Agent(caller.Value.Id);
    }

    public async Task<ActionResult<ConversationAccess>> AccessAsync(HttpContext context, long id,
        CancellationToken cancellationToken)
    {
        var detail = await conversations.DetailAsync(id, cancellationToken);
        if (detail.IsFailure)
        {
            return detail.Error.Code == "conversation.not_found"
                ? new NotFoundObjectResult(new { error = "会话不存在" })
                : new ObjectResult(new { error = "查询失败" }) { StatusCode = 500 };
        }

        if (context.User.Identity?.IsAuthenticated == true)
        {
            var agent = await RequireAsync(context.User, "chat", cancellationToken);
            if (agent.Result is not null) return agent.Result;
            return new ConversationAccess(agent.Value!, detail.Value);
        }

        var token = await conversations.ValidateTokenAsync(id, VisitorToken(context.Request), cancellationToken);
        if (token.IsFailure || !token.Value) return Denied("无权限访问该会话");
        return new ConversationAccess(ConversationActor.Visitor(id), detail.Value);
    }

    private static ObjectResult Denied(string error) => new(new { error }) { StatusCode = 403 };
}

public sealed record ConversationAccess(ConversationActor Actor, ConversationDetail Detail);
