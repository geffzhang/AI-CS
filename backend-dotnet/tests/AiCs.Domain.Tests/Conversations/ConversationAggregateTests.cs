using AiCs.Domain.Conversations;
using AiCs.Domain.Conversations.Events;
using AiCs.Domain.Users.Events;

namespace AiCs.Domain.Tests.Conversations;

public sealed class ConversationAggregateTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 30, 2, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void CreateRequiresPositiveId(long id)
    {
        var result = ConversationAggregate.Create(
            id,
            chatMode: null,
            Now,
            Payload,
            InitialMessages);

        Assert.True(result.IsFailure);
    }

    [Fact]
    public void CreateDefaultsToHumanAndEmitsInitialSystemAndSourceMessages()
    {
        var result = ConversationAggregate.Create(
            42,
            chatMode: null,
            Now,
            Payload,
            InitialMessages);

        Assert.True(result.IsSuccess, result.Error?.Message);
        var conversation = result.Value;
        Assert.Equal("open", conversation.State.Status);
        Assert.Equal("human", conversation.State.ChatMode);
        Assert.Equal("conversation:42", ConversationAggregate.StreamId(conversation.Id));
        Assert.Equal(3, conversation.AggregateVersion);
        Assert.Collection(
            conversation.PendingEvents,
            item => Assert.IsType<ConversationCreatedEvent>(item),
            item =>
            {
                var message = Assert.IsType<ConversationMessageCreatedEvent>(item);
                Assert.Equal("system_message", message.MessageType);
                Assert.Equal(Payload, message.ProtectedPayload);
            },
            item =>
            {
                var message = Assert.IsType<ConversationMessageCreatedEvent>(item);
                Assert.Equal("system_message", message.MessageType);
                Assert.Equal(Payload, message.ProtectedPayload);
            });
    }

    [Fact]
    public void ContactUpdateIgnoresAbsentFieldsAndAcceptsPresentEmptyValue()
    {
        var conversation = CreateConversation();

        var absent = conversation.UpdateContact(
            [],
            protectedPayload: null,
            Now.AddMinutes(1));

        Assert.True(absent.IsSuccess, absent.Error?.Message);
        Assert.Empty(absent.Value);
        Assert.Empty(conversation.PendingEvents.Skip(3));

        var suppliedEmptyEmail = conversation.UpdateContact(
            [ConversationContactField.Email],
            Payload,
            Now.AddMinutes(2));

        Assert.True(suppliedEmptyEmail.IsSuccess, suppliedEmptyEmail.Error?.Message);
        var updated = Assert.IsType<ConversationContactUpdatedEvent>(Assert.Single(suppliedEmptyEmail.Value));
        Assert.Equal(["email"], updated.UpdatedFields);
        Assert.Equal(Payload, updated.ProtectedPayload);
    }

    [Fact]
    public void AgentCannotSendMessageToClosedConversation()
    {
        var conversation = CreateConversation();
        Assert.True(conversation.Close(Now.AddMinutes(1)).IsSuccess);
        var version = conversation.AggregateVersion;

        var result = conversation.CreateMessage(
            senderId: 7,
            senderIsAgent: true,
            messageType: "user_message",
            protectedPayload: Payload,
            occurredOn: Now.AddMinutes(2));

        Assert.True(result.IsFailure);
        Assert.Equal("closed", conversation.State.Status);
        Assert.Equal(version, conversation.AggregateVersion);
    }

    [Fact]
    public void VisitorMessageReopensClosedConversation()
    {
        var conversation = CreateConversation();
        Assert.True(conversation.Close(Now.AddMinutes(1)).IsSuccess);

        var result = conversation.CreateMessage(
            senderId: 0,
            senderIsAgent: false,
            messageType: "user_message",
            protectedPayload: Payload,
            occurredOn: Now.AddMinutes(2));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("open", conversation.State.Status);
        Assert.IsType<ConversationMessageCreatedEvent>(Assert.Single(result.Value));
    }

    [Fact]
    public void FirstAgentMessageAssignsAnUnsetAgent()
    {
        var conversation = CreateConversation();

        var result = conversation.CreateMessage(
            senderId: 7,
            senderIsAgent: true,
            messageType: "user_message",
            protectedPayload: Payload,
            occurredOn: Now.AddMinutes(1));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(7, conversation.State.AgentId);
    }

    [Fact]
    public void MessageTypeCannotCarrySensitiveMessageContent()
    {
        var conversation = CreateConversation();
        var version = conversation.AggregateVersion;

        var result = conversation.CreateMessage(
            senderId: 0,
            senderIsAgent: false,
            messageType: "private message body",
            protectedPayload: Payload,
            occurredOn: Now.AddMinutes(1));

        Assert.True(result.IsFailure);
        Assert.Equal(version, conversation.AggregateVersion);
    }

    [Fact]
    public void RepeatedCloseDoesNotEmitAnotherEvent()
    {
        var conversation = CreateConversation();

        var first = conversation.Close(Now.AddMinutes(1));
        var versionAfterFirstClose = conversation.AggregateVersion;
        var second = conversation.Close(Now.AddMinutes(2));

        Assert.True(first.IsSuccess, first.Error?.Message);
        Assert.True(second.IsSuccess, second.Error?.Message);
        Assert.Single(first.Value);
        Assert.Empty(second.Value);
        Assert.Equal(versionAfterFirstClose, conversation.AggregateVersion);
    }

    [Fact]
    public void ReadStateDoesNotEmitEventWhenThereAreNoEligibleUnreadMessageIds()
    {
        var conversation = CreateConversation();

        var result = conversation.MarkMessagesRead(
            [],
            readerIsAgent: true,
            readAt: Now.AddMinutes(1));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Empty(result.Value);
        Assert.Empty(conversation.PendingEvents.Skip(3));
    }

    [Fact]
    public void RestoreRequiresConversationEventsInAggregateVersionOrder()
    {
        var conversation = CreateConversation();

        var restored = ConversationAggregate.Restore(42, conversation.PendingEvents);
        var outOfOrder = ConversationAggregate.Restore(
            42,
            [
                conversation.PendingEvents[0],
                conversation.PendingEvents[2],
                conversation.PendingEvents[1]
            ]);

        Assert.True(restored.IsSuccess, restored.Error?.Message);
        Assert.Equal(conversation.AggregateVersion, restored.Value.AggregateVersion);
        Assert.Empty(restored.Value.PendingEvents);
        Assert.True(outOfOrder.IsFailure);
    }

    [Fact]
    public void EventsCarryConversationIdentityAndVersionMetadata()
    {
        var conversation = CreateConversation();

        Assert.Collection(
            conversation.PendingEvents.Cast<ConversationDomainEvent>(),
            first => AssertEventMetadata(first, 1),
            second => AssertEventMetadata(second, 2),
            third => AssertEventMetadata(third, 3));
    }

    [Fact]
    public void EventPropertiesKeepSensitiveValuesInsideProtectedPayload()
    {
        var conversation = CreateConversation();
        var protectedEventTypes = new[]
        {
            typeof(ConversationCreatedEvent),
            typeof(ConversationMetadataUpdatedEvent),
            typeof(ConversationContactUpdatedEvent),
            typeof(ConversationMessageCreatedEvent)
        };
        var sensitivePropertyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "VisitorId",
            "AccessToken",
            "Website",
            "Referrer",
            "Browser",
            "OperatingSystem",
            "Language",
            "IpAddress",
            "Location",
            "Email",
            "Phone",
            "Notes",
            "Content",
            "FileUrl",
            "FileType",
            "FileName",
            "FileSize",
            "MimeType"
        };

        foreach (var eventType in protectedEventTypes)
        {
            var eventProperties = eventType.GetProperties().Select(property => property.Name);
            Assert.Empty(eventProperties.Intersect(sensitivePropertyNames, StringComparer.OrdinalIgnoreCase));
        }

        Assert.All(
            conversation.PendingEvents.OfType<ConversationMessageCreatedEvent>(),
            item => Assert.NotNull(item.ProtectedPayload));
    }

    private static ConversationAggregate CreateConversation()
    {
        var result = ConversationAggregate.Create(
            42,
            "human",
            Now,
            Payload,
            InitialMessages);

        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    private static IReadOnlyList<ConversationInitialMessage> InitialMessages =>
    [
        new("system_message", Payload),
        new("system_message", Payload)
    ];

    private static ProtectedPayload Payload => new(1, "nonce", "ciphertext", "tag");

    private static void AssertEventMetadata(ConversationDomainEvent domainEvent, long expectedVersion)
    {
        Assert.Equal(42, domainEvent.ConversationId);
        Assert.Equal("conversation:42", domainEvent.AggregateId);
        Assert.Equal("conversation", domainEvent.AggregateType);
        Assert.Equal(expectedVersion, domainEvent.AggregateVersion);
        Assert.Equal(1, domainEvent.EventVersion);
        Assert.NotEqual(Guid.Empty, domainEvent.EventId);
        Assert.Equal(Now, domainEvent.OccurredOn);
    }
}
