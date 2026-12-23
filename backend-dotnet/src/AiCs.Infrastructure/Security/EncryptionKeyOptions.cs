using System.Text;

namespace AiCs.Infrastructure.Security;

public sealed class EncryptionKeyOptions
{
    private const string InvalidKeyMessage =
        "ENCRYPTION_KEY must be exactly 64 hexadecimal characters or exactly 32 UTF-8 bytes.";

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private byte[] _aesKey = [];
    private byte[] _hmacKey = [];

    public ReadOnlyMemory<byte> AesKey => _aesKey;

    public ReadOnlyMemory<byte> HmacKey => _hmacKey;

    public EncryptionKeyOptions()
    {
    }

    public static EncryptionKeyOptions Parse(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            throw new ArgumentException(InvalidKeyMessage, nameof(key));
        }

        if (key.Length == 64 && IsHex(key))
        {
            return new EncryptionKeyOptions(
                Convert.FromHexString(key),
                StrictUtf8.GetBytes(key));
        }

        byte[] rawKey;
        try
        {
            rawKey = StrictUtf8.GetBytes(key);
        }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException(InvalidKeyMessage, nameof(key));
        }

        if (rawKey.Length != 32)
        {
            throw new ArgumentException(InvalidKeyMessage, nameof(key));
        }

        return new EncryptionKeyOptions(rawKey.ToArray(), rawKey);
    }

    internal bool IsConfigured => _aesKey.Length == 32 && _hmacKey.Length is 32 or 64;

    internal void InitializeFromEnvironment()
    {
        var parsed = Parse(Environment.GetEnvironmentVariable("ENCRYPTION_KEY"));
        _aesKey = parsed._aesKey;
        _hmacKey = parsed._hmacKey;
    }

    private EncryptionKeyOptions(byte[] aesKey, byte[] hmacKey)
    {
        _aesKey = aesKey;
        _hmacKey = hmacKey;
    }

    private static bool IsHex(string value) =>
        value.All(character =>
            character is >= '0' and <= '9'
                or >= 'a' and <= 'f'
                or >= 'A' and <= 'F');
}
