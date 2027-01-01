using AiCs.Domain.Users;
using AiCs.Domain.Users.Events;
using AiCs.Domain.KnowledgeBases.Events;
using AiCs.Domain.Conversations.Events;
using AiCs.Domain.AiConfigurations.Events;
using AiCs.Domain.Prompts.Events;
using AiCs.Api.Authentication;
using AiCs.Api.Authorization;
using AiCs.Api.Configuration;
using AiCs.Api.Controllers;
using AiCs.Api.Realtime;
using AiCs.Api.Serialization;
using AiCs.Application.Authentication;
using AiCs.Application.Conversations;
using AiCs.Infrastructure;
using AiCs.Infrastructure.AiChat;
using AiCs.Infrastructure.Persistence;
using AiCs.Infrastructure.Realtime;
using AiCs.Infrastructure.Security;
using Compendium.Abstractions.EventSourcing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Postgres");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "ConnectionStrings:Postgres must be configured before the API can start.");
}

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
var realtimeRedisOptions = RealtimeRedisOptions.FromConfiguration(builder.Configuration);
builder.Services.AddSingleton(realtimeRedisOptions);
builder.Services.AddSingleton<ConversationWebSocketHub>();
if (realtimeRedisOptions.IsConfigured)
{
    builder.Services.AddSingleton<RedisRealtimeBus>(provider =>
        new RedisRealtimeBus(
            provider.GetRequiredService<ConversationWebSocketHub>(),
            realtimeRedisOptions,
            ConversationRealtimeJsonOptions.Create(),
            provider.GetRequiredService<ILogger<RedisRealtimeBus>>()));
    builder.Services.AddSingleton<IConversationRealtimePublisher>(provider =>
        provider.GetRequiredService<RedisRealtimeBus>());
    builder.Services.AddHostedService(provider => provider.GetRequiredService<RedisRealtimeBus>());
}
else
{
    builder.Services.AddSingleton<IConversationRealtimePublisher>(provider =>
        provider.GetRequiredService<ConversationWebSocketHub>());
}
builder.Services.AddHostedService<AiGenerationBackgroundService>();
builder.Services.AddScoped<ConversationWebSocketEndpoint>();
builder.Services.AddSingleton(provider => new AgentTokenService(
    TimeProvider.System,
    provider.GetRequiredService<EncryptionKeyOptions>().HmacKey));
builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = AgentTokenAuthenticationHandler.SchemeName;
        options.DefaultChallengeScheme = AgentTokenAuthenticationHandler.SchemeName;
    })
    .AddScheme<AuthenticationSchemeOptions, AgentTokenAuthenticationHandler>(
        AgentTokenAuthenticationHandler.SchemeName,
        _ => { });
builder.Services.AddAuthorization();
builder.Services.AddScoped<AdminAccessFilter>();
builder.Services.AddScoped<AgentPermissionSupport>();
builder.Services.AddSingleton(BootstrapAdminOptions.FromConfiguration(builder.Configuration));
builder.Services.AddSingleton<DefaultAdminBootstrapper>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<DefaultAdminBootstrapper>());
builder.Services.AddControllers(options =>
    {
        options.Conventions.Add(new RetrievalHealthControllerConvention(builder.Services));
    })
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        options.JsonSerializerOptions.Converters.Add(new GoTimestampJsonConverter());
    });
var app = builder.Build();
_ = app.Services.GetRequiredService<EncryptionKeyOptions>();
await app.Services.GetRequiredService<DatabaseInitializer>().InitializeAsync();
var projectionWorker = app.Services.GetRequiredService<OrderedProjectionWorker>();
await projectionWorker.RecoverAllStreamsAsync();
var eventStore = app.Services.GetRequiredService<IEventStore>();
var identityVersion = await eventStore.GetVersionAsync(UserAggregate.IdentityStreamId);
if (identityVersion.IsFailure)
{
    throw new InvalidOperationException(
        $"Could not read the identity stream before serving requests: {identityVersion.Error.Message}");
}

var identityBarrier = await app.Services.GetRequiredService<ProjectionBarrier>()
    .WaitAsync(UserAggregate.IdentityStreamId, identityVersion.Value, CancellationToken.None);
if (identityBarrier.IsFailure)
{
    throw new InvalidOperationException(
        $"The identity projection did not catch up before serving requests: {identityBarrier.Error.Message}");
}

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(54),
    KeepAliveTimeout = TimeSpan.FromSeconds(60)
});
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapGet("/ws", (HttpContext context, ConversationWebSocketEndpoint endpoint, CancellationToken cancellationToken) =>
    endpoint.HandleAsync(context, cancellationToken));
app.MapGet("/api/ws", (HttpContext context, ConversationWebSocketEndpoint endpoint, CancellationToken cancellationToken) =>
    endpoint.HandleAsync(context, cancellationToken));
app.Run();

public partial class Program
{
}
