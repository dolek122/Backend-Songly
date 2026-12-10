using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace Songly.IntegrationTests.Identity;

/// <summary>
/// The limit of login attempts per e-mail address (original ADR 0051), in an instance with a limit of 3. Ported
/// from the original <c>LoginAttemptLimitIntegrationTest</c>. The limit per client address does not protect an
/// account from an attack spread over many addresses; this one does. Every test uses addresses of its own: the
/// windows live in the Redis every test shares.
/// </summary>
public sealed class LoginLimitTests : IDisposable
{
    private const int Limit = 3;

    private readonly SonglyApiFactory _factory;
    private readonly WebApplicationFactory<Program> _app;
    private readonly HttpClient _client;

    public LoginLimitTests(SonglyApiFactory factory)
    {
        _factory = factory;
        _app = factory.WithSettings(("Songly:Security:Login:AccountLimit", Limit.ToString(CultureInfo.InvariantCulture)));
        _client = _app.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _app.Dispose();
    }

    [Fact]
    public async Task Attempts_over_the_limit_are_refused_with_retry_after()
    {
        var user = await _factory.CreateUserAsync("login-limit");
        using var attempts = new MetricCollector<long>(_app.Services.GetRequiredService<IMeterFactory>(), "Songly.Identity", "songly.auth.login.attempts");
        for (var i = 0; i < Limit; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await _client.TryLoginAsync(user.Email, "zle-haslo")).StatusCode);
        }

        var refused = await _client.TryLoginAsync(user.Email, "zle-haslo");

        var error = await refused.ReadErrorAsync(HttpStatusCode.TooManyRequests, "LOGIN_RATE_LIMIT_EXCEEDED");
        Assert.Equal("Zbyt wiele prób logowania na ten adres, spróbuj ponownie później", error.GetProperty("message").GetString());
        Assert.InRange(int.Parse(Assert.Single(refused.Headers.GetValues("Retry-After")), CultureInfo.InvariantCulture), 1, 900);
        Assert.Equal("throttled", attempts.GetMeasurementSnapshot().Last().Tags["outcome"]);
    }

    /// <summary>Over the limit, even the right password is refused — otherwise the limit would only slow down failures.</summary>
    [Fact]
    public async Task Over_the_limit_the_right_password_is_refused_too()
    {
        var user = await _factory.CreateUserAsync("login-limit-right");
        for (var i = 0; i < Limit; i++)
        {
            await _client.TryLoginAsync(user.Email, "zle-haslo");
        }

        await (await _client.TryLoginAsync(user.Email, user.Password)).ReadErrorAsync(HttpStatusCode.TooManyRequests, "LOGIN_RATE_LIMIT_EXCEEDED");
    }

    /// <summary>An address without an account gets the same limit, so the refusal says nothing about who is registered.</summary>
    [Fact]
    public async Task An_address_without_an_account_gets_the_same_limit()
    {
        var nobody = TestAccounts.UniqueEmail("login-limit-nobody");
        for (var i = 0; i < Limit; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await _client.TryLoginAsync(nobody, "zle-haslo")).StatusCode);
        }

        await (await _client.TryLoginAsync(nobody, "zle-haslo")).ReadErrorAsync(HttpStatusCode.TooManyRequests, "LOGIN_RATE_LIMIT_EXCEEDED");
    }

    /// <summary>A successful login starts the count over: someone who mistypes now and then is never locked out.</summary>
    [Fact]
    public async Task A_successful_login_resets_the_count()
    {
        var user = await _factory.CreateUserAsync("login-limit-reset");
        for (var i = 0; i < Limit - 1; i++)
        {
            await _client.TryLoginAsync(user.Email, "zle-haslo");
        }

        Assert.Equal(HttpStatusCode.OK, (await _client.TryLoginAsync(user.Email, user.Password)).StatusCode);

        for (var i = 0; i < Limit; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await _client.TryLoginAsync(user.Email, "zle-haslo")).StatusCode);
        }
    }

    /// <summary>The window belongs to the address: hammering one account locks no one else out.</summary>
    [Fact]
    public async Task Another_address_is_not_affected()
    {
        var victim = await _factory.CreateUserAsync("login-limit-victim");
        var bystander = await _factory.CreateUserAsync("login-limit-bystander");
        for (var i = 0; i <= Limit; i++)
        {
            await _client.TryLoginAsync(victim.Email, "zle-haslo");
        }

        Assert.Equal(HttpStatusCode.OK, (await _client.TryLoginAsync(bystander.Email, bystander.Password)).StatusCode);
    }
}
