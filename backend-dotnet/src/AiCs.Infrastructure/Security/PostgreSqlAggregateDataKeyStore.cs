using System.Security.Cryptography;
using Compendium.Core.Results;
using Npgsql;

namespace AiCs.Infrastructure.Security;

public sealed class PostgreSqlAggregateDataKeyStore(
    NpgsqlDataSource dataSource,
    EncryptionKeyOptions encryptionKeyOptions) : IAggregateDataKeyStore
{
    private const short KeyVersion = 1;
    private const int DataKeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public async Task<Result<byte[]>> CreateAsync(
        string aggregateType,
        string aggregateId,
        CancellationToken cancellationToken)
    {
        if (!IsValidIdentity(aggregateType, aggregateId))
        {
            return Result.Failure<byte[]>(Error.Validation(
                "aggregate_data_key.invalid_identity",
                "A non-empty aggregate type and ID are required."));
        }

        var dataKey = RandomNumberGenerator.GetBytes(DataKeySize);
        var wrappedKey = new byte[DataKeySize];
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        try
        {
            using (var aes = new AesGcm(encryptionKeyOptions.AesKey.Span, TagSize))
            {
                aes.Encrypt(nonce, dataKey, wrappedKey, tag);
            }

            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO aggregate_data_keys(
                    aggregate_type, aggregate_id, wrapped_key, wrap_nonce, wrap_tag, key_version, created_at)
                VALUES (@aggregateType, @aggregateId, @wrappedKey, @nonce, @tag, @keyVersion, now())
                """,
                connection);
            command.Parameters.AddWithValue("aggregateType", aggregateType);
            command.Parameters.AddWithValue("aggregateId", aggregateId);
            command.Parameters.AddWithValue("wrappedKey", wrappedKey);
            command.Parameters.AddWithValue("nonce", nonce);
            command.Parameters.AddWithValue("tag", tag);
            command.Parameters.AddWithValue("keyVersion", KeyVersion);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return Result.Success(dataKey);
        }
        catch (OperationCanceledException)
        {
            CryptographicOperations.ZeroMemory(dataKey);
            throw;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(dataKey);
            return Result.Failure<byte[]>(Error.Failure(
                "aggregate_data_key.wrap_failed",
                "The aggregate data key could not be wrapped."));
        }
        catch (Exception)
        {
            CryptographicOperations.ZeroMemory(dataKey);
            return Result.Failure<byte[]>(Error.Failure(
                "aggregate_data_key.create_failed",
                "The aggregate data key could not be created."));
        }
    }

    public async Task<Result<byte[]>> GetAsync(
        string aggregateType,
        string aggregateId,
        CancellationToken cancellationToken)
    {
        if (!IsValidIdentity(aggregateType, aggregateId))
        {
            return Result.Failure<byte[]>(Error.Validation(
                "aggregate_data_key.invalid_identity",
                "A non-empty aggregate type and ID are required."));
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                SELECT wrapped_key, wrap_nonce, wrap_tag, key_version
                FROM aggregate_data_keys
                WHERE aggregate_type = @aggregateType AND aggregate_id = @aggregateId
                """,
                connection);
            command.Parameters.AddWithValue("aggregateType", aggregateType);
            command.Parameters.AddWithValue("aggregateId", aggregateId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return MissingKey();
            }

            var wrappedKey = reader.GetFieldValue<byte[]>(0);
            var nonce = reader.GetFieldValue<byte[]>(1);
            var tag = reader.GetFieldValue<byte[]>(2);
            var keyVersion = reader.GetInt16(3);
            if (keyVersion != KeyVersion)
            {
                return Result.Failure<byte[]>(Error.Failure(
                    "aggregate_data_key.unsupported_version",
                    "The aggregate data key version is not supported."));
            }

            if (wrappedKey.Length != DataKeySize
                || nonce.Length != NonceSize
                || tag.Length != TagSize)
            {
                return AuthenticationFailed();
            }

            var dataKey = new byte[DataKeySize];
            try
            {
                using var aes = new AesGcm(encryptionKeyOptions.AesKey.Span, TagSize);
                aes.Decrypt(nonce, wrappedKey, tag, dataKey);
                return Result.Success(dataKey);
            }
            catch (CryptographicException)
            {
                CryptographicOperations.ZeroMemory(dataKey);
                return AuthenticationFailed();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure<byte[]>(Error.Failure(
                "aggregate_data_key.read_failed",
                "The aggregate data key could not be read."));
        }
    }

    public async Task<Result> DestroyAsync(
        string aggregateType,
        string aggregateId,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (!IsValidIdentity(aggregateType, aggregateId))
        {
            return Result.Failure(Error.Validation(
                "aggregate_data_key.invalid_identity",
                "A non-empty aggregate type and ID are required."));
        }

        ArgumentNullException.ThrowIfNull(transaction);
        if (transaction.Connection is not NpgsqlConnection connection)
        {
            return Result.Failure(Error.Failure(
                "aggregate_data_key.destroy_failed",
                "The caller's transaction is not associated with an active PostgreSQL connection."));
        }

        try
        {
            await using var command = new NpgsqlCommand(
                """
                DELETE FROM aggregate_data_keys
                WHERE aggregate_type = @aggregateType AND aggregate_id = @aggregateId
                """,
                connection,
                transaction);
            command.Parameters.AddWithValue("aggregateType", aggregateType);
            command.Parameters.AddWithValue("aggregateId", aggregateId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return Result.Success();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure(Error.Failure(
                "aggregate_data_key.destroy_failed",
                "The aggregate data key could not be destroyed."));
        }
    }

    private static bool IsValidIdentity(string aggregateType, string aggregateId) =>
        !string.IsNullOrWhiteSpace(aggregateType)
        && !string.IsNullOrWhiteSpace(aggregateId);

    private static Result<byte[]> MissingKey() =>
        Result.Failure<byte[]>(Error.Failure(
            "aggregate_data_key.not_found",
            "No data key exists for the specified aggregate."));

    private static Result<byte[]> AuthenticationFailed() =>
        Result.Failure<byte[]>(Error.Failure(
            "aggregate_data_key.authentication_failed",
            "The aggregate data key could not be authenticated."));
}
