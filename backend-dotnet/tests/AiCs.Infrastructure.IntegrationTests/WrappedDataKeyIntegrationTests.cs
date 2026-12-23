using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure;
using AiCs.Infrastructure.Persistence;
using AiCs.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class WrappedDataKeyIntegrationTests(PostgreSqlFixture fixture)
{
    private const string RootKey = "0123456789ABCDEFGHIJKLMNOPQRSTUV";

    [Fact]
    public async Task CreatedDataKeyCanBeUnwrappedAndWrappedKeyTamperingFailsAuthentication()
    {
        await using var services = await CreateServicesAsync(fixture.ConnectionString);
        var store = CreateStore(services);
        var aggregateId = $"wrapped-key-{Guid.NewGuid():N}";
        var created = await store.CreateAsync("user", aggregateId, CancellationToken.None);

        Assert.True(created.IsSuccess, created.Error?.Message);
        Assert.Equal(32, created.Value.Length);

        var wrapped = await ReadWrappedKeyAsync(services, aggregateId);
        Assert.NotEqual(created.Value, wrapped.Ciphertext);

        var retrieved = await store.GetAsync("user", aggregateId, CancellationToken.None);
        Assert.True(retrieved.IsSuccess, retrieved.Error?.Message);
        Assert.Equal(created.Value, retrieved.Value);
        CryptographicOperations.ZeroMemory(retrieved.Value);

        foreach (var column in new[] { "wrapped_key", "wrap_nonce", "wrap_tag" })
        {
            var original = column switch
            {
                "wrapped_key" => wrapped.Ciphertext,
                "wrap_nonce" => wrapped.Nonce,
                _ => wrapped.Tag
            };
            var tampered = original.ToArray();
            tampered[0] ^= 0x01;
            await UpdateWrappedKeyColumnAsync(services, aggregateId, column, tampered);

            var failed = await store.GetAsync("user", aggregateId, CancellationToken.None);

            Assert.True(failed.IsFailure);
            Assert.Equal("aggregate_data_key.authentication_failed", failed.Error.Code);
            await UpdateWrappedKeyColumnAsync(services, aggregateId, column, original);
        }

        CryptographicOperations.ZeroMemory(created.Value);
    }

    [Fact]
    public async Task DestroyingAggregateKeyPreventsPayloadDecryptionWithoutDeletingEnvelope()
    {
        await using var services = await CreateServicesAsync(fixture.ConnectionString);
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        var store = CreateStore(services);
        var protector = new AesGcmEventPayloadProtector();
        var aggregateId = $"erase-key-{Guid.NewGuid():N}";
        var created = await store.CreateAsync("user", aggregateId, CancellationToken.None);
        Assert.True(created.IsSuccess, created.Error?.Message);
        var dataKey = created.Value;
        var sameIdDifferentType = await store.CreateAsync(
            "organization",
            aggregateId,
            CancellationToken.None);
        Assert.True(sameIdDifferentType.IsSuccess, sameIdDifferentType.Error?.Message);

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(new ProtectedTestEvent(
            "private-user-username",
            "private-user@example.test",
            "private-nickname",
            "$2b$12$private-bcrypt-hash"));
        var payload = protector.Protect("user", aggregateId, "ProtectedTestEvent", 5, plaintext, dataKey);
        var eventJson = JsonSerializer.Serialize(payload);

        Assert.DoesNotContain("private-user-username", eventJson, StringComparison.Ordinal);
        Assert.DoesNotContain("private-user@example.test", eventJson, StringComparison.Ordinal);
        Assert.DoesNotContain("private-nickname", eventJson, StringComparison.Ordinal);
        Assert.DoesNotContain("$2b$12$private-bcrypt-hash", eventJson, StringComparison.Ordinal);

        var beforeDestroy = protector.Unprotect("user", aggregateId, "ProtectedTestEvent", 5, payload, dataKey);
        Assert.True(beforeDestroy.IsSuccess, beforeDestroy.Error?.Message);
        Assert.Equal(plaintext, beforeDestroy.Value);
        CryptographicOperations.ZeroMemory(beforeDestroy.Value);

        await PersistProtectedEventAsync(services, aggregateId, payload);
        CryptographicOperations.ZeroMemory(plaintext);
        CryptographicOperations.ZeroMemory(dataKey);

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var destroyed = await store.DestroyAsync("user", aggregateId, transaction, CancellationToken.None);
            Assert.True(destroyed.IsSuccess, destroyed.Error?.Message);

            var stillVisibleBeforeCallerCommit = await store.GetAsync(
                "user",
                aggregateId,
                CancellationToken.None);
            Assert.True(stillVisibleBeforeCallerCommit.IsSuccess, stillVisibleBeforeCallerCommit.Error?.Message);
            CryptographicOperations.ZeroMemory(stillVisibleBeforeCallerCommit.Value);
            await transaction.CommitAsync();
        }

        var unavailable = await store.GetAsync("user", aggregateId, CancellationToken.None);
        Assert.True(unavailable.IsFailure);
        Assert.Equal("aggregate_data_key.not_found", unavailable.Error.Code);

        var afterDestroy = protector.Unprotect("user", aggregateId, "ProtectedTestEvent", 5, payload, dataKey);
        Assert.True(afterDestroy.IsFailure);

        var persistedEventJson = await ReadProtectedEventAsync(services, aggregateId);
        Assert.Equal(payload, JsonSerializer.Deserialize<ProtectedPayload>(persistedEventJson));
        using (var envelope = JsonDocument.Parse(persistedEventJson))
        {
            Assert.Equal(
                new[] { "Ciphertext", "Nonce", "Tag", "Version" },
                envelope.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        }

        Assert.Contains(payload.Nonce, persistedEventJson, StringComparison.Ordinal);
        Assert.Contains(payload.Ciphertext, persistedEventJson, StringComparison.Ordinal);
        Assert.Contains(payload.Tag, persistedEventJson, StringComparison.Ordinal);

        var otherAggregateKey = await store.GetAsync("organization", aggregateId, CancellationToken.None);
        Assert.True(otherAggregateKey.IsSuccess, otherAggregateKey.Error?.Message);
        Assert.Equal(sameIdDifferentType.Value, otherAggregateKey.Value);
        CryptographicOperations.ZeroMemory(otherAggregateKey.Value);
        CryptographicOperations.ZeroMemory(sameIdDifferentType.Value);

        await using var retryConnection = await dataSource.OpenConnectionAsync();
        await using var retryTransaction = await retryConnection.BeginTransactionAsync();
        var retry = await store.DestroyAsync("user", aggregateId, retryTransaction, CancellationToken.None);
        Assert.True(retry.IsSuccess, retry.Error?.Message);
        var cleanUpOtherType = await store.DestroyAsync(
            "organization",
            aggregateId,
            retryTransaction,
            CancellationToken.None);
        Assert.True(cleanUpOtherType.IsSuccess, cleanUpOtherType.Error?.Message);
        await retryTransaction.CommitAsync();
    }

    private static PostgreSqlAggregateDataKeyStore CreateStore(ServiceProvider services) =>
        new(
            services.GetRequiredService<NpgsqlDataSource>(),
            EncryptionKeyOptions.Parse(RootKey));

    private static async Task<ServiceProvider> CreateServicesAsync(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAiCsInfrastructure(connectionString, typeof(IntegrationTestEvent));
        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<DatabaseInitializer>().InitializeAsync();

        await using var connection = await provider.GetRequiredService<NpgsqlDataSource>()
            .OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            CREATE TABLE IF NOT EXISTS wrapped_data_key_test_events (
                aggregate_id text PRIMARY KEY,
                event_type text NOT NULL,
                aggregate_version bigint NOT NULL,
                payload_json jsonb NOT NULL
            )
            """,
            connection);
        await command.ExecuteNonQueryAsync();
        return provider;
    }

    private static async Task PersistProtectedEventAsync(
        ServiceProvider services,
        string aggregateId,
        ProtectedPayload payload)
    {
        var json = JsonSerializer.Serialize(payload);
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>()
            .OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO wrapped_data_key_test_events(
                aggregate_id, event_type, aggregate_version, payload_json)
            VALUES (@aggregateId, @eventType, @aggregateVersion, @payloadJson)
            """,
            connection);
        command.Parameters.AddWithValue("aggregateId", aggregateId);
        command.Parameters.AddWithValue("eventType", "ProtectedTestEvent");
        command.Parameters.AddWithValue("aggregateVersion", 5L);
        command.Parameters.AddWithValue("payloadJson", json);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> ReadProtectedEventAsync(ServiceProvider services, string aggregateId)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>()
            .OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT payload_json::text FROM wrapped_data_key_test_events WHERE aggregate_id = @aggregateId",
            connection);
        command.Parameters.AddWithValue("aggregateId", aggregateId);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<WrappedKeySnapshot> ReadWrappedKeyAsync(ServiceProvider services, string aggregateId)
    {
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>()
            .OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT wrapped_key, wrap_nonce, wrap_tag
            FROM aggregate_data_keys
            WHERE aggregate_type = 'user' AND aggregate_id = @aggregateId
            """,
            connection);
        command.Parameters.AddWithValue("aggregateId", aggregateId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new WrappedKeySnapshot(
            reader.GetFieldValue<byte[]>(0),
            reader.GetFieldValue<byte[]>(1),
            reader.GetFieldValue<byte[]>(2));
    }

    private static async Task UpdateWrappedKeyColumnAsync(
        ServiceProvider services,
        string aggregateId,
        string column,
        byte[] value)
    {
        Assert.Contains(column, new[] { "wrapped_key", "wrap_nonce", "wrap_tag" });
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>()
            .OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"UPDATE aggregate_data_keys SET {column} = @value WHERE aggregate_type = 'user' AND aggregate_id = @aggregateId",
            connection);
        command.Parameters.AddWithValue("aggregateId", aggregateId);
        command.Parameters.AddWithValue("value", value);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private sealed record WrappedKeySnapshot(byte[] Ciphertext, byte[] Nonce, byte[] Tag);

    private sealed record ProtectedTestEvent(
        string Username,
        string Email,
        string Nickname,
        string PasswordHash);

    public sealed class IntegrationTestEvent : Compendium.Core.Domain.Events.DomainEventBase
    {
        public IntegrationTestEvent(string aggregateId, long aggregateVersion)
            : base(aggregateId, "integration-test", aggregateVersion)
        {
        }

        [System.Text.Json.Serialization.JsonConstructor]
        public IntegrationTestEvent(
            Guid eventId,
            string aggregateId,
            string aggregateType,
            DateTimeOffset occurredOn,
            long aggregateVersion,
            int eventVersion)
            : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion)
        {
        }
    }
}

public sealed class EventPayloadProtectorTests
{
    [Fact]
    public void PayloadProtectorRejectsTamperingAndChangedAssociatedData()
    {
        var protector = new AesGcmEventPayloadProtector();
        var key = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
        var plaintext = Encoding.UTF8.GetBytes("{\"value\":\"authenticated\"}");
        var payload = protector.Protect("user", "42", "UserUpdated", 9, plaintext, key);

        foreach (var tampered in new[]
        {
            payload with { Ciphertext = ChangeFirstByte(payload.Ciphertext) },
            payload with { Nonce = ChangeFirstByte(payload.Nonce) },
            payload with { Tag = ChangeFirstByte(payload.Tag) },
            payload with { Version = payload.Version + 1 }
        })
        {
            var result = protector.Unprotect("user", "42", "UserUpdated", 9, tampered, key);

            Assert.True(result.IsFailure);
        }

        foreach (var result in new[]
        {
            protector.Unprotect("different", "42", "UserUpdated", 9, payload, key),
            protector.Unprotect("user", "different", "UserUpdated", 9, payload, key),
            protector.Unprotect("user", "42", "DifferentEvent", 9, payload, key),
            protector.Unprotect("user", "42", "UserUpdated", 10, payload, key)
        })
        {
            Assert.True(result.IsFailure);
        }

        CryptographicOperations.ZeroMemory(key);
    }

    private static string ChangeFirstByte(string value)
    {
        var bytes = Convert.FromBase64String(value);
        bytes[0] ^= 0x01;
        return Convert.ToBase64String(bytes);
    }
}
