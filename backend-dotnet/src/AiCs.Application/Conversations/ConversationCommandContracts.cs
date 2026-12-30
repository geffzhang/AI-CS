using Compendium.Core.Results;

namespace AiCs.Application.Conversations;

public sealed record InitializeConversationRequest(long VisitorId, string? ChatMode = null)
{
    public Result Validate()
    {
        if (VisitorId <= 0)
        {
            return Result.Failure(Error.Validation("conversation.visitor.invalid", "请求参数错误"));
        }

        return ChatMode switch
        {
            null or "" or "human" => Result.Success(),
            "ai" => Result.Failure(Error.Failure("conversation.ai.unsupported", "AI 模式暂未实现")),
            _ => Result.Failure(Error.Validation("conversation.mode.invalid", "无效的对话模式"))
        };
    }
}

public sealed record VisitorMetadata(string? Website = null, string? Referrer = null, string? Browser = null,
    string? Os = null, string? Language = null, string? IpAddress = null, string? Location = null)
{
    public IEnumerable<string> InitialMessages()
    {
        yield return string.IsNullOrEmpty(Website) ? "Visitor opened the page" : $"Visitor opened the page [{Website}]";
        if (!string.IsNullOrEmpty(Referrer))
        {
            yield return $"Visitor came from [{Referrer}]";
        }
    }
}

public sealed class ConversationActor
{
    private readonly long _conversationId;
    public long AgentId { get; }
    public bool IsAgent => AgentId > 0;

    private ConversationActor(long agentId, long conversationId)
    {
        AgentId = agentId;
        _conversationId = conversationId;
    }

    public static ConversationActor Agent(long agentId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(agentId);
        return new(agentId, 0);
    }

    public static ConversationActor Visitor(long conversationId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(conversationId);
        return new(0, conversationId);
    }

    public bool CanAccess(long conversationId) => conversationId > 0 && (IsAgent || _conversationId == conversationId);
}

public sealed record InitializedConversation(long ConversationId, string Status, string AccessToken)
{
    public override string ToString() => $"Conversation {ConversationId} ({Status})";
}

public sealed record CreateMessageRequest(long ConversationId, string Content, bool SenderIsAgent,
    string? FileUrl = null, string? FileType = null, string? FileName = null, long? FileSize = null,
    string? MimeType = null);
