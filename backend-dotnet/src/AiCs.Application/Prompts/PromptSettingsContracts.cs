using AiCs.Domain.Prompts;
using Compendium.Core.Results;

namespace AiCs.Application.Prompts;

public sealed record PromptSettingView(string Key, string Content);

public static class PromptSettingsDefaults
{
    public const string NoKbPrompt =
        "你是一个智能客服助手。当前未使用知识库，请仅基于你的知识回答用户问题。\n\n用户问题：\n{{user_message}}\n\n请简洁、友好地回答。若无法回答，可建议用户联系人工客服。";

    public const string AiFailReply = "AI客服好像出了点差错，请联系人工客服解决";

    public static IReadOnlyList<PromptSettingView> All { get; } =
    [
        new("no_kb_prompt", NoKbPrompt),
        new("ai_fail_reply", AiFailReply)
    ];

    public static string Get(string key) => key switch
    {
        "no_kb_prompt" => NoKbPrompt,
        "ai_fail_reply" => AiFailReply,
        _ => throw new ArgumentOutOfRangeException(nameof(key), "Unsupported prompt setting key.")
    };
}

public interface IPromptSettingsQueries
{
    Task<Result<IReadOnlyList<PromptSettingView>>> ListAsync(CancellationToken cancellationToken);

    Task<Result<string>> GetValueAsync(string key, CancellationToken cancellationToken);
}

public interface IPromptSettingsCommandService
{
    Task<Result<PromptSettingView>> UpdateAsync(
        long actorUserId,
        long userId,
        string key,
        string content,
        CancellationToken cancellationToken);
}

public interface IPromptSettingsEventRepository
{
    Task<Result<PromptSettingsAggregate>> LoadAsync(CancellationToken cancellationToken);

    Task<Result> AppendAsync(
        PromptSettingsAggregate aggregate,
        long expectedVersion,
        CancellationToken cancellationToken);

    Task<Result> WaitForProjectionAsync(long version, CancellationToken cancellationToken);
}
