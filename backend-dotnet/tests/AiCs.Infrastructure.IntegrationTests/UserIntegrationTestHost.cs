using AiCs.Domain.Users.Events;
using AiCs.Infrastructure;
using AiCs.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AiCs.Infrastructure.IntegrationTests;

internal sealed class UserIntegrationTestHost : IAsyncDisposable
{
    private const string SyntheticEncryptionKey = "0123456789ABCDEFGHIJKLMNOPQRSTUV";
    private readonly IHost _host;
    private bool _stopped;

    private UserIntegrationTestHost(IHost host, bool started)
    {
        _host = host;
        _stopped = !started;
    }

    public IServiceProvider Services => _host.Services;

    public static async Task<UserIntegrationTestHost> StartAsync(
        string connectionString,
        IProjectionWriteInterceptor? interceptor = null,
        bool startWorker = true,
        CancellationToken cancellationToken = default,
        Action<IServiceCollection>? configureServices = null)
    {
        var previousKey = Environment.GetEnvironmentVariable("ENCRYPTION_KEY");
        Environment.SetEnvironmentVariable("ENCRYPTION_KEY", SyntheticEncryptionKey);
        try
        {
            var builder = Host.CreateApplicationBuilder();
            if (interceptor is not null)
            {
                builder.Services.AddSingleton<IProjectionWriteInterceptor>(interceptor);
            }

            builder.Services.AddAiCsInfrastructure(
                connectionString,
                typeof(UserCreatedEvent),
                typeof(UserProfileUpdatedEvent),
                typeof(UserPasswordChangedEvent),
                typeof(UserErasedEvent));
            configureServices?.Invoke(builder.Services);
            var host = builder.Build();
            await host.Services.GetRequiredService<DatabaseInitializer>()
                .InitializeAsync(cancellationToken);
            _ = host.Services.GetRequiredService<AiCs.Infrastructure.Security.IAggregateDataKeyStore>();
            if (startWorker)
            {
                await host.StartAsync(cancellationToken);
            }

            return new UserIntegrationTestHost(host, startWorker);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ENCRYPTION_KEY", previousKey);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_stopped)
        {
            return;
        }

        await _host.StopAsync(cancellationToken);
        _stopped = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_stopped)
        {
            await StopAsync();
        }

        _host.Dispose();
    }
}
