# CLAUDE.md

Guidance for Claude Code when working in this repository.

## What this is

An unofficial .NET client for the Toss Securities Open API, ported from the TypeScript client
inside the author's private `toss-autotrader` repo. Status (2026-11-29): scaffold only, no code ported yet.
The GitHub repo is private until the open decisions below are settled.

## Port source

Local checkout: `C:\Users\jj272\Desktop\Source\toss-autotrader` (private; read it, never copy secrets or `.env` values).

| File (under `apps/api/src/`) | Lines | Contents |
|---|---|---|
| `client/auth.ts` | 132 | `TokenManager`: OAuth client-credentials token, refresh 60 s before expiry, concurrent callers share one refresh, 10 s cooldown after a failed issue, `TokenIssueError` keeps the HTTP status |
| `client/http.ts` | 250 | `TossHttpClient`: auth header, 250 ms request pacing (slowed after a 429), timeout, 429/5xx retry, `{ result }` envelope unwrapping, `TossApiError`, `TossNotSentError` (request never left), and one shared client per credential set because issuing a new token invalidates the previous one |
| `client/trading.ts` | 358 | `TossTradingClient`: holdings, buying power, sellable quantity, place/cancel/get order, open orders, closed order lookups, `parseTossTime` |
| `client/market.ts` | 228 | `TossMarketClient`: quotes, candles, price limits, business day, KR after-market window, NXT status, USD/KRW |
| `util/retry.ts` | 41 | `withRetry` |

Tests to port alongside: `apps/api/tests/tossClient.test.ts`, `apps/api/src/client/parseTossTime.test.ts`.

Endpoints the source uses: `/oauth2/token`, `/api/v1/accounts`, `/buying-power`, `/holdings`, `/sellable-quantity`,
`/orders`, `/orders/{id}`, `/orders/{id}/cancel`, `/prices`, `/candles`, `/price-limits`, `/stocks`,
`/exchange-rate`, `/market-calendar/KR`, `/market-calendar/US`. Base URL `https://openapi.tossinvest.com`.

API spec: <https://openapi.tossinvest.com/openapi-docs/latest/openapi.json> (1.2.28 when last checked on 2026-11-16),
docs: <https://developers.tossinvest.com/docs>. Re-read the spec before porting; the source may lag behind it.

Out of scope: `client/upbit.ts`, the brokers (`broker/`), strategies, the market calendar module.

## Open decisions (ask the user)

- Hand-port the DTOs or generate them from the OpenAPI spec and hand-port only the token/retry/error layer.
- Whether to cover the realtime WebSocket API (the TypeScript source does not).
- README language (the audience is mostly Korean).
- Check the Open API terms on unofficial SDKs before making the repo public or publishing to NuGet.

## Rules

- The Open API has no sandbox. Tests never call the live API: fake the `HttpMessageHandler`.
- Never commit client ids, secrets, account numbers or captured live responses that contain them.
- Multi-targeted package: `netstandard2.0;netstandard2.1;net8.0;net10.0`.
  Keep new code compatible with netstandard2.0 (no `Math.Clamp`, `Index`/`Range`, etc.).
- NuGet publishing runs only on `v*` tag push and verifies the tag matches `<Version>` in the csproj.
- Never run `dotnet pack` on its own: `GeneratePackageOnBuild=true` makes it skip the build and
  package a stale `bin` (or fail with NU5026 when `bin` is clean). Use `dotnet build -c Release`,
  then `dotnet test -c Release --no-build`.
- Keep `CHANGELOG.md` (Keep a Changelog format) up to date with user-visible changes.

## Commit messages

- **Write all commit messages in English.** No AI or session trailers.
- Format: `<type>: <subject>` (no `[service]` prefix).
  - Types: `feat`, `fix`, `refactor`, `style`, `docs`, `test`, `chore`, `perf`, `ci`, `hotfix`
- Subject: imperative mood, 50 characters or less, no trailing period.
