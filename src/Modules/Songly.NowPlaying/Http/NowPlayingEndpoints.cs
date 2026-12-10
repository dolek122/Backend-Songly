using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Songly.Common.Web;
using Songly.NowPlaying.Providers;
using Songly.NowPlaying.Status;
using Songly.NowPlaying.Stream;
using Songly.Social.Contracts;

namespace Songly.NowPlaying.Http;

internal static class NowPlayingEndpoints
{
    public static void MapNowPlayingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var nowPlaying = endpoints.MapGroup("/api/v1/now-playing").WithTags("Now playing");

        nowPlaying.MapGet("/me", async Task<Results<Ok<NowPlayingStatusResponse>, NoContent>> (ClaimsPrincipal user, NowPlayingService service, CancellationToken cancellationToken) =>
            await service.MineAsync(user.GetUserId(), cancellationToken) is { } status ? TypedResults.Ok(status) : TypedResults.NoContent());

        nowPlaying.MapPost("/spotify/connect", async (ClaimsPrincipal user, ProviderConnections connections) =>
            new ConnectResponse(await connections.BeginAsync(user.GetUserId())));

        // Public: the browser comes back here from Spotify's redirect without our token; the one-time
        // state says which connection it is. Every result, errors included, ends in a redirect to the app
        // (original ADR 0038) — on the other side is a browser, not an API client, so a JSON error would be
        // a dead end for the user and a 204 a blank page. The only exception is a missing state: then this
        // is no return from the provider. Success does not connect the account yet (original ADR 0050): the
        // redirect carries a ticket the app finishes the connection with.
        nowPlaying.MapGet("/spotify/callback", async (string? state, string? code, string? error, ProviderConnections connections, IOptions<NowPlayingOptions> options, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrEmpty(state))
            {
                throw new MissingParameterException("state");
            }

            if (string.IsNullOrEmpty(code))
            {
                // Refusing consent is a result of its own, not a failure.
                await connections.AbandonAsync(state);
                return error == "access_denied"
                    ? BackToApp(options.Value, "denied")
                    : BackToApp(options.Value, "error", ("code", "MUSIC_PROVIDER_ERROR"));
            }

            string ticket;
            try
            {
                ticket = await connections.AcceptAuthorizationAsync(state, code);
            }
            catch (ApiException exception)
            {
                return BackToApp(options.Value, "error", ("code", exception.Code));
            }

            return BackToApp(options.Value, "authorized", ("ticket", ticket));
        }).AllowAnonymous();

        // The second step (original ADR 0050), called by the app once the browser is back. Only here does the
        // code from Spotify turn into tokens, and only when the account asking is the one that started the
        // connection — otherwise a link sent to someone would attach their Spotify to the sender's account.
        // The code's errors come back as ordinary API answers: INVALID_AUTHORIZATION_CODE, MUSIC_PROVIDER_ERROR.
        nowPlaying.MapPost("/spotify/connect/complete", async Task<NoContent> (CompleteConnectRequest request, ClaimsPrincipal user, ProviderConnections connections, CancellationToken cancellationToken) =>
        {
            await connections.CompleteAsync(user.GetUserId(), request.Ticket!, cancellationToken);
            return TypedResults.NoContent();
        });

        nowPlaying.MapDelete("/spotify", async Task<NoContent> (ClaimsPrincipal user, ProviderConnections connections, CancellationToken cancellationToken) =>
        {
            await connections.DisconnectAsync(user.GetUserId(), cancellationToken);
            return TypedResults.NoContent();
        });

        // The friends' statuses live (original ADR 0007): one connection, an event "now-playing" with a
        // FriendNowPlayingResponse whenever a friend's status changes — "status": null means they stopped
        // listening. The initial state comes from GET /friends. A comment every few seconds keeps the
        // connection alive; its absence for longer is the client's signal to reconnect. The response is
        // written by hand rather than as .NET's SSE result, which cannot send comments.
        nowPlaying.MapGet("/stream", async Task (HttpContext http, StreamHub hub, ISocialGraph socialGraph, IOptions<StreamOptions> options) =>
        {
            var userId = http.User.GetUserId();

            // Registered before the response starts, so that the limit is an ordinary 429 with a JSON body.
            var connection = hub.Register(userId, await socialGraph.FriendIdsAsync(userId, http.RequestAborted));
            try
            {
                http.Response.ContentType = "text/event-stream";
                http.Response.Headers.CacheControl = "no-cache";
                http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                await http.Response.Body.FlushAsync(http.RequestAborted);

                // The stream ends after its timeout; the client reconnects, and a stream nobody reads
                // does not live for ever.
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
                lifetime.CancelAfter(options.Value.Timeout);
                await foreach (var frame in connection.Frames.ReadAllAsync(lifetime.Token))
                {
                    await http.Response.WriteAsync(frame, lifetime.Token);
                    await http.Response.Body.FlushAsync(lifetime.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // The client went away, or the stream's time ran out.
            }
            finally
            {
                hub.Unregister(userId, connection);
            }
        });

        nowPlaying.MapGet("/friends", (ClaimsPrincipal user, NowPlayingService service, CancellationToken cancellationToken) =>
            service.FriendsAsync(user.GetUserId(), cancellationToken));

        nowPlaying.MapPut("/manual", async Task<NoContent> (ManualNowPlayingRequest request, ClaimsPrincipal user, NowPlayingService service) =>
        {
            await service.SetManualAsync(user.GetUserId(), request);
            return TypedResults.NoContent();
        });

        nowPlaying.MapDelete("/manual", async Task<NoContent> (ClaimsPrincipal user, NowPlayingService service) =>
        {
            await service.ClearManualAsync(user.GetUserId());
            return TypedResults.NoContent();
        });

        nowPlaying.MapGet("/settings", (ClaimsPrincipal user, NowPlayingService service, CancellationToken cancellationToken) =>
            service.SettingsAsync(user.GetUserId(), cancellationToken));

        nowPlaying.MapPut("/settings", async Task<NoContent> (UpdateNowPlayingSettingsRequest request, ClaimsPrincipal user, NowPlayingService service, CancellationToken cancellationToken) =>
        {
            await service.UpdateSettingsAsync(user.GetUserId(), request.ShareWithFriends!.Value, cancellationToken);
            return TypedResults.NoContent();
        });
    }

    private static RedirectHttpResult BackToApp(NowPlayingOptions options, string result, (string Name, string Value)? parameter = null)
    {
        var location = QueryHelpers.AddQueryString(options.ConnectResultUrl, "result", result);
        return TypedResults.Redirect(parameter is { } extra ? QueryHelpers.AddQueryString(location, extra.Name, extra.Value) : location);
    }
}
