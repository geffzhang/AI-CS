using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AiCs.Application.AiChat;
using AiCs.Application.AiConfigurations;
using AiCs.Application.Conversations;
using AiCs.Application.Prompts;
using AiCs.Domain.AiConfigurations;
using AiCs.Domain.Conversations;
using AiCs.Domain.Conversations.Events;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.AiChat;
using Compendium.Core.Results;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AiCs.Infrastructure.IntegrationTests;

public sealed class AiGenerationBackgroundServiceTests
{
    private const long ConversationId = 40;
    private const long SourceMessageId = 500;
    private const long ConfigurationId = 50;
    private const long ReplyMessageId = 700;
    private const string ApiKey = "worker-test-secret";

    [Fact]
    public async Task PersistsOneCorrelatedReplyAndPublishesOnlyToItsConversation()
    {
        var harness = CreateHarness();

        await RunUntilAsync(harness, harness.Publisher.Published.Task);

        Assert.Equal(1, harness.JobStore.ClaimedJobCount);
        Assert.True(harness.ConversationRepository.HasAiReplyChecked);
        Assert.Equal(1, harness.Client.ResponseCount);
        Assert.Equal(1, harness.ConversationRepository.AppendCount);
        Assert.Equal(1, harness.ConversationRepository.ProjectionWaitCount);
        Assert.Equal(SourceMessageId, harness.ConversationRepository.ProtectedPayload!.ReplyToMessageId);
        Assert.Equal("generated reply", harness.ConversationRepository.ProtectedPayload.Content);
        Assert.False(harness.ConversationRepository.ProtectedPayload.IsAiGenerationFailed);
        var published = Assert.Single(harness.Publisher.Messages);
        Assert.Equal(RealtimeAudience.Conversation, published.Audience);
        var publishedMessage = Assert.IsType<MessageView>(published.Event.Data);
        Assert.Equal(ConversationId, publishedMessage.ConversationId);
        Assert.Equal("generated reply", publishedMessage.Content);
        Assert.DoesNotContain(ApiKey, string.Join(Environment.NewLine, harness.Logs.Messages), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExistingAuthoritativeReplySkipsModelAndDoesNotAppendAnotherReply()
    {
        var harness = CreateHarness(hasExistingReply: true);

        await RunUntilAsync(harness, harness.ConversationRepository.ReplyCheck.Task);

        Assert.Equal(0, harness.Client.ResponseCount);
        Assert.Equal(0, harness.ConversationRepository.AppendCount);
        Assert.Empty(harness.Publisher.Messages);
    }

    [Fact]
    public async Task OverlappingAttemptsDoNotPersistTwiceWhenTheFirstProviderCallFinishesLast()
    {
        var harness = CreateHarness(blockFirstProviderCall: true);
        var firstJobStore = new FakeJobStore(harness.JobStore.Job, retryAfterLeaseExpiry: false);
        var secondJobStore = new FakeJobStore(harness.JobStore.Job, retryAfterLeaseExpiry: false);
        using var firstHost = harness.CreateHost(firstJobStore);
        using var secondHost = harness.CreateHost(secondJobStore);

        await firstHost.StartAsync();
        await harness.Client.FirstResponseStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await secondHost.StartAsync();
        await harness.Publisher.Published.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await secondJobStore.FirstJobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(harness.Client.FirstResponseCompleted.Task.IsCompleted);
        harness.Client.ReleaseFirstResponse.TrySetResult();
        await firstJobStore.FirstJobFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.WhenAll(firstHost.StopAsync(), secondHost.StopAsync());

        Assert.Equal(2, harness.Client.ResponseCount);
        Assert.Equal(1, harness.ConversationRepository.AppendCount);
        Assert.Single(harness.Publisher.Messages);
    }

    [Fact]
    public async Task PersistsConfiguredFallbackAsAnAiGenerationFailure()
    {
        const string configuredFailureReply = "configured worker failure reply";
        var harness = CreateHarness(
            providerFailure: true,
            aiFailReply: configuredFailureReply);

        await RunUntilAsync(harness, harness.Publisher.Published.Task);

        Assert.Equal(configuredFailureReply, harness.ConversationRepository.ProtectedPayload!.Content);
        Assert.True(harness.ConversationRepository.ProtectedPayload.IsAiGenerationFailed);
        var published = Assert.Single(harness.Publisher.Messages);
        var message = Assert.IsType<MessageView>(published.Event.Data);
        Assert.Equal(configuredFailureReply, message.Content);
        Assert.True(message.IsAiGenerationFailed);
        Assert.DoesNotContain(ApiKey, string.Join(" ", harness.Logs.Messages), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("encrypt", 0)]
    [InlineData("append", 1)]
    [InlineData("projection", 1)]
    public async Task PersistenceFailuresRemainRecoverableAndAreLoggedWithoutSecrets(
        string failedStage,
        int expectedAppendCount)
    {
        var harness = CreateHarness(failedStage: failedStage);

        await RunUntilAsync(harness, harness.Logs.FirstMessage.Task);

        Assert.Equal(expectedAppendCount, harness.ConversationRepository.AppendCount);
        Assert.Empty(harness.Publisher.Messages);
        Assert.Contains("persistence", string.Join(" ", harness.Logs.Messages), StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, string.Join(" ", harness.Logs.Messages), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PersistenceFailureCanBeRetriedWhenTheLeaseExpires()
    {
        var harness = CreateHarness(
            failedStage: "encrypt",
            failOnce: true,
            retryAfterLeaseExpiry: true);
        using var host = harness.CreateHost();
        await host.StartAsync();
        try
        {
            await harness.Logs.FirstMessage.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await harness.JobStore.WaitingForRetry.Task.WaitAsync(TimeSpan.FromSeconds(10));
            harness.JobStore.ReleaseExpiredLease();
            await harness.Publisher.Published.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.Equal(2, harness.JobStore.ClaimedJobCount);
        Assert.Equal(2, harness.ConversationRepository.ProtectionCount);
        Assert.Equal(1, harness.ConversationRepository.AppendCount);
        Assert.Equal(SourceMessageId, harness.ConversationRepository.ProtectedPayload!.ReplyToMessageId);
        Assert.DoesNotContain(ApiKey, string.Join(" ", harness.Logs.Messages), StringComparison.Ordinal);
    }

    private static Harness CreateHarness(
        bool hasExistingReply = false,
        string? failedStage = null,
        bool providerFailure = false,
        string? aiFailReply = null,
        bool failOnce = false,
        bool retryAfterLeaseExpiry = false,
        bool blockFirstProviderCall = false)
    {
        var jobStore = new FakeJobStore(new AiGenerationJob(
            SourceMessageId,
            ConversationId,
            ConfigurationId,
            1,
            DateTimeOffset.UtcNow.AddMinutes(1)), retryAfterLeaseExpiry);
        var conversationRepository = new FakeConversationEventRepository(
            hasExistingReply,
            failedStage,
            failOnce);
        var conversationQueries = new FakeConversationQueries(conversationRepository);
        var client = new ScriptedChatClient("generated reply", blockFirstProviderCall);
        if (providerFailure)
        {
            client.ThrowOnResponse = new InvalidOperationException($"Provider failed with {ApiKey}.");
        }
        var factory = new FakeChatClientFactory(client);

        var configuration = AiConfigurationAggregate.Create(
            ConfigurationId,
            1,
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            new ProtectedPayload(1, "nonce", "ciphertext", "tag"));
        Assert.True(configuration.IsSuccess, configuration.Error?.Message);
        var configurationRepository = new FakeConfigurationRepository(
            new AiConfigurationSnapshot(
                configuration.Value,
                new AiConfigurationPayload(
                    "openai-compatible",
                    "https://provider.test/v1/chat/completions",
                    ApiKey,
                    "worker-model",
                    "text",
                    true,
                    false,
                    "")));
        var prompts = new FakePromptSettingsQueries(aiFailReply);
        var generator = new AiReplyGenerator(
            configurationRepository,
            conversationQueries,
            prompts,
            factory);
        var idGenerator = new FakeConversationIdGenerator();
        var publisher = new RecordingPublisher();
        var logs = new RecordingLoggerProvider();

        return new Harness(
            jobStore,
            conversationRepository,
            conversationQueries,
            generator,
            client,
            idGenerator,
            publisher,
            logs);
    }

    private static async Task RunUntilAsync(Harness harness, Task signal)
    {
        using var host = harness.CreateHost();
        await host.StartAsync();
        try
        {
            await signal.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private sealed record Harness(
        FakeJobStore JobStore,
        FakeConversationEventRepository ConversationRepository,
        FakeConversationQueries ConversationQueries,
        AiReplyGenerator Generator,
        ScriptedChatClient Client,
        FakeConversationIdGenerator IdGenerator,
        RecordingPublisher Publisher,
        RecordingLoggerProvider Logs)
    {
        public IHost CreateHost(IAiGenerationJobStore? jobStore = null)
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(Logs);
            builder.Services.AddSingleton<IAiGenerationJobStore>(jobStore ?? JobStore);
            builder.Services.AddSingleton<IConversationEventRepository>(ConversationRepository);
            builder.Services.AddSingleton<IConversationQueries>(ConversationQueries);
            builder.Services.AddSingleton<IConversationIdGenerator>(IdGenerator);
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton<IConversationRealtimePublisher>(Publisher);
            builder.Services.AddSingleton<AiReplyGenerator>(Generator);
            builder.Services.AddHostedService<AiGenerationBackgroundService>();
            return builder.Build();
        }
    }

    private sealed class FakeJobStore(AiGenerationJob job, bool retryAfterLeaseExpiry)
        : IAiGenerationJobStore
    {
        private int _claimCalls;
        private int _claimedJobs;
        private int _expiredLeaseReleased;
        private int _retryClaimed;

        public int ClaimedJobCount => Volatile.Read(ref _claimedJobs);

        public AiGenerationJob Job => job;

        public TaskCompletionSource FirstJobFinished { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource WaitingForRetry { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseExpiredLease() => Interlocked.Exchange(ref _expiredLeaseReleased, 1);

        public Task<Result<AiGenerationJob?>> ClaimNextAsync(
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            var claim = Interlocked.Increment(ref _claimCalls);
            if (claim == 1)
            {
                Interlocked.Increment(ref _claimedJobs);
                return Task.FromResult(Result.Success<AiGenerationJob?>(job));
            }

            if (retryAfterLeaseExpiry && claim == 2)
            {
                WaitingForRetry.TrySetResult();
            }
            else if (claim == 2)
            {
                FirstJobFinished.TrySetResult();
            }

            var retry = retryAfterLeaseExpiry
                && Volatile.Read(ref _expiredLeaseReleased) == 1
                && Interlocked.CompareExchange(ref _retryClaimed, 1, 0) == 0;
            if (retry)
            {
                Interlocked.Increment(ref _claimedJobs);
            }

            return Task.FromResult(Result.Success<AiGenerationJob?>(retry ? job : null));
        }
    }

    private sealed class FakeConversationEventRepository : IConversationEventRepository
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        private readonly ConversationAggregate _aggregate;
        private readonly string? _failedStage;
        private readonly bool _failOnce;
        private int _hasReply;
        private int _failureConsumed;

        public FakeConversationEventRepository(
            bool hasExistingReply,
            string? failedStage,
            bool failOnce)
        {
            _hasReply = hasExistingReply ? 1 : 0;
            _failedStage = failedStage;
            _failOnce = failOnce;
            var created = ConversationAggregate.Create(
                ConversationId,
                ConversationAggregate.AiChatMode,
                DateTimeOffset.UtcNow,
                Guid.NewGuid(),
                new ProtectedPayload(1, "nonce", "ciphertext", "tag"),
                aiConfigId: ConfigurationId);
            _aggregate = ConversationAggregate.Restore(
                ConversationId,
                created.Value.PendingEvents).Value;
        }

        public int AppendCount { get; private set; }

        public int ProjectionWaitCount { get; private set; }

        public int ProtectionCount { get; private set; }

        public bool HasAiReplyChecked { get; private set; }

        public TaskCompletionSource ReplyCheck { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MessageCreatedPayload? ProtectedPayload { get; private set; }

        public Task<Result<ConversationAggregate>> LoadAsync(
            long conversationId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(_aggregate));

        public Task<Result<bool>> HasAiReplyAsync(
            long conversationId,
            long sourceMessageId,
            CancellationToken cancellationToken)
        {
            HasAiReplyChecked = true;
            ReplyCheck.TrySetResult();
            return Task.FromResult(Result.Success(Volatile.Read(ref _hasReply) == 1));
        }

        public Task<Result> AppendAsync(
            ConversationAggregate aggregate,
            long expectedVersion,
            CancellationToken cancellationToken)
        {
            AppendCount++;
            if (ShouldFail("append"))
            {
                return Task.FromResult(Result.Failure(Error.Failure(
                    "conversation.append.failed",
                    "redacted")));
            }

            Interlocked.Exchange(ref _hasReply, 1);
            return Task.FromResult(Result.Success());
        }

        public Task<Result<string>> ReadVisitorAccessTokenAsync(
            long conversationId,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Result<ProtectedPayload>> ProtectPayloadAsync(
            long conversationId,
            Guid eventId,
            long aggregateVersion,
            string eventType,
            ReadOnlyMemory<byte> plaintext,
            CancellationToken cancellationToken)
        {
            ProtectionCount++;
            ProtectedPayload = JsonSerializer.Deserialize<MessageCreatedPayload>(plaintext.Span, JsonOptions);
            return Task.FromResult(ShouldFail("encrypt")
                ? Result.Failure<ProtectedPayload>(Error.Failure(
                    "conversation.protection.failed",
                    "redacted"))
                : Result.Success(new ProtectedPayload(1, "nonce", "ciphertext", "tag")));
        }

        public Task<Result> WaitForProjectionAsync(
            string streamId,
            long version,
            CancellationToken cancellationToken)
        {
            ProjectionWaitCount++;
            return Task.FromResult(ShouldFail("projection")
                ? Result.Failure(Error.Failure("conversation.projection.failed", "redacted"))
                : Result.Success());
        }

        private bool ShouldFail(string stage) =>
            _failedStage == stage
            && (!_failOnce || Interlocked.CompareExchange(ref _failureConsumed, 1, 0) == 0);
    }

    private sealed class FakeConversationQueries(
        FakeConversationEventRepository repository) : IConversationQueries
    {
        public Task<Result<IReadOnlyList<MessageView>>> MessagesAsync(
            long id,
            bool includeAiMessages = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success<IReadOnlyList<MessageView>>(
                [Message(SourceMessageId, "visitor question", false)]));

        public Task<Result<MessageView>> MessageAsync(
            long id,
            long messageId,
            CancellationToken cancellationToken = default)
        {
            var payload = repository.ProtectedPayload!;
            return Task.FromResult(Result.Success(Message(
                messageId,
                payload.Content,
                true,
                payload.IsAiGenerationFailed)));
        }

        private static MessageView Message(
            long id,
            string content,
            bool senderIsAgent,
            bool isAiGenerationFailed = false) =>
            new(
                id,
                ConversationId,
                senderIsAgent ? 0 : 1,
                senderIsAgent,
                content,
                ConversationAggregate.UserMessageType,
                ConversationAggregate.AiChatMode,
                false,
                null,
                DateTimeOffset.UtcNow,
                null,
                null,
                null,
                null,
                null,
                "",
                isAiGenerationFailed);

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

    private sealed class FakeConversationIdGenerator : IConversationIdGenerator
    {
        public Task<Result<long>> NextConversationIdAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<long>> NextMessageIdAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(ReplyMessageId));
    }

    private sealed class RecordingPublisher : IConversationRealtimePublisher
    {
        public ConcurrentQueue<(ConversationRealtimeEvent Event, RealtimeAudience Audience)> Messages { get; } = new();

        public TaskCompletionSource Published { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PublishAsync(
            ConversationRealtimeEvent message,
            RealtimeAudience audience,
            CancellationToken cancellationToken)
        {
            Messages.Enqueue((message, audience));
            Published.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class FakeConfigurationRepository(AiConfigurationSnapshot snapshot)
        : IAiConfigurationEventRepository
    {
        public Task<Result<AiConfigurationSnapshot>> LoadAsync(long id, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(snapshot));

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

    private sealed class FakePromptSettingsQueries(string? aiFailReply = null) : IPromptSettingsQueries
    {
        public Task<Result<string>> GetValueAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(key == "ai_fail_reply"
                ? aiFailReply ?? PromptSettingsDefaults.AiFailReply
                : PromptSettingsDefaults.Get(key)));

        public Task<Result<IReadOnlyList<PromptSettingView>>> ListAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeChatClientFactory(IChatClient client) : IAiChatClientFactory
    {
        public IChatClient Create(string apiUrl, string apiKey) => client;
    }

    private sealed class ScriptedChatClient(string content, bool blockFirstResponse = false) : IChatClient
    {
        private int _responseCount;

        public int ResponseCount => Volatile.Read(ref _responseCount);

        public Exception? ThrowOnResponse { get; set; }

        public TaskCompletionSource FirstResponseStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseFirstResponse { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstResponseCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var responseCount = Interlocked.Increment(ref _responseCount);
            if (ThrowOnResponse is not null)
            {
                throw ThrowOnResponse;
            }

            if (blockFirstResponse && responseCount == 1)
            {
                FirstResponseStarted.TrySetResult();
                await ReleaseFirstResponse.Task.WaitAsync(cancellationToken);
                FirstResponseCompleted.TrySetResult();
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, content));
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

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyCollection<string> Messages => _messages.ToArray();

        public TaskCompletionSource<string> FirstMessage { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(this, categoryName);

        public void Dispose()
        {
        }

        private void Record(string category, string message)
        {
            _messages.Enqueue(message);
            if (category.EndsWith(nameof(AiGenerationBackgroundService), StringComparison.Ordinal))
            {
                FirstMessage.TrySetResult(message);
            }
        }

        private sealed class RecordingLogger(RecordingLoggerProvider provider, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                provider.Record(category, formatter(state, exception));
        }
    }
}
