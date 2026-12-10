using System.Collections.Concurrent;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Songly.Common.Push;

namespace Songly.IntegrationTests;

/// <summary>
/// Records every push by device token, in front of the application's own push channel — like the mail
/// recorder. A token marked unregistered answers the way FCM does for a phone that is gone.
/// </summary>
public sealed class RecordingPushSender(IPushSender inner) : IPushSender
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<PushMessage>> _sent = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _unregistered = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TimeSpan> _delays = new(StringComparer.Ordinal);

    public async Task SendAsync(PushMessage message, CancellationToken cancellationToken)
    {
        if (_unregistered.ContainsKey(message.Token))
        {
            throw new InvalidPushTokenException("FCM does not know this device");
        }

        if (_delays.TryGetValue(message.Token, out var delay))
        {
            await Task.Delay(delay, cancellationToken);
        }

        _sent.GetOrAdd(message.Token, _ => new ConcurrentQueue<PushMessage>()).Enqueue(message);
        await inner.SendAsync(message, cancellationToken);
    }

    public IReadOnlyList<PushMessage> SentTo(string token) =>
        _sent.TryGetValue(token, out var pushes) ? pushes.ToList() : [];

    public void MarkUnregistered(string token) => _unregistered[token] = true;

    /// <summary>A slow push server for this device — per token, so tests running in parallel do not slow down.</summary>
    public void DelaySendsTo(string token, TimeSpan delay) => _delays[token] = delay;

    /// <summary>Wraps whatever the application registered as its push channel.</summary>
    public static void Install(IServiceCollection services)
    {
        var channel = services.Last(descriptor => descriptor.ServiceType == typeof(IPushSender));
        services.Remove(channel);
        services.AddSingleton(provider => new RecordingPushSender(
            (IPushSender)(channel.ImplementationInstance
                ?? channel.ImplementationFactory?.Invoke(provider)
                ?? ActivatorUtilities.CreateInstance(provider, channel.ImplementationType!))));
        services.AddSingleton<IPushSender>(provider => provider.GetRequiredService<RecordingPushSender>());
    }
}

public static class RecordingPushSenderExtensions
{
    public static RecordingPushSender PushesOf(this WebApplicationFactory<Program> app) =>
        app.Services.GetRequiredService<RecordingPushSender>();
}
