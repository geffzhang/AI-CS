using System.Globalization;
using System.Net.WebSockets;
using AiCs.Application.Authentication;
using AiCs.Application.Conversations;
using AiCs.Application.Users;

namespace AiCs.Api.Realtime;

public sealed class ConversationWebSocketEndpoint(
    AgentTokenService agentTokens,
    IUserQueries users,
    IConversationQueries conversations,
    ConversationCommandService commands,
    ConversationWebSocketHub hub,
    IConversationRealtimePublisher realtimePublisher,
    ILogger<ConversationWebSocketEndpoint> logger)
{
    public async Task HandleAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var conversationIdText = context.Request.Query["conversation_id"].FirstOrDefault();
        if (string.IsNullOrEmpty(conversationIdText))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "conversation_id 不能为空", cancellationToken);
            return;
        }

        if (!uint.TryParse(conversationIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedConversationId))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "无效的 conversation_id", cancellationToken);
            return;
        }

        var conversationId = (long)parsedConversationId;
        var visitorMode = context.Request.Query["is_visitor"].FirstOrDefault() is not { } visitorValue
            || visitorValue is "true" or "1";
        UserSummary? agent = null;

        if (visitorMode)
        {
            var detail = await conversations.DetailAsync(conversationId, cancellationToken);
            if (detail.IsFailure)
            {
                if (detail.Error.Code == "conversation.not_found")
                {
                    await WriteErrorAsync(context, StatusCodes.Status404NotFound, "会话不存在", cancellationToken);
                    return;
                }

                logger.LogError("Could not validate visitor WebSocket conversation {ConversationId}: {ErrorCode}",
                    conversationId, detail.Error.Code);
                await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "会话校验失败", cancellationToken);
                return;
            }

            var visitorToken = context.Request.Query["access_token"].FirstOrDefault()?.Trim();
            if (string.IsNullOrEmpty(visitorToken))
            {
                visitorToken = context.Request.Headers["X-Conversation-Token"].FirstOrDefault()?.Trim();
            }

            var tokenResult = await conversations.ValidateTokenAsync(
                conversationId, visitorToken ?? "", cancellationToken);
            if (tokenResult.IsFailure)
            {
                logger.LogError("Could not validate visitor WebSocket token for conversation {ConversationId}: {ErrorCode}",
                    conversationId, tokenResult.Error.Code);
                await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "会话校验失败", cancellationToken);
                return;
            }

            if (!tokenResult.Value)
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "access_token 无效或缺失", cancellationToken);
                return;
            }
        }
        else
        {
            var agentIdText = context.Request.Query["agent_id"].FirstOrDefault();
            if (string.IsNullOrEmpty(agentIdText))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "agent_id 不能为空", cancellationToken);
                return;
            }

            if (!uint.TryParse(agentIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedAgentId)
                || parsedAgentId == 0)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "无效的 agent_id", cancellationToken);
                return;
            }

            var agentId = (long)parsedAgentId;
            var agentToken = context.Request.Query["ws_token"].FirstOrDefault() ?? "";
            if (!agentTokens.TryValidate(agentToken, out var tokenSubject) || tokenSubject != agentId)
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "ws_token 无效或已过期", cancellationToken);
                return;
            }

            var userResult = await users.GetByIdAsync(agentId, cancellationToken);
            if (userResult.IsFailure)
            {
                if (userResult.Error.Code == "user.not_found")
                {
                    await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "客服身份无效", cancellationToken);
                    return;
                }

                logger.LogError("Could not resolve WebSocket agent {AgentId}: {ErrorCode}",
                    agentId, userResult.Error.Code);
                await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "身份校验失败", cancellationToken);
                return;
            }

            agent = userResult.Value;
            if (agent.Role is not ("admin" or "agent"))
            {
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "仅客服账号允许建立该连接", cancellationToken);
                return;
            }

            if (agent.Role != "admin" && !agent.Permissions.Contains("chat", StringComparer.Ordinal))
            {
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "权限不足：缺少功能权限 chat", cancellationToken);
                return;
            }

            var detail = await conversations.DetailAsync(conversationId, cancellationToken);
            if (detail.IsFailure)
            {
                if (detail.Error.Code == "conversation.not_found")
                {
                    await WriteErrorAsync(context, StatusCodes.Status404NotFound, "会话不存在", cancellationToken);
                    return;
                }

                logger.LogError("Could not validate agent WebSocket conversation {ConversationId}: {ErrorCode}",
                    conversationId, detail.Error.Code);
                await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "会话校验失败", cancellationToken);
                return;
            }
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "需要 WebSocket 升级请求", cancellationToken);
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var client = hub.Register(socket, conversationId, visitorMode, agent?.Id ?? 0, realtimePublisher);
        var visitorPresencePublished = false;
        try
        {
            if (visitorMode)
            {
                var touch = await commands.TouchVisitorAsync(conversationId, cancellationToken);
                if (touch.IsFailure)
                {
                    logger.LogError("Could not persist visitor WebSocket presence for conversation {ConversationId}: {ErrorCode}",
                        conversationId, touch.Error.Code);
                    await hub.RemoveAsync(client);
                    await CloseSetupFailureAsync(socket);
                    return;
                }

                await PublishVisitorStatusAsync(conversationId, isOnline: true,
                    hub.VisitorConnectionCount(conversationId), cancellationToken);
                visitorPresencePublished = true;
            }
            else
            {
                var agentName = string.IsNullOrEmpty(agent!.Nickname) ? agent.Username : agent.Nickname;
                var joinMessage = await commands.CreateAgentJoinedMessageAsync(
                    conversationId, agent.Id, agentName, cancellationToken);
                if (joinMessage.IsFailure)
                {
                    logger.LogError("Could not persist agent join message for conversation {ConversationId}: {ErrorCode}",
                        conversationId, joinMessage.Error.Code);
                    await hub.RemoveAsync(client);
                    await CloseSetupFailureAsync(socket);
                    return;
                }
            }

            await client.RunAsync(cancellationToken);
        }
        finally
        {
            await hub.RemoveAsync(client);
            if (visitorMode && visitorPresencePublished)
            {
                await UpdateVisitorAfterDisconnectAsync(conversationId);
            }
        }
    }

    private async Task UpdateVisitorAfterDisconnectAsync(long conversationId)
    {
        using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var touch = await commands.TouchVisitorAsync(conversationId, cleanupTimeout.Token);
            if (touch.IsFailure)
            {
                logger.LogError("Could not persist visitor disconnect for conversation {ConversationId}: {ErrorCode}",
                    conversationId, touch.Error.Code);
                return;
            }

            var visitorCount = hub.VisitorConnectionCount(conversationId);
            if (visitorCount == 0)
            {
                await PublishVisitorStatusAsync(conversationId, isOnline: false, visitorCount, cleanupTimeout.Token);
            }
        }
        catch (OperationCanceledException) when (cleanupTimeout.IsCancellationRequested)
        {
            logger.LogWarning("Timed out persisting visitor disconnect for conversation {ConversationId}", conversationId);
        }
    }

    private Task PublishVisitorStatusAsync(
        long conversationId,
        bool isOnline,
        int visitorCount,
        CancellationToken cancellationToken) =>
        realtimePublisher.PublishAsync(
            new ConversationRealtimeEvent(
                "visitor_status_update",
                conversationId,
                new
                {
                    conversation_id = conversationId,
                    is_online = isOnline,
                    visitor_count = visitorCount
                }),
            RealtimeAudience.AllAgents,
            cancellationToken);

    private static Task WriteErrorAsync(
        HttpContext context,
        int statusCode,
        string error,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(new { error }, cancellationToken);
    }

    private static Task CloseSetupFailureAsync(WebSocket socket) =>
        socket.State == WebSocketState.Open
            ? socket.CloseAsync(
                WebSocketCloseStatus.InternalServerError,
                "Connection setup failed",
                CancellationToken.None)
            : Task.CompletedTask;
}
