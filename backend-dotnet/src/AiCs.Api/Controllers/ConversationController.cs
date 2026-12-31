using System.Globalization;
using System.Text.Json.Serialization;
using AiCs.Api.Authorization;
using AiCs.Application.AiConfigurations;
using AiCs.Application.Conversations;
using Microsoft.AspNetCore.Mvc;
using static AiCs.Api.Serialization.GoTimestampJsonConverter;

namespace AiCs.Api.Controllers;

[ApiController]
[Route("")]
[Route("api")]
public sealed class ConversationController(ConversationCommandService commands, IConversationQueries queries,
    AgentPermissionSupport permissions, IAiConfigurationQueries aiConfigurations) : ControllerBase
{
    [HttpPost("conversation/init")]
    public async Task<IActionResult> Initialize(CancellationToken cancellationToken)
    {
        var body = await ApiControllerSupport.ReadJsonAsync(Request, cancellationToken, static () => new InitBody());
        if (body.Value is not { VisitorId: > 0 } input)
        {
            return ApiControllerSupport.Error(this, 400, "请求参数错误");
        }

        var metadata = VisitorMetadataResolver.Resolve(Request, input.Website, input.Referrer,
            input.Browser, input.Os, input.Language);
        var result = await commands.InitializeAsync(
            new(input.VisitorId, input.ChatMode, input.AiConfigId),
            metadata,
            cancellationToken);
        if (result.IsSuccess) return Ok(result.Value);
        return result.Error.Code switch
        {
            "conversation.mode.invalid" => ApiControllerSupport.Error(this, 400, result.Error.Message),
            "conversation.ai.configuration_required"
                or "conversation.ai.configuration_not_found"
                or "conversation.ai.configuration_private"
                or "conversation.ai.configuration_inactive"
                or "conversation.ai.configuration_type_unsupported"
                => ApiControllerSupport.Error(this, 500, result.Error.Message),
            _ => ApiControllerSupport.Error(this, 500, "初始化会话失败")
        };
    }

    [HttpGet("conversations/ai-models")]
    public async Task<IActionResult> Models(CancellationToken cancellationToken)
    {
        var modelType = Request.Query["model_type"].FirstOrDefault();
        if (string.IsNullOrEmpty(modelType))
        {
            modelType = "text";
        }

        var result = await aiConfigurations.ListPublicAsync(modelType, cancellationToken);
        return result.IsSuccess
            ? Ok(new { Models = result.Value })
            : ApiControllerSupport.Error(this, 500, "查询失败");
    }

    [HttpPost("conversations/internal")]
    public async Task<IActionResult> Internal(CancellationToken cancellationToken)
    {
        var agent = await permissions.RequireAsync(User, "kb_test", cancellationToken);
        return agent.Result ?? UnsupportedInternal();
    }

    [HttpGet("conversations/{id}")]
    public async Task<IActionResult> Detail(string id, CancellationToken cancellationToken)
    {
        if (!TryId(id, out var key)) return InvalidId();
        var access = await permissions.AccessAsync(HttpContext, key, cancellationToken);
        if (access.Result is not null) return access.Result;
        var d = access.Value!.Detail;
        return Ok(new
        {
            d.Id, d.VisitorId, d.AgentId, d.Status, d.Website, d.Referrer, d.Browser, d.Os,
            d.Language, d.IpAddress, d.Location, d.Email, d.Phone, d.Notes,
            CreatedAt = Timestamp(d.CreatedAt), UpdatedAt = Timestamp(d.UpdatedAt),
            LastSeenAt = Timestamp(d.LastSeenAt), d.UnreadCount, LastMessage = Last(d.LastMessage)
        });
    }

    [HttpPut("conversations/{id}/contact")]
    public async Task<IActionResult> Contact(string id, CancellationToken cancellationToken)
    {
        if (!TryId(id, out var key)) return InvalidId();
        var access = await permissions.AccessAsync(HttpContext, key, cancellationToken);
        if (access.Result is not null) return access.Result;
        var body = await ApiControllerSupport.ReadJsonAsync(Request, cancellationToken, static () => new ContactBody());
        if (body.Value is not { } input) return ApiControllerSupport.Error(this, 400, "请求参数错误");
        var result = await commands.UpdateContactAsync(key, input.Email, input.Phone, input.Notes,
            access.Value!.Actor, cancellationToken);
        if (result.IsSuccess) return Ok(new { result.Value.Email, result.Value.Phone, result.Value.Notes });
        return result.Error.Code switch
        {
            "conversation.contact.empty" => ApiControllerSupport.Error(this, 400, result.Error.Message),
            "conversation.not_found" => ApiControllerSupport.Error(this, 404, "会话不存在"),
            _ => ApiControllerSupport.Error(this, 500, "更新失败")
        };
    }

    [HttpPost("conversations/{id}/close")]
    public async Task<IActionResult> Close(string id, CancellationToken cancellationToken)
    {
        var agent = await permissions.RequireAsync(User, "chat", cancellationToken);
        if (agent.Result is not null) return agent.Result;
        if (!TryId(id, out var key)) return InvalidId();
        var result = await commands.CloseAsync(key, agent.Value!.AgentId, cancellationToken);
        if (result.IsSuccess) return Ok(new { ok = true });
        return result.Error.Code == "conversation.not_found"
            ? ApiControllerSupport.Error(this, 404, "会话不存在")
            : ApiControllerSupport.Error(this, 400, "关闭会话失败");
    }

    [HttpGet("conversations")]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var internalOnly = Request.Query["type"].FirstOrDefault() == "internal";
        var agent = await permissions.RequireAsync(User, internalOnly ? "kb_test" : "chat", cancellationToken);
        if (agent.Result is not null) return agent.Result;
        if (internalOnly) return UnsupportedInternal();
        var status = Request.Query["status"].FirstOrDefault();
        var result = await queries.ListAsync(agent.Value!.AgentId, string.IsNullOrEmpty(status) ? "open" : status,
            PageParameter("page", 1), PageParameter("page_size", 50), cancellationToken);
        if (result.IsFailure) return ApiControllerSupport.Error(this, 500, "查询对话列表失败");
        var page = result.Value;
        return Ok(new
        {
            Items = page.Items.Select(c => Summary(c, true)), page.Total, page.Page,
            page.PageSize, page.HasMore, page.TotalUnread
        });
    }

    [HttpGet("conversations/search")]
    public async Task<IActionResult> Search(CancellationToken cancellationToken)
    {
        var agent = await permissions.RequireAsync(User, "chat", cancellationToken);
        if (agent.Result is not null) return agent.Result;
        var query = Request.Query["q"].FirstOrDefault();
        if (string.IsNullOrEmpty(query)) return ApiControllerSupport.Error(this, 400, "搜索关键词不能为空");
        var type = Request.Query["type"].FirstOrDefault() ?? "visitor";
        if (type == "internal") return UnsupportedInternal();
        if (type is not ("visitor" or "")) return Ok(Array.Empty<SummaryResponse>());
        var status = Request.Query["status"].FirstOrDefault() ?? "open";
        var result = await queries.SearchAsync(query, agent.Value!.AgentId, status == "" ? "all" : status, cancellationToken);
        return result.IsSuccess
            ? Ok(result.Value.Select(c => Summary(c, false)))
            : ApiControllerSupport.Error(this, 500, "搜索失败");
    }

    private int PageParameter(string name, int fallback) =>
        int.TryParse(Request.Query[name].FirstOrDefault(), NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static bool TryId(string text, out long id) =>
        ApiControllerSupport.TryParsePositiveLongRouteId(text, out id, out var overflow) && !overflow;

    private IActionResult InvalidId() => ApiControllerSupport.Error(this, 400, "会话ID不合法");
    private IActionResult UnsupportedInternal() => ApiControllerSupport.Error(this, 501, "内部知识库会话暂未实现");

    private static LastMessageResponse? Last(LastMessageView? m) => m is null ? null :
        new(m.Id, m.Content, m.SenderIsAgent, m.MessageType, m.IsRead, Timestamp(m.ReadAt), Timestamp(m.CreatedAt));

    private static SummaryResponse Summary(ConversationSummary c, bool includeType) =>
        new(c.Id, c.VisitorId, c.AgentId, c.Status, Timestamp(c.CreatedAt), Timestamp(c.UpdatedAt),
            Timestamp(c.LastSeenAt), c.UnreadCount, c.HasParticipated, Last(c.LastMessage),
            includeType ? c.ConversationType : null, includeType ? c.ChatMode : null);

    private sealed record InitBody([property: JsonNumberHandling(JsonNumberHandling.Strict)] long VisitorId = 0,
        string? Website = null, string? Referrer = null, string? Browser = null, string? Os = null,
        string? Language = null, string? ChatMode = null,
        [property: JsonNumberHandling(JsonNumberHandling.Strict)] long? AiConfigId = null);
    private sealed record ContactBody(string? Email = null, string? Phone = null, string? Notes = null);
    private sealed record LastMessageResponse(long Id, string Content, bool SenderIsAgent,
        string MessageType, bool IsRead, string ReadAt, string CreatedAt);
    private sealed record SummaryResponse(long Id, long VisitorId, long AgentId, string Status,
        string CreatedAt, string UpdatedAt, string LastSeenAt, long UnreadCount, bool HasParticipated,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LastMessageResponse? LastMessage,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ConversationType,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ChatMode);
}
