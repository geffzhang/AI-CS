using AiCs.Application.Users;

namespace AiCs.Application.Tests;

public sealed class BcryptCompatibilityTests
{
    private const string GoBcryptCostTenPasswordFixture =
        "$2a$10$G1ABe0jXSr.PPfU0xkzzcuI1mrQ4SuucfwBt9jLal3cvctpeJwzQO";

    [Fact]
    public void PasswordHashUsesWorkFactorTen()
    {
        var hashResult = UserCommandService.HashPassword("correct horse battery staple");
        Assert.True(hashResult.IsSuccess, hashResult.Error?.Message);

        Assert.Equal("10", BCrypt.Net.BCrypt.InterrogateHash(hashResult.Value).WorkFactor);
    }

    [Fact]
    public void VerifiesGoGeneratedBcryptFixtureAndRejectsWrongPassword()
    {
        Assert.True(UserCommandService.VerifyPassword(
            "public-bcrypt-fixture",
            GoBcryptCostTenPasswordFixture));
        Assert.False(UserCommandService.VerifyPassword(
            "wrong password",
            GoBcryptCostTenPasswordFixture));
    }

    [Fact]
    public void RejectsPasswordsExceedingTheGoBcryptByteLimit()
    {
        var password = new string('x', 73);

        Assert.True(UserCommandService.HashPassword(password).IsFailure);
        Assert.False(UserCommandService.VerifyPassword(password, GoBcryptCostTenPasswordFixture));
    }
}
