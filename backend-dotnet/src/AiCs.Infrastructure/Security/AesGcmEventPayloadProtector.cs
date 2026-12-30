using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AiCs.Domain.Users.Events;
using Compendium.Core.Results;

namespace AiCs.Infrastructure.Security;

public sealed class AesGcmEventPayloadProtector : IEventPayloadProtector
{
    private const int CurrentVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int DataKeySize = 32;

    public ProtectedPayload Protect(
        string aggregateType,
        string aggregateId,
        string eventType,
        long aggregateVersion,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> dataKey)
    {
        ValidateContext(aggregateType, aggregateId, eventType);
        if (dataKey.Length != DataKeySize)
        {
            throw new ArgumentException("A 256-bit data key is required.", nameof(dataKey));
        }

        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(dataKey, TagSize))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag, CreateAssociatedData(
                aggregateType,
                aggregateId,
                eventType,
                aggregateVersion));
        }

        return new ProtectedPayload(
            CurrentVersion,
            Convert.ToBase64String(nonce),
            Convert.ToBase64String(ciphertext),
            Convert.ToBase64String(tag));
    }

    public ProtectedPayload Protect(
        string aggregateType,
        string aggregateId,
        string eventType,
        long aggregateVersion,
        Guid eventId,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> dataKey)
    {
        ValidateContext(aggregateType, aggregateId, eventType);
        if (eventId == Guid.Empty)
        {
            throw new ArgumentException("A non-empty event ID is required.", nameof(eventId));
        }

        if (dataKey.Length != DataKeySize)
        {
            throw new ArgumentException("A 256-bit data key is required.", nameof(dataKey));
        }

        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(dataKey, TagSize))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag, CreateAssociatedData(
                aggregateType,
                aggregateId,
                eventType,
                aggregateVersion,
                eventId));
        }

        return new ProtectedPayload(
            CurrentVersion,
            Convert.ToBase64String(nonce),
            Convert.ToBase64String(ciphertext),
            Convert.ToBase64String(tag));
    }

    public Result<byte[]> Unprotect(
        string aggregateType,
        string aggregateId,
        string eventType,
        long aggregateVersion,
        ProtectedPayload payload,
        ReadOnlySpan<byte> dataKey)
    {
        if (string.IsNullOrWhiteSpace(aggregateType)
            || string.IsNullOrWhiteSpace(aggregateId)
            || string.IsNullOrWhiteSpace(eventType))
        {
            return Result.Failure<byte[]>(Error.Validation(
                "event_payload.invalid_context",
                "A non-empty aggregate type, aggregate ID, and event type are required."));
        }

        if (payload is null)
        {
            return Result.Failure<byte[]>(Error.Validation(
                "event_payload.invalid_envelope",
                "A protected payload is required."));
        }

        return UnprotectWithAssociatedData(
            payload,
            dataKey,
            CreateAssociatedData(aggregateType, aggregateId, eventType, aggregateVersion));
    }

    public Result<byte[]> Unprotect(
        string aggregateType,
        string aggregateId,
        string eventType,
        long aggregateVersion,
        Guid eventId,
        ProtectedPayload payload,
        ReadOnlySpan<byte> dataKey)
    {
        if (string.IsNullOrWhiteSpace(aggregateType)
            || string.IsNullOrWhiteSpace(aggregateId)
            || string.IsNullOrWhiteSpace(eventType)
            || eventId == Guid.Empty)
        {
            return Result.Failure<byte[]>(Error.Validation(
                "event_payload.invalid_context",
                "A non-empty aggregate type, aggregate ID, event type, and event ID are required."));
        }

        if (payload is null)
        {
            return Result.Failure<byte[]>(Error.Validation(
                "event_payload.invalid_envelope",
                "A protected payload is required."));
        }

        return UnprotectWithAssociatedData(
            payload,
            dataKey,
            CreateAssociatedData(aggregateType, aggregateId, eventType, aggregateVersion, eventId));
    }

    private static Result<byte[]> UnprotectWithAssociatedData(
        ProtectedPayload payload,
        ReadOnlySpan<byte> dataKey,
        ReadOnlySpan<byte> associatedData)
    {
        if (payload.Version != CurrentVersion)
        {
            return Result.Failure<byte[]>(Error.Failure(
                "event_payload.unsupported_version",
                "The protected payload version is not supported."));
        }

        if (dataKey.Length != DataKeySize)
        {
            return Result.Failure<byte[]>(Error.Validation(
                "event_payload.invalid_data_key",
                "A 256-bit data key is required."));
        }

        byte[] nonce;
        byte[] ciphertext;
        byte[] tag;
        try
        {
            nonce = Convert.FromBase64String(payload.Nonce);
            ciphertext = Convert.FromBase64String(payload.Ciphertext);
            tag = Convert.FromBase64String(payload.Tag);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return InvalidEnvelope();
        }

        if (nonce.Length != NonceSize || tag.Length != TagSize)
        {
            return InvalidEnvelope();
        }

        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(dataKey, TagSize);
            aes.Decrypt(
                nonce,
                ciphertext,
                tag,
                plaintext,
                associatedData);
            return Result.Success(plaintext);
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            return Result.Failure<byte[]>(Error.Failure(
                "event_payload.authentication_failed",
                "The protected payload could not be authenticated."));
        }
    }

    private static byte[] CreateAssociatedData(
        string aggregateType,
        string aggregateId,
        string eventType,
        long aggregateVersion) =>
        Encoding.UTF8.GetBytes(string.Concat(
            aggregateType,
            ":",
            aggregateId,
            ":",
            eventType,
            ":",
            aggregateVersion.ToString(CultureInfo.InvariantCulture)));

    private static byte[] CreateAssociatedData(
        string aggregateType,
        string aggregateId,
        string eventType,
        long aggregateVersion,
        Guid eventId) =>
        Encoding.UTF8.GetBytes(string.Concat(
            aggregateType,
            ":",
            aggregateId,
            ":",
            eventType,
            ":",
            aggregateVersion.ToString(CultureInfo.InvariantCulture),
            ":",
            eventId.ToString("N")));

    private static void ValidateContext(string aggregateType, string aggregateId, string eventType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
    }

    private static Result<byte[]> InvalidEnvelope() =>
        Result.Failure<byte[]>(Error.Failure(
            "event_payload.invalid_envelope",
            "The protected payload envelope is invalid."));
}
