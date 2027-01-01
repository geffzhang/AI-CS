using System.Runtime.CompilerServices;
using AiCs.Application.AiChat;
using AiCs.Application.AiConfigurations;
using AiCs.Application.Conversations;
using AiCs.Application.Prompts;
using AiCs.Domain.AiConfigurations;
using AiCs.Domain.Conversations;
using AiCs.Domain.Users.Events;
using Compendium.Core.Results;
using Microsoft.Extensions.AI;

namespace AiCs.Application.Tests;

public sealed class AiReplyGeneratorTests
{
    private const long ConversationId = 40;
    private const long ConfigurationId = 50;

    [Fact]
    public async Task MapsPromptAndPersistedHistoryAndAddsTheCurrentQuestionOnce()
    {
        var client = new ScriptedChatClient("generated answer");
        var generator = CreateGenerator(
            [Message(1, "older question"), Message(2, "agent answer", senderIsAgent: true),
                Message(3, "current question")],
            client,
            noKbPrompt: "Question: {{user_message}} / {{user_message}}");

        var result = await generator.GenerateAsync(Job(3), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(new AiReplyGenerationResult("generated answer", false), result.Value);
        Assert.Equal(
            [
                (ChatRole.System, "Question: current question / current question"),
                (ChatRole.User, "older question"),
                (ChatRole.Assistant, "agent answer"),
                (ChatRole.User, "current question")
            ],
            client.Messages.Select(message => (message.Role, message.Text)));
    }

    [Fact]
    public async Task UsesOnlyTheLatestTenPersistedMessagesAndExcludesSystemAndSourceMessages()
    {
        var persisted = Enumerable.Range(1, 15)
            .Select(id => Message(id, $"message-{id}", id == 7 ? "system_message" : "user_message"))
            .ToArray();
        var client = new ScriptedChatClient("answer");
        var generator = CreateGenerator(persisted, client);

        var result = await generator.GenerateAsync(Job(15), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(
            ["message-6", "message-8", "message-9", "message-10", "message-11",
                "message-12", "message-13", "message-14", "message-15"],
            client.Messages.Skip(1).Select(message => message.Text));
        Assert.Equal(9, client.Messages.Count - 1);
        Assert.Equal(1, client.Messages.Count(message => message.Role == ChatRole.User
            && message.Text == "message-15"));
    }

    [Fact]
    public async Task AllowsNinePriorMessagesPlusTheCurrentQuestion()
    {
        var persisted = Enumerable.Range(1, 15)
            .Select(id => Message(id, $"message-{id}"))
            .ToArray();
        var client = new ScriptedChatClient("answer");
        var generator = CreateGenerator(persisted, client);

        var result = await generator.GenerateAsync(Job(15), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(11, client.Messages.Count);
        Assert.Equal(
            ["message-6", "message-7", "message-8", "message-9", "message-10",
                "message-11", "message-12", "message-13", "message-14", "message-15"],
            client.Messages.Skip(1).Select(message => message.Text));
    }

    [Theory]
    [InlineData("configuration.lookup_failed")]
    [InlineData("configuration.key_decryption_failed")]
    public async Task ConfigurationFailuresReturnConfiguredFailureReplyWithoutCallingProvider(string errorCode)
    {
        var client = new ScriptedChatClient("must not be used");
        var generator = CreateGenerator(
            [Message(3, "current question")],
            client,
            configuration: Result.Failure<AiConfigurationSnapshot>(
                Error.Failure(errorCode, "redacted configuration failure")),
            aiFailReply: "configured fallback");

        var result = await generator.GenerateAsync(Job(3), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(new AiReplyGenerationResult("configured fallback", true), result.Value);
        Assert.Empty(client.Messages);
    }

    [Fact]
    public async Task ProviderFailureReturnsConfiguredFailureReplyWithoutExposingProviderError()
    {
        const string apiKey = "sensitive-test-api-key";
        const string providerError = "request failed with sensitive-test-api-key";
        var client = new ScriptedChatClient(providerError);
        client.ThrowOnResponse = new InvalidOperationException(providerError);
        var generator = CreateGenerator(
            [Message(3, "current question")],
            client,
            apiKey: apiKey,
            aiFailReply: "configured fallback");

        var result = await generator.GenerateAsync(Job(3), default);
        var serialized = System.Text.Json.JsonSerializer.Serialize(result.Value);

        Assert.True(result.IsSuccess);
        Assert.Equal(new AiReplyGenerationResult("configured fallback", true), result.Value);
        Assert.DoesNotContain(apiKey, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(providerError, serialized, StringComparison.Ordinal);
    }

    private static AiReplyGenerator CreateGenerator(
        IReadOnlyList<MessageView> messages,
        ScriptedChatClient client,
        string noKbPrompt = "Question: {{user_message}}",
        string aiFailReply = "AI failed",
        string apiKey = "configured-test-key",
        Result<AiConfigurationSnapshot>? configuration = null)
    {
        var created = AiConfigurationAggregate.Create(
            ConfigurationId,
            1,
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            new ProtectedPayload(1, "nonce", "ciphertext", "tag"));
        Assert.True(created.IsSuccess, created.Error?.Message);

        var snapshot = configuration ?? Result.Success(new AiConfigurationSnapshot(
            created.Value,
            new AiConfigurationPayload(
                "openai-compatible",
                "https://provider.test/v1/chat/completions",
                apiKey,
                "test-model",
                "text",
                true,
                false,
                "")));

        return new AiReplyGenerator(
            new FakeConfigurationRepository(snapshot),
            new FakeConversationQueries(messages),
            new FakePromptSettingsQueries(noKbPrompt, aiFailReply),
            new FakeChatClientFactory(client));
    }

    private static AiGenerationJob Job(long sourceMessageId) =>
        new(sourceMessageId, ConversationId, ConfigurationId, 1, null);

    private static MessageView Message(
        long id,
        string content,
        string messageType = "user_message",
        bool senderIsAgent = false) =>
        new(
            id,
            ConversationId,
            senderIsAgent ? 1 : 0,
            senderIsAgent,
            content,
            messageType,
            ConversationAggregate.AiChatMode,
            false,
            null,
            DateTimeOffset.UnixEpoch.AddSeconds(id),
            null,
            null,
            null,
            null,
            null,
            "",
            false);

    private sealed class ScriptedChatClient(string response) : IChatClient
    {
        public IReadOnlyList<ChatMessage> Messages { get; private set; } = [];

        public Exception? ThrowOnResponse { get; set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Messages = messages.ToArray();
            if (ThrowOnResponse is not null)
            {
                throw ThrowOnResponse;
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, response)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class FakeChatClientFactory(IChatClient client) : IAiChatClientFactory
    {
        public IChatClient Create(string apiUrl, string apiKey) => client;
    }

    private sealed class FakeConfigurationRepository(Result<AiConfigurationSnapshot> result)
        : IAiConfigurationEventRepository
    {
        public Task<Result<AiConfigurationSnapshot>> LoadAsync(long id, CancellationToken cancellationToken) =>
            Task.FromResult(result);

        public Task<Result<long>> NextIdAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<ProtectedPayload>> ProtectPayloadAsync(
            long id,
            Guid eventId,
            long aggregateVersion,
            string eventType,
            ReadOnlyMemory<byte> plaintext,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Result> AppendAsync(
            AiConfigurationAggregate aggregate,
            long expectedVersion,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Result> WaitForProjectionAsync(
            string streamId,
            long version,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeConversationQueries(IReadOnlyList<MessageView> messages) : IConversationQueries
    {
        public Task<Result<IReadOnlyList<MessageView>>> MessagesAsync(
            long id,
            bool includeAiMessages = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success(messages));

        public Task<Result<ConversationDetail>> DetailAsync(long id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<ConversationDetail?>> FindOpenAsync(
            long visitorId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Result<bool>> ValidateTokenAsync(
            long id,
            string token,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Result<ConversationPage>> ListAsync(
            long agentId,
            string status = "open",
            int page = 1,
            int pageSize = 50,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Result<IReadOnlyList<ConversationSummary>>> SearchAsync(
            string query,
            long agentId,
            string status = "open",
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Result<MessageView>> MessageAsync(
            long id,
            long messageId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Result<IReadOnlyList<long>>> UnreadIdsAsync(
            long id,
            bool readerIsAgent,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Result<MessagesReadView>> ReadResultAsync(
            long id,
            bool readerIsAgent,
            IReadOnlyList<long> messageIds,
            DateTimeOffset? readAt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakePromptSettingsQueries(string noKbPrompt, string aiFailReply)
        : IPromptSettingsQueries
    {
        public Task<Result<string>> GetValueAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(key == "no_kb_prompt" ? noKbPrompt : aiFailReply));

        public Task<Result<IReadOnlyList<PromptSettingView>>> ListAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
