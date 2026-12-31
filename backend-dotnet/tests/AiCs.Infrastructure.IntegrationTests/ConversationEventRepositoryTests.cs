using AiCs.Application.AiConfigurations;
using AiCs.Application.Conversations;
using AiCs.Domain.Conversations;
using AiCs.Domain.Conversations.Events;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.Persistence;
using AiCs.Infrastructure.Security;
using Compendium.Core.Results;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AiCs.Infrastructure.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class ConversationEventRepositoryTests(PostgreSqlFixture fixture)
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 30, 3, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task RetryAfterFailedAppendDoesNotMistakePendingIdForACommittedConversation()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync(), failFirstAppend: true);
        var commands = host.Services.GetRequiredService<ConversationCommandService>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.True((await commands.InitializeAsync(new(78), new(), timeout.Token)).IsFailure);
        var retry = await commands.InitializeAsync(new(78), new(), timeout.Token);
        Assert.True(retry.IsSuccess, retry.Error?.Message);
        await using var pending = host.Services.GetRequiredService<NpgsqlDataSource>()
            .CreateCommand("SELECT count(*) FROM pending_visitor_initializations");
        Assert.Equal(0L, await pending.ExecuteScalarAsync(timeout.Token));
    }

    [Fact]
    public async Task RetryRecoversCommittedCreationBeforeLookingUpTheVisitor()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var commands = services.GetRequiredService<ConversationCommandService>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await services.GetRequiredService<OrderedProjectionWorker>().StopAsync(timeout.Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var first = commands.InitializeAsync(new(75), new(), cancel.Token);
        var db = services.GetRequiredService<NpgsqlDataSource>();
        await using var check = db.CreateCommand("SELECT count(DISTINCT stream_id) FROM event_store");
        while ((long)(await check.ExecuteScalarAsync(timeout.Token))! == 0)
        {
            await Task.Delay(20, timeout.Token);
        }

        cancel.Cancel();
        Assert.True((await first).IsFailure);
        var queries = services.GetRequiredService<IConversationQueries>();
        Assert.Null((await queries.FindOpenAsync(75)).Value);
        await using (await services.GetRequiredService<IVisitorConversationLock>().AcquireAsync(75, timeout.Token))
        {
            var recovered = (await queries.FindOpenAsync(75)).Value;
            Assert.NotNull(recovered);
            Assert.Single((await queries.MessagesAsync(recovered.Id)).Value);
        }
        Assert.Equal(1L, await check.ExecuteScalarAsync(timeout.Token));
    }

    [Fact]
    public async Task VisitorLeasesCannotExhaustTheProjectionConnectionPool()
    {
        var options = new NpgsqlConnectionStringBuilder(await fixture.CreateIsolatedDatabaseAsync()) { MaxPoolSize = 2 };
        await using var host = await ConversationIntegrationTestHost.StartAsync(options.ConnectionString);
        var locks = host.Services.GetRequiredService<IVisitorConversationLock>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var first = await locks.AcquireAsync(76, timeout.Token);
        await using var second = await locks.AcquireAsync(77, timeout.Token);
        await using var connection = await host.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(timeout.Token);
        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
    }

    [Fact]
    public async Task CancellingAWaitingVisitorDoesNotBlockLaterInitialization()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(await fixture.CreateIsolatedDatabaseAsync());
        var locks = host.Services.GetRequiredService<IVisitorConversationLock>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using (await locks.AcquireAsync(73, timeout.Token))
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var waiter = locks.AcquireAsync(73, cancel.Token);
            await WaitForAdvisoryLockWaiterAsync(host.Services.GetRequiredService<NpgsqlDataSource>(), "visitor:73", timeout.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        }

        await using var reacquired = await locks.AcquireAsync(73, timeout.Token);
    }

    [Fact]
    public async Task ConcurrentInitializationAndResumeKeepOneTokenAndOneSetOfInitialMessages()
    {
        var connection = await fixture.CreateIsolatedDatabaseAsync();
        await using var first = await ConversationIntegrationTestHost.StartAsync(connection);
        await using var second = await ConversationIntegrationTestHost.StartAsync(connection);
        var service = first.Services.GetRequiredService<ConversationCommandService>();
        var other = second.Services.GetRequiredService<ConversationCommandService>();
        var queries = first.Services.GetRequiredService<IConversationQueries>();
        var repo = first.Services.GetRequiredService<IConversationEventRepository>();
        var metadata = new VisitorMetadata("docs", "https://example.test/");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var results = await Task.WhenAll(service.InitializeAsync(new(71), metadata, timeout.Token),
            other.InitializeAsync(new(71, "human"), metadata, timeout.Token));
        Assert.All(results, r => Assert.True(r.IsSuccess, r.Error?.Message));
        var id = results[0].Value.ConversationId;
        Assert.Equal(id, results[1].Value.ConversationId);
        Assert.True(results[0].Value.AccessToken == results[1].Value.AccessToken);
        Assert.Equal(64, results[0].Value.AccessToken.Length);
        Assert.True(results[0].Value.AccessToken.All(char.IsAsciiHexDigitLower));
        var before = (await queries.DetailAsync(id)).Value;
        var resume = await service.InitializeAsync(new(71), new("other", Browser: "Chrome"), timeout.Token);
        Assert.True(resume.IsSuccess, resume.Error?.Message);
        Assert.True(resume.Value.AccessToken == results[0].Value.AccessToken);
        var detail = (await queries.DetailAsync(id)).Value;
        Assert.Equal("docs", detail.Website);
        Assert.Equal("Chrome", detail.Browser);
        Assert.True(detail.LastSeenAt > before.LastSeenAt);
        Assert.Equal(5, (await repo.LoadAsync(id, default)).Value.AggregateVersion);
        Assert.Equal(["Visitor opened the page [docs]", "Visitor came from [https://example.test/]"],
            (await queries.MessagesAsync(id)).Value.Select(x => x.Content));
        Assert.Equal(1, (await queries.ListAsync(3)).Value.Total);
    }

    [Fact]
    public async Task CommandsEnforceActorIdentityAndPersistContactMessageAndReadTransitions()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(await fixture.CreateIsolatedDatabaseAsync());
        var service = host.Services.GetRequiredService<ConversationCommandService>();
        var repo = host.Services.GetRequiredService<IConversationEventRepository>();
        var queries = host.Services.GetRequiredService<IConversationQueries>();
        var init = await service.InitializeAsync(new(72), new(), default);
        Assert.True(init.IsSuccess, init.Error?.Message);
        var id = init.Value.ConversationId;
        var visitor = ConversationActor.Visitor(id);
        var agent = ConversationActor.Agent(23);
        async Task<long> Version() => (await repo.LoadAsync(id, default)).Value.AggregateVersion;

        Assert.True((await service.UpdateContactAsync(id, null, null, null, visitor, default)).IsFailure);
        Assert.True((await service.UpdateContactAsync(id, " a@example.test ", " 123 ", null, visitor, default)).IsSuccess);
        var contact = await service.UpdateContactAsync(id, null, " ", " note ", agent, default);
        Assert.Equal("a@example.test", contact.Value.Email);
        Assert.Equal("", contact.Value.Phone);
        Assert.Equal("note", contact.Value.Notes);
        var invalid = await service.CreateMessageAsync(new(id, "bad", false), visitor, "invalid", default);
        Assert.Equal("conversation.forbidden", invalid.Error.Code);
        Assert.True((await service.CreateMessageAsync(new(id, "bad", true), visitor, init.Value.AccessToken, default)).IsFailure);
        var sent = await service.CreateMessageAsync(new(id, "answer", true), agent, null, default);
        Assert.Equal(23, sent.Value.SenderId);
        Assert.Equal(23, (await queries.DetailAsync(id)).Value.AgentId);
        Assert.True((await service.MarkMessagesReadAsync(id, true, visitor, default)).IsFailure);
        var read = await service.MarkMessagesReadAsync(id, false, visitor, default);
        Assert.Equal([sent.Value.Id], read.Value.MessageIds);
        var version = await Version();
        var noChange = (await service.MarkMessagesReadAsync(id, false, visitor, default)).Value;
        Assert.Equal(0, noChange.Updated);
        Assert.Equal(DateTimeOffset.MinValue, noChange.ReadAt);
        Assert.Equal(version, await Version());
        Assert.True((await service.CloseAsync(id, 23, default)).IsSuccess);
        Assert.True((await service.CloseAsync(id, 23, default)).IsSuccess);
        Assert.True((await service.CreateMessageAsync(new(id, "closed", true), agent, null, default)).IsFailure);
        Assert.Equal(version + 1, await Version());
        var reopened = await service.CreateMessageAsync(new(id, "", false, "/manual", "document",
            "manual.pdf", 12, "application/pdf"), visitor, init.Value.AccessToken, default);
        Assert.True(reopened.IsSuccess, reopened.Error?.Message);
        Assert.Equal(0, reopened.Value.SenderId);
        Assert.Equal("open", (await queries.DetailAsync(id)).Value.Status);
        Assert.Equal(0, (await service.CreateMessageAsync(new(id, "demo", false), agent, null, default)).Value.SenderId);
        Assert.Equal(reopened.Value, (await queries.MessagesAsync(id)).Value.Single(m => m.Id == reopened.Value.Id));
    }

    [Fact]
    public async Task TouchVisitorAppendsLastSeenWithoutReopeningConversation()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var commands = services.GetRequiredService<ConversationCommandService>();
        var initialized = await commands.InitializeAsync(new(82), new(), CancellationToken.None);
        Assert.True(initialized.IsSuccess, initialized.Error?.Message);
        var conversationId = initialized.Value.ConversationId;
        Assert.True((await commands.CloseAsync(conversationId, 23, CancellationToken.None)).IsSuccess);

        var repository = services.GetRequiredService<IConversationEventRepository>();
        var before = await repository.LoadAsync(conversationId, CancellationToken.None);
        Assert.True(before.IsSuccess, before.Error?.Message);
        var touchTime = DateTimeOffset.UtcNow.AddMinutes(1);
        var touchCommands = new ConversationCommandService(
            new FixedTimeProvider(touchTime),
            services.GetRequiredService<IConversationIdGenerator>(),
            repository,
            services.GetRequiredService<IConversationQueries>(),
            services.GetRequiredService<IVisitorConversationLock>(),
            services.GetRequiredService<IConversationRealtimePublisher>(),
            services.GetRequiredService<IAiConfigurationQueries>());

        var touched = await touchCommands.TouchVisitorAsync(conversationId, CancellationToken.None);

        Assert.True(touched.IsSuccess, touched.Error?.Message);
        var detail = await services.GetRequiredService<IConversationQueries>()
            .DetailAsync(conversationId, CancellationToken.None);
        Assert.True(detail.IsSuccess, detail.Error?.Message);
        Assert.Equal("closed", detail.Value.Status);
        Assert.Equal(touchTime.AddTicks(-(touchTime.Ticks % 10)), detail.Value.LastSeenAt);
        var after = await repository.LoadAsync(conversationId, CancellationToken.None);
        Assert.True(after.IsSuccess, after.Error?.Message);
        Assert.Equal(before.Value.AggregateVersion + 1, after.Value.AggregateVersion);
        var eventStore = services.GetRequiredService<Compendium.Abstractions.EventSourcing.IEventStore>();
        var history = await eventStore.GetEventsInRangeAsync(
            ConversationAggregate.StreamId(conversationId),
            1,
            after.Value.AggregateVersion,
            CancellationToken.None);
        Assert.True(history.IsSuccess, history.Error?.Message);
        var metadata = Assert.IsType<ConversationMetadataUpdatedEvent>(history.Value[^1]);
        Assert.Equal(["last_seen_at"], metadata.UpdatedFields);
    }

    [Fact]
    public async Task AgentJoinMessageDeduplicatesOnlyTheExactAgentAndContentTuple()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var commands = services.GetRequiredService<ConversationCommandService>();
        var queries = services.GetRequiredService<IConversationQueries>();
        var initialized = await commands.InitializeAsync(new(83, "human"), new(), CancellationToken.None);
        Assert.True(initialized.IsSuccess, initialized.Error?.Message);
        var conversationId = initialized.Value.ConversationId;

        var first = await commands.CreateAgentJoinedMessageAsync(
            conversationId, 23, "Agent One", CancellationToken.None);
        Assert.True(first.IsSuccess, first.Error?.Message);
        Assert.NotNull(first.Value);
        Assert.Equal(23, first.Value.SenderId);
        Assert.True(first.Value.SenderIsAgent);
        Assert.Equal("system_message", first.Value.MessageType);
        Assert.Equal("Agent One加入了会话", first.Value.Content);
        Assert.Equal("human", first.Value.ChatMode);
        Assert.True(first.Value.IsRead);
        Assert.NotNull(first.Value.ReadAt);

        var repository = services.GetRequiredService<IConversationEventRepository>();
        var afterFirst = await repository.LoadAsync(conversationId, CancellationToken.None);
        Assert.True(afterFirst.IsSuccess, afterFirst.Error?.Message);
        var duplicate = await commands.CreateAgentJoinedMessageAsync(
            conversationId, 23, "Agent One", CancellationToken.None);
        Assert.True(duplicate.IsSuccess, duplicate.Error?.Message);
        Assert.Null(duplicate.Value);
        var afterDuplicate = await repository.LoadAsync(conversationId, CancellationToken.None);
        Assert.True(afterDuplicate.IsSuccess, afterDuplicate.Error?.Message);
        Assert.Equal(afterFirst.Value.AggregateVersion, afterDuplicate.Value.AggregateVersion);

        var changedName = await commands.CreateAgentJoinedMessageAsync(
            conversationId, 23, "Agent Two", CancellationToken.None);
        Assert.True(changedName.IsSuccess, changedName.Error?.Message);
        Assert.NotNull(changedName.Value);
        Assert.NotEqual(first.Value.Id, changedName.Value.Id);
        var joined = (await queries.MessagesAsync(conversationId, cancellationToken: CancellationToken.None))
            .Value.Where(message =>
                message.SenderId == 23
                && message.SenderIsAgent
                && message.MessageType == "system_message")
            .ToArray();
        Assert.Equal(["Agent One加入了会话", "Agent Two加入了会话"], joined.Select(message => message.Content));
    }

    [Fact]
    public async Task ConcurrentAgentJoinAttemptsPersistOnlyOneMessage()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var commands = services.GetRequiredService<ConversationCommandService>();
        var initialized = await commands.InitializeAsync(new(84, "human"), new(), CancellationToken.None);
        Assert.True(initialized.IsSuccess, initialized.Error?.Message);
        var conversationId = initialized.Value.ConversationId;
        var repository = services.GetRequiredService<IConversationEventRepository>();
        var racingRepository = new TwoPartyAppendBarrierRepository(repository);
        var queries = services.GetRequiredService<IConversationQueries>();
        var ids = services.GetRequiredService<IConversationIdGenerator>();
        var visitorLock = services.GetRequiredService<IVisitorConversationLock>();
        var publisher = services.GetRequiredService<IConversationRealtimePublisher>();
        var first = new ConversationCommandService(
            TimeProvider.System, ids, racingRepository, queries, visitorLock, publisher,
            services.GetRequiredService<IAiConfigurationQueries>());
        var second = new ConversationCommandService(
            TimeProvider.System, ids, racingRepository, queries, visitorLock, publisher,
            services.GetRequiredService<IAiConfigurationQueries>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var results = await Task.WhenAll(
            first.CreateAgentJoinedMessageAsync(conversationId, 24, "Agent Three", timeout.Token),
            second.CreateAgentJoinedMessageAsync(conversationId, 24, "Agent Three", timeout.Token));

        Assert.All(results, result => Assert.True(result.IsSuccess, result.Error?.Message));
        Assert.Single(results, result => result.Value is not null);
        var messages = await queries.MessagesAsync(
            conversationId,
            includeAiMessages: true,
            cancellationToken: timeout.Token);
        Assert.True(messages.IsSuccess, messages.Error?.Message);
        Assert.Single(messages.Value, message =>
            message.SenderId == 24
            && message.SenderIsAgent
            && message.MessageType == "system_message"
            && message.Content == "Agent Three加入了会话");
    }

    [Fact]
    public async Task FailedAgentJoinAppendDoesNotPersistMessage()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync();
        await using var setup = await ConversationIntegrationTestHost.StartAsync(connectionString);
        var initialized = await setup.Services.GetRequiredService<ConversationCommandService>()
            .InitializeAsync(new(85), new(), CancellationToken.None);
        Assert.True(initialized.IsSuccess, initialized.Error?.Message);
        var conversationId = initialized.Value.ConversationId;
        var before = await setup.Services.GetRequiredService<IConversationEventRepository>()
            .LoadAsync(conversationId, CancellationToken.None);
        Assert.True(before.IsSuccess, before.Error?.Message);

        await using var failing = await ConversationIntegrationTestHost.StartAsync(
            connectionString,
            failFirstAppend: true);
        var result = await failing.Services.GetRequiredService<ConversationCommandService>()
            .CreateAgentJoinedMessageAsync(conversationId, 25, "Agent Four", CancellationToken.None);

        Assert.True(result.IsFailure);
        var after = await failing.Services.GetRequiredService<IConversationEventRepository>()
            .LoadAsync(conversationId, CancellationToken.None);
        Assert.True(after.IsSuccess, after.Error?.Message);
        Assert.Equal(before.Value.AggregateVersion, after.Value.AggregateVersion);
        var messages = await failing.Services.GetRequiredService<IConversationQueries>()
            .MessagesAsync(conversationId, includeAiMessages: true, CancellationToken.None);
        Assert.True(messages.IsSuccess, messages.Error?.Message);
        Assert.DoesNotContain(messages.Value, message => message.Content == "Agent Four加入了会话");
    }

    [Fact]
    public async Task FailedVisitorTouchAppendDoesNotChangeLastSeen()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync();
        await using var setup = await ConversationIntegrationTestHost.StartAsync(connectionString);
        var initialized = await setup.Services.GetRequiredService<ConversationCommandService>()
            .InitializeAsync(new(86), new(), CancellationToken.None);
        Assert.True(initialized.IsSuccess, initialized.Error?.Message);
        var conversationId = initialized.Value.ConversationId;
        var before = await setup.Services.GetRequiredService<IConversationQueries>()
            .DetailAsync(conversationId, CancellationToken.None);
        Assert.True(before.IsSuccess, before.Error?.Message);
        var beforeVersion = await setup.Services.GetRequiredService<IConversationEventRepository>()
            .LoadAsync(conversationId, CancellationToken.None);
        Assert.True(beforeVersion.IsSuccess, beforeVersion.Error?.Message);

        await using var failing = await ConversationIntegrationTestHost.StartAsync(
            connectionString,
            failFirstAppend: true);
        var result = await failing.Services.GetRequiredService<ConversationCommandService>()
            .TouchVisitorAsync(conversationId, CancellationToken.None);

        Assert.True(result.IsFailure);
        var after = await failing.Services.GetRequiredService<IConversationQueries>()
            .DetailAsync(conversationId, CancellationToken.None);
        Assert.True(after.IsSuccess, after.Error?.Message);
        Assert.Equal(before.Value.LastSeenAt, after.Value.LastSeenAt);
        var afterVersion = await failing.Services.GetRequiredService<IConversationEventRepository>()
            .LoadAsync(conversationId, CancellationToken.None);
        Assert.True(afterVersion.IsSuccess, afterVersion.Error?.Message);
        Assert.Equal(beforeVersion.Value.AggregateVersion, afterVersion.Value.AggregateVersion);
    }

    [Fact]
    public async Task HumanMessagePublishesToConversationAndAllAgentsAfterAppend()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var services = host.Services;
        var commands = services.GetRequiredService<ConversationCommandService>();
        var initialized = await commands.InitializeAsync(new(87, "human"), new(), CancellationToken.None);
        Assert.True(initialized.IsSuccess, initialized.Error?.Message);
        host.RealtimePublisher.Clear();

        var message = await commands.CreateMessageAsync(
            new(initialized.Value.ConversationId, "visitor text", false),
            ConversationActor.Visitor(initialized.Value.ConversationId),
            initialized.Value.AccessToken,
            CancellationToken.None);

        Assert.True(message.IsSuccess, message.Error?.Message);
        var published = host.RealtimePublisher.Events;
        Assert.Equal(2, published.Count);
        Assert.All(published, item =>
        {
            Assert.Equal("new_message", item.Message.Type);
            Assert.Equal(initialized.Value.ConversationId, item.Message.ConversationId);
            Assert.Equal(message.Value.Id, Assert.IsType<MessageView>(item.Message.Data).Id);
        });
        Assert.Equal(RealtimeAudience.Conversation, published[0].Audience);
        Assert.Equal(RealtimeAudience.AllAgents, published[1].Audience);
    }

    [Fact]
    public async Task ReadReceiptPublishesOnlyAfterAnUnreadMessageIsAppended()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var commands = host.Services.GetRequiredService<ConversationCommandService>();
        var initialized = await commands.InitializeAsync(new(89, "human"), new(), CancellationToken.None);
        Assert.True(initialized.IsSuccess, initialized.Error?.Message);
        var conversationId = initialized.Value.ConversationId;
        var message = await commands.CreateMessageAsync(
            new(conversationId, "visitor text", false),
            ConversationActor.Visitor(conversationId),
            initialized.Value.AccessToken,
            CancellationToken.None);
        Assert.True(message.IsSuccess, message.Error?.Message);
        host.RealtimePublisher.Clear();

        var read = await commands.MarkMessagesReadAsync(
            conversationId,
            readerIsAgent: true,
            ConversationActor.Agent(23),
            CancellationToken.None);

        Assert.True(read.IsSuccess, read.Error?.Message);
        var published = Assert.Single(host.RealtimePublisher.Events);
        Assert.Equal("messages_read", published.Message.Type);
        Assert.Equal(RealtimeAudience.Conversation, published.Audience);
        var data = Assert.IsType<MessagesReadRealtimeData>(published.Message.Data);
        Assert.Equal(conversationId, data.ConversationId);
        Assert.Equal([message.Value.Id], data.MessageIds);
        Assert.True(data.ReaderIsAgent);
        Assert.Equal(read.Value.ReadAt, data.ReadAt);
        Assert.Equal(read.Value.UnreadCount, data.UnreadCount);

        host.RealtimePublisher.Clear();
        var unchanged = await commands.MarkMessagesReadAsync(
            conversationId,
            readerIsAgent: true,
            ConversationActor.Agent(23),
            CancellationToken.None);
        Assert.True(unchanged.IsSuccess, unchanged.Error?.Message);
        Assert.Empty(host.RealtimePublisher.Events);
    }

    [Fact]
    public async Task FailedMessageAppendDoesNotPublishRealtimeEvents()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync();
        await using var setup = await ConversationIntegrationTestHost.StartAsync(connectionString);
        var initialized = await setup.Services.GetRequiredService<ConversationCommandService>()
            .InitializeAsync(new(90, "human"), new(), CancellationToken.None);
        Assert.True(initialized.IsSuccess, initialized.Error?.Message);

        await using var failing = await ConversationIntegrationTestHost.StartAsync(
            connectionString,
            failFirstAppend: true);
        var conversationId = initialized.Value.ConversationId;
        var result = await failing.Services.GetRequiredService<ConversationCommandService>()
            .CreateMessageAsync(
                new(conversationId, "not persisted", false),
                ConversationActor.Visitor(conversationId),
                initialized.Value.AccessToken,
                CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Empty(failing.RealtimePublisher.Events);
    }

    [Fact]
    public async Task AgentJoinPublishesOnlyWhenItsMessageIsNew()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            await fixture.CreateIsolatedDatabaseAsync());
        var commands = host.Services.GetRequiredService<ConversationCommandService>();
        var initialized = await commands.InitializeAsync(new(91, "human"), new(), CancellationToken.None);
        Assert.True(initialized.IsSuccess, initialized.Error?.Message);
        host.RealtimePublisher.Clear();

        var created = await commands.CreateAgentJoinedMessageAsync(
            initialized.Value.ConversationId,
            26,
            "Agent Five",
            CancellationToken.None);

        Assert.True(created.IsSuccess, created.Error?.Message);
        Assert.NotNull(created.Value);
        var published = Assert.Single(host.RealtimePublisher.Events);
        Assert.Equal("new_message", published.Message.Type);
        Assert.Equal(RealtimeAudience.Conversation, published.Audience);
        Assert.Equal(created.Value.Id, Assert.IsType<MessageView>(published.Message.Data).Id);

        var duplicate = await commands.CreateAgentJoinedMessageAsync(
            initialized.Value.ConversationId,
            26,
            "Agent Five",
            CancellationToken.None);
        Assert.True(duplicate.IsSuccess, duplicate.Error?.Message);
        Assert.Null(duplicate.Value);
        Assert.Single(host.RealtimePublisher.Events);
    }

    [Fact]
    public async Task ConversationAndMessageIdsUseIndependentPositiveSequences()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var generator = host.Services.GetRequiredService<IConversationIdGenerator>();

        var conversationOne = await generator.NextConversationIdAsync(CancellationToken.None);
        var conversationTwo = await generator.NextConversationIdAsync(CancellationToken.None);
        var messageOne = await generator.NextMessageIdAsync(CancellationToken.None);
        var conversationThree = await generator.NextConversationIdAsync(CancellationToken.None);
        var messageTwo = await generator.NextMessageIdAsync(CancellationToken.None);

        Assert.True(conversationOne.IsSuccess, conversationOne.Error?.Message);
        Assert.True(conversationTwo.IsSuccess, conversationTwo.Error?.Message);
        Assert.True(messageOne.IsSuccess, messageOne.Error?.Message);
        Assert.True(conversationThree.IsSuccess, conversationThree.Error?.Message);
        Assert.True(messageTwo.IsSuccess, messageTwo.Error?.Message);
        Assert.True(conversationOne.Value > 0);
        Assert.Equal(conversationOne.Value + 1, conversationTwo.Value);
        Assert.Equal(conversationTwo.Value + 1, conversationThree.Value);
        Assert.True(messageOne.Value > 0);
        Assert.Equal(messageOne.Value + 1, messageTwo.Value);
    }

    [Fact]
    public async Task FailedFirstAppendRemovesTheNewConversationDataKey()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            failFirstAppend: true);
        var generator = host.Services.GetRequiredService<IConversationIdGenerator>();
        var repository = host.Services.GetRequiredService<IConversationEventRepository>();
        var id = await generator.NextConversationIdAsync(CancellationToken.None);
        Assert.True(id.IsSuccess, id.Error?.Message);
        host.AllowConversationForProjection(id.Value);

        var aggregate = await CreateNewAggregateAsync(repository, id.Value, "synthetic-visitor-token");
        var append = await repository.AppendAsync(aggregate, 0, CancellationToken.None);

        Assert.True(append.IsFailure);
        Assert.Equal(0, await ReadConversationDataKeyCountAsync(host, id.Value));
    }

    [Fact]
    public async Task FailedCompetingCreationKeepsKeyForTheCommittedConversation()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var generator = host.Services.GetRequiredService<IConversationIdGenerator>();
        var repository = host.Services.GetRequiredService<IConversationEventRepository>();
        var id = await generator.NextConversationIdAsync(CancellationToken.None);
        Assert.True(id.IsSuccess, id.Error?.Message);
        host.AllowConversationForProjection(id.Value);

        var winner = await CreateNewAggregateAsync(repository, id.Value, "synthetic-winner-token");
        var winnerAppend = await repository.AppendAsync(winner, 0, CancellationToken.None);
        Assert.True(winnerAppend.IsSuccess, winnerAppend.Error?.Message);

        var competing = await CreateNewAggregateAsync(repository, id.Value, "synthetic-competing-token");
        var competingAppend = await repository.AppendAsync(competing, 0, CancellationToken.None);

        Assert.True(competingAppend.IsFailure);
        Assert.Equal(1, await ReadConversationDataKeyCountAsync(host, id.Value));
        var loaded = await repository.LoadAsync(id.Value, CancellationToken.None);
        Assert.True(loaded.IsSuccess, loaded.Error?.Message);
        var winnerToken = await repository.ReadVisitorAccessTokenAsync(id.Value, CancellationToken.None);
        Assert.True(winnerToken.IsSuccess, winnerToken.Error?.Message);
        Assert.Equal("synthetic-winner-token", winnerToken.Value);
    }

    [Fact]
    public async Task FailedCreationCleanupCannotDeleteKeyUsedByACompetingAppend()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            failFirstAppend: true,
            pauseConversationKeyDeletion: true);
        var generator = host.Services.GetRequiredService<IConversationIdGenerator>();
        var repository = host.Services.GetRequiredService<IConversationEventRepository>();
        var eventStore = host.Services.GetRequiredService<Compendium.Abstractions.EventSourcing.IEventStore>();
        var id = await generator.NextConversationIdAsync(CancellationToken.None);
        Assert.True(id.IsSuccess, id.Error?.Message);
        host.AllowConversationForProjection(id.Value);

        var first = await CreateNewAggregateAsync(repository, id.Value, "synthetic-first-token");
        var competing = await CreateNewAggregateAsync(repository, id.Value, "synthetic-competing-token");
        var firstAppendTask = repository.AppendAsync(first, 0, CancellationToken.None);
        Task<Compendium.Core.Results.Result>? competingAppendTask = null;

        try
        {
            using var coordinationTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await host.ConversationKeyDeletionPaused.WaitAsync(coordinationTimeout.Token);
            host.PauseNextConversationDataKeyRead();

            competingAppendTask = repository.AppendAsync(competing, 0, CancellationToken.None);
            await WaitForCompetingAppendStateAsync(
                host,
                ConversationAggregate.StreamId(id.Value),
                coordinationTimeout.Token);

            host.ReleaseConversationKeyDeletion();
            var firstAppend = await firstAppendTask.WaitAsync(coordinationTimeout.Token);
            Assert.True(firstAppend.IsFailure);
            Assert.Equal(0, await ReadConversationDataKeyCountAsync(host, id.Value));

            host.ReleaseConversationDataKeyRead();
            var competingAppend = await competingAppendTask.WaitAsync(coordinationTimeout.Token);
            var version = await eventStore.GetVersionAsync(
                ConversationAggregate.StreamId(id.Value),
                coordinationTimeout.Token);
            Assert.True(version.IsSuccess, version.Error?.Message);

            var keyCount = await ReadConversationDataKeyCountAsync(host, id.Value);
            Assert.False(
                version.Value > 0 && keyCount == 0,
                "A committed conversation stream must not lose the data key used to encrypt its events.");

            if (version.Value > 0)
            {
                Assert.True(competingAppend.IsSuccess, competingAppend.Error?.Message);
                Assert.True(keyCount > 0);

                var loaded = await repository.LoadAsync(id.Value, coordinationTimeout.Token);
                Assert.True(loaded.IsSuccess, loaded.Error?.Message);
                var token = await repository.ReadVisitorAccessTokenAsync(id.Value, coordinationTimeout.Token);
                Assert.True(token.IsSuccess, token.Error?.Message);
                Assert.Equal("synthetic-competing-token", token.Value);
            }
            else
            {
                Assert.True(competingAppend.IsFailure);
            }
        }
        finally
        {
            host.ReleaseConversationKeyDeletion();
            host.ReleaseConversationDataKeyRead();
            await firstAppendTask;
            if (competingAppendTask is not null)
            {
                await competingAppendTask;
            }
        }
    }

    [Fact]
    public async Task FailedPayloadProtectionCannotDeleteKeyUsedByACommittedConversation()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(
            fixture.ConnectionString,
            failFirstProtect: true);
        var generator = host.Services.GetRequiredService<IConversationIdGenerator>();
        var repository = host.Services.GetRequiredService<IConversationEventRepository>();
        var id = await generator.NextConversationIdAsync(CancellationToken.None);
        Assert.True(id.IsSuccess, id.Error?.Message);
        host.AllowConversationForProjection(id.Value);

        var eventId = Guid.NewGuid();
        var firstPlaintext = JsonSerializer.SerializeToUtf8Bytes(
            new ConversationCreatedPayload(7, "synthetic-first-token", null, null, null, null, null, null, null, null),
            JsonOptions);
        var firstProtectionTask = Task.Run(() => repository.ProtectPayloadAsync(
            id.Value,
            eventId,
            1,
            ConversationCreatedEvent.EventName,
            firstPlaintext,
            CancellationToken.None));

        try
        {
            using var coordinationTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await host.FirstPayloadProtectionPaused.WaitAsync(coordinationTimeout.Token);
            Assert.Equal(1, await ReadConversationDataKeyCountAsync(host, id.Value));

            var secondPayload = await repository.ProtectPayloadAsync(
                id.Value,
                eventId,
                1,
                ConversationCreatedEvent.EventName,
                JsonSerializer.SerializeToUtf8Bytes(
                    new ConversationCreatedPayload(
                        7,
                        "synthetic-competing-token",
                        null,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null),
                    JsonOptions),
                CancellationToken.None);
            Assert.True(secondPayload.IsSuccess, secondPayload.Error?.Message);

            var aggregate = ConversationAggregate.Create(
                id.Value,
                null,
                Now,
                eventId,
                secondPayload.Value);
            Assert.True(aggregate.IsSuccess, aggregate.Error?.Message);

            var append = await repository.AppendAsync(aggregate.Value, 0, coordinationTimeout.Token);
            Assert.True(append.IsSuccess, append.Error?.Message);

            host.ReleaseFirstPayloadProtection();
            var firstProtection = await firstProtectionTask.WaitAsync(coordinationTimeout.Token);
            Assert.True(firstProtection.IsFailure);
            Assert.Equal(1, await ReadConversationDataKeyCountAsync(host, id.Value));

            var loaded = await repository.LoadAsync(id.Value, coordinationTimeout.Token);
            Assert.True(loaded.IsSuccess, loaded.Error?.Message);
            var token = await repository.ReadVisitorAccessTokenAsync(id.Value, coordinationTimeout.Token);
            Assert.True(token.IsSuccess, token.Error?.Message);
            Assert.Equal("synthetic-competing-token", token.Value);
        }
        finally
        {
            host.ReleaseFirstPayloadProtection();
            await firstProtectionTask;
        }
    }

    [Fact]
    public async Task ProtectingNonCreationPayloadDoesNotCreateAnOrphanConversationKey()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var generator = host.Services.GetRequiredService<IConversationIdGenerator>();
        var repository = host.Services.GetRequiredService<IConversationEventRepository>();
        var id = await generator.NextConversationIdAsync(CancellationToken.None);
        Assert.True(id.IsSuccess, id.Error?.Message);

        var protectedPayload = await ProtectMessageAsync(repository, generator, id.Value, Guid.NewGuid(), "first");

        Assert.True(protectedPayload.IsFailure);
        Assert.Equal(0, await ReadConversationDataKeyCountAsync(host, id.Value));
    }

    [Fact]
    public async Task SuccessfulAppendKeepsKeyAndRecoversVisitorTokenOnlyFromProtectedEvent()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var generator = host.Services.GetRequiredService<IConversationIdGenerator>();
        var repository = host.Services.GetRequiredService<IConversationEventRepository>();
        var id = await generator.NextConversationIdAsync(CancellationToken.None);
        Assert.True(id.IsSuccess, id.Error?.Message);
        host.AllowConversationForProjection(id.Value);

        var aggregate = await CreateNewAggregateAsync(repository, id.Value, "synthetic-visitor-token");
        var append = await repository.AppendAsync(aggregate, 0, CancellationToken.None);

        Assert.True(append.IsSuccess, append.Error?.Message);
        Assert.Equal(1, await ReadConversationDataKeyCountAsync(host, id.Value));

        var loaded = await repository.LoadAsync(id.Value, CancellationToken.None);
        Assert.True(loaded.IsSuccess, loaded.Error?.Message);
        Assert.Equal(id.Value, loaded.Value.Id);
        Assert.Equal(1, loaded.Value.AggregateVersion);

        var token = await repository.ReadVisitorAccessTokenAsync(id.Value, CancellationToken.None);
        Assert.True(token.IsSuccess, token.Error?.Message);
        Assert.Equal("synthetic-visitor-token", token.Value);
        Assert.Equal(0, await ReadPlaintextTokenColumnCountAsync(host));
    }

    [Fact]
    public async Task StaleConversationAppendReturnsFailure()
    {
        await using var host = await ConversationIntegrationTestHost.StartAsync(fixture.ConnectionString);
        var generator = host.Services.GetRequiredService<IConversationIdGenerator>();
        var repository = host.Services.GetRequiredService<IConversationEventRepository>();
        var id = await generator.NextConversationIdAsync(CancellationToken.None);
        Assert.True(id.IsSuccess, id.Error?.Message);
        host.AllowConversationForProjection(id.Value);

        var created = await CreateNewAggregateAsync(repository, id.Value, "synthetic-visitor-token");
        var firstAppend = await repository.AppendAsync(created, 0, CancellationToken.None);
        Assert.True(firstAppend.IsSuccess, firstAppend.Error?.Message);

        var firstLoaded = await repository.LoadAsync(id.Value, CancellationToken.None);
        var secondLoaded = await repository.LoadAsync(id.Value, CancellationToken.None);
        Assert.True(firstLoaded.IsSuccess, firstLoaded.Error?.Message);
        Assert.True(secondLoaded.IsSuccess, secondLoaded.Error?.Message);

        var firstUpdateId = Guid.NewGuid();
        var secondUpdateId = Guid.NewGuid();
        var firstPayload = await ProtectMessageAsync(repository, generator, id.Value, firstUpdateId, "first");
        var secondPayload = await ProtectMessageAsync(repository, generator, id.Value, secondUpdateId, "second");
        Assert.True(firstPayload.IsSuccess, firstPayload.Error?.Message);
        Assert.True(secondPayload.IsSuccess, secondPayload.Error?.Message);

        var firstChange = firstLoaded.Value.CreateMessage(
            0,
            false,
            ConversationAggregate.UserMessageType,
            firstUpdateId,
            firstPayload.Value,
            Now.AddMinutes(1));
        var secondChange = secondLoaded.Value.CreateMessage(
            0,
            false,
            ConversationAggregate.UserMessageType,
            secondUpdateId,
            secondPayload.Value,
            Now.AddMinutes(2));
        Assert.True(firstChange.IsSuccess, firstChange.Error?.Message);
        Assert.True(secondChange.IsSuccess, secondChange.Error?.Message);

        var firstUpdate = await repository.AppendAsync(firstLoaded.Value, 1, CancellationToken.None);
        var staleUpdate = await repository.AppendAsync(secondLoaded.Value, 1, CancellationToken.None);

        Assert.True(firstUpdate.IsSuccess, firstUpdate.Error?.Message);
        Assert.True(staleUpdate.IsFailure);
        Assert.True((await repository.WaitForProjectionAsync(ConversationAggregate.StreamId(id.Value), 2, default)).IsSuccess);
        var queries = host.Services.GetRequiredService<IConversationQueries>();
        Assert.Equal("first", Assert.Single((await queries.MessagesAsync(id.Value)).Value).Content);
    }

    [Fact]
    public void EventIdConversationIdVersionAndTypeAreAuthenticatedAsAssociatedData()
    {
        var protector = new AesGcmEventPayloadProtector();
        var key = RandomNumberGenerator.GetBytes(32);
        var plaintext = Encoding.UTF8.GetBytes("synthetic-protected-payload");
        var eventId = Guid.NewGuid();
        const string aggregateId = "42";
        const string eventType = ConversationCreatedEvent.EventName;
        const long aggregateVersion = 1;

        try
        {
            var payload = protector.Protect(
                ConversationAggregate.AggregateType,
                aggregateId,
                eventType,
                aggregateVersion,
                eventId,
                plaintext,
                key);
            var recovered = protector.Unprotect(
                ConversationAggregate.AggregateType,
                aggregateId,
                eventType,
                aggregateVersion,
                eventId,
                payload,
                key);

            Assert.True(recovered.IsSuccess, recovered.Error?.Message);
            Assert.Equal(plaintext, recovered.Value);
            Assert.True(protector.Unprotect(
                ConversationAggregate.AggregateType,
                aggregateId,
                eventType,
                aggregateVersion,
                Guid.NewGuid(),
                payload,
                key).IsFailure);
            Assert.True(protector.Unprotect(
                ConversationAggregate.AggregateType,
                "43",
                eventType,
                aggregateVersion,
                eventId,
                payload,
                key).IsFailure);
            Assert.True(protector.Unprotect(
                ConversationAggregate.AggregateType,
                aggregateId,
                eventType,
                aggregateVersion + 1,
                eventId,
                payload,
                key).IsFailure);
            Assert.True(protector.Unprotect(
                ConversationAggregate.AggregateType,
                aggregateId,
                "conversation.metadata_updated",
                aggregateVersion,
                eventId,
                payload,
                key).IsFailure);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    [Fact]
    public void OriginalProtectorMethodsStillRoundTripIdentityPayloads()
    {
        var protector = new AesGcmEventPayloadProtector();
        var key = RandomNumberGenerator.GetBytes(32);
        var plaintext = Encoding.UTF8.GetBytes("synthetic-identity-payload");

        try
        {
            var payload = protector.Protect(
                "user",
                "42",
                "user.created",
                1,
                plaintext,
                key);
            var recovered = protector.Unprotect(
                "user",
                "42",
                "user.created",
                1,
                payload,
                key);

            Assert.True(recovered.IsSuccess, recovered.Error?.Message);
            Assert.Equal(plaintext, recovered.Value);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static async Task<ConversationAggregate> CreateNewAggregateAsync(
        IConversationEventRepository repository,
        long conversationId,
        string accessToken)
    {
        var eventId = Guid.NewGuid();
        var payload = await repository.ProtectPayloadAsync(
            conversationId,
            eventId,
            1,
            ConversationCreatedEvent.EventName,
            JsonSerializer.SerializeToUtf8Bytes(
                new ConversationCreatedPayload(7, accessToken, null, null, null, null, null, null, null, null),
                JsonOptions),
            CancellationToken.None);
        Assert.True(payload.IsSuccess, payload.Error?.Message);

        var aggregate = ConversationAggregate.Create(
            conversationId,
            null,
            Now,
            eventId,
            payload.Value);
        Assert.True(aggregate.IsSuccess, aggregate.Error?.Message);
        return aggregate.Value;
    }

    private static async Task<Compendium.Core.Results.Result<ProtectedPayload>> ProtectMessageAsync(
        IConversationEventRepository repository,
        IConversationIdGenerator generator,
        long conversationId,
        Guid eventId,
        string content) =>
        await repository.ProtectPayloadAsync(
            conversationId,
            eventId,
            2,
            ConversationMessageCreatedEvent.EventName,
            JsonSerializer.SerializeToUtf8Bytes(
                new MessageCreatedPayload((await generator.NextMessageIdAsync(default)).Value,
                    content, null, null, null, null, null),
                JsonOptions),
            CancellationToken.None);

    private static async Task WaitForCompetingAppendStateAsync(
        ConversationIntegrationTestHost host,
        string streamId,
        CancellationToken cancellationToken)
    {
        using var lockWaitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var lockWait = WaitForAdvisoryLockWaiterAsync(
            host.Services.GetRequiredService<NpgsqlDataSource>(),
            streamId,
            lockWaitCancellation.Token);
        var keyReadPaused = host.ConversationDataKeyReadPaused.WaitAsync(cancellationToken);
        var completed = await Task.WhenAny(lockWait, keyReadPaused);
        if (completed == keyReadPaused)
        {
            await keyReadPaused;
            lockWaitCancellation.Cancel();
            try
            {
                await lockWait;
            }
            catch (OperationCanceledException) when (lockWaitCancellation.IsCancellationRequested)
            {
            }

            return;
        }

        await lockWait;
    }

    private static async Task WaitForAdvisoryLockWaiterAsync(
        NpgsqlDataSource dataSource,
        string streamId,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand(
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_locks
                    WHERE locktype = 'advisory'
                        AND granted = false
                        AND objsubid = 1
                        AND ((classid::bigint << 32) | objid::bigint)
                            = hashtextextended(@streamId, 0)
                )
                """,
                connection);
            command.Parameters.AddWithValue("streamId", streamId);
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
        }
    }

    private static async Task<long> ReadConversationDataKeyCountAsync(
        ConversationIntegrationTestHost host,
        long conversationId)
    {
        await using var connection = await host.Services.GetRequiredService<NpgsqlDataSource>()
            .OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM aggregate_data_keys
            WHERE aggregate_type = 'conversation' AND aggregate_id = @aggregateId
            """,
            connection);
        command.Parameters.AddWithValue(
            "aggregateId",
            conversationId.ToString(CultureInfo.InvariantCulture));
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> ReadPlaintextTokenColumnCountAsync(ConversationIntegrationTestHost host)
    {
        await using var connection = await host.Services.GetRequiredService<NpgsqlDataSource>()
            .OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM information_schema.columns
            WHERE table_schema = current_schema()
                AND table_name = 'conversations'
                AND column_name ILIKE '%token%'
                AND column_name NOT ILIKE '%hash%'
            """,
            connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class TwoPartyAppendBarrierRepository(IConversationEventRepository inner)
        : IConversationEventRepository
    {
        private readonly TaskCompletionSource _bothAppending =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _appendCount;

        public Task<Result<ConversationAggregate>> LoadAsync(
            long conversationId,
            CancellationToken cancellationToken) =>
            inner.LoadAsync(conversationId, cancellationToken);

        public Task<Result<bool>> HasAiReplyAsync(
            long conversationId,
            long sourceMessageId,
            CancellationToken cancellationToken) =>
            inner.HasAiReplyAsync(conversationId, sourceMessageId, cancellationToken);

        public async Task<Result> AppendAsync(
            ConversationAggregate aggregate,
            long expectedVersion,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _appendCount) == 2)
            {
                _bothAppending.TrySetResult();
            }

            await _bothAppending.Task.WaitAsync(cancellationToken);
            return await inner.AppendAsync(aggregate, expectedVersion, cancellationToken);
        }

        public Task<Result<string>> ReadVisitorAccessTokenAsync(
            long conversationId,
            CancellationToken cancellationToken) =>
            inner.ReadVisitorAccessTokenAsync(conversationId, cancellationToken);

        public Task<Result<ProtectedPayload>> ProtectPayloadAsync(
            long conversationId,
            Guid eventId,
            long aggregateVersion,
            string eventType,
            ReadOnlyMemory<byte> plaintext,
            CancellationToken cancellationToken) =>
            inner.ProtectPayloadAsync(
                conversationId,
                eventId,
                aggregateVersion,
                eventType,
                plaintext,
                cancellationToken);

        public Task<Result> WaitForProjectionAsync(
            string streamId,
            long version,
            CancellationToken cancellationToken) =>
            inner.WaitForProjectionAsync(streamId, version, cancellationToken);
    }
}
