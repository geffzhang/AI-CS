using AiCs.Api.Authorization;
using AiCs.Api.Serialization;
using AiCs.Application.Conversations;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json.Serialization;

namespace AiCs.Api.Controllers;

[ApiController]
[Route("")]
[Route("api")]
public sealed class MessageController(ConversationCommandService commands, IConversationQueries queries,
    AgentPermissionSupport permissions) : ControllerBase
{
    [HttpPost("messages")]
    public async Task<IActionResult> Create(CancellationToken cancellationToken)
    {
        var body = await ApiControllerSupport.ReadJsonAsync(Request, cancellationToken, static () => new MessageBody());
        if (body.Value is not { ConversationId: > 0 } input) return InvalidBody();
        var request = new CreateMessageRequest(input.ConversationId, input.Content ?? "", input.SenderIsAgent,
            input.FileUrl, input.FileType, input.FileName, input.FileSize, input.MimeType, input.NeedWebSearch);
        ConversationActor actor;
        if (User.Identity?.IsAuthenticated == true)
        {
            var agent = await permissions.MessageSenderAsync(User, request, cancellationToken);
            if (agent.Result is not null) return agent.Result;
            actor = agent.Value!;
        }
        else
        {
            if (input.SenderIsAgent) return LoginRequired();
            actor = ConversationActor.Visitor(input.ConversationId);
        }

        var result = await commands.CreateMessageAsync(request, actor, AgentPermissionSupport.VisitorToken(Request),
            cancellationToken);
        if (result.IsSuccess) return Ok(result.Value);
        return result.Error.Code switch
        {
            "conversation.forbidden" => ApiControllerSupport.Error(this, 403, "无权限访问该会话"),
            "conversation.not_found" when input.SenderIsAgent => ApiControllerSupport.Error(this, 403, "无权限访问该会话"),
            "conversation.not_found" => ApiControllerSupport.Error(this, 400, "会话不存在"),
            "conversation.closed" => ApiControllerSupport.Error(this, 400, "会话已关闭"),
            "message.web_search.unsupported" => ApiControllerSupport.Error(this, 501, result.Error.Message),
            "message.empty" => ApiControllerSupport.Error(this, 400, result.Error.Message),
            _ => ApiControllerSupport.Error(this, 500, "创建消息失败")
        };
    }

    [HttpGet("messages")]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var text = Request.Query["conversation_id"].FirstOrDefault();
        if (string.IsNullOrEmpty(text)) return ApiControllerSupport.Error(this, 400, "会话ID不能为空");
        if (!ApiControllerSupport.TryParsePositiveLongRouteId(text, out var id, out var overflow) || overflow)
        {
            return ApiControllerSupport.Error(this, 400, "会话ID不合法");
        }

        var access = await permissions.AccessAsync(HttpContext, id, cancellationToken);
        if (access.Result is not null) return access.Result;
        var result = await queries.MessagesAsync(id, Request.Query["include_ai_messages"].FirstOrDefault() == "true",
            cancellationToken);
        return result.IsSuccess ? Ok(result.Value) : ApiControllerSupport.Error(this, 500, "查询消息失败");
    }

    [HttpPut("messages/read")]
    public async Task<IActionResult> Read(CancellationToken cancellationToken)
    {
        var body = await ApiControllerSupport.ReadJsonAsync(Request, cancellationToken, static () => new ReadBody());
        if (body.Value is not { ConversationId: > 0 } input) return InvalidBody();
        var access = await permissions.AccessAsync(HttpContext, input.ConversationId, cancellationToken);
        if (access.Result is not null) return access.Result;
        var actor = access.Value!.Actor;
        if (input.ReaderIsAgent && !actor.IsAgent) return LoginRequired();
        var result = await commands.MarkMessagesReadAsync(input.ConversationId, input.ReaderIsAgent, actor, cancellationToken);
        if (result.IsFailure) return ApiControllerSupport.Error(this, 500, "更新消息状态失败");
        var read = result.Value;
        return Ok(new
        {
            read.Updated, read.MessageIds, read.ConversationId, read.UnreadCount,
            ReadAt = GoTimestampJsonConverter.Timestamp(read.ReadAt)
        });
    }

    private IActionResult InvalidBody() => ApiControllerSupport.Error(this, 400, "请求参数错误");
    private IActionResult LoginRequired() => ApiControllerSupport.Error(this, 403, "未授权访问，请登录");

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    private sealed record MessageBody(long ConversationId = 0, string? Content = null, bool SenderIsAgent = false,
        ulong? SenderId = null, string? FileUrl = null, string? FileType = null, string? FileName = null,
        long? FileSize = null, string? MimeType = null, bool NeedWebSearch = false);

    [JsonNumberHandling(JsonNumberHandling.Strict)]
    private sealed record ReadBody(long ConversationId = 0, bool ReaderIsAgent = false);
}
