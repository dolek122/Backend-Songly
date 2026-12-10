using System.Net;
using Songly.IntegrationTests.Community;
using Songly.IntegrationTests.NowPlaying;

namespace Songly.IntegrationTests.Identity;

/// <summary>
/// A deleted account's token stops working at once, not when it expires (original ADR 0052). Ported from the
/// original <c>DeletedAccountTokenIntegrationTest</c> and <c>NowPlayingStreamAccountDeletionIntegrationTest</c>.
/// </summary>
/// <remarks>
/// The account is read from the database on every request anyway (original ADR 0006), but a missing row used to
/// read as an ordinary account: the feed, the search, a manual status and a new stream all worked for up to 15
/// minutes after the deletion, and a stream already open hung until its timeout.
/// </remarks>
public sealed class DeletedAccountTests(SonglyApiFactory factory)
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task The_token_of_a_deleted_account_is_refused_everywhere()
    {
        var user = await factory.CreateLoggedInUserAsync(_client, "deleted-token");
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/v1/feed", user.Token)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await new CommunityTestClient(factory, _client).DeleteAccountAsync(user)).StatusCode);

        await (await _client.GetAsync("/api/v1/feed", user.Token)).ReadErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await (await _client.GetAsync("/api/v1/profiles/search?query=a", user.Token)).ReadErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await (await _client.PutJsonAsync("/api/v1/now-playing/manual", new { title = "Utwór" }, user.Token)).ReadErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await (await _client.GetAsync("/api/v1/now-playing/stream", user.Token)).ReadErrorAsync(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    /// <summary>
    /// The deletion's commit ends the account's open streams. After the commit: a deletion that rolled back must not
    /// disconnect an account that still exists.
    /// </summary>
    [Fact]
    public async Task Deleting_the_account_ends_its_open_streams()
    {
        var user = await factory.CreateLoggedInUserAsync(_client, "deleted-stream");
        await using var stream = await LiveStream.OpenAsync(_client, user);
        Assert.False(await stream.EndsWithinAsync(TimeSpan.FromMilliseconds(200)));

        Assert.Equal(HttpStatusCode.NoContent, (await new CommunityTestClient(factory, _client).DeleteAccountAsync(user)).StatusCode);

        Assert.True(await stream.EndsWithinAsync(TimeSpan.FromSeconds(5)));
    }
}
