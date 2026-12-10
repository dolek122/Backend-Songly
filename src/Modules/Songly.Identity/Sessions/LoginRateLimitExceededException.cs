using Microsoft.AspNetCore.Http;
using Songly.Common.Web;

namespace Songly.Identity.Sessions;

/// <summary>
/// Too many login attempts on one address (original ADR 0051). The message speaks of the address, not of an
/// account, because the limit works the same for addresses without one — otherwise the refusal itself would tell
/// which addresses are registered.
/// </summary>
internal sealed class LoginRateLimitExceededException(long retryAfterSeconds)
    : ApiException(StatusCodes.Status429TooManyRequests, "LOGIN_RATE_LIMIT_EXCEEDED", "Zbyt wiele prób logowania na ten adres, spróbuj ponownie później")
{
    public override long? RetryAfterSeconds { get; } = retryAfterSeconds;
}
