# ADR 0016: Row locks through a query tag

- Status: accepted
- Date: 2026-12-10

## Context

The original's ADR 0052 found decisions that passed every test one request at a time and broke when the same
request came in several times at once. Each request checked the row's state before the previous one had
changed it. Examples: three appeals against one ban gave two accepted; three appeals against a suspension gave
several. The original reads such rows with JPA's `PESSIMISTIC_WRITE`, which is `SELECT … FOR NO KEY UPDATE` on
PostgreSQL. The second request then waits, sees the new state and answers exactly as a second click would.

EF Core has no locking hint.

## Decisions

**A query tag and an interceptor.**
- `query.ForNoKeyUpdate()` (`Songly.Common.Persistence.RowLock`) tags the query.
- `RowLockInterceptor`, added to every module's `DbContext`, appends `FOR NO KEY UPDATE` to the SQL of a tagged
  query.
- The query stays LINQ, typed against the entity. The alternative was raw SQL per table (`FromSql`), which repeats
  table and column names the mapping already knows.

**A locked read outside a transaction throws.**
- A lock lasts until the transaction ends, and a query outside one is its own transaction. The lock would be
  released before the decision is written, silently protecting nothing.
- So the interceptor refuses the query unless it runs in a transaction: the `DbContext`'s own, or an ambient one
  from `ModuleTransaction`.
- The decisions that lock now open a transaction around the read and the save, and publish their events after
  the commit.

**Where the port was already safe, it stays as it was.**
- The refresh and the report dismissal were written with a conditional `UPDATE … WHERE` from the start: only one
  of the racing requests can change the row, and the others see 0 rows changed. That is the same guarantee, with
  the same answers.
- `ConcurrentDecisionsTests` covers them as well, so a refactor cannot lose it.

**Six requests at once in the tests, not the original's three.**
- The original kept three below its test pool of four connections.
- Here, with three, an unprotected ban appeal passed the test often enough to prove nothing.
- With six, removing each protection made its test fail in three runs out of three.

## Consequences

- A new decision that checks a row's state before changing it reads the row with `ForNoKeyUpdate()`, inside a
  transaction. A plain read brings the race back, and no single-request test catches it.
- New rows have nothing to lock; a unique index decides them (V34, taken from the original verbatim), and the
  loser gets the error the second click would get where there is one — `COMMUNITY_NAME_TAKEN` — or 409
  `CONFLICT`.
