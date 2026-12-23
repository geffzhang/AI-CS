using AiCs.Application.Users;
using AiCs.Domain.Users;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.Persistence;
using Compendium.Abstractions.EventSourcing;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class UserProjectionRestartTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task UserProjectionAndCredentialsRemainVisibleAfterWorkerRestartAndDuplicateReplay()
    {
        var username = $"restart-{Guid.NewGuid():N}";
        const string password = "integration-password";
        long userId;

        await using (var first = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString))
        {
            var create = await first.Services.GetRequiredService<UserCommandService>()
                .CreateUserAsync(username, password, "agent", ["chat"]);

            Assert.True(create.IsSuccess, create.Error?.Message);
            userId = create.Value.Id;
            await first.StopAsync();
        }

        await using var restarted = await UserIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var query = restarted.Services.GetRequiredService<IUserQueries>();
        var credentials = await query.FindCredentialsByUsernameAsync(username, CancellationToken.None);
        Assert.True(credentials.IsSuccess, credentials.Error?.Message);
        Assert.Equal(userId, credentials.Value.Id);
        Assert.True(BCrypt.Net.BCrypt.Verify(password, credentials.Value.PasswordHash));
        Assert.True((await restarted.Services.GetRequiredService<UserCommandService>()
            .AuthenticateAsync(username, password)).IsSuccess);

        var worker = restarted.Services.GetRequiredService<OrderedProjectionWorker>();
        await worker.ProcessStreamAsync(UserAggregate.IdentityStreamId);

        var visible = await query.GetByIdAsync(userId, CancellationToken.None);
        Assert.True(visible.IsSuccess, visible.Error?.Message);
        Assert.Equal(username, visible.Value.Username);
        Assert.DoesNotContain("PasswordHash", string.Join(',', typeof(UserSummary).GetProperties().Select(property => property.Name)));
    }

    [Fact]
    public async Task AppendedCreationRecoversAfterUnconfirmedResponseWithTwoWorkersAndEncryptedPayload()
    {
        var username = $"recovery-{Guid.NewGuid():N}";
        const string password = "recovery-password";
        long userId;
        await using (var crashed = await UserIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            startWorker: false))
        {
            var eventStore = crashed.Services.GetRequiredService<IEventStore>();
            var previousVersion = await eventStore.GetVersionAsync(UserAggregate.IdentityStreamId);
            Assert.True(previousVersion.IsSuccess, previousVersion.Error?.Message);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var createTask = crashed.Services.GetRequiredService<UserCommandService>()
                .CreateUserAsync(username, password, "agent", ["chat"], cancellationToken: cancellation.Token);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            var appendedVersion = 0L;
            while (DateTime.UtcNow < deadline)
            {
                var version = await eventStore.GetVersionAsync(
                    UserAggregate.IdentityStreamId,
                    cancellation.Token);
                if (version.IsFailure)
                {
                    Assert.Fail(version.Error.Message);
                }

                if (version.Value > previousVersion.Value)
                {
                    appendedVersion = version.Value;
                    break;
                }

                await Task.Delay(25, cancellation.Token);
            }

            Assert.True(appendedVersion > 0, "The identity event was not appended before the deadline.");
            Assert.Equal(previousVersion.Value + 1, appendedVersion);
            cancellation.Cancel();
            var unconfirmed = await createTask;
            Assert.True(unconfirmed.IsFailure);

            var storedEvents = await eventStore.GetEventsInRangeAsync(
                UserAggregate.IdentityStreamId,
                appendedVersion,
                appendedVersion,
                CancellationToken.None);
            Assert.True(storedEvents.IsSuccess, storedEvents.Error?.Message);
            var created = Assert.IsType<UserCreatedEvent>(Assert.Single(storedEvents.Value));
            userId = created.UserId;
            var persistedJson = System.Text.Json.JsonSerializer.Serialize(created);
            Assert.DoesNotContain(username, persistedJson, StringComparison.Ordinal);
            Assert.DoesNotContain(password, persistedJson, StringComparison.Ordinal);
        }

        await using var first = await UserIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            startWorker: false);
        await using var second = await UserIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            startWorker: false);
        var firstWorker = first.Services.GetRequiredService<OrderedProjectionWorker>();
        var secondWorker = second.Services.GetRequiredService<OrderedProjectionWorker>();
        await Task.WhenAll(
            firstWorker.ProcessStreamAsync(UserAggregate.IdentityStreamId),
            secondWorker.ProcessStreamAsync(UserAggregate.IdentityStreamId));

        var credentials = await first.Services.GetRequiredService<IUserQueries>()
            .FindCredentialsByUsernameAsync(username, CancellationToken.None);
        Assert.True(credentials.IsSuccess, credentials.Error?.Message);
        Assert.Equal(userId, credentials.Value.Id);
        Assert.True(BCrypt.Net.BCrypt.Verify(password, credentials.Value.PasswordHash));
        await firstWorker.ProcessStreamAsync(UserAggregate.IdentityStreamId);
        Assert.True((await first.Services.GetRequiredService<UserCommandService>()
            .AuthenticateAsync(username, password)).IsSuccess);
    }
}
