using System.Net;

namespace Songly.IntegrationTests.Profile;

/// <summary>
/// The order of a list belongs to the server (original ADR 0051). Its search and genre queries had no order of
/// their own, so pages could overlap; and a <c>sort</c> from the client reached every query — <c>?sort=foo</c> was a
/// 500. Here no list ever took a sort, and these keep it so.
/// </summary>
public sealed class ListOrderTests(SonglyApiFactory factory)
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Genres_come_alphabetically()
    {
        var user = await factory.CreateLoggedInUserAsync(_client, "order-genres");

        var names = await GenreNamesAsync(user, "/api/v1/genres?size=100");

        Assert.Equal(names.Order(StringComparer.Ordinal), names);
    }

    /// <summary>A sort from the client is ignored like any unknown parameter — not a 500, and not a different order.</summary>
    [Fact]
    public async Task A_sort_from_the_client_is_ignored()
    {
        var user = await factory.CreateLoggedInUserAsync(_client, "order-sort");

        Assert.Equal(await GenreNamesAsync(user, "/api/v1/genres?size=100"), await GenreNamesAsync(user, "/api/v1/genres?size=100&sort=foo"));
        Assert.Equal(await GenreNamesAsync(user, "/api/v1/genres?size=100"), await GenreNamesAsync(user, "/api/v1/genres?size=100&sort=name,desc"));
    }

    /// <summary>The search orders by name whatever its letter case — the way a person reads a list.</summary>
    [Fact]
    public async Task The_search_orders_by_name_regardless_of_case()
    {
        var viewer = await factory.CreateLoggedInUserAsync(_client, "order-search-viewer");
        var marker = Guid.NewGuid().ToString("N")[..10];
        foreach (var name in new[] { $"b{marker}", $"A{marker}", $"C{marker}" })
        {
            var user = await factory.CreateLoggedInUserAsync(_client, "order-search");
            Assert.Equal(HttpStatusCode.OK, (await _client.PutJsonAsync("/api/v1/profiles/me", new { displayName = name }, user.Token)).StatusCode);
        }

        var found = (await (await _client.GetAsync($"/api/v1/profiles/search?query={marker}", viewer.Token)).ReadJsonAsync())
            .GetProperty("content").EnumerateArray().Select(p => p.GetProperty("displayName").GetString()).ToList();

        Assert.Equal(new[] { $"A{marker}", $"b{marker}", $"C{marker}" }, found);
    }

    private async Task<List<string?>> GenreNamesAsync(LoggedInUser user, string path) =>
        [.. (await (await _client.GetAsync(path, user.Token)).ReadJsonAsync()).GetProperty("content").EnumerateArray().Select(g => g.GetProperty("name").GetString())];
}
