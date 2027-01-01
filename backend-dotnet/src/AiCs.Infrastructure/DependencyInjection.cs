using Compendium.Adapters.PostgreSQL.DependencyInjection;
using Compendium.Core.Domain.Primitives;
using Compendium.Core.EventSourcing;
using Compendium.Multitenancy;
using AiCs.Application.AiConfigurations;
using AiCs.Application.AiChat;
using AiCs.Application.Conversations;
using AiCs.Application.KnowledgeBases;
using AiCs.Application.Prompts;
using AiCs.Application.Users;
using AiCs.Infrastructure.AiChat;
using AiCs.Infrastructure.Persistence;
using AiCs.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AiCs.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddAiCsInfrastructure(
        this IServiceCollection services,
        string connectionString,
        params Type[] eventTypes)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(eventTypes);

        services.AddPostgreSqlEventStore(options =>
        {
            options.ConnectionString = connectionString;
            options.AutoCreateSchema = true;
        });

        services.AddSingleton<ILockingStrategy, EventTypeRegistryLockingStrategy>();
        services.AddSingleton<IEventTypeRegistry>(provider =>
        {
            var registry = new EventTypeRegistry(provider.GetRequiredService<ILockingStrategy>());
            registry.RegisterEventTypes(eventTypes);
            return registry;
        });
        services.AddSingleton<IEventDeserializer>(provider =>
        {
            var logger = provider.GetRequiredService<ILogger<SecureEventDeserializer>>();
            return new SecureEventDeserializer(
                provider.GetRequiredService<IEventTypeRegistry>(),
                null,
                message => logger.LogWarning("{EventDeserializationWarning}", message),
                (exception, message) => logger.LogError(
                    exception,
                    "{EventDeserializationError}",
                    message),
                null);
        });

        services.AddSingleton<ITenantContext, TenantContext>();
        services.AddSingleton<NpgsqlDataSource>(_ => NpgsqlDataSource.Create(connectionString));
        services.AddSingleton<SqlMigrationRunner>();
        services.AddSingleton<DatabaseInitializer>();
        services.TryAddSingleton<IProjectionWriteInterceptor, NoOpProjectionWriteInterceptor>();
        services.AddSingleton<OrderedProjectionWorker>();
        services.AddHostedService(provider => provider.GetRequiredService<OrderedProjectionWorker>());
        services.AddSingleton<ProjectionBarrier>();

        services.AddOptions<EncryptionKeyOptions>()
            .Configure(options => options.InitializeFromEnvironment())
            .Validate(options => options.IsConfigured, "ENCRYPTION_KEY is invalid or missing.")
            .ValidateOnStart();
        services.AddSingleton(provider => provider.GetRequiredService<IOptions<EncryptionKeyOptions>>().Value);
        services.AddSingleton<IAggregateDataKeyStore, PostgreSqlAggregateDataKeyStore>();
        services.AddSingleton<IEventPayloadProtector, AesGcmEventPayloadProtector>();

        services.AddSingleton<IOrderedProjection, UserProjectionApplier>();
        services.AddSingleton<IOrderedProjection, AiConfigurationProjectionApplier>();
        services.AddSingleton<IOrderedProjection, PromptSettingsProjectionApplier>();
        services.AddSingleton<IOrderedProjection, ConversationProjectionApplier>();
        services.AddSingleton<IAiConfigurationQueries, PostgreSqlAiConfigurationQueries>();
        services.AddSingleton<IAiGenerationJobStore, AiGenerationJobStore>();
        services.AddSingleton<IAiConfigurationEventRepository, AiConfigurationEventRepository>();
        services.AddSingleton<IAiChatClientFactory, OpenAiCompatibleChatClientFactory>();
        services.AddSingleton<AiReplyGenerator>();
        services.AddSingleton<AiConfigurationCommandService>();
        services.AddSingleton<IAiConfigurationCommandService>(provider =>
            provider.GetRequiredService<AiConfigurationCommandService>());
        services.AddSingleton<IPromptSettingsQueries, PostgreSqlPromptSettingsQueries>();
        services.AddSingleton<IPromptSettingsEventRepository, PromptSettingsEventRepository>();
        services.AddSingleton<PromptSettingsCommandService>();
        services.AddSingleton<IPromptSettingsCommandService>(provider =>
            provider.GetRequiredService<PromptSettingsCommandService>());
        services.AddSingleton<IConversationQueries, PostgreSqlConversationQueries>();
        services.AddSingleton<IConversationEventRepository, ConversationEventRepository>();
        services.AddSingleton<IConversationIdGenerator, PostgreSqlConversationIdGenerator>();
        services.AddSingleton<IOrderedProjection, KnowledgeBaseProjectionApplier>();
        services.AddSingleton<IKnowledgeBaseQueries, PostgreSqlKnowledgeBaseQueries>();
        services.AddSingleton<IKnowledgeBaseEventRepository, KnowledgeBaseEventRepository>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IVisitorConversationLock>(provider => new PostgreSqlVisitorConversationLock(
            connectionString, provider.GetRequiredService<OrderedProjectionWorker>()));
        services.AddSingleton<ConversationCommandService>();
        services.AddSingleton<KnowledgeBaseCommandService>();
        services.AddSingleton<IKnowledgeBaseCommandService>(provider =>
            provider.GetRequiredService<KnowledgeBaseCommandService>());
        services.AddSingleton<IUserEventRepository, UserEventRepository>();
        services.AddSingleton<IUserQueries, PostgreSqlUserQueries>();
        services.AddSingleton<IUserIdGenerator, PostgreSqlUserIdGenerator>();
        services.AddSingleton<IAgentConfigurationOwnershipTransfer, AiConfigurationOwnershipTransfer>();
        services.AddSingleton<UserCommandService>();

        return services;
    }

    private sealed class NoOpProjectionWriteInterceptor : IProjectionWriteInterceptor
    {
        public Task AfterWriteAsync(
            ProjectionWriteStage stage,
            string projectionName,
            string streamId,
            long streamVersion,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class EventTypeRegistryLockingStrategy : ILockingStrategy
    {
        private readonly SemaphoreSlim _semaphore = new(1, 1);
        private int _disposed;

        public T ExecuteRead<T>(Func<T> operation) => Execute(operation);

        public void ExecuteWrite(Action operation) => Execute(() =>
        {
            operation();
            return true;
        });

        public Task<T> ExecuteReadAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken) =>
            ExecuteAsync(operation, cancellationToken);

        public Task ExecuteWriteAsync(Func<Task> operation, CancellationToken cancellationToken) =>
            ExecuteAsync(async () =>
            {
                await operation().ConfigureAwait(false);
                return true;
            }, cancellationToken);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _semaphore.Dispose();
            }
        }

        private T Execute<T>(Func<T> operation)
        {
            _semaphore.Wait();
            try
            {
                return operation();
            }
            finally
            {
                _semaphore.Release();
            }
        }

        private async Task<T> ExecuteAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
        {
            await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await operation().ConfigureAwait(false);
            }
            finally
            {
                _semaphore.Release();
            }
        }
    }
}
