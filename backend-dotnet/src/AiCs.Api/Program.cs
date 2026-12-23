using AiCs.Domain.Users;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure;
using AiCs.Infrastructure.Persistence;
using Compendium.Abstractions.EventSourcing;
using Microsoft.Extensions.DependencyInjection;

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
    typeof(UserErasedEvent));
builder.Services.AddControllers();
var app = builder.Build();
await app.Services.GetRequiredService<DatabaseInitializer>().InitializeAsync();
var eventStore = app.Services.GetRequiredService<IEventStore>();
var identityVersion = await eventStore.GetVersionAsync(UserAggregate.IdentityStreamId);
if (identityVersion.IsFailure)
{
    throw new InvalidOperationException(
        $"Could not read the identity stream before serving requests: {identityVersion.Error.Message}");
}

var projectionWorker = app.Services.GetRequiredService<OrderedProjectionWorker>();
await projectionWorker.RecoverStreamAsync(UserAggregate.IdentityStreamId);
var identityBarrier = await app.Services.GetRequiredService<ProjectionBarrier>()
    .WaitAsync(UserAggregate.IdentityStreamId, identityVersion.Value, CancellationToken.None);
if (identityBarrier.IsFailure)
{
    throw new InvalidOperationException(
        $"The identity projection did not catch up before serving requests: {identityBarrier.Error.Message}");
}

app.MapControllers();
app.Run();

public partial class Program
{
}
