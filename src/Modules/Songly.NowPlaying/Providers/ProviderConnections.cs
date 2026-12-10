using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Songly.NowPlaying.Persistence;
using Songly.NowPlaying.Status;
using Songly.NowPlaying.Stream;
using StackExchange.Redis;

namespace Songly.NowPlaying.Providers;

/// <summary>Connecting and disconnecting a music service: the OAuth round trip through the browser, in two steps.</summary>
/// <remarks>
/// <para>
/// The browser comes back to the callback from the provider's redirect without our JWT, so the callback is
/// public and identifies the connection by a one-time <c>state</c>: random, kept in Redis with a short
/// lifetime, and used up by the first callback that brings it — whatever its result.
/// </para>
/// <para>
/// <b>The callback does not connect the account; the app does</b> (original ADR 0050). Nothing tied the return
/// to the person who started the connection: anyone could call <c>/connect</c> on their own account and send
/// the authorize URL to a victim. Spotify skips its consent screen for someone who agreed before, so the
/// victim's browser came back with <i>their</i> code, and the callback attached their Spotify to the sender's
/// account — which then read what the victim listens to. The state cannot close that, because the sender knows
/// it. So the callback puts the code under a new ticket that only the browser which went through Spotify
/// receives, and the app finishes with it — on the account that started, or not at all.
/// </para>
/// </remarks>
internal sealed partial class ProviderConnections(
    IConnectionMultiplexer redis,
    IMusicProvider provider,
    NowPlayingDbContext db,
    StatusStore statuses,
    StatusPublisher publisher,
    IOptions<NowPlayingOptions> options,
    ILogger<ProviderConnections> logger)
{
    private const string StateKeyPrefix = "now-playing:oauth-state:";
    private const string TicketKeyPrefix = "now-playing:oauth-ticket:";

    public async Task<string> BeginAsync(Guid userId)
    {
        var state = RandomToken();
        await redis.GetDatabase().StringSetAsync(StateKeyPrefix + state, userId.ToString(), options.Value.OAuthStateTtl);
        return provider.AuthorizeUrl(state);
    }

    /// <summary>
    /// The return from the provider: uses the state up and keeps the code under a new one-time ticket, which
    /// goes back to the app in the redirect.
    /// </summary>
    /// <remarks>
    /// The code waits unencrypted: without our client secret it cannot be exchanged for tokens, and it lives
    /// minutes. Exchanging it here instead would mean keeping the tokens — the long-lived refresh token among
    /// them — in Redis until the app confirms.
    /// </remarks>
    public async Task<string> AcceptAuthorizationAsync(string state, string authorizationCode)
    {
        var userId = await redis.GetDatabase().StringGetDeleteAsync(StateKeyPrefix + state);
        if (userId.IsNullOrEmpty)
        {
            throw new InvalidOAuthStateException();
        }

        var ticket = RandomToken();
        var pending = JsonSerializer.Serialize(new PendingConnection(Guid.Parse(userId.ToString()), authorizationCode));
        await redis.GetDatabase().StringSetAsync(TicketKeyPrefix + ticket, pending, options.Value.OAuthTicketTtl);
        return ticket;
    }

    /// <summary>
    /// Finishes the connection, only on the account that started it. With a link sent to a victim, the ticket
    /// lands in the victim's app, signed in to the victim's account, so the comparison refuses it. The ticket is
    /// gone after the first attempt, a failed one too: a ticket that might have leaked stops working.
    /// </summary>
    public async Task CompleteAsync(Guid userId, string ticket, CancellationToken cancellationToken)
    {
        var value = await redis.GetDatabase().StringGetDeleteAsync(TicketKeyPrefix + ticket);
        if (value.IsNullOrEmpty)
        {
            throw new InvalidConnectTicketException();
        }

        var pending = JsonSerializer.Deserialize<PendingConnection>(value.ToString())!;
        if (pending.UserId != userId)
        {
            // A trace of an attempt to take over someone's Spotify: both accounts, nothing else.
            LogForeignTicket(pending.UserId, userId);
            throw new InvalidConnectTicketException();
        }

        await provider.ConnectAsync(userId, pending.Code, cancellationToken);
    }

    /// <summary>The provider came back without a code (consent refused, or its error). The state is used up at once, so it cannot be put into the callback again for the rest of its lifetime.</summary>
    public Task AbandonAsync(string state) => redis.GetDatabase().KeyDeleteAsync(StateKeyPrefix + state);

    /// <summary>
    /// Idempotent. A manual status stays — it does not depend on the provider — and while it does, the
    /// user still "plays" something, so "stopped listening" would be a lie.
    /// </summary>
    public async Task DisconnectAsync(Guid userId, CancellationToken cancellationToken)
    {
        await db.Links.Where(l => l.UserId == userId && l.Provider == provider.Name).ExecuteDeleteAsync(cancellationToken);
        await statuses.ForgetProviderAsync(userId);
        if (await statuses.ManualAsync(userId) is null)
        {
            await publisher.PublishStoppedAsync(userId);
        }
    }

    private static string RandomToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [LoggerMessage(Level = LogLevel.Warning, Message = "A Spotify connection ticket from another account's flow: flow owner {FlowOwnerId}, caller {CallerId}")]
    private partial void LogForeignTicket(Guid flowOwnerId, Guid callerId);

    private sealed record PendingConnection(Guid UserId, string Code);
}
