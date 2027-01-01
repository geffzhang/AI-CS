using AiCs.Application.Conversations;
using AiCs.Domain.AiConfigurations.Events;
using AiCs.Domain.Conversations.Events;
using AiCs.Domain.Prompts.Events;
using AiCs.Domain.KnowledgeBases.Events;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure;
using AiCs.Infrastructure.Persistence;
using AiCs.Infrastructure.Security;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.EventSourcing;
using Compendium.Core.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;

namespace AiCs.Infrastructure.IntegrationTests;

internal sealed class ConversationIntegrationTestHost : IAsyncDisposable
{
    private const string SyntheticEncryptionKey = "0123456789ABCDEFGHIJKLMNOPQRSTUV";
    private readonly IHost _host;
    private readonly ConversationBarrierProjection _barrierProjection;
    private readonly GatedAggregateDataKeyStore? _dataKeyStoreGate;
    private readonly FirstProtectFailureEventPayloadProtector? _payloadProtectorGate;
    public RecordingConversationRealtimePublisher RealtimePublisher { get; }
    private bool _stopped;

    private ConversationIntegrationTestHost(
        IHost host,
        ConversationBarrierProjection barrierProjection,
        GatedAggregateDataKeyStore? dataKeyStoreGate,
        FirstProtectFailureEventPayloadProtector? payloadProtectorGate,
        RecordingConversationRealtimePublisher realtimePublisher)
    {
        _host = host;
        _barrierProjection = barrierProjection;
        _dataKeyStoreGate = dataKeyStoreGate;
        _payloadProtectorGate = payloadProtectorGate;
        RealtimePublisher = realtimePublisher;
    }

    public IServiceProvider Services => _host.Services;

    public Task ConversationKeyDeletionPaused =>
        _dataKeyStoreGate?.ConversationKeyDeletionPaused
        ?? throw new InvalidOperationException("The conversation key deletion gate is not enabled.");

    public Task ConversationDataKeyReadPaused =>
        _dataKeyStoreGate?.ConversationDataKeyReadPaused
        ?? throw new InvalidOperationException("The conversation key read gate is not enabled.");

    public Task FirstPayloadProtectionPaused =>
        _payloadProtectorGate?.FirstPayloadProtectionPaused
        ?? throw new InvalidOperationException("The payload protector gate is not enabled.");

    public void AllowConversationForProjection(long conversationId)
    {
        if (conversationId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(conversationId));
        }

