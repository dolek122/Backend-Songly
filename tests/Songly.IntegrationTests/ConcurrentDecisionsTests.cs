using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Songly.IntegrationTests.Community;
using Songly.IntegrationTests.Content;
using Songly.IntegrationTests.Profile;

namespace Songly.IntegrationTests;

/// <summary>
/// The same requests sent at once (original ADR 0052). Ported from the original
/// <c>ConcurrentDecisionsIntegrationTest</c>. Each case was right one request at a time, and wrong in parallel:
/// every request checked the state before the one before it had changed it.
/// </summary>
/// <remarks>
/// Decisions on an existing row read it locked (<c>FOR NO KEY UPDATE</c>), so the second waits and answers as a
/// second click would; new rows are decided by a unique index (V34). The refresh and the report dismissal were
/// race-safe in this port from the start — a conditional <c>UPDATE</c> that only one request can win — and are
/// here so that it stays so.
/// </remarks>
public sealed class ConcurrentDecisionsTests(SonglyApiFactory factory)
{
    // More than the original's 3 (its test pool had 4 connections): the requests have to overlap for the race to
    // show, and with 3 an unprotected decision passed often enough to prove nothing.
    private const int Parallel = 6;

    private readonly HttpClient _client = factory.CreateClient();
    private readonly ReportTestClient _reports = new(factory, factory.CreateClient());

    private CommunityTestClient Communities => _reports.Communities;

