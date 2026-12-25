using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AiCs.Application.Authentication;

public sealed record AgentToken(string Token, long ExpiresAt);

public sealed class AgentTokenService
{
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(24);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly TimeProvider _timeProvider;
    private readonly byte[] _hmacKey;

    public AgentTokenService(TimeProvider timeProvider, ReadOnlyMemory<byte> hmacKey)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (hmacKey.IsEmpty)
        {
            throw new ArgumentException("HMAC key cannot be empty.", nameof(hmacKey));
        }

        _timeProvider = timeProvider;
        _hmacKey = hmacKey.ToArray();
    }

    public AgentToken Generate(long userId, TimeSpan? lifetime = null)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId), "User ID must be positive.");
        }

        var effectiveLifetime = lifetime is null || lifetime <= TimeSpan.Zero
            ? DefaultLifetime
            : lifetime.Value;
        var expiresAt = _timeProvider.GetUtcNow().Add(effectiveLifetime).ToUnixTimeSeconds();
        var payload = $"{userId.ToString(CultureInfo.InvariantCulture)}:{expiresAt.ToString(CultureInfo.InvariantCulture)}";
        var encodedPayload = Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
        var signature = HMACSHA256.HashData(_hmacKey, Encoding.UTF8.GetBytes(encodedPayload));

        return new AgentToken($"{encodedPayload}.{Base64UrlEncode(signature)}", expiresAt);
    }

    public bool TryValidate(string token, out long userId)
    {
        userId = 0;
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var separator = token.IndexOf('.');
        if (separator <= 0 || separator != token.LastIndexOf('.') || separator == token.Length - 1)
        {
            return false;
        }

        var encodedPayload = token.AsSpan(0, separator);
        var encodedSignature = token.AsSpan(separator + 1);
        if (!TryBase64UrlDecodeCanonical(encodedSignature, out var suppliedSignature))
        {
            return false;
        }

        var expectedSignature = HMACSHA256.HashData(_hmacKey, Encoding.UTF8.GetBytes(encodedPayload.ToString()));
        if (!CryptographicOperations.FixedTimeEquals(expectedSignature, suppliedSignature))
        {
            return false;
        }

        if (!TryBase64UrlDecodeCanonical(encodedPayload, out var payloadBytes))
        {
            return false;
        }

        string payload;
        try
        {
            payload = StrictUtf8.GetString(payloadBytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        var payloadSeparator = payload.IndexOf(':');
        if (payloadSeparator <= 0 || payloadSeparator != payload.LastIndexOf(':'))
        {
            return false;
        }

        if (!long.TryParse(
                payload.AsSpan(0, payloadSeparator),
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var parsedUserId)
            || parsedUserId <= 0
            || !long.TryParse(
                payload.AsSpan(payloadSeparator + 1),
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var expiresAt)
            || _timeProvider.GetUtcNow().ToUnixTimeSeconds() > expiresAt)
        {
            return false;
        }

        userId = parsedUserId;
        return true;
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryBase64UrlDecodeCanonical(ReadOnlySpan<char> encoded, out byte[] decoded)
    {
        decoded = [];
        if (encoded.IsEmpty || encoded.Length % 4 == 1)
        {
            return false;
        }

        foreach (var character in encoded)
        {
            if (character is not (>= 'A' and <= 'Z')
                and not (>= 'a' and <= 'z')
                and not (>= '0' and <= '9')
                and not '-'
                and not '_')
            {
                return false;
            }
        }

        var base64 = encoded.ToString().Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + ((4 - base64.Length % 4) % 4), '=');
        try
        {
            decoded = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!string.Equals(Base64UrlEncode(decoded), encoded.ToString(), StringComparison.Ordinal))
        {
            decoded = [];
            return false;
        }

        return true;
    }
}
