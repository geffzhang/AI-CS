using AiCs.Application.Users;
using AiCs.Domain.Users;
using AiCs.Domain.Users.Events;
using Compendium.Core.Results;

namespace AiCs.Application.Tests;

public sealed class UserCommandServiceTests
{
    [Fact]
    public async Task UnknownUserAndWrongPasswordReturnTheSameInvalidCredentialError()
    {
        var unknownQuery = new FakeUserQueries(Result.Failure<UserCredential>(
            Error.Failure("user.not_found", "not found")));
        var knownQuery = new FakeUserQueries(Result.Success(new UserCredential(
            42,
            "alice",
            "agent",
            BCrypt.Net.BCrypt.HashPassword("correct-password", workFactor: 10),
            ["chat"])));
        var unknownService = new UserCommandService(null!, unknownQuery, null!, null!);
        var knownService = new UserCommandService(null!, knownQuery, null!, null!);

        var unknown = await unknownService.AuthenticateAsync("missing", "wrong");
        var wrongPassword = await knownService.AuthenticateAsync("alice", "wrong");

        Assert.True(unknown.IsFailure);
        Assert.True(wrongPassword.IsFailure);
        Assert.Equal(unknown.Error.Code, wrongPassword.Error.Code);
        Assert.Equal(unknown.Error.Message, wrongPassword.Error.Message);
    }

    [Fact]
    public void UserSummaryDoesNotExposePasswordHash()
    {
        Assert.DoesNotContain(
            typeof(UserSummary).GetProperties(),
            property => string.Equals(property.Name, "PasswordHash", StringComparison.Ordinal));
        Assert.Contains(
            typeof(UserCredential).GetProperties(),
            property => string.Equals(property.Name, "PasswordHash", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AdminPermissionsOnlyPatchRejectsUnknownPermissionWithoutAppending()
    {
        var (service, repository) = CreateUpdateService("admin");

        var result = await service.UpdateUserAsync(
            7,
            new UserUpdateRequest(Permissions: ["billing"]));

        Assert.True(result.IsFailure);
        Assert.Equal("user.permissions.invalid", result.Error.Code);
        Assert.Equal(0, repository.AppendCount);
    }

    [Fact]
    public async Task RoleChangeToAdminRejectsUnknownPermissionWithoutAppending()
    {
        var (service, repository) = CreateUpdateService("agent");

        var result = await service.UpdateUserAsync(
            7,
            new UserUpdateRequest(Role: "admin", Permissions: ["billing"]));

        Assert.True(result.IsFailure);
        Assert.Equal("user.permissions.invalid", result.Error.Code);
        Assert.Equal(0, repository.AppendCount);
    }

    private static (UserCommandService Service, FakeUserEventRepository Repository) CreateUpdateService(string role)
    {
        var now = DateTimeOffset.UtcNow;
        var aggregate = UserAggregate.Restore(
            7,
            "user",
            "password-hash",
            role,
            role == "admin" ? [] : ["chat"],
            string.Empty,
            string.Empty,
            string.Empty,
            true,
            now,
            now,
            1,
            1,
            false);
        Assert.True(aggregate.IsSuccess, aggregate.Error?.Message);

        var repository = new FakeUserEventRepository(aggregate.Value, role);
        return (new UserCommandService(repository, null!, null!, null!), repository);
    }

    private sealed class FakeUserQueries(Result<UserCredential> credentials) : IUserQueries
    {
        public Task<Result<IReadOnlyList<UserSummary>>> ListAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<UserSummary>> GetByIdAsync(long id, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<AgentProfile>> GetProfileAsync(long id, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<UserCredential>> FindCredentialsByUsernameAsync(
            string username,
            CancellationToken cancellationToken) => Task.FromResult(credentials);

        public Task<Result<AuthenticatedUser>> FindAuthenticatedUserByIdAsync(
            long id,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeUserEventRepository(UserAggregate aggregate, string role) : IUserEventRepository
    {
        public int AppendCount { get; private set; }

        public Task<Result<UserAggregate>> LoadAsync(long id, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(aggregate));

        public Task<Result> AppendAsync(
            UserAggregate updatedAggregate,
            long expectedVersion,
            CancellationToken cancellationToken)
        {
            AppendCount++;
            return Task.FromResult(Result.Success());
        }

        public Task<Result<IdentityWriteSnapshot>> ReadWriteSnapshotAsync(
            string? username,
            long? userId,
            long? callerId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(new IdentityWriteSnapshot(
                aggregate.StreamVersion,
                aggregate.StreamVersion,
                false,
                aggregate.UserVersion,
                role,
                null)));

        public Task<Result<ProtectedPayload>> CreateProtectedPayloadAsync(
            long userId,
            string eventType,
            long userVersion,
            ReadOnlyMemory<byte> plaintext,
            CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(new ProtectedPayload(1, "nonce", "ciphertext", "tag")));

        public Task<Result<ProtectedPayload>> ProtectPayloadAsync(
            long userId,
            string eventType,
            long userVersion,
            ReadOnlyMemory<byte> plaintext,
            CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(new ProtectedPayload(1, "nonce", "ciphertext", "tag")));

        public Task<Result> CleanupUncommittedDataKeyAsync(
            long userId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success());

        public Task<Result> WaitForProjectionAsync(
            long streamVersion,
            CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success());
    }
}
