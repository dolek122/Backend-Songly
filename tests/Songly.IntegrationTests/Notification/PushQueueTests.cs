using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Songly.IntegrationTests.Content;

namespace Songly.IntegrationTests.Notification;

/// <summary>
/// Pushes go out in the background (original ADR 0051). Ported from the original
/// <c>PushDeliveryConcurrencyIntegrationTest</c>: a slow push server must not make the request that caused the
/// notification wait for it — and every push still goes out.
/// </summary>
/// <remarks>The shared instance sends pushes inline so other tests can check them at once; this one turns the queue on.</remarks>
public sealed class PushQueueTests(SonglyApiFactory factory)
{
    private static readonly TimeSpan SlowPush = TimeSpan.FromSeconds(1.5);

    [Fact]
    public async Task A_slow_push_server_does_not_hold_up_the_request()
    {
        using var app = factory.WithSettings(("Songly:Notification:Push:AsyncDelivery", "true"));
        using var client = app.CreateClient();
        var content = new ContentTestClient(client);
        var author = await factory.CreateLoggedInUserAsync(client, "push-queue-author");
        var phone = $"device-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutJsonAsync("/api/v1/notifications/push-devices", new { token = phone, platform = "ANDROID" }, author.Token)).StatusCode);
        var postId = await content.PublishAsync(author, "post pod wolne pushe");
        var likers = new List<LoggedInUser>();
        for (var i = 0; i < 3; i++)
        {
            likers.Add(await factory.CreateLoggedInUserAsync(client, "push-queue-liker"));
        }

        app.PushesOf().DelaySendsTo(phone, SlowPush);
        var watch = Stopwatch.StartNew();
        var statuses = await Task.WhenAll(likers.Select(async liker => (await content.LikeAsync(liker, postId)).StatusCode));
        watch.Stop();

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.NoContent, status));
        Assert.True(watch.Elapsed < SlowPush, $"The likes took {watch.Elapsed} — they waited for the push server");

        // In the background, but every one of them.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (app.PushesOf().SentTo(phone).Count < likers.Count)
        {
            Assert.True(DateTime.UtcNow < deadline, "Not every push went out within 30 seconds");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }
}
