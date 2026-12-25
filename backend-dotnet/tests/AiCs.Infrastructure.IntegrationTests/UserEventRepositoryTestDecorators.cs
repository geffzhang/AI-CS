using System.Reflection;
using AiCs.Application.Users;
using AiCs.Domain.Users;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.Persistence;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Results;
using Microsoft.Extensions.DependencyInjection;

namespace AiCs.Infrastructure.IntegrationTests;

internal static class UserEventRepositoryTestDecorators
{
    public static void DecorateUserEventRepository(
        IServiceCollection services,
        Func<IServiceProvider, UserEventRepository, IUserEventRepository> decorate) =>
        Decorate(
            services,
            typeof(IUserEventRepository),
            (provider, instance) => decorate(provider, (UserEventRepository)instance));

    public static void DecorateEventStore(
        IServiceCollection services,
        Func<IServiceProvider, IEventStore, IEventStore> decorate) =>
        Decorate(services, typeof(IEventStore), (provider, instance) => decorate(provider, (IEventStore)instance));

    private static void Decorate(
        IServiceCollection services,
        Type serviceType,
        Func<IServiceProvider, object, object> decorate)
    {
        var descriptor = services.Last(item => item.ServiceType == serviceType);
        services.Remove(descriptor);
        services.Add(new ServiceDescriptor(
            serviceType,
            provider => decorate(provider, CreateService(provider, descriptor)),
            descriptor.Lifetime));
    }

    private static object CreateService(IServiceProvider provider, ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is not null)
        {
            return descriptor.ImplementationInstance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return descriptor.ImplementationFactory(provider);
        }

        if (descriptor.ImplementationType is not null)
        {
            return ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType);
        }

        throw new InvalidOperationException($"Could not resolve the original {descriptor.ServiceType} service.");
    }
}

internal sealed class DelegatingUserEventRepository(
    IUserEventRepository inner,
    Func<string?, long?, CancellationToken, Task>? beforeSnapshot = null,
    Func<string?, IdentityWriteSnapshot, CancellationToken, Task>? afterSnapshot = null) : IUserEventRepository
{
    public Task<Result<UserAggregate>> LoadAsync(long id, CancellationToken cancellationToken) =>
        inner.LoadAsync(id, cancellationToken);

    public Task<Result> AppendAsync(
        UserAggregate aggregate,
        long expectedVersion,
        CancellationToken cancellationToken) =>
        inner.AppendAsync(aggregate, expectedVersion, cancellationToken);

    public async Task<Result<IdentityWriteSnapshot>> ReadWriteSnapshotAsync(
        string? username,
        long? userId,
        long? callerId,
        CancellationToken cancellationToken)
    {
        if (beforeSnapshot is not null)
        {
            await beforeSnapshot(username, userId, cancellationToken).ConfigureAwait(false);
        }

        var result = await inner.ReadWriteSnapshotAsync(username, userId, callerId, cancellationToken)
            .ConfigureAwait(false);
        if (result.IsSuccess && afterSnapshot is not null)
        {
            await afterSnapshot(username, result.Value, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    public Task<Result<ProtectedPayload>> CreateProtectedPayloadAsync(
        long userId,
        string eventType,
        long userVersion,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken cancellationToken) =>
        inner.CreateProtectedPayloadAsync(userId, eventType, userVersion, plaintext, cancellationToken);

    public Task<Result<ProtectedPayload>> ProtectPayloadAsync(
        long userId,
        string eventType,
        long userVersion,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken cancellationToken) =>
        inner.ProtectPayloadAsync(userId, eventType, userVersion, plaintext, cancellationToken);

    public Task<Result> CleanupUncommittedDataKeyAsync(long userId, CancellationToken cancellationToken) =>
        inner.CleanupUncommittedDataKeyAsync(userId, cancellationToken);

    public Task<Result> WaitForProjectionAsync(long streamVersion, CancellationToken cancellationToken) =>
        inner.WaitForProjectionAsync(streamVersion, cancellationToken);
}

internal sealed class MatchingSnapshotBarrier(int participants)
{
    private readonly object _sync = new();
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrivals;
    private long? _firstVersion;

    public bool SameHead { get; private set; }

    public async Task WaitForMatchingHeadAsync(long streamVersion, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_arrivals >= participants)
            {
                return;
            }

            _arrivals++;
            if (_firstVersion is null)
            {
                _firstVersion = streamVersion;
            }
            else if (_firstVersion.Value != streamVersion)
            {
                _released.TrySetException(new InvalidOperationException(
                    $"Write snapshots observed different identity stream heads {_firstVersion} and {streamVersion}."));
            }

            if (_arrivals == participants && !_released.Task.IsFaulted)
            {
                SameHead = true;
                _released.TrySetResult();
            }
        }

        await _released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}

public class AppendThenFailureEventStoreProxy : DispatchProxy
{
    private IEventStore? _inner;
    private int _failureInjected;

    public bool FailureInjected => Volatile.Read(ref _failureInjected) > 0;

    public static IEventStore Wrap(IEventStore inner)
    {
        var proxy = Create<IEventStore, AppendThenFailureEventStoreProxy>();
        ((AppendThenFailureEventStoreProxy)(object)proxy).Initialize(inner);
        return proxy;
    }

    public void Initialize(IEventStore inner) => _inner = inner;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null || _inner is null)
        {
            throw new InvalidOperationException("The event store proxy was not initialized.");
        }

        var invocation = targetMethod.Invoke(_inner, args);
        if (targetMethod.Name != nameof(IEventStore.AppendEventsAsync))
        {
            return invocation;
        }

        return FailAfterSuccessfulAppendAsync((Task<Result>)invocation!);
    }

    private async Task<Result> FailAfterSuccessfulAppendAsync(Task<Result> appendTask)
    {
        var result = await appendTask.ConfigureAwait(false);
        if (!result.IsSuccess || Interlocked.Exchange(ref _failureInjected, 1) != 0)
        {
            return result;
        }

        return Result.Failure(Error.Failure(
            "test.event_store.outcome_unknown",
            "The test proxy discarded the successful append receipt."));
    }
}
