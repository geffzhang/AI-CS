using AiCs.Domain.Conversations.Events;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure;
using AiCs.Infrastructure.Persistence;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.EventSourcing;
using Compendium.Core.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Reflection;

namespace AiCs.Infrastructure.IntegrationTests;

internal sealed class ConversationIntegrationTestHost : IAsyncDisposable
{
    private const string SyntheticEncryptionKey = "0123456789ABCDEFGHIJKLMNOPQRSTUV";
    private readonly IHost _host;
    private readonly ConversationBarrierProjection _barrierProjection;
    private bool _stopped;

    private ConversationIntegrationTestHost(IHost host, ConversationBarrierProjection barrierProjection)
    {
        _host = host;
        _barrierProjection = barrierProjection;
    }

    public IServiceProvider Services => _host.Services;

    public void AllowConversationForProjection(long conversationId)
    {
        if (conversationId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(conversationId));
        }

        _barrierProjection.Allow(conversationId);
    }

    public static async Task<ConversationIntegrationTestHost> StartAsync(
        string connectionString,
        bool failFirstAppend = false,
        CancellationToken cancellationToken = default)
    {
        var previousKey = Environment.GetEnvironmentVariable("ENCRYPTION_KEY");
        Environment.SetEnvironmentVariable("ENCRYPTION_KEY", SyntheticEncryptionKey);
        try
        {
            var builder = Host.CreateApplicationBuilder();
            var barrierProjection = new ConversationBarrierProjection();
            builder.Services.AddSingleton<IOrderedProjection>(barrierProjection);
            builder.Services.AddAiCsInfrastructure(
                connectionString,
                typeof(UserCreatedEvent),
                typeof(UserProfileUpdatedEvent),
                typeof(UserPasswordChangedEvent),
                typeof(UserErasedEvent),
                typeof(ConversationCreatedEvent),
                typeof(ConversationMetadataUpdatedEvent),
                typeof(ConversationContactUpdatedEvent),
                typeof(ConversationClosedEvent),
                typeof(ConversationMessageCreatedEvent),
                typeof(ConversationMessagesReadEvent));
            if (failFirstAppend)
            {
                DecorateEventStoreWithFirstAppendFailure(builder.Services);
            }

            var host = builder.Build();
            await host.Services.GetRequiredService<DatabaseInitializer>()
                .InitializeAsync(cancellationToken);
            _ = host.Services.GetRequiredService<IEventDeserializer>();
            await host.Services.GetRequiredService<OrderedProjectionWorker>()
                .RecoverAllStreamsAsync(cancellationToken);
            await host.StartAsync(cancellationToken);
            return new ConversationIntegrationTestHost(host, barrierProjection);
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
}
