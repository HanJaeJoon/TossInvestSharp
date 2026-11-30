# CLAUDE.md

Guidance for Claude Code when working in this repository.

## What this is

An unofficial .NET client for the Toss Securities Open API: REST endpoints and DTOs generated from the official
OpenAPI spec, on top of a transport layer (token, pacing, retry, errors) hand-ported from the TypeScript client
inside the author's private `toss-autotrader` repo, plus a hand-written realtime WebSocket client.
Status (2026-11-30): 0.1.0 is on NuGet, the GitHub repo is public. Everything is implemented and tested against fakes
(REST, transport, helpers, realtime).
Verified against the live API with `tools/LiveCheck`:
- 2026-11-29 (a Sunday, before the dogfooding fixes): token, REST reads, account header, closed-order paging,
  WebSocket handshake, subscription ack and a 200 s keepalive.
- 2026-11-30 (market hours, the released code): a limit order created and canceled, `FindClosedOrderAsync`, realtime
  trade, orderbook and order events with no unknown frame, and the server answering `PING` with a pong.
  `GET /api/v1/orders/{orderId}` kept reporting the canceled order as `PENDING` minutes later, while the closed list
  and the order event said `CANCELED`. Later that day: a REST call after the token was revoked (401, token re-issued,
  retry succeeded) and a real 429 on the `ACCOUNT` group (`Retry-After: 1`, `X-RateLimit-Limit: 1`, retry succeeded).
  Order modify: it returns a new `orderId` and the original ends `CANCELED` (not `REPLACED`) in the closed list.
  Conditional order create, get, modify (new id, the old one gets a `MODIFIED` event with status `CANCELED`) and
  cancel (`CANCELED` event; a single lookup then answers 404 `conditional-order-not-found`), with all their events.

Not yet verified live: market and amount orders, a conditional order triggering, a keepalive past
180 s with the half-open check armed, and the WebSocket reconnect after `auth-revoked`: the server kept the connection
open and sending for 45 s after another client issued a new token, so its revalidation is not immediate.
Dogfooding round 1 is done (2026-11-29): findings, fixes and what was left for later are in `docs/dogfooding/round1.md`.

## Decisions (settled 2026-11-29)

- **Generation**: DTOs and endpoint calls come from `tools/generate.cs` (`dotnet run tools/generate.cs`), an
  in-repo generator. Off-the-shelf generators were rejected: NSwag 14.8 on this spec returned `Response1..41`
  envelope types, dropped the `orderAmount` variant of `OrderCreateRequest` and made the account header a
  parameter of every call; Kiota, OpenAPI Generator and Refitter need runtime packages.
- **The official documents are never committed.** `spec/` is git-ignored; the generator downloads the spec and
  only generated code is committed. Generated code carries names, types and paths, not the spec's prose
  (no descriptions, summaries or examples copied from it).
- **Hand-ported**: token management, request pacing, retry and the error hierarchy.
- **Realtime**: the WebSocket client is written from the official AsyncAPI document (the source has none) and
  reuses the generated REST DTOs for payloads.
- **Enums** are string-backed structs that keep unknown values (the spec requires tolerating unknown values).
- **Pacing** is per Rate Limits Group (defaults from the docs table, updated from `X-RateLimit-Limit`),
  not the source's single 250 ms interval.
- **Order creation is never retried on 5xx or network errors** (only on 429), as in the source. The server may
  have accepted the order, and there is no sandbox to verify the `clientOrderId` idempotency window.
- **Helpers**: only the ones that encode Toss API knowledge are ported (closed-order paging, find a closed
  order, `OrderStatus.IsOpen`/`IsClosed`, 200-symbol chunking, `IsBusinessDayAsync`). Autotrader policy is not
  (heuristic buy matching, fee rule, price filters, USD/KRW sanity range, domain types).
- **Kept after dogfooding** (reasons in `docs/dogfooding/round1.md`): cancel and modify are retried on 5xx and
  network errors (a lost response comes back as 409 `already-canceled` / `already-modified`); response models keep
  `[JsonRequired]`; no logging hook, no trimming/AOT support, no `<param>` docs or range checks on generated methods.
- **Realtime**: the last set passed to `SetSubscriptionsAsync` is the desired state, declared on every connection until
  the server answers it. The half-open check (no frame within `AckTimeout` of a `PING`) arms only after a first `pong`:
  the live server does answer `PING` (seen 2026-11-30), the rule stays as a guard in case that changes.
- **README is in Korean.** Code, comments, exception messages and commit messages are in English.

## Terms of use

