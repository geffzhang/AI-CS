using AiCs.Application.Users;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AiCs.Api.Configuration;

public sealed class DefaultAdminBootstrapper(
    BootstrapAdminOptions options,
    IUserQueries userQueries,
    UserCommandService userCommands,
    ILogger<DefaultAdminBootstrapper> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        InitializeAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(options.Password))
        {
            logger.LogWarning(
                "ADMIN_PASSWORD is not configured; default administrator creation was skipped.");
            return;
        }

        var existing = await userQueries.FindCredentialsByUsernameAsync(
                options.Username,
                cancellationToken)
            .ConfigureAwait(false);
        if (existing.IsSuccess)
        {
            logger.LogInformation(
                "Default administrator {AdminUsername} already exists; credentials were left unchanged.",
                options.Username);
            return;
        }

        if (!string.Equals(existing.Error.Code, "user.not_found", StringComparison.Ordinal))
        {
            logger.LogError(
                "Default administrator lookup failed with code {ErrorCode}.",
                existing.Error.Code);
            throw new InvalidOperationException("Could not verify the default administrator account.");
        }

        var created = await userCommands.CreateUserAsync(
                options.Username,
                options.Password,
                "admin",
                [],
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (created.IsFailure)
        {
            if (string.Equals(created.Error.Code, "user.username_exists", StringComparison.Ordinal))
            {
                var raced = await userQueries.FindCredentialsByUsernameAsync(
                        options.Username,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (raced.IsSuccess)
                {
                    logger.LogInformation(
                        "Default administrator {AdminUsername} was created concurrently.",
                        options.Username);
                    return;
                }
            }

            logger.LogError(
                "Default administrator creation failed with code {ErrorCode}.",
                created.Error.Code);
            throw new InvalidOperationException("Could not create the default administrator account.");
        }

        logger.LogInformation(
            "Created default administrator {AdminUsername}.",
            created.Value.Username);
    }
}
