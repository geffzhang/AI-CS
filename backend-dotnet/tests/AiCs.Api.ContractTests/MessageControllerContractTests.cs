using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using static AiCs.Api.ContractTests.ConversationControllerContractTests;

namespace AiCs.Api.ContractTests;

[Collection(PostgreSqlApiCollection.Name)]
public sealed class MessageControllerContractTests(PostgreSqlApiFixture fixture)
{
    [Theory]
    [InlineData("")]
    [InlineData("/api")]
    public async Task MessageRoundTripPreservesSenderAttachmentAndReadShapes(string prefix)
    {
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Real-IP", "192.0.2.4");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Firefox/100 (Linux)");
        var init = await JsonAsync(await client.PostAsJsonAsync(prefix + "/conversation/init",
            new { visitor_id = Random.Shared.NextInt64(1, long.MaxValue), browser = "custom" }));
        var id = init.GetProperty("conversation_id").GetInt64();
        var path = prefix + "/messages";
        var list = $"{path}?conversation_id={id}";
        var detail = $"{prefix}/conversations/{id}";
        client.DefaultRequestHeaders.Add("X-User-Id", "99");
        var reply = new { conversation_id = id, sender_is_agent = true, sender_id = 99, content = "reply" };
        await JsonAsync(await client.PostAsJsonAsync(path, reply), HttpStatusCode.Forbidden);
        await JsonAsync(await client.GetAsync(list), HttpStatusCode.Forbidden);
        client.DefaultRequestHeaders.Add("X-Conversation-Token", init.GetProperty("access_token").GetString());
        var sent = await JsonAsync(await client.PostAsJsonAsync(path, new
        {
            conversation_id = id, sender_id = 99, content = "hello", file_url = "/manual",
            file_name = "manual.pdf", file_size = 12, file_type = "document", mime_type = "application/pdf"
        }));
        Assert.Equal(0, sent.GetProperty("sender_id").GetInt64());
        Assert.Equal(JsonValueKind.Null, sent.GetProperty("read_at").ValueKind);
        Assert.Equal(12, sent.GetProperty("file_size").GetInt64());
        Assert.Equal("application/pdf", sent.GetProperty("mime_type").GetString());
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,3})?(?:Z|[+-]\d\d:\d\d)$",
            sent.GetProperty("created_at").GetString());
        var conversation = await JsonAsync(await client.GetAsync(detail));
        Assert.Equal("custom", conversation.GetProperty("browser").GetString());
        Assert.Equal("Linux", conversation.GetProperty("os").GetString());
        Assert.Equal("192.0.2.4", conversation.GetProperty("ip_address").GetString());
        var summaryTime = conversation.GetProperty("last_message").GetProperty("created_at").GetString();
        var sentTime = sent.GetProperty("created_at").GetDateTimeOffset();
        Assert.True(sentTime.AddTicks(-(sentTime.Ticks % TimeSpan.TicksPerSecond))
            .EqualsExact(DateTimeOffset.Parse(summaryTime!, System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal("", conversation.GetProperty("last_message").GetProperty("read_at").GetString());
        var messages = await JsonAsync(await client.GetAsync(list));
        Assert.True(JsonElement.DeepEquals(sent, messages[1]));
        await JsonAsync(await client.PutAsJsonAsync(path + "/read", new { conversation_id = id, reader_is_agent = true }),
            HttpStatusCode.Forbidden);
        using var agent = factory.CreateClient();
        var agentId = await SignInAsync(factory, agent, "chat");
        var answer = await JsonAsync(await agent.PostAsJsonAsync(path, reply));
        Assert.Equal(agentId, answer.GetProperty("sender_id").GetInt64());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("file_url").ValueKind);
        var read = await JsonAsync(await client.PutAsJsonAsync(path + "/read", new { conversation_id = id }));
        Assert.Equal(1, read.GetProperty("updated").GetInt32());
        Assert.Equal(answer.GetProperty("id").GetInt64(), read.GetProperty("message_ids")[0].GetInt64());
        await JsonAsync(await agent.PostAsync(detail + "/close", null));
        await JsonAsync(await agent.PostAsJsonAsync(path, reply), HttpStatusCode.BadRequest);
        await JsonAsync(await client.PostAsJsonAsync(path, new { conversation_id = id, content = "again" }));
        Assert.Equal("open", (await JsonAsync(await client.GetAsync(detail))).GetProperty("status").GetString());
        await SignInAsync(factory, agent, "kb_test");
        var visitorMessage = new { conversation_id = id, content = "visitor", sender_is_agent = false, sender_id = 99 };
        await JsonAsync(await agent.PostAsJsonAsync(path, visitorMessage), HttpStatusCode.Forbidden);
        agent.DefaultRequestHeaders.Add("X-Conversation-Token", init.GetProperty("access_token").GetString());
        await JsonAsync(await agent.PostAsJsonAsync(path, reply), HttpStatusCode.Forbidden);
        var asVisitor = await JsonAsync(await agent.PostAsJsonAsync(path, visitorMessage));
        Assert.Equal(0, asVisitor.GetProperty("sender_id").GetInt64());
    }
}
