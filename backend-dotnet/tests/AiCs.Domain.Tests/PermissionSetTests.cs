using AiCs.Domain.Users;

namespace AiCs.Domain.Tests;

public sealed class PermissionSetTests
{
    private static readonly string[] AllPermissions =
    [
        "analytics",
        "chat",
        "faqs",
        "kb_test",
        "knowledge",
        "logs",
        "prompts",
        "settings",
        "users"
    ];

    [Fact]
    public void CreateTrimsDeduplicatesAndSortsPermissionKeysOrdinally()
    {
        var result = PermissionSet.Create([" logs ", "chat", "logs", "analytics"]);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(["analytics", "chat", "logs"], result.Value.Values);
    }

    [Fact]
    public void CreateRejectsUnknownPermissionKeys()
    {
        var result = PermissionSet.Create(["chat", "billing"]);

        Assert.True(result.IsFailure);
    }

    [Fact]
    public void AdministratorPermissionsContainEveryAllowedKey()
    {
        var result = PermissionSet.ForRole("admin", []);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(AllPermissions, result.Value.Values);
    }

    [Fact]
    public void ForRoleRejectsUnknownAdministratorPermissionKeys()
    {
        var result = PermissionSet.ForRole("admin", ["chat", "billing"]);

        Assert.True(result.IsFailure);
    }

    [Fact]
    public void ForRoleValidatesAdministratorInputsAndReturnsAllPermissions()
    {
        var result = PermissionSet.ForRole("admin", [" chat ", "logs", "chat"]);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(AllPermissions, result.Value.Values);
    }

    [Theory]
    [MemberData(nameof(InvalidLegacyPermissions))]
    public void InvalidOrEmptyLegacyAgentPermissionsDefaultToChat(string[]? permissions)
    {
        var result = PermissionSet.ForLegacyAgent(permissions);

        Assert.Equal(["chat"], result.Values);
    }

    public static TheoryData<string[]?> InvalidLegacyPermissions =>
    [
        null,
        [],
        ["not-a-permission"]
    ];
}
