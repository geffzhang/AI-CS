using AiCs.Domain.Prompts;
using AiCs.Domain.Prompts.Events;

namespace AiCs.Domain.Tests.Prompts;

public sealed class PromptSettingsAggregateTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("no_kb_prompt")]
    [InlineData("ai_fail_reply")]
    public void SetAcceptsOnlyTheApprovedPromptKeys(string key)
    {
        var aggregate = PromptSettingsAggregate.Create();
        var eventId = Guid.Parse("4708c0c0-5b6a-48b5-842a-4a7b87030134");

        var result = aggregate.Set(key, "prompt content", eventId, Now);

        Assert.True(result.IsSuccess, result.Error?.Message);
        var changed = Assert.IsType<PromptSettingChangedEvent>(
            Assert.Single(result.Value));
        Assert.Equal("prompts:global", changed.AggregateId);
        Assert.Equal(key, changed.Key);
        Assert.Equal("prompt content", changed.Content);
        Assert.Equal(1, changed.AggregateVersion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("rag_prompt")]
    [InlineData("web_search_prompt")]
    public void SetRejectsUnsupportedPromptKeysWithoutAppending(string key)
    {
        var aggregate = PromptSettingsAggregate.Create();

        var result = aggregate.Set(
            key,
            "prompt content",
            Guid.Parse("4708c0c0-5b6a-48b5-842a-4a7b87030134"),
            Now);

        Assert.True(result.IsFailure);
        Assert.Empty(aggregate.PendingEvents);
        Assert.Equal(0, aggregate.AggregateVersion);
    }

    [Fact]
    public void SetAllowsAnEmptyValueSoQueriesCanApplyTheGoDefault()
    {
        var aggregate = PromptSettingsAggregate.Create();

        var result = aggregate.Set(
            "ai_fail_reply",
            string.Empty,
            Guid.Parse("4708c0c0-5b6a-48b5-842a-4a7b87030134"),
            Now);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(string.Empty, aggregate.Values["ai_fail_reply"]);
    }
}