- The repo went public and 0.1.0 was published on 2026-11-30 (the user's decision). The terms were read on 2026-11-29
  ("오픈 API 서비스 이용 약관", revised 2026-08-12, <https://corp.tossinvest.com/en/terms/v2?id=752>): nothing in them
  covers client software, redistributing the documents or the trademark. Article 5(2) forbids sharing the keys and
  article 5(3) forbids redistributing or commercially using market data, which the rules below already respect.
  Not read: the consent screen in WTS and the general electronic-transactions terms.

## Sources

Port source: `C:\Users\jj272\Desktop\Source\toss-autotrader` (private; read it, never copy secrets or `.env` values).
Under `apps/api/src/`: `client/auth.ts` (`TokenManager`), `client/http.ts` (`TossHttpClient`, errors),
`util/retry.ts`, `util/pacer.ts`, `client/trading.ts` and `client/market.ts` (helpers, `parseTossTime`).
Tests: `apps/api/tests/tossClient.test.ts`, `apps/api/src/client/parseTossTime.test.ts`.
Out of scope: `client/upbit.ts`, the brokers (`broker/`), strategies, the market calendar module.

Official documents (base `https://openapi.tossinvest.com/openapi-docs/`, index at
<https://developers.tossinvest.com/llms.txt>):

| Document | URL suffix | Version when last read |
|---|---|---|
| OpenAPI (REST) | `latest/openapi.json` | 1.2.31 |
| AsyncAPI (WebSocket) | `latest/asyncapi.json` | 1.2.3 |
| Overview: rate limits, error codes, WebSocket guide | `overview.md` | |
| FAQ | `faq.md` | |

REST base URL `https://openapi.tossinvest.com`, WebSocket `wss://openapi-ws.tossinvest.com/ws/v1`.
A client has exactly one valid access token: issuing a new one revokes the previous one, so REST and
WebSocket must share one `TokenManager`.

## Layout

| Path | Contents |
|---|---|
| `tools/generate.cs` | Generator (file-based app). Reads `spec/openapi.json`, downloading it when missing |
| `tools/LiveCheck/` | Console check against the live API. Not in the solution or the package; reads only, unless `--order` or `--conditional` |
| `src/TossInvestSharp/Generated/` | Generated code (`*.g.cs`). Never edit by hand: change the generator and regenerate |
| `src/TossInvestSharp/Internal/` | Hand-ported transport: `TokenManager`, `RequestPacer`, retry, `TossTransport`, JSON converters |
| `src/TossInvestSharp/Helpers/` | Hand-written partial members next to the generated ones |
| `src/TossInvestSharp/Realtime/` | WebSocket client |
| `tests/TossInvestSharp.Tests/` | `Http/`, `Generated/`, `Helpers/`, `Realtime/`, shared fakes in `Fakes/`; `DogfoodRound1*Tests.cs` are the regression tests of the dogfooding findings |
| `docs/dogfooding/` | Dogfooding records, one file per round |

## Rules

- The Open API has no sandbox. Tests never call the live API: fake the `HttpMessageHandler` and the `WebSocket`.
- Never commit client ids, secrets, account numbers, captured live responses or the official documents.
- Multi-targeted package: `netstandard2.0;netstandard2.1;net8.0;net10.0`.
  Keep new code compatible with netstandard2.0 (no `Math.Clamp`, `Index`/`Range`, etc.) and keep the public API
  identical across target frameworks. Package validation compares every build with the published 0.1.0
  (`PackageValidationBaselineVersion`): a breaking change to the public API fails the build.
- Runtime dependencies: `System.Text.Json` on the netstandard targets only, nothing on net8.0/net10.0.
  Do not add packages for a few lines of code.
- NuGet publishing runs only on `v*` tag push and verifies the tag matches `<Version>` in the csproj.
- Never run `dotnet pack` on its own: `GeneratePackageOnBuild=true` makes it skip the build and
  package a stale `bin` (or fail with NU5026 when `bin` is clean). Use `dotnet build -c Release`,
  then `dotnet test -c Release --no-build`.
- Keep `CHANGELOG.md` (Keep a Changelog format) up to date with user-visible changes.

## Machine notes

- Tests target `net8.0;net10.0` plus `net48` on Windows. This machine has only the .NET 6 and 10 runtimes, so a
  plain `dotnet test` aborts on net8.0; run that target as `DOTNET_ROLL_FORWARD=Major dotnet test -c Release --no-build -f net8.0`.
- The generator is a .NET 10 file-based app: `dotnet run tools/generate.cs -- [--out <dir>] [--spec <file>] [--fetch]`.
  It fails loudly on spec shapes it does not handle; extend it rather than hand-editing `*.g.cs`.
  `ConditionalOrderStatus.Canceled` is hand-written in `Realtime/RealtimeEvents.cs` (realtime-only value); if a
  regenerated `Enums.g.cs` gains `CANCELED` for that struct, delete the hand-written member.
- The live check must run from an allow-listed IP, which is the author's server, not this machine. Publish it as
  one file (`dotnet publish tools/LiveCheck -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true`),
  copy it over, run it with `TOSS_CLIENT_ID`/`TOSS_CLIENT_SECRET` in the environment and delete it afterwards.
  The trading bot on that server uses the same client id, so the two revoke each other's token. `--order` and
  `--conditional` place real orders: prepare the command and let the user start that run themselves.
- CI (`ubuntu-latest`) runs the net8.0 and net10.0 tests on every push to `main`; net48 runs only on Windows.
- README code samples are not built by the solution. After a public API change, compile them in a scratch console
  project outside the repo that references `src/TossInvestSharp/TossInvestSharp.csproj`.

## Commit messages

- **Write all commit messages in English.** No AI or session trailers.
- Format: `<type>: <subject>` (no `[service]` prefix).
  - Types: `feat`, `fix`, `refactor`, `style`, `docs`, `test`, `chore`, `perf`, `ci`, `hotfix`
- Subject: imperative mood, 50 characters or less, no trailing period.