    /// <summary>Three dismissals at once are still one decision, one penalty and one notification.</summary>
    [Fact]
    public async Task Parallel_dismissals_record_one_decision()
    {
        var (owner, author, communityId) = await _reports.CommunityWithAuthorAsync("race-dismiss");
        var reporter = await factory.CreateLoggedInUserAsync(_client, "race-dismiss-reporter");
        await _reports.ReportedAsync(reporter, await _reports.Content.PublishedInAsync(author, communityId));
        var reportId = (await _reports.QueueAsync(owner, communityId))[0].GetProperty("id").GetGuid();

        var statuses = await StatusesAsync(AllAtOnceAsync(Parallel, () => _reports.DismissAsync(owner, communityId, reportId)));

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.NoContent, status));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM reporter_decisions WHERE user_id = @id AND outcome = 'DISMISSED'", reporter.Id));
        Assert.Equal(1, await NotificationsAsync(reporter, "POST_REPORT_DISMISSED"));
    }

    /// <summary>One appeal per ban, also when it was clicked three times at once.</summary>
    [Fact]
    public async Task Parallel_ban_appeals_accept_one()
    {
        var (owner, banned, communityId) = await _reports.CommunityWithAuthorAsync("race-ban-appeal");
        await Communities.BannedAsync(owner, communityId, banned.Id);

        var responses = await AllAtOnceAsync(Parallel, () => Communities.AppealAsync(banned, communityId));

        await AssertOneWinsAsync(responses, "BAN_APPEAL_ALREADY_SUBMITTED");
        Assert.Equal(1, await NotificationsAsync(owner, "BAN_APPEAL_SUBMITTED"));
    }

    [Fact]
    public async Task Parallel_suspension_appeals_accept_one()
    {
        var admin = await factory.CreateAdminAsync(_client, "race-suspension-admin");
        var suspended = await factory.CreateLoggedInUserAsync(_client, "race-suspension-target");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/v1/admin/users/{suspended.Id}/suspension", new { reason = "nękanie" }, admin.Token)).StatusCode);

        var responses = await AllAtOnceAsync(Parallel, () => _client.PostJsonAsync("/api/v1/auth/me/suspension/appeal", new { text = "to pomyłka" }, suspended.Token));

        await AssertOneWinsAsync(responses, "SUSPENSION_APPEAL_ALREADY_SUBMITTED");
    }

    /// <summary>
    /// A rotated token may be used once. Used three times at once, each request used to see an active session and
    /// issue its own — three independent chains the theft detection never saw, as none used a revoked token.
    /// </summary>
    [Fact]
    public async Task Parallel_refreshes_leave_at_most_one_chain()
    {
        var user = await factory.CreateLoggedInUserAsync(_client, "race-refresh");

        var responses = await AllAtOnceAsync(Parallel, () => _client.RefreshAsync(user.Tokens.RefreshToken));

        var liveChains = 0;
        foreach (var response in responses.Where(r => r.StatusCode == HttpStatusCode.OK))
        {
            var next = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
            if ((await _client.RefreshAsync(next.GetProperty("refreshToken").GetString()!)).StatusCode == HttpStatusCode.OK)
            {
                liveChains++;
            }
        }

        Assert.True(liveChains <= 1, $"{liveChains} session chains came out of one refresh token");
    }

    /// <summary>
    /// A request the other way turns into a friendship. Sent at once, they used to leave two pending requests and no
    /// friendship. Now the index lets one through; the other gets a 409, and retried, accepts the first.
    /// </summary>
    [Fact]
    public async Task Crossing_friend_requests_do_not_leave_two_pending()
    {
        var first = await factory.CreateLoggedInUserAsync(_client, "race-crossing-first");
        var second = await factory.CreateLoggedInUserAsync(_client, "race-crossing-second");

        await Task.WhenAll(
            _client.PostJsonAsync("/api/v1/friends/requests", new { addresseeId = second.Id }, first.Token),
            _client.PostJsonAsync("/api/v1/friends/requests", new { addresseeId = first.Id }, second.Token));

        var pending = await factory.QuerySingleAsync<long>(
            """
            SELECT count(*) FROM friend_requests WHERE status = 'PENDING'
            AND ((requester_id = @first AND addressee_id = @second) OR (requester_id = @second AND addressee_id = @first))
            """,
            ("first", first.Id),
            ("second", second.Id));
        Assert.True(pending <= 1, $"{pending} pending requests between the two");
    }

    /// <summary>
    /// A community's name is unique whatever its letter case, and the request that loses the race gets the error the
    /// second person clicking after the first would — not a generic 409.
    /// </summary>
    [Fact]
    public async Task Community_names_differing_in_case_cannot_both_be_created()
    {
        var first = await factory.CreateLoggedInUserAsync(_client, "race-names-first");
        var second = await factory.CreateLoggedInUserAsync(_client, "race-names-second");
        var name = $"Nazwa {Guid.NewGuid():N}";
        var spellings = new[] { name, name.ToUpperInvariant(), name.ToLowerInvariant() };
        var attempt = 0;

        // Every request a different owner and spelling — the same name in another case, sent at once.
        var responses = await AllAtOnceAsync(Parallel, () =>
        {
            var index = Interlocked.Increment(ref attempt);
            return _client.PostJsonAsync("/api/v1/communities", new { name = spellings[index % spellings.Length] }, (index % 2 == 0 ? first : second).Token);
        });

        await AssertOneWinsAsync(responses, "COMMUNITY_NAME_TAKEN", HttpStatusCode.Created);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM communities WHERE lower(name) = lower(@id)", name));
    }

    /// <summary>All the requests start from one gate, so they really overlap.</summary>
    private static async Task<HttpResponseMessage[]> AllAtOnceAsync(int count, Func<Task<HttpResponseMessage>> request)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, count).Select(async _ =>
        {
            await gate.Task;
            return await request();
        }).ToList();
        gate.SetResult();
        return await Task.WhenAll(requests);
    }

    /// <summary>One request wins; every other gets the error a second click after it would — not a generic 409.</summary>
    private static async Task AssertOneWinsAsync(HttpResponseMessage[] responses, string loserCode, HttpStatusCode winner = HttpStatusCode.NoContent)
    {
        Assert.Single(responses, response => response.StatusCode == winner);
        foreach (var loser in responses.Where(response => response.StatusCode != winner))
        {
            await loser.ReadErrorAsync(HttpStatusCode.Conflict, loserCode);
        }
    }

    private static async Task<HttpStatusCode[]> StatusesAsync(Task<HttpResponseMessage[]> responses) =>
        [.. (await responses).Select(response => response.StatusCode)];

    private Task<long> NotificationsAsync(LoggedInUser recipient, string type) =>
        factory.QuerySingleAsync<long>("SELECT count(*) FROM notifications WHERE user_id = @id AND type = @type", ("id", recipient.Id), ("type", type));

    private Task<long> CountAsync(string sql, object id) => factory.QuerySingleAsync<long>(sql, ("id", id));
}
