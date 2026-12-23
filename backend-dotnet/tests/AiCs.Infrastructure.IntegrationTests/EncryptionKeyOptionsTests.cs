using System.Runtime.InteropServices;
using System.Text;
using AiCs.Infrastructure.Security;

namespace AiCs.Infrastructure.IntegrationTests;

public sealed class EncryptionKeyOptionsTests
{
    [Fact]
    public void Parse_DecodesExactly64HexCharactersInto32AesBytes()
    {
        var input = string.Concat(Enumerable.Range(0, 32).Select(value => value.ToString("x2")));

        var options = EncryptionKeyOptions.Parse(input);

        Assert.Equal(Enumerable.Range(0, 32).Select(value => (byte)value), options.AesKey.ToArray());
        Assert.Equal(Encoding.UTF8.GetBytes(input), options.HmacKey.ToArray());
    }

    [Fact]
    public void Parse_AcceptsExactly32NonHexUtf8BytesAndKeepsKeyBuffersDistinct()
    {
        const string input = "0123456789ABCDEFGHIJKLMNOPQRSTUV";
        var expected = Encoding.UTF8.GetBytes(input);

        var options = EncryptionKeyOptions.Parse(input);

        Assert.Equal(expected, options.AesKey.ToArray());
        Assert.Equal(expected, options.HmacKey.ToArray());
        Assert.True(MemoryMarshal.TryGetArray(options.AesKey, out var aesKey));
        Assert.True(MemoryMarshal.TryGetArray(options.HmacKey, out var hmacKey));
        Assert.NotSame(aesKey.Array, hmacKey.Array);
    }

    [Fact]
    public void Parse_UsesUtf8ByteCountRatherThanCharacterCount()
    {
        var input = string.Concat(Enumerable.Repeat("é", 16));
        var expected = Encoding.UTF8.GetBytes(input);

        var options = EncryptionKeyOptions.Parse(input);

        Assert.Equal(32, expected.Length);
        Assert.Equal(expected, options.AesKey.ToArray());
        Assert.Equal(expected, options.HmacKey.ToArray());
    }

    [Theory]
    [MemberData(nameof(InvalidKeys))]
    public void Parse_RejectsMissingOrMalformedKeys(string? input)
    {
        var exception = Assert.Throws<ArgumentException>(() => EncryptionKeyOptions.Parse(input));

        if (!string.IsNullOrEmpty(input))
        {
            Assert.DoesNotContain(input, exception.Message, StringComparison.Ordinal);
        }
    }

    public static IEnumerable<object?[]> InvalidKeys()
    {
        yield return [null];
        yield return [string.Empty];
        yield return [new string('a', 31)];
        yield return [new string('a', 33)];
        yield return [$"g{new string('0', 63)}"];
    }
}
