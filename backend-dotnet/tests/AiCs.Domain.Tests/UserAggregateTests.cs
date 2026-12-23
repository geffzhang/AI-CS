using AiCs.Domain.Users;
using AiCs.Domain.Users.Events;

namespace AiCs.Domain.Tests;

public sealed class UserAggregateTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("", "password-hash", "agent")]
    [InlineData("alice", "", "agent")]
    [InlineData("alice", "password-hash", "owner")]
    public void CreateRequiresUsernamePasswordHashAndValidRole(
        string username,
        string passwordHash,
        string role)
    {
        var result = UserAggregate.Create(
            42,
            username,
            passwordHash,
            role,
            ["chat"],
            "",
            "",
            "",
            true,
            Now,
            Payload);

        Assert.True(result.IsFailure);
    }

    [Fact]
    public void ProfileUpdateChangesOnlyProvidedFields()
    {
        var user = CreateUser();

        var result = user.UpdateProfile(
            nickname: "New nickname",
            email: null,
            receiveAiConversations: null,
            protectedPayload: Payload,
            occurredOn: Now.AddMinutes(1));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("New nickname", user.Nickname);
        Assert.Equal("alice@example.test", user.Email);
        Assert.True(user.ReceiveAiConversations);
    }

    [Fact]
    public void PasswordChangeStoresOnlyTheNewHashInAggregateState()
    {
        var user = CreateUser();

        var result = user.ChangePassword(
            "new-bcrypt-hash",
            Payload,
            Now.AddMinutes(1));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("new-bcrypt-hash", user.PasswordHash);
        Assert.DoesNotContain(
            "new-bcrypt-hash",
            System.Text.Json.JsonSerializer.Serialize(Assert.IsType<UserPasswordChangedEvent>(Assert.Single(result.Value))));
    }

    [Fact]
    public void ErasureEventContainsOnlyTombstoneMetadata()
    {
        var user = CreateUser();

        var result = user.Erase(Now.AddMinutes(1));

        Assert.True(result.IsSuccess, result.Error?.Message);
        var erased = Assert.IsType<UserErasedEvent>(Assert.Single(result.Value));
        Assert.Equal(42, erased.UserId);
        Assert.Equal(2, erased.UserVersion);
        Assert.DoesNotContain("alice", System.Text.Json.JsonSerializer.Serialize(erased));
        Assert.DoesNotContain("alice@example.test", System.Text.Json.JsonSerializer.Serialize(erased));
        Assert.DoesNotContain("password-hash", System.Text.Json.JsonSerializer.Serialize(erased));
    }

    private static UserAggregate CreateUser()
    {
        var result = UserAggregate.Create(
            42,
            "alice",
            "password-hash",
            "agent",
            ["chat"],
            "",
            "Alice",
            "alice@example.test",
            true,
            Now,
            Payload);

        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    private static ProtectedPayload Payload => new(1, "nonce", "ciphertext", "tag");
}
