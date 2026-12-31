using AiCs.Domain.Conversations;
using AiCs.Domain.Conversations.Events;
using AiCs.Domain.Users.Events;

namespace AiCs.Domain.Tests.Conversations;

public sealed class ConversationAggregateTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 30, 2, 0, 0, TimeSpan.Zero);

    private static readonly Guid CreatedEventId = Guid.Parse("a6fe70b5-1271-422b-b923-9176062487b5");
    private static readonly Guid InitialMessageOneId = Guid.Parse("2992a61b-a223-4e50-ae34-68f7627ebbb6");
    private static readonly Guid InitialMessageTwoId = Guid.Parse("a0ec3031-aec3-4c0d-8947-dfa969027d12");

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void CreateRequiresPositiveId(long id)
    {
        var result = ConversationAggregate.Create(
            id,
            chatMode: null,
            Now,
            CreatedEventId,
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
            CreatedEventId,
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
            item => Assert.Equal(CreatedEventId, Assert.IsType<ConversationCreatedEvent>(item).EventId),
            item =>
            {
                var message = Assert.IsType<ConversationMessageCreatedEvent>(item);
                Assert.Equal(InitialMessageOneId, message.EventId);
                Assert.Equal("system_message", message.MessageType);
                Assert.Equal(Payload, message.ProtectedPayload);
            },
            item =>
            {
                var message = Assert.IsType<ConversationMessageCreatedEvent>(item);
                Assert.Equal(InitialMessageTwoId, message.EventId);
                Assert.Equal("system_message", message.MessageType);
                Assert.Equal(Payload, message.ProtectedPayload);
            });
    }

    [Fact]
    public void AiModeRequiresASelectedConfiguration()
    {
        var result = ConversationAggregate.Create(
            42,
            chatMode: "ai",
            Now,
            CreatedEventId,
            Payload,
            InitialMessages);

        Assert.True(result.IsFailure);
        Assert.Equal("conversation.create.ai_config_required", result.Error.Code);
    }

    [Fact]
    public void ContactUpdateIgnoresAbsentFieldsAndAcceptsPresentEmptyValue()
    {
        var conversation = CreateConversation();

        var absent = conversation.UpdateContact(
            [],
            Guid.Empty,
            null,
            Now.AddMinutes(1));

        Assert.True(absent.IsSuccess, absent.Error?.Message);
        Assert.Empty(absent.Value);
        Assert.Empty(conversation.PendingEvents.Skip(3));

        var suppliedEmptyEmail = conversation.UpdateContact(
            [ConversationContactField.Email],
            InitialMessageOneId,
            Payload,
            Now.AddMinutes(2));

        Assert.True(suppliedEmptyEmail.IsSuccess, suppliedEmptyEmail.Error?.Message);
        var updated = Assert.IsType<ConversationContactUpdatedEvent>(Assert.Single(suppliedEmptyEmail.Value));
        Assert.Equal(["email"], updated.UpdatedFields);
        Assert.Equal(InitialMessageOneId, updated.EventId);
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
            eventId: InitialMessageOneId,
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
            eventId: InitialMessageOneId,
            protectedPayload: Payload,
            occurredOn: Now.AddMinutes(2));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("open", conversation.State.Status);
        Assert.Equal(InitialMessageOneId, Assert.IsType<ConversationMessageCreatedEvent>(Assert.Single(result.Value)).EventId);
    }

    [Fact]
    public void FirstAgentMessageAssignsAnUnsetAgent()
    {
        var conversation = CreateConversation();

        var result = conversation.CreateMessage(
            senderId: 7,
            senderIsAgent: true,
            messageType: "user_message",
            eventId: InitialMessageOneId,
            protectedPayload: Payload,
            occurredOn: Now.AddMinutes(1));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(7, conversation.State.AgentId);
    }

    [Fact]
    public void AiReplyUsesAgentSenderZeroAndRestoresFromItsMessageEvent()
    {
        var created = ConversationAggregate.Create(
            42,
            ConversationAggregate.AiChatMode,
            Now,
            CreatedEventId,
            Payload,
            aiConfigId: 9001);
        Assert.True(created.IsSuccess, created.Error?.Message);
        var conversation = created.Value;
        Assert.True(conversation.ChangeChatMode(
            ConversationAggregate.HumanChatMode,
            null,
            InitialMessageOneId,
            Now.AddMinutes(1)).IsSuccess);

        var reply = conversation.CreateAiReply(
            123,
            InitialMessageOneId,
            Payload,
            Now.AddMinutes(2));

        Assert.True(reply.IsSuccess, reply.Error?.Message);
        var message = Assert.IsType<ConversationMessageCreatedEvent>(Assert.Single(reply.Value));
        Assert.Equal(0, message.SenderId);
        Assert.True(message.SenderIsAgent);
        Assert.Equal(ConversationAggregate.UserMessageType, message.MessageType);
        Assert.True(message.IsAiReply);
        var restored = ConversationAggregate.Restore(42, conversation.PendingEvents);
        Assert.True(restored.IsSuccess, restored.Error?.Message);
        Assert.Equal(conversation.AggregateVersion, restored.Value.AggregateVersion);
    }

    [Fact]
    public void OrdinaryAgentMessagesStillRequireAnAgentId()
    {
        var humanConversation = CreateConversation();
        var ordinaryAgentMessage = humanConversation.CreateMessage(
            senderId: 0,
            senderIsAgent: true,
            messageType: ConversationAggregate.UserMessageType,
            eventId: InitialMessageTwoId,
            protectedPayload: Payload,
            occurredOn: Now.AddMinutes(1));

        Assert.True(ordinaryAgentMessage.IsFailure);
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
            eventId: InitialMessageOneId,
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
    public void PayloadEventsUseCallerSuppliedEventIds()
    {
        var conversation = CreateConversation();
        var metadataEventId = Guid.Parse("aa0bd450-bebb-46c4-a974-6c55f29f674b");
        var contactEventId = Guid.Parse("3a641ce6-6b46-4ee4-b8ed-68074591f93f");
        var messageEventId = Guid.Parse("c995ee9b-c533-4306-9219-4c6fc31d2165");

        var metadata = conversation.UpdateMetadata(
            [ConversationMetadataField.Website],
            metadataEventId,
            Payload,
            Now.AddMinutes(1));
        var contact = conversation.UpdateContact(
            [ConversationContactField.Email],
            contactEventId,
            Payload,
            Now.AddMinutes(2));
        var message = conversation.CreateMessage(
            senderId: 0,
            senderIsAgent: false,
            messageType: "user_message",
            eventId: messageEventId,
            protectedPayload: Payload,
            occurredOn: Now.AddMinutes(3));

        Assert.True(metadata.IsSuccess, metadata.Error?.Message);
        Assert.True(contact.IsSuccess, contact.Error?.Message);
        Assert.True(message.IsSuccess, message.Error?.Message);
        Assert.Equal(metadataEventId, Assert.IsType<ConversationMetadataUpdatedEvent>(Assert.Single(metadata.Value)).EventId);
        Assert.Equal(contactEventId, Assert.IsType<ConversationContactUpdatedEvent>(Assert.Single(contact.Value)).EventId);
        Assert.Equal(messageEventId, Assert.IsType<ConversationMessageCreatedEvent>(Assert.Single(message.Value)).EventId);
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
            CreatedEventId,
            Payload,
            InitialMessages);

        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    private static IReadOnlyList<ConversationInitialMessage> InitialMessages =>
    [
        new(InitialMessageOneId, "system_message", Payload),
        new(InitialMessageTwoId, "system_message", Payload)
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
