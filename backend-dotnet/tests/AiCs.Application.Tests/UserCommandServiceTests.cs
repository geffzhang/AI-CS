using AiCs.Application.Users;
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
}
