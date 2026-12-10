# ADR 0017: The original's deployment review, in .NET

- Status: accepted
- Date: 2026-12-10

## Context

The original's ADR 0051 ran the backend the way Render runs it: a 512 MB container, real SMTP, behind a proxy and
under load. Its unit and integration tests could not have caught any of the seven findings. Some of them belong
to Spring and the JVM; some describe behaviour that this port has too.

## Decisions

**Ported:**
- **A limit of login attempts per e-mail address** (`LoginAttemptLimiter`, 10 per 15 minutes,
  `Songly:Security:Login`).
  - Every attempt counts before the password is checked, and a successful login resets the count.
  - Over the limit: 429 `LOGIN_RATE_LIMIT_EXCEEDED` with `Retry-After`, even with the right password, and
    `songly.auth.login.attempts{outcome="throttled"}`.
  - The key is a hash of the address, the same for addresses without an account.
  - It reuses the rate limiters' `FixedWindowCounter`, which is now public in `Songly.Common` for that.
- **`ApiException.RetryAfterSeconds`.** A 429 from a domain exception carries `Retry-After` as the limiters'
  429 does.
- **Pushes from a background queue** (`PushQueue`: two workers, room for 1000; full, the push is dropped with
  `outcome="dropped"`).
  - The original moved pushes off the request because the request held two pooled connections while it talked to
    FCM, which emptied its pool under load. EF Core returns a connection after each command, so that deadlock
    cannot happen here.
  - What remained was the wait itself: a like answered only after FCM had, up to the sender's timeout per device.
    That alone is reason enough.
- **The order of lists belongs to the server.**
  - The search orders by `lower(display_name)`, then id.
  - Genres come alphabetically, then by id. They used to come in seed order.
  - `sort` was never read here. The contract (`openapi.reference.json`) no longer mentions it, as in the
    original.

**Already true here, now tested:**
- `/health` counts only the database, so Redis being down does not take the instance out of rotation.
- Every error response states `charset=utf-8`. In the original, 401/403/429 written outside MVC came out with
  `?` in place of Polish letters.
- The client address behind a proxy comes from the last `X-Forwarded-For` entry (ADR 0014). That is the
  original's `native` strategy, which it moved to from `framework` in this ADR.

**Not applicable, and why:**
- The Spring mail bean's name.
- JVM flags. .NET reads the container's memory limit itself: the GC's hard limit defaults to 75% of it.
- Tomcat's thread pool against Hikari's. ASP.NET Core has no fixed request thread pool, and Npgsql's pool is
  not held across an after-commit handler.
- Without the original's measurements to justify changes, none of these is tuned blind.

## Consequences

- The shared test instance sends pushes inline (`Songly:Notification:Push:AsyncDelivery=false`), so a test sees
  the push right after its request. `PushQueueTests` covers the queue.
- The shared test instance has a login limit of 1000. Some tests log in to fixed, made-up addresses, and the
  counts live in the Redis every test shares. `LoginLimitTests` uses a limit of 3 and addresses of its own.
- A push can arrive a moment after the request, and with the queue full it is lost. The inbox has the
  notification either way.
- A stranger can block logins to someone's address for 15 minutes with ten wrong passwords. Devices already
  signed in keep working, because refreshing a token is not limited. That is the price of stopping an attack
  spread over many addresses.
