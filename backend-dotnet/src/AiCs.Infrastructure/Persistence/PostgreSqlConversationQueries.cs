using AiCs.Application.Conversations;
using Compendium.Core.Results;
using Npgsql;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AiCs.Infrastructure.Persistence;

public sealed class PostgreSqlConversationQueries(NpgsqlDataSource db) : IConversationQueries
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectRequiredConstructorParameters = true
    };

    private const string LastMessageSelect = """
        LEFT JOIN LATERAL (
            SELECT id,content,message_type,sender_is_agent,is_read,read_at,created_at
            FROM messages WHERE conversation_id=c.id ORDER BY
        """;

    // Go's batch queries use MAX(id); the detail query uses the newest timestamp.
    private const string LastMessage = LastMessageSelect + " id DESC LIMIT 1) last_msg ON true";
    private const string DetailLastMessage = LastMessageSelect + " created_at DESC,id DESC LIMIT 1) last_msg ON true";

    private const string Detail = """
        SELECT row_to_json(detail) FROM (
            SELECT c.id,c.visitor_id,c.agent_id,c.status,c.created_at,c.updated_at,c.last_seen_at,
                c.website,c.referrer,c.browser,c.os,c.language,c.ip_address,c.location,c.email,c.phone,
                c.notes,c.unread_count,row_to_json(last_msg) AS last_message
            FROM conversations c
        """ + "\n" + DetailLastMessage;

    private const string Summary = """
        SELECT c.id,c.visitor_id,c.agent_id,c.status,c.created_at,c.updated_at,c.last_seen_at,
            c.conversation_type,c.chat_mode,c.unread_count,row_to_json(last_msg) AS last_message,
            EXISTS(SELECT 1 FROM messages m WHERE m.conversation_id=c.id AND m.sender_is_agent
                AND m.sender_id=@agent) AS has_participated
        """;

    public async Task<Result<ConversationDetail>> DetailAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var command = db.CreateCommand(Detail + " WHERE c.id=$1) detail");
        command.Parameters.AddWithValue(id);
        return await command.ExecuteScalarAsync(cancellationToken) is string json
            ? Result.Success(Parse<ConversationDetail>(json))
            : NotFound<ConversationDetail>();
    }

    public async Task<Result<ConversationDetail?>> FindOpenAsync(long visitorId, CancellationToken cancellationToken = default)
    {
        await using var command = db.CreateCommand(Detail + """

            WHERE c.visitor_id=$1 AND c.conversation_type='visitor' AND c.status='open'
            ORDER BY c.created_at DESC,c.id DESC LIMIT 1) detail
            """);
        command.Parameters.AddWithValue(visitorId);
        return Result.Success<ConversationDetail?>(await command.ExecuteScalarAsync(cancellationToken) is string json
            ? Parse<ConversationDetail>(json) : null);
    }

    public async Task<Result<bool>> ValidateTokenAsync(long id, string token, CancellationToken cancellationToken = default)
    {
        await using var command = db.CreateCommand("SELECT token_hash FROM conversations WHERE id=$1");
        command.Parameters.AddWithValue(id);
        if (await command.ExecuteScalarAsync(cancellationToken) is not string hash)
        {
            return NotFound<bool>();
        }

        return Result.Success(hash.Length != 0 && !string.IsNullOrEmpty(token)
            && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash),
                SHA256.HashData(Encoding.UTF8.GetBytes(token))));
    }

    public async Task<Result<ConversationPage>> ListAsync(long agentId, string status = "open", int page = 1,
        int pageSize = 50, CancellationToken cancellationToken = default)
    {
        if (status is not ("open" or "closed" or "all"))
        {
            return Result.Failure<ConversationPage>(Error.Validation("conversation.status.invalid", "Invalid status."));
        }

        page = Math.Max(1, page);
        pageSize = pageSize <= 0 ? 50 : Math.Min(pageSize, 100);
        var offset = (page - 1L) * pageSize;
        await using var command = db.CreateCommand($"""
            WITH eligible AS (
                SELECT id,updated_at,unread_count FROM conversations c
                WHERE conversation_type='visitor' AND chat_mode<>'ai' AND (@status='all' OR status=@status)
                    AND EXISTS(SELECT 1 FROM messages WHERE conversation_id=c.id AND NOT sender_is_agent)
            ), totals AS (
                SELECT count(*) AS total,coalesce(sum(unread_count),0)::bigint AS unread FROM eligible
            ), page AS (
                SELECT id FROM eligible ORDER BY updated_at DESC,id DESC LIMIT @size OFFSET @offset
            ), items AS (
                {Summary}
                FROM page JOIN conversations c USING(id)
                {LastMessage}
            )
            SELECT total,unread,row_to_json(items) FROM totals LEFT JOIN items ON true
            ORDER BY items.updated_at DESC,items.id DESC
            """);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("size", pageSize);
        command.Parameters.AddWithValue("offset", offset);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var total = reader.GetInt64(0);
        var unread = reader.GetInt64(1);
        var items = new List<ConversationSummary>();
        do
        {
            if (!reader.IsDBNull(2))
            {
                items.Add(Parse<ConversationSummary>(reader.GetString(2)));
            }
        } while (await reader.ReadAsync(cancellationToken));

        return Result.Success(new ConversationPage(items, page, pageSize, total, unread, offset + items.Count < total));
    }

    public async Task<Result<IReadOnlyList<ConversationSummary>>> SearchAsync(string query, long agentId,
        string status = "open", CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Result.Failure<IReadOnlyList<ConversationSummary>>(
                Error.Validation("conversation.query.required", "A search query is required."));
        }

        await using var command = db.CreateCommand($"""
            SELECT row_to_json(item) FROM (
                {Summary}
                FROM conversations c
                {LastMessage}
                WHERE c.conversation_type='visitor' AND c.status<>'closed' AND (@status='all' OR c.status=@status)
                    AND (c.id::text LIKE @pattern OR c.visitor_id::text LIKE @pattern
                        OR EXISTS(SELECT 1 FROM messages WHERE conversation_id=c.id AND content ILIKE @pattern))
                ORDER BY c.updated_at DESC,c.id DESC
            ) item
            """);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("pattern", $"%{query}%");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<ConversationSummary>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(Parse<ConversationSummary>(reader.GetString(0)));
        }

        return Result.Success<IReadOnlyList<ConversationSummary>>(items);
    }

    public async Task<Result<MessageView>> MessageAsync(long id, long messageId, CancellationToken cancellationToken = default)
    {
        await using var command = db.CreateCommand("SELECT row_to_json(m) FROM messages m WHERE conversation_id=$1 AND id=$2");
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(messageId);
        return await command.ExecuteScalarAsync(cancellationToken) is string json
            ? Result.Success(Parse<MessageView>(json))
            : Result.Failure<MessageView>(Error.Failure("message.not_found", "Message projection not found."));
    }

    public Task<Result<IReadOnlyList<MessageView>>> MessagesAsync(long id, bool includeAiMessages = false,
        CancellationToken cancellationToken = default) =>
        ReadMessagesAsync<MessageView>(id, includeAiMessages, """
            SELECT row_to_json(m) FROM conversations c LEFT JOIN messages m
                ON m.conversation_id=c.id AND ($2 OR m.chat_mode<>'ai')
            WHERE c.id=$1 ORDER BY m.created_at,m.id
            """, reader => Parse<MessageView>(reader.GetString(0)), cancellationToken);

    public Task<Result<IReadOnlyList<long>>> UnreadIdsAsync(long id, bool readerIsAgent,
        CancellationToken cancellationToken = default) =>
        ReadMessagesAsync<long>(id, readerIsAgent, """
            SELECT m.id FROM conversations c LEFT JOIN messages m
                ON m.conversation_id=c.id AND NOT m.is_read AND m.sender_is_agent<>$2
            WHERE c.id=$1 ORDER BY m.created_at,m.id
            """, reader => reader.GetInt64(0), cancellationToken);

    public async Task<Result<MessagesReadView>> ReadResultAsync(long id, bool readerIsAgent,
        IReadOnlyList<long> messageIds, DateTimeOffset? readAt, CancellationToken cancellationToken = default)
    {
        await using var command = db.CreateCommand("""
            SELECT count(m.id) FROM conversations c LEFT JOIN messages m
                ON m.conversation_id=c.id AND NOT m.is_read AND m.sender_is_agent<>$2
            WHERE c.id=$1 GROUP BY c.id
            """);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(readerIsAgent);
        return await command.ExecuteScalarAsync(cancellationToken) is long remaining
            ? Result.Success(new MessagesReadView(id, messageIds, messageIds.Count, remaining, readAt))
            : NotFound<MessagesReadView>();
    }

    private async Task<Result<IReadOnlyList<T>>> ReadMessagesAsync<T>(long id, bool flag, string sql,
        Func<NpgsqlDataReader, T> map, CancellationToken cancellationToken)
    {
        await using var command = db.CreateCommand(sql);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(flag);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return NotFound<IReadOnlyList<T>>();
        }

        var items = new List<T>();
        do
        {
            if (!reader.IsDBNull(0))
            {
                items.Add(map(reader));
            }
        } while (await reader.ReadAsync(cancellationToken));
        return Result.Success<IReadOnlyList<T>>(items);
    }

    private static T Parse<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, Options) ?? throw new InvalidOperationException("Null projection row.");

    private static Result<T> NotFound<T>() =>
        Result.Failure<T>(Error.Failure("conversation.not_found", "会话不存在"));
}