        _barrierProjection.Allow(conversationId);
    }

    public void PauseNextConversationDataKeyRead() =>
        (_dataKeyStoreGate
            ?? throw new InvalidOperationException("The conversation key deletion gate is not enabled."))
        .PauseNextConversationDataKeyRead();

    public void ReleaseConversationKeyDeletion() =>
        (_dataKeyStoreGate
            ?? throw new InvalidOperationException("The conversation key deletion gate is not enabled."))
        .ReleaseConversationKeyDeletion();

    public void ReleaseConversationDataKeyRead() =>
        (_dataKeyStoreGate
            ?? throw new InvalidOperationException("The conversation key deletion gate is not enabled."))
        .ReleaseConversationDataKeyRead();

    public void ReleaseFirstPayloadProtection() =>
        (_payloadProtectorGate
            ?? throw new InvalidOperationException("The payload protector gate is not enabled."))
        .ReleaseFirstPayloadProtection();

    public static async Task<ConversationIntegrationTestHost> StartAsync(
        string connectionString,
        bool failFirstAppend = false,
        bool pauseConversationKeyDeletion = false,
        bool failFirstProtect = false,
        CancellationToken cancellationToken = default,
        long? failProjectionAfterApplyAtVersion = null)
    {
        var previousKey = Environment.GetEnvironmentVariable("ENCRYPTION_KEY");
        Environment.SetEnvironmentVariable("ENCRYPTION_KEY", SyntheticEncryptionKey);
        try
        {
            var builder = Host.CreateApplicationBuilder();
            var barrierProjection = new ConversationBarrierProjection();
            builder.Services.AddSingleton<IOrderedProjection>(barrierProjection);
            if (failProjectionAfterApplyAtVersion is long failVersion)
            {
                builder.Services.AddSingleton<IProjectionWriteInterceptor>(
                    new FailOnceProjectionWriteInterceptor(failVersion));
            }

            var realtimePublisher = new RecordingConversationRealtimePublisher();
            builder.Services.AddSingleton<IConversationRealtimePublisher>(realtimePublisher);
            builder.Services.AddAiCsInfrastructure(
                connectionString,
                typeof(UserCreatedEvent),
                typeof(UserProfileUpdatedEvent),
                typeof(UserPasswordChangedEvent),
                typeof(UserErasedEvent),
                typeof(AiConfigurationCreatedEvent),
                typeof(AiConfigurationUpdatedEvent),
                typeof(AiConfigurationDeletedEvent),
                typeof(AiConfigurationOwnershipTransferredEvent),
                typeof(PromptSettingChangedEvent),
                typeof(ConversationCreatedEvent),
                typeof(ConversationMetadataUpdatedEvent),
                typeof(ConversationContactUpdatedEvent),
                typeof(ConversationClosedEvent),
                typeof(ConversationMessageCreatedEvent),
                typeof(ConversationMessagesReadEvent),
                typeof(ConversationModeChangedEvent),
                typeof(KnowledgeBaseCreatedEvent),
                typeof(KnowledgeBaseUpdatedEvent),
                typeof(KnowledgeBaseDeletedEvent));
            if (failFirstAppend)
            {
                DecorateEventStoreWithFirstAppendFailure(builder.Services);
            }

            if (pauseConversationKeyDeletion)
            {
                DecorateDataKeyStoreWithDeletionGate(builder.Services);
            }

            if (failFirstProtect)
            {
                DecoratePayloadProtectorWithFirstCallFailure(builder.Services);
            }

            var host = builder.Build();
            var dataKeyStoreGate = pauseConversationKeyDeletion
                ? (GatedAggregateDataKeyStore)host.Services.GetRequiredService<IAggregateDataKeyStore>()
                : null;
            var payloadProtectorGate = failFirstProtect
                ? (FirstProtectFailureEventPayloadProtector)host.Services.GetRequiredService<IEventPayloadProtector>()
                : null;
            await host.Services.GetRequiredService<DatabaseInitializer>()
                .InitializeAsync(cancellationToken);
            _ = host.Services.GetRequiredService<IEventDeserializer>();
            await host.Services.GetRequiredService<OrderedProjectionWorker>()
                .RecoverAllStreamsAsync(cancellationToken);
            await host.StartAsync(cancellationToken);
            return new ConversationIntegrationTestHost(
                host,
                barrierProjection,
                dataKeyStoreGate,
                payloadProtectorGate,
                realtimePublisher);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ENCRYPTION_KEY", previousKey);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_stopped)
        {
            await _host.StopAsync();
            _stopped = true;
        }

        _host.Dispose();
    }

    private static void DecorateEventStoreWithFirstAppendFailure(IServiceCollection services)
    {
        var descriptor = services.Last(item => item.ServiceType == typeof(IEventStore));
        services.Remove(descriptor);
        services.Add(new ServiceDescriptor(
            typeof(IEventStore),
            provider => FirstAppendFailureEventStoreProxy.Wrap(
                CreateService(provider, descriptor)),
            descriptor.Lifetime));
    }

    private static void DecorateDataKeyStoreWithDeletionGate(IServiceCollection services)
    {
        var descriptor = services.Last(item => item.ServiceType == typeof(IAggregateDataKeyStore));
        services.Remove(descriptor);
        services.Add(new ServiceDescriptor(
            typeof(IAggregateDataKeyStore),
            provider => new GatedAggregateDataKeyStore(CreateDataKeyStore(provider, descriptor)),
            descriptor.Lifetime));
    }

    private static void DecoratePayloadProtectorWithFirstCallFailure(IServiceCollection services)
    {
        var descriptor = services.Last(item => item.ServiceType == typeof(IEventPayloadProtector));
        services.Remove(descriptor);
        services.Add(new ServiceDescriptor(
            typeof(IEventPayloadProtector),
            provider => new FirstProtectFailureEventPayloadProtector(
                CreatePayloadProtector(provider, descriptor)),
            descriptor.Lifetime));
    }

    private static IEventStore CreateService(IServiceProvider provider, ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is not null)
        {
            return (IEventStore)descriptor.ImplementationInstance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return (IEventStore)descriptor.ImplementationFactory(provider);
        }

        if (descriptor.ImplementationType is not null)
        {
            return (IEventStore)ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType);
        }

        throw new InvalidOperationException("The event store service descriptor has no implementation.");
    }

    private static IAggregateDataKeyStore CreateDataKeyStore(
        IServiceProvider provider,
        ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is not null)
        {
            return (IAggregateDataKeyStore)descriptor.ImplementationInstance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return (IAggregateDataKeyStore)descriptor.ImplementationFactory(provider);
        }

        if (descriptor.ImplementationType is not null)
        {
            return (IAggregateDataKeyStore)ActivatorUtilities.CreateInstance(
                provider,
                descriptor.ImplementationType);
        }

        throw new InvalidOperationException("The data key store service descriptor has no implementation.");
    }

    private static IEventPayloadProtector CreatePayloadProtector(
        IServiceProvider provider,
        ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is not null)
        {
            return (IEventPayloadProtector)descriptor.ImplementationInstance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return (IEventPayloadProtector)descriptor.ImplementationFactory(provider);
        }

        if (descriptor.ImplementationType is not null)
        {
            return (IEventPayloadProtector)ActivatorUtilities.CreateInstance(
                provider,
                descriptor.ImplementationType);
        }

        throw new InvalidOperationException("The payload protector service descriptor has no implementation.");
    }

    private sealed class FirstProtectFailureEventPayloadProtector(IEventPayloadProtector inner)
        : IEventPayloadProtector, IDisposable
    {
        private readonly TaskCompletionSource _firstPayloadProtectionPaused =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _releaseFirstPayloadProtection = new();
        private int _protectCallCount;

        public Task FirstPayloadProtectionPaused => _firstPayloadProtectionPaused.Task;

        public ProtectedPayload Protect(
            string aggregateType,
            string aggregateId,
            string eventType,
            long aggregateVersion,
            ReadOnlySpan<byte> plaintext,
            ReadOnlySpan<byte> dataKey) =>
            inner.Protect(aggregateType, aggregateId, eventType, aggregateVersion, plaintext, dataKey);

        public ProtectedPayload Protect(
            string aggregateType,
            string aggregateId,
            string eventType,
            long aggregateVersion,
            Guid eventId,
            ReadOnlySpan<byte> plaintext,
            ReadOnlySpan<byte> dataKey)
        {
            if (Interlocked.Increment(ref _protectCallCount) == 1)
            {
                _firstPayloadProtectionPaused.TrySetResult();
                if (!_releaseFirstPayloadProtection.Wait(TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("The test did not release the first payload protection gate.");
                }

                throw new CryptographicException("The test injected a first-call payload protection failure.");
            }

            return inner.Protect(
                aggregateType,
                aggregateId,
                eventType,
                aggregateVersion,
                eventId,
                plaintext,
                dataKey);
        }

        public Compendium.Core.Results.Result<byte[]> Unprotect(
            string aggregateType,
            string aggregateId,
            string eventType,
            long aggregateVersion,
            ProtectedPayload payload,
            ReadOnlySpan<byte> dataKey) =>
            inner.Unprotect(aggregateType, aggregateId, eventType, aggregateVersion, payload, dataKey);

        public Compendium.Core.Results.Result<byte[]> Unprotect(
            string aggregateType,
            string aggregateId,
            string eventType,
            long aggregateVersion,
            Guid eventId,
            ProtectedPayload payload,
            ReadOnlySpan<byte> dataKey) =>
            inner.Unprotect(aggregateType, aggregateId, eventType, aggregateVersion, eventId, payload, dataKey);

        public void ReleaseFirstPayloadProtection() => _releaseFirstPayloadProtection.Set();

        public void Dispose()
        {
            _releaseFirstPayloadProtection.Set();
            _releaseFirstPayloadProtection.Dispose();
        }
    }

    private sealed class FailOnceProjectionWriteInterceptor(long failVersion) : IProjectionWriteInterceptor
    {
        private int _failed;

        public Task AfterWriteAsync(
            ProjectionWriteStage stage,
            string projectionName,
            string streamId,
            long streamVersion,
            CancellationToken cancellationToken)
        {
            if (stage == ProjectionWriteStage.ProjectionApplied
                && streamVersion == failVersion
                && Interlocked.Exchange(ref _failed, 1) == 0)
            {
                throw new InvalidOperationException("The test injected a projection transaction failure.");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class GatedAggregateDataKeyStore(IAggregateDataKeyStore inner) : IAggregateDataKeyStore
    {
        private readonly TaskCompletionSource _conversationKeyDeletionPaused =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseConversationKeyDeletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private GetGate? _nextConversationDataKeyRead;
        private GetGate? _activeConversationDataKeyRead;
        private int _conversationKeyDeletionGateUsed;

        public Task ConversationKeyDeletionPaused => _conversationKeyDeletionPaused.Task;

        public Task ConversationDataKeyReadPaused { get; private set; } = Task.CompletedTask;

        public async Task<Result<byte[]>> CreateAsync(
            string aggregateType,
            string aggregateId,
            CancellationToken cancellationToken) =>
            await inner.CreateAsync(aggregateType, aggregateId, cancellationToken).ConfigureAwait(false);

        public async Task<Result<byte[]>> GetAsync(
            string aggregateType,
            string aggregateId,
            CancellationToken cancellationToken)
        {
            var result = await inner.GetAsync(aggregateType, aggregateId, cancellationToken)
                .ConfigureAwait(false);
            var gate = aggregateType == "conversation"
                ? Interlocked.Exchange(ref _nextConversationDataKeyRead, null)
                : null;
            if (gate is not null)
            {
                Volatile.Write(ref _activeConversationDataKeyRead, gate);
                gate.Paused.TrySetResult();
                try
                {
                    await gate.Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    Volatile.Write(ref _activeConversationDataKeyRead, null);
                }
            }

            return result;
        }

        public async Task<Result> DestroyAsync(
            string aggregateType,
            string aggregateId,
            Npgsql.NpgsqlTransaction transaction,
            CancellationToken cancellationToken)
        {
            if (aggregateType == "conversation"
                && Interlocked.Exchange(ref _conversationKeyDeletionGateUsed, 1) == 0)
            {
                _conversationKeyDeletionPaused.TrySetResult();
                await _releaseConversationKeyDeletion.Task.WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            return await inner.DestroyAsync(aggregateType, aggregateId, transaction, cancellationToken)
                .ConfigureAwait(false);
        }

        public void PauseNextConversationDataKeyRead()
        {
            var gate = new GetGate();
            if (Interlocked.CompareExchange(ref _nextConversationDataKeyRead, gate, null) is not null)
            {
                throw new InvalidOperationException("A conversation data key read is already gated.");
            }

            ConversationDataKeyReadPaused = gate.Paused.Task;
        }

        public void ReleaseConversationKeyDeletion() => _releaseConversationKeyDeletion.TrySetResult();

        public void ReleaseConversationDataKeyRead()
        {
            Volatile.Read(ref _nextConversationDataKeyRead)?.Release.TrySetResult();
            Volatile.Read(ref _activeConversationDataKeyRead)?.Release.TrySetResult();
        }

        private sealed class GetGate
        {
            public TaskCompletionSource Paused { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed class ConversationBarrierProjection : IOrderedProjection
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _conversationIds = new();

        public string Name => "conversation-test-barrier";

        public bool HandlesStream(string streamId) =>
            streamId.StartsWith("conversation:", StringComparison.Ordinal)
            && long.TryParse(
                streamId.AsSpan("conversation:".Length),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var conversationId)
            && _conversationIds.ContainsKey(conversationId);

        public void Allow(long conversationId) => _conversationIds.TryAdd(conversationId, 0);

        public Task ApplyAsync(
            Compendium.Core.Domain.Events.IDomainEvent domainEvent,
            Npgsql.NpgsqlConnection connection,
            Npgsql.NpgsqlTransaction transaction,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public class FirstAppendFailureEventStoreProxy : DispatchProxy
    {
        private IEventStore? _inner;
        private int _failureInjected;

        public static IEventStore Wrap(IEventStore inner)
        {
            var proxy = Create<IEventStore, FirstAppendFailureEventStoreProxy>();
            ((FirstAppendFailureEventStoreProxy)(object)proxy).Initialize(inner);
            return proxy;
        }

        public void Initialize(IEventStore inner) => _inner = inner;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || _inner is null)
            {
                throw new InvalidOperationException("The event store proxy was not initialized.");
            }

            if (targetMethod.Name == nameof(IEventStore.AppendEventsAsync)
                && Interlocked.Exchange(ref _failureInjected, 1) == 0)
            {
                return Task.FromResult(Result.Failure(Error.Failure(
                    "test.event_store.append_failed",
                    "The test event append failed before persistence.")));
            }

            return targetMethod.Invoke(_inner, args);
        }
    }

    internal sealed class RecordingConversationRealtimePublisher : IConversationRealtimePublisher
    {
        private readonly ConcurrentQueue<(ConversationRealtimeEvent Message, RealtimeAudience Audience)> _events = new();

        public IReadOnlyList<(ConversationRealtimeEvent Message, RealtimeAudience Audience)> Events =>
            _events.ToArray();

        public Task PublishAsync(
            ConversationRealtimeEvent message,
            RealtimeAudience audience,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _events.Enqueue((message, audience));
            return Task.CompletedTask;
        }

        public void Clear() => _events.Clear();
    }
}
