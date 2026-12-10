using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Songly.Common.Web;
using Songly.Notification.Domain;

namespace Songly.Notification.Push;

/// <summary>
/// Pushes go out in the background (original ADR 0051): the request that made the notification only queues it,
/// and two workers do the reads (devices, blocks, suspensions, names) and talk to FCM.
/// </summary>
/// <remarks>
/// <para>
/// A like used to wait for FCM — up to the sender's timeout per device — before it answered. In the original
/// the request also held its database connections all that time, which with enough likes at once emptied the
/// pool; here EF Core returns a connection after every command, so what remained was the wait itself, paid by
/// whoever happened to make the notification.
/// </para>
/// <para>
/// The queue is bounded. Full, it drops the push with <c>songly.push.deliveries{outcome="dropped"}</c> — never
/// the request. The inbox already has the notification, so only the ring is lost, not the information. Every
/// push runs in a DI scope of its own, logged under the request id of the request that queued it; on shutdown the
/// workers finish what was accepted.
/// </para>
/// </remarks>
internal sealed partial class PushQueue : BackgroundService
{
    private const int Workers = 2;
    private const int Capacity = 1000;

    private readonly Channel<QueuedPush> _queue = Channel.CreateBounded<QueuedPush>(new BoundedChannelOptions(Capacity)
    {
        SingleWriter = false,
        SingleReader = false,
    });

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<PushQueue> _logger;
    private readonly Counter<long> _deliveries;

    public PushQueue(IServiceScopeFactory scopes, IMeterFactory meterFactory, ILogger<PushQueue> logger)
    {
        _scopes = scopes;
        _logger = logger;
        _deliveries = meterFactory.Create(PushNotifier.MeterName).CreateCounter<long>(PushNotifier.DeliveriesMetric);
    }

    public void Enqueue(UserNotification notification)
    {
        if (!_queue.Writer.TryWrite(new QueuedPush(notification, RequestCorrelation.Current)))
        {
            _deliveries.Add(1, new KeyValuePair<string, object?>("outcome", "dropped"));
            LogDropped(notification.UserId);
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        // Accept nothing new; the workers finish what is already queued.
        _queue.Writer.TryComplete();
        return base.StopAsync(cancellationToken);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => DeliverQueuedAsync()));

    private async Task DeliverQueuedAsync()
    {
        // Not the stopping token: reading ends when StopAsync completes the queue, so whatever was accepted
        // before shutdown still goes out. PushNotifier catches its own failures.
        await foreach (var push in _queue.Reader.ReadAllAsync(CancellationToken.None))
        {
            using var logScope = push.RequestId is null
                ? null
                : _logger.BeginScope(new Dictionary<string, object> { [RequestCorrelation.LogProperty] = push.RequestId });
            await using var scope = _scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<PushNotifier>().NotifyAsync(push.Notification, CancellationToken.None);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The push queue is full — a push to {UserId} is dropped")]
    private partial void LogDropped(Guid userId);

    private sealed record QueuedPush(UserNotification Notification, string? RequestId);
}

/// <summary>Where a new inbox entry's push goes: the background queue, or — in the shared test instance — right here.</summary>
internal sealed class PushDelivery(PushQueue queue, PushNotifier notifier, IOptions<PushDeviceOptions> options)
{
    public Task DeliverAsync(UserNotification notification, CancellationToken cancellationToken)
    {
        if (!options.Value.AsyncDelivery)
        {
            return notifier.NotifyAsync(notification, cancellationToken);
        }

        queue.Enqueue(notification);
        return Task.CompletedTask;
    }
}
