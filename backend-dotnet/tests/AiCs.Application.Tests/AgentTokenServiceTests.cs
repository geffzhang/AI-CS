using System.Security.Cryptography;
using System.Text;
using AiCs.Application.Authentication;

namespace AiCs.Application.Tests;

public sealed class AgentTokenServiceTests
{
    private const string Secret =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string GoTokenFixture =
        "NDI6NDEwMjQ0NDgwMA.WlgAJT5MJt-T09AGa24cehMLydSgehOBbMNOTYKNPGE";
    private const long FixedNow = 4_102_358_400;

    [Fact]
    public void GenerateMatchesGoCompatibilityFixture()
    {
        var service = CreateService(FixedNow);

        var result = service.Generate(42);

        Assert.Equal(new AgentToken(GoTokenFixture, 4_102_444_800), result);
    }

    [Fact]
    public void TryValidateAcceptsGoCompatibilityFixture()
    {
        var service = CreateService(FixedNow);

        var isValid = service.TryValidate(GoTokenFixture, out var userId);

        Assert.True(isValid);
        Assert.Equal(42, userId);
    }

    [Fact]
    public void TryValidateAcceptsTokenAtExactExpirySecond()
    {
        var service = CreateService(4_102_444_800);

        Assert.True(service.TryValidate(GoTokenFixture, out var userId));
        Assert.Equal(42, userId);
    }

    [Fact]
    public void TryValidateRejectsTokenAfterExpirySecond()
    {
        var service = CreateService(4_102_444_801);

        Assert.False(service.TryValidate(GoTokenFixture, out var userId));
        Assert.Equal(0, userId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData(".signature")]
    [InlineData("payload.")]
    [InlineData("payload.signature.more")]
    [InlineData("%%%..%%%")]
    public void TryValidateRejectsMalformedToken(string token)
    {
        Assert.False(CreateService(FixedNow).TryValidate(token, out _));
    }

    [Fact]
    public void TryValidateRejectsModifiedPayloadAndSignature()
    {
        var service = CreateService(FixedNow);
        var separator = GoTokenFixture.IndexOf('.');
        var modifiedPayload = (GoTokenFixture[0] == 'A' ? "B" : "A")
            + GoTokenFixture[1..];
        var modifiedSignature = GoTokenFixture[..(separator + 1)]
            + (GoTokenFixture[separator + 1] == 'A' ? "B" : "A")
            + GoTokenFixture[(separator + 2)..];

        Assert.False(service.TryValidate(modifiedPayload, out _));
        Assert.False(service.TryValidate(modifiedSignature, out _));
    }

    [Fact]
    public void TryValidateRejectsPaddedNonCanonicalBase64Url()
    {
        var separator = GoTokenFixture.IndexOf('.');
        var paddedPayload = GoTokenFixture[..separator] + "=" + GoTokenFixture[separator..];
        var paddedSignature = GoTokenFixture + "=";
        var service = CreateService(FixedNow);

        Assert.False(service.TryValidate(paddedPayload, out _));
        Assert.False(service.TryValidate(paddedSignature, out _));
    }

    [Fact]
    public void TryValidateRejectsInvalidIdsAndExpiriesEvenWithValidSignatures()
    {
        var service = CreateService(FixedNow);
        var invalidPayloads = new[]
        {
            "0:4102444800",
            "not-a-number:4102444800",
            "9223372036854775808:4102444800",
            "42:not-an-expiry",
            "42:9223372036854775808",
            "42:4102444800:extra"
        };

        foreach (var payload in invalidPayloads)
        {
            Assert.False(service.TryValidate(Sign(payload), out _), payload);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void GenerateUsesTwentyFourHourFallbackForNonPositiveLifetime(long? lifetimeSeconds)
    {
        var service = CreateService(FixedNow);

        var result = service.Generate(
            42,
            lifetimeSeconds is null ? null : TimeSpan.FromSeconds(lifetimeSeconds.Value));

        Assert.Equal(FixedNow + (long)TimeSpan.FromHours(24).TotalSeconds, result.ExpiresAt);
        Assert.True(service.TryValidate(result.Token, out var userId));
        Assert.Equal(42, userId);
    }

    private static AgentTokenService CreateService(long unixTimeSeconds) =>
        new(new FixedTimeProvider(DateTimeOffset.FromUnixTimeSeconds(unixTimeSeconds)), Encoding.UTF8.GetBytes(Secret));

    private static string Sign(string payload)
    {
        var encodedPayload = Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(encodedPayload));
        return $"{encodedPayload}.{Base64UrlEncode(signature)}";
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
