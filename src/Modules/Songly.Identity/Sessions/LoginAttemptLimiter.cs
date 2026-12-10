using Microsoft.Extensions.Options;
using Songly.Common.RateLimiting;
using Songly.Identity.Security;

namespace Songly.Identity.Sessions;

internal sealed class LoginLimitOptions
{
    public const string Section = "Songly:Security:Login";

    /// <summary>Attempts per e-mail address in a window; the next one is refused, a correct password included.</summary>
    public int AccountLimit { get; set; } = 10;

    public TimeSpan AccountWindow { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>
/// A limit of login attempts per e-mail address (original ADR 0051), next to the limit per client address. That
/// one does not protect an account from a distributed attack: every source address has a window of its own, so a
/// hundred addresses gave a hundred times more guesses at one password.
/// </summary>
/// <remarks>
/// <para>
/// <b>The key is a hash of the address, without asking whether an account exists.</b> An address without an
/// account gets the same limit, so a refusal says nothing about who is registered. A hash rather than the address,
/// because Redis keys show up in monitoring tools and an address is personal data.
/// </para>
/// <para>
/// <b>Every attempt counts, before the password is checked, and a successful login resets the count.</b> Counting
/// failures only would need a read before bcrypt and a write after it, and parallel attempts would slip through in
/// between. <c>INCR</c> is atomic, so the limit holds at any parallelism — and an attempt over it does not even
/// cost a bcrypt.
/// </para>
/// <para>
/// A known cost: a stranger can block logging in to someone's address for the length of the window. Devices
/// already signed in keep working — refreshing a token is not limited — and the window is short. Fail-open like
/// every limit: a Redis outage does not cut off logging in.
/// </para>
/// </remarks>
internal sealed class LoginAttemptLimiter(FixedWindowCounter counter, IOptions<LoginLimitOptions> options)
{
    private const string KeyPrefix = "login-attempts:";

    /// <exception cref="LoginRateLimitExceededException">This attempt goes over the address's limit.</exception>
    public async Task RecordAttemptAsync(string email)
    {
        var key = Key(email);
        var attempts = await counter.IncrementAsync(key, options.Value.AccountWindow);
        if (attempts > options.Value.AccountLimit)
        {
            throw new LoginRateLimitExceededException(await counter.RetryAfterSecondsAsync(key, options.Value.AccountWindow));
        }
    }

    public Task ResetAsync(string email) => counter.ResetAsync(Key(email));

    private static string Key(string email) => KeyPrefix + SecureTokens.Hash(email);
}
