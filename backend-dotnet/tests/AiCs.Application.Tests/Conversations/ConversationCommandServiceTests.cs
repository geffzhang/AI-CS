using AiCs.Application.Conversations;

namespace AiCs.Application.Tests.Conversations;

public sealed class ConversationCommandServiceTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("human")]
    public void HumanInitializationCreatesExactSourceMessages(string? mode)
    {
        var request = new InitializeConversationRequest(7, mode);
        Assert.True(request.Validate().IsSuccess);
        Assert.Equal(["Visitor opened the page"], new VisitorMetadata().InitialMessages());
        Assert.Equal(["Visitor opened the page [docs]", "Visitor came from [https://example.test/]"],
            new VisitorMetadata("docs", "https://example.test/").InitialMessages());
    }

    [Theory]
    [InlineData(0, "human", "conversation.visitor.invalid")]
    [InlineData(7, "ai", "conversation.ai.unsupported")]
    [InlineData(7, "bot", "conversation.mode.invalid")]
    public void InvalidInitializationIsRejected(long visitorId, string mode, string code)
    {
        Assert.Equal(code, new InitializeConversationRequest(visitorId, mode).Validate().Error.Code);
    }

    [Fact]
    public void VisitorAuthorizationIsScopedToOneConversation()
    {
        var visitor = ConversationActor.Visitor(12);
        Assert.True(visitor.CanAccess(12));
        Assert.False(visitor.CanAccess(13));
        Assert.False(visitor.IsAgent);
        Assert.Throws<ArgumentOutOfRangeException>(() => ConversationActor.Agent(0));
    }
}
