using AiCs.Domain.Conversations;
using AiCs.Domain.Conversations.Events;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.Security;
using Compendium.Core.Domain.Events;
using Npgsql;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AiCs.Infrastructure.Persistence;

public sealed class ConversationProjectionApplier(
    IAggregateDataKeyStore keys, IEventPayloadProtector protector) : IRebuildableOrderedProjection
{
    public string Name => "conversations";

    public bool HandlesStream(string streamId) =>
        streamId.StartsWith("conversation:", StringComparison.Ordinal)
        && long.TryParse(streamId.AsSpan("conversation:".Length), NumberStyles.None,
            CultureInfo.InvariantCulture, out var id)
        && id > 0 && streamId == ConversationAggregate.StreamId(id);

    public bool RequiresTombstoneAwareRebuild(IReadOnlyList<IDomainEvent> events) => false;

    public void CompleteRebuild() { }

    public async Task ResetAsync(IReadOnlyList<IDomainEvent> events, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (events.Count == 0)
        {
            return;
        }

        var first = Validate(events[0]);
        if (first is not ConversationCreatedEvent || events.Any(e => Validate(e).ConversationId != first.ConversationId))
        {
            throw new InvalidOperationException("Invalid conversation history for rebuild.");
        }

        await using var command = new NpgsqlCommand("DELETE FROM conversations WHERE id=$1", connection, transaction);
        command.Parameters.AddWithValue(first.ConversationId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private ConversationDomainEvent Validate(IDomainEvent value)
    {
        if (value is not ConversationDomainEvent e || !HandlesStream(e.AggregateId)
            || e.AggregateId != ConversationAggregate.StreamId(e.ConversationId)
            || e.AggregateType != ConversationAggregate.AggregateType || e.EventVersion != 1)
        {
            throw new InvalidOperationException("Invalid conversation stream or event.");
        }

        return e;
    }

    public async Task ApplyAsync(IDomainEvent domainEvent, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var e = Validate(domainEvent);
        await using var command = new NpgsqlCommand { Connection = connection, Transaction = transaction };
        var p = command.Parameters;
        p.AddWithValue("id", e.ConversationId);
        p.AddWithValue("version", e.AggregateVersion);
        p.AddWithValue("time", e.OccurredOn);
        switch (e)
        {
            case ConversationCreatedEvent created:
                var initial = await DecodeAsync<ConversationCreatedPayload>(e, ConversationCreatedEvent.EventName,
                    created.ProtectedPayload, cancellationToken);
                if (initial.AiConfigId != created.AiConfigId)
                {
                    throw new InvalidOperationException("Conversation AI configuration selection is inconsistent.");
                }

                command.CommandText = """
                    INSERT INTO conversations(id,visitor_id,created_at,updated_at,last_seen_at,chat_mode,token_hash,
                        website,referrer,browser,os,language,ip_address,location,ai_config_id,aggregate_version)
                    VALUES (@id,@visitor,@time,@time,@time,@mode,@hash,@website,@referrer,@browser,@os,
                        @language,@ip,@location,@config,@version)
                    """;
                p.AddWithValue("visitor", initial.VisitorId);
                p.AddWithValue("mode", created.ChatMode);
                p.AddWithValue("hash", string.IsNullOrEmpty(initial.AccessToken) ? "" :
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(initial.AccessToken))));
                p.AddWithValue("config", (object?)initial.AiConfigId ?? DBNull.Value);
                AddMetadata(p, initial.Website, initial.Referrer, initial.Browser, initial.OperatingSystem,
                    initial.Language, initial.IpAddress, initial.Location);
                break;
            case ConversationMetadataUpdatedEvent metadata:
                var info = await DecodeAsync<ConversationMetadataUpdatedPayload>(e, ConversationMetadataUpdatedEvent.EventName,
                    metadata.ProtectedPayload, cancellationToken);
                command.CommandText = """
                    UPDATE conversations SET
                        website=CASE WHEN 'website'=ANY(@fields) THEN @website ELSE website END,
                        referrer=CASE WHEN 'referrer'=ANY(@fields) THEN @referrer ELSE referrer END,
                        browser=CASE WHEN 'browser'=ANY(@fields) THEN @browser ELSE browser END,
                        os=CASE WHEN 'operating_system'=ANY(@fields) THEN @os ELSE os END,
                        language=CASE WHEN 'language'=ANY(@fields) THEN @language ELSE language END,
                        ip_address=CASE WHEN 'ip_address'=ANY(@fields) THEN @ip ELSE ip_address END,
                        location=CASE WHEN 'location'=ANY(@fields) THEN @location ELSE location END,
                        last_seen_at=@time, updated_at=@time, aggregate_version=@version WHERE id=@id
                    """;
                p.AddWithValue("fields", metadata.UpdatedFields.ToArray());
                AddMetadata(p, info.Website, info.Referrer, info.Browser, info.OperatingSystem,
                    info.Language, info.IpAddress, info.Location);
                break;
            case ConversationModeChangedEvent modeChanged:
                command.CommandText = """
                    UPDATE conversations SET chat_mode=@mode,ai_config_id=@config,
                        updated_at=@time,aggregate_version=@version WHERE id=@id
                    """;
                p.AddWithValue("mode", modeChanged.ChatMode);
                p.AddWithValue("config", (object?)modeChanged.AiConfigId ?? DBNull.Value);
                break;
            case ConversationContactUpdatedEvent contact:
                var details = await DecodeAsync<ConversationContactUpdatedPayload>(e, ConversationContactUpdatedEvent.EventName,
                    contact.ProtectedPayload, cancellationToken);
                command.CommandText = """
                    UPDATE conversations SET
                        email=CASE WHEN 'email'=ANY(@fields) THEN @email ELSE email END,
                        phone=CASE WHEN 'phone'=ANY(@fields) THEN @phone ELSE phone END,
                        notes=CASE WHEN 'notes'=ANY(@fields) THEN @notes ELSE notes END,
                        updated_at=@time, aggregate_version=@version WHERE id=@id
                    """;
                p.AddWithValue("fields", contact.UpdatedFields.ToArray());
                p.AddWithValue("email", details.Email ?? "");
                p.AddWithValue("phone", details.Phone ?? "");
                p.AddWithValue("notes", details.Notes ?? "");
                break;
            case ConversationClosedEvent:
                command.CommandText = """
                    UPDATE conversations SET status='closed',updated_at=@time,aggregate_version=@version WHERE id=@id
                    """;
                break;
            case ConversationMessageCreatedEvent message:
                var body = await DecodeAsync<MessageCreatedPayload>(e, ConversationMessageCreatedEvent.EventName,
                    message.ProtectedPayload, cancellationToken);
                if (body.MessageId <= 0)
                {
                    throw new InvalidOperationException("Missing public message ID in conversation event.");
                }

                if (body.ReplyToMessageId is <= 0
                    || message.IsAiReply != (body.ReplyToMessageId is > 0)
                    || message.IsAiReply
                        && (message.SenderId != 0
                            || !message.SenderIsAgent
                            || message.MessageType != ConversationAggregate.UserMessageType))
                {
                    throw new InvalidOperationException("AI reply event metadata is inconsistent.");
                }

                command.CommandText = """
                    WITH inserted AS (
                        INSERT INTO messages(id,conversation_id,sender_id,sender_is_agent,content,message_type,
                            chat_mode,is_read,read_at,created_at,file_url,file_type,file_name,file_size,mime_type,
                            sources_used,is_ai_generation_failed,reply_to_message_id,aggregate_version)
                        SELECT @mid,id,@sender,@agent,@content,@type,
                            CASE WHEN @isAiReply THEN 'ai' ELSE chat_mode END,@system,
                            CASE WHEN @system THEN @time END,@time,@url,@fileType,@fileName,@size,@mime,
                            @sources,@failed,@reply,@version
                        FROM conversations WHERE id=@id RETURNING conversation_id
                    ), queued AS (
                        INSERT INTO ai_generation_jobs(source_message_id,conversation_id,ai_configuration_id,
                            status,attempt_count,created_at,updated_at)
                        SELECT @mid,c.id,c.ai_config_id,'pending',0,@time,@time
                        FROM inserted i JOIN conversations c ON c.id=i.conversation_id
                        WHERE c.chat_mode='ai' AND c.ai_config_id IS NOT NULL
                            AND NOT @agent AND @type='user_message'
                    ), completed AS (
                        UPDATE ai_generation_jobs job
                        SET status='completed',lease_expires_at=NULL,updated_at=@time
                        FROM inserted i
                        WHERE @isAiReply AND job.source_message_id=@reply
                            AND job.conversation_id=i.conversation_id
                        RETURNING job.source_message_id
                    )
                    UPDATE conversations SET
                        status='open', updated_at=@time, aggregate_version=@version,
                        last_seen_at=CASE WHEN @agent THEN last_seen_at ELSE @time END,
                        agent_id=CASE WHEN @agent AND NOT @isAiReply AND agent_id=0 THEN @sender ELSE agent_id END,
                        agent_participated=agent_participated OR (@agent AND NOT @isAiReply),
                        unread_count=unread_count + CASE WHEN @agent OR @system THEN 0 ELSE 1 END
                    FROM inserted
                    WHERE id=inserted.conversation_id AND (NOT @isAiReply OR EXISTS (SELECT 1 FROM completed))
                    """;
                p.AddWithValue("mid", body.MessageId);
                p.AddWithValue("sender", message.SenderId);
                p.AddWithValue("agent", message.SenderIsAgent);
                p.AddWithValue("type", message.MessageType);
                p.AddWithValue("isAiReply", message.IsAiReply);
                p.AddWithValue("system", message.MessageType == ConversationAggregate.SystemMessageType);
                p.AddWithValue("content", body.Content);
                p.AddWithValue("url", (object?)body.FileUrl ?? DBNull.Value);
                p.AddWithValue("fileType", (object?)body.FileType ?? DBNull.Value);
                p.AddWithValue("fileName", (object?)body.FileName ?? DBNull.Value);
                p.AddWithValue("size", (object?)body.FileSize ?? DBNull.Value);
                p.AddWithValue("mime", (object?)body.MimeType ?? DBNull.Value);
                p.AddWithValue("sources", body.SourcesUsed ?? "");
                p.AddWithValue("failed", body.IsAiGenerationFailed);
                p.AddWithValue("reply", (object?)body.ReplyToMessageId ?? DBNull.Value);
                break;
            case ConversationMessagesReadEvent read:
                command.CommandText = """
                    WITH marked AS (
                        UPDATE messages SET is_read=true,read_at=@time,aggregate_version=@version
                        WHERE conversation_id=@id AND id=ANY(@ids) AND sender_is_agent<>@reader AND NOT is_read
                        RETURNING sender_is_agent
                    )
                    UPDATE conversations SET aggregate_version=@version,
                        unread_count=unread_count-(SELECT count(*) FROM marked WHERE NOT sender_is_agent)
                    WHERE id=@id
                    """;
                p.AddWithValue("ids", read.MessageIds.ToArray());
                p.AddWithValue("reader", read.ReaderIsAgent);
                break;
            default:
                throw new InvalidOperationException("Unsupported conversation event.");
        }

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Expected one conversation projection row.");
        }
    }

    private static void AddMetadata(NpgsqlParameterCollection p, string? website, string? referrer,
        string? browser, string? os, string? language, string? ip, string? location)
    {
        p.AddWithValue("website", website ?? "");
        p.AddWithValue("referrer", referrer ?? "");
        p.AddWithValue("browser", browser ?? "");
        p.AddWithValue("os", os ?? "");
        p.AddWithValue("language", language ?? "");
        p.AddWithValue("ip", ip ?? "");
        p.AddWithValue("location", location ?? "");
    }

    private async Task<T> DecodeAsync<T>(ConversationDomainEvent e, string type, ProtectedPayload payload,
        CancellationToken cancellationToken)
    {
        var id = e.ConversationId.ToString(CultureInfo.InvariantCulture);
        var key = await keys.GetAsync(ConversationAggregate.AggregateType, id, cancellationToken);
        if (key.IsFailure)
        {
            throw new InvalidOperationException(key.Error.Message);
        }

        try
        {
            var bytes = protector.Unprotect(ConversationAggregate.AggregateType, id, type,
                e.AggregateVersion, e.EventId, payload, key.Value);
            if (bytes.IsFailure)
            {
                throw new InvalidOperationException(bytes.Error.Message);
            }

            try
            {
                return JsonSerializer.Deserialize<T>(bytes.Value, JsonSerializerOptions.Web)
                    ?? throw new InvalidOperationException("Null conversation payload.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes.Value);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key.Value);
        }
    }
}
