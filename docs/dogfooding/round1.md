# TossInvestSharp round 1 dogfooding findings

Target: `TossInvestSharp 0.1.0` at commit `d292e29`, consumed as a snapshot of the Release build: the DLLs of the four
target frameworks by `HintPath`, and the `.nupkg` from a local folder source with its own packages folder.
Three consumers in `%TEMP%\dogfood-TossInvestSharp` (`bot/`, `data/`, `platform/`) were written from the README, the
XML docs and IntelliSense only; the library source was read only to find the cause of a problem.
The Open API has no sandbox, so nothing called the live service. Each consumer built its own fake from the official
documents (OpenAPI 1.2.31, AsyncAPI 1.2.3, the overview and the FAQ).
After the fixes, each scenario was run again against a second snapshot of the fixed working tree.

## Scenarios

- [x] 1. Trading bot (net10.0) against a fake Toss server that speaks real HTTP and real WebSocket on localhost: token
  revocation, order idempotency window, rate limits per group, the WebSocket protocol with fault switches. 20 trouble
  scenarios (429 bursts, 5xx and dropped connections, lost responses, a second client with the same credentials, token
  endpoint down, slow server, half-open socket, idle timeouts, floods, token expiry cycles, every shutdown order, a soak
  of 116 forced disconnects)
- [x] 2. Generated API surface driven from the OpenAPI document: all 42 operations in 10 response modes (348 calls) and
  91 request calls validated against the document
- [x] 3. Screener and account tool: 500 symbols, candles and transactions paged to the end, rankings, sectors,
  calendars, closed orders, conditional orders created, listed, modified and cancelled
- [x] 4. Boundaries: null, empty and `default` arguments, ids that need escaping, cancellation and `Dispose` at every
  point of a call, 200 concurrent calls, tr-TR, de-DE and ar-SA cultures, odd server shapes, a 5 MB body
- [x] 5. Error surface: every exception type the README lists, produced and dumped; no secret, token or account number
  in any message
- [x] 6. .NET Framework 4.8 console on the netstandard2.0 asset (also net6.0 on netstandard2.1 and net10.0), REST and
  realtime against a localhost fake
- [x] 7. Generic host on net8.0 (roll-forward) and net10.0: options from configuration, `IHttpClientFactory`,
  `BackgroundService`, host stopped with a request and a reconnect in flight
- [x] 8. Consumer-side unit tests of code that uses the client
- [x] 9. Package audit: files per target framework, nuspec, dependency groups, symbols, SourceLink, public surface by
  reflection on the four target frameworks
- [x] 10. Trimmed publish
- [x] 11. README as a newcomer: every snippet compiled in the context it implies
- [ ] Native AOT: the machine has no C++ linker, so `PublishAot` never reached ILC
- [ ] The live service (no sandbox; see "Not verified")

---

# Verdict: 0.1.0 can ship. 48 findings (38 in the first run, 10 from the reruns): 17 defects fixed in code, 3 public API changes made before the first release, the rest documented or left for later.

The generated REST surface held up completely: 348 response calls and 91 request calls against the document without a
single mismatch (decimal scale, timestamp offsets, nullability of 389 properties, enum wire values, the account header
on exactly the 15 operations that declare it), identical on net10.0, net8.0 and netstandard2.1 and under three
cultures. Pacing matched the documented table per Rate Limits Group with zero 429s, the one-token rule held under 200
concurrent calls and 30 concurrent 401s, and the public surface is identical on the four target frameworks.

The defects were where the unit tests' in-process fakes could not reach: a real socket that goes quiet, a server that
processes a request and loses the answer, a host that disposes things in the wrong order, the .NET Framework flavor of
`ClientWebSocket`, and arguments no test passed. Two would have hurt a bot badly in a 0.1.0: a half-open WebSocket
that silently stops delivering order events (BOT-1), and a README that called a 5xx on order creation "rejected" while
the order can be live (BOT-2).

## Bugs found (all fixed in this round)

Regression tests, named after the finding ids, under `tests/TossInvestSharp.Tests/`: `DogfoodRound1TransportTests.cs`
(32 cases), `DogfoodRound1RealtimeTests.cs` (20), `DogfoodRound1GeneratedTests.cs` (8) and `DogfoodRound1HelperTests.cs`
(5).

### 1. [BUG, was blocking] A half-open WebSocket was never detected (BOT-1)

The fake stopped sending and stopped answering `PING` but kept the TCP connection open. The client kept sending its
`PING`s, emitted no `Disconnected`, never reconnected, and `ReadAllAsync` went quiet: 73 order closes in 73 s were
learned only because the bot also polled REST. `pong` frames were dropped unread and nothing checked that a `PING` was
answered. Now a session that receives no frame at all within `AckTimeout` of a `PING` ends with a `TimeoutException`
(`Disconnected`, then the normal reconnect). The check arms only after the client has received one `pong`: the live
server answering `PING` is documented but was never observed, and a wrong assumption must not reconnect a quiet market
in a loop. Tests: `Bot1_an_unanswered_ping_ends_the_session_once_a_pong_was_seen_on_any_session`,
`Bot1_an_unanswered_ping_ends_nothing_before_any_pong_was_seen`.

### 2. [BUG] A 403 handshake was retried forever on the netstandard builds (PLAT-1)

| Runtime (asset) | before | after |
|---|---|---|
| net10.0 | `forbidden`, 1 handshake | same |
| net6.0 (netstandard2.1) | `connect-failed`, 10 handshakes in 6 s and counting | `forbidden`, 1 handshake |
| net48 (netstandard2.0) | `connect-failed` with no status, 9 handshakes and counting | `forbidden`, 1 handshake |

The status was read only where `ClientWebSocket.HttpStatusCode` exists. The netstandard branch now takes it from the
inner `WebException`'s `HttpWebResponse` (.NET Framework) or from the `WebSocketException` message (.NET Core 3.1 to 7,
where framework messages are not localized). Tests: three `Plat1_` tests.

### 3. [BUG] Account configuration errors were reported as retryable (BOT-3)

With two accounts and neither `AccountNo` nor `AccountSeq` set, or an `AccountNo` that matches nothing, calls threw
`TossNotSentException` with `IsRetryable = true`, which the README defines as "worth sending again later": a bot
following it retried a configuration error forever. They are now `IsRetryable = false`; a transport failure of the
account lookup stays retryable and is not cached. Also (DATA-13) the constructor rejects an `AccountNo` without digits
and an `AccountSeq <= 0`. Tests: `Bot3_AccountConfigurationErrorIsNotRetryable`,
`Bot3_AccountLookupTransportFailureStaysRetryableAndIsNotCached`,
`Data13_ConstructorRejectsAnAccountNoWithoutDigitsAndANonPositiveAccountSeq`.

### 4. [BUG] One 429 with a long `Retry-After` froze a whole group for every caller (DATA-1)

A 429 with `Retry-After: 3600` made the caller wait an hour per retry, and every other call of the same Rate Limits
Group waited with it, cancellable only by the caller's own token. A `Retry-After` above 60 s now fails the call at once
with the `TossApiException` (its `RetryAfter` keeps the server's value) and holds the group for 60 s only. Tests:
`Data1_ARetryAfterAboveTheCapFailsAtOnceAndPenalizesTheGroupForTheCapOnly`, `Data1_ARetryAfterAtTheCapIsStillWaitedOn`.

### 5. [BUG] `.` and `..` as path arguments reached other endpoints (DATA-3)

| Call | Request sent before |
|---|---|
| `ModifyOrderAsync("..", req)` | `POST /api/v1/modify` |
| `CancelOrderAsync(".")` | `POST /api/v1/orders/cancel` |
| `GetOrderAsync(".")` | `GET /api/v1/orders/` (the list endpoint) |
| `GetSectorStocksAsync("..", Kr)` | `GET /api/v1/stocks?marketCountry=KR` |

`Uri.EscapeDataString` leaves dots alone and `System.Uri` collapses dot segments. The generator now emits a check that
throws `ArgumentException` before anything is sent. Test: `Data3_DotPathArgumentsAreRejectedBeforeSending`.

### 6. [BUG] Required arguments were not validated (DATA-4)

A null path argument threw `ArgumentNullException` naming `stringToEscape`; a null required query argument was dropped
and the request sent without it; an empty id changed the URL (`POST /api/v1/orders//cancel`); `default` enum structs
went out as empty values (`interval=`, `transactionTypes=BUY,,SELL`); the symbol-list helpers sent `symbols=005930,,, `.
Generated methods now check required strings, path arguments, enum structs and list elements and throw with the method's
own parameter name; the helpers reject null and blank symbols and an empty order id. Required properties inside request
bodies are still left to the server (400). Tests: `Data4_*` (9).

### 7. [BUG] A disposed client looked like a transient failure, or kept working (BOT-10, DATA-6, PLAT-8)

After `Dispose()` a call threw `TossTokenException` with `IsRetryable = true` (library-owned `HttpClient`) or simply
succeeded (caller-supplied one); a call in flight was classified as a timeout and retried on the disposed `HttpClient`;
a realtime client whose owner was disposed went silent at its next reconnect and `ReadAllAsync` never ended. Now
`Dispose()` marks the client disposed in both ownership modes: later calls, calls in flight or waiting and
`CreateRealtime()` throw `ObjectDisposedException` naming `TossInvestClient`, never retried, and such a realtime client
stops with `TossRealtimeException` code `client-disposed`. Tests: `Bot10_Data6_Plat8_CallsAfterDisposeThrowObjectDisposedException`,
`Bot10_Data6_DisposeEndsAWaitingCallWithoutRetry`, `Plat8_disposing_the_owner_stops_the_realtime_client_at_its_next_reconnect`,
`Plat8_CreateRealtime_on_a_disposed_client_throws`.

### 8. [BUG] A token with `expires_in` of 60 s or less was re-issued on every call (BOT-5, DATA-8)

With a fixed 60 s expiry margin such a token was expired when stored: 203 tokens in 40 s, each revoking the one the
WebSocket had just connected with (32 reconnects). Not reachable today (tokens last 24 h), but it broke the library's
own rule of never issuing tokens in a loop. The margin is now `min(60 s, expires_in / 2)`. Test:
`Bot5_Data8_AShortLivedTokenIsCachedForHalfItsLife`.

### 9. [BUG] The token endpoint's `Retry-After` was ignored and the failure cooldown was invisible (BOT-6, DATA-8)

A token 429 with `Retry-After: 1` was retried after 340 ms. After a failed issue every call within 10 s got the same
cached exception with nothing saying so, although `IsRetryable` was true. The token loop now waits for `Retry-After`
(same 60 s cap), and a call failing fast in the cooldown gets a new `TossTokenException` whose message says issuance is
paused for N s and that no request was sent (the cached failure is its `InnerException`). Tests:
`Data8_ATokenRetryAfterIsHonored`, `Data8_ATokenRetryAfterAboveTheCapFailsAtOnce`,
`Bot6_Data8_AFailureDuringTheCooldownSaysItWasCached`.

### 10. [BUG] A lowered `X-RateLimit-Limit` took effect one request late (DATA-5)

After a response announcing 1 request per second, the next three calls were spaced 74 ms, 1009 ms and 1006 ms: the next
slot had been computed with the old interval. That is one avoidable 429 each time the service lowers a limit (the
documented peak-time limit, for example). Test: `Data5_ALoweredLimitAppliesToTheVeryNextRequest`.

### 11. [BUG] Smaller ones

- A decimal that is numeric but does not fit `System.Decimal` failed with "is not a decimal" (DATA-11). Tests: `Data11_*`.
- `PackageTags` were comma-separated, which nuspec reads as tokens like `Toss,` (PLAT-13); the description did not
  mention realtime. Test: `Plat13_PackageTagsHaveNoSpacesAndTheDescriptionMentionsRealtime`.
- The library-owned `HttpClient` never recycled connections, so a client living for weeks would not see a DNS change
  (PLAT-7). On net8.0+ it now uses `PooledConnectionLifetime` 15 min. Test:
  `Plat7_TheOwnedHttpClientRecyclesPooledConnections`.
- `OrderStatus.IsClosed` was documented as "the statuses the API lists under its CLOSED filter", but the API lists
  `PARTIAL_FILLED` under both OPEN and CLOSED (DATA-2). The behavior stays (`PARTIAL_FILLED` is open); the docs now say
  that such an order can be finished and that the closed list is the reliable signal.

## Public API changes made before the first release

- **`TossTokenException.StatusCode` is `HttpStatusCode?`** (`null` when there was no response); it was `int` with 0,
  next to `TossApiException.StatusCode` of type `HttpStatusCode` (BOT-8, DATA-7, reported twice independently).
- **`RealtimeConnectionState.ConnectFailed`**: every failed and retried connection attempt emits a `ConnectionEvent`
  with it and the error (PLAT-3). Before, a reader saw one `Disconnected` and then silence, and could not tell
  "reconnecting, attempt 7, 503" from a quiet market; a first connection that never succeeded gave no event at all.
- **Public constructors** on the event types, `SubscriptionResult`, `SubscriptionRejection`, `TossApiException`,
  `TossTokenException` and `TossRealtimeException` (PLAT-4): a consumer's test of an event handler or a `catch` branch
  needed reflection.
- XML summaries on the four API group classes and the four client properties (PLAT-12).

## Documentation fixes

- **A 5xx on order creation was labelled "the server rejected it" (BOT-2, was blocking).** The fake placed the order
  and answered 500: a bot written from the README's table dropped the order from its books and left it live. The table
  now splits `TossApiException` into 4xx (rejected) and 5xx (unknown outcome), and the sample has the matching branch.
- Cancel and modify are retried, so a lost response comes back as 409 `already-canceled` / `already-modified`, and
  modify loses the replacement's id (BOT-4): documented with what to do. The 10 s token cooldown (BOT-6) and the worst
  case of one call, over 80 s with the defaults (BOT-7), are stated.
- The packaged README said the package was not published and showed a `ProjectReference` (PLAT-5). It installs by
  package now, and the repo-only sections say so.
- New sections: hosts and DI (PLAT-7), testing your own code with a stub handler (PLAT-4), .NET Framework and
  netstandard (C# 7.3 default, `System.Net.Http` reference, System.Text.Json 10.x: PLAT-6, PLAT-10), trimming with the
  verified workaround (PLAT-2).
- The enum structs cannot be `case` labels (DATA-10): a working `switch` sample. `IsBusinessDayAsync(Kr, DateTime.Today)`
  asked about the machine's date, not the Korean one (DATA-9): the sample computes the KST date and the README says
  dates are calendar dates in the market's zone. Strict required fields in responses are stated (PLAT-11).

## Rerun against the fixed build

Each scenario was run again by a fresh consumer against the fixed build, with a verdict per finding and the first run's
measurements as the baseline. No regressions in any of the three.

| Scenario | Result |
|---|---|
| Bot (16 min, net10.0) | Half-open socket: ends 5.0 s after the freeze with `PingInterval` 1 s and `AckTimeout` 3 s, reconnected at 5.9 s, 66 order events (11 before). A server that never answers `PING`: 117 `PING`s in 60 s, 0 disconnects. `expires_in` 5 s over 40 s: 16 tokens and 152 order events (203 and 25 before). Dispose with a call pending: `ObjectDisposedException` at once (0.29 s later and naming `HttpClient` before). Pacing, 429 handling, create-order safety, reconnect times and the soak are unchanged. |
| Generated API (16 min; net10.0, net8.0, netstandard2.1; 3 cultures, 3 time zones) | Response sweep (348) and request sweep (91) identical to the first run. A new sweep of 7,988 spec-valid argument values: none rejected by the new checks, none changed on the wire. A 429 with `Retry-After: 3600` fails in 2 ms and the group resumes after 60 s. A lowered limit applies to the next call (gap 1001 to 1010 ms; 74 ms before). |
| Platform (3 min; net48, net6.0, net8.0, net10.0) | 403 handshake: `forbidden` after 1 handshake on net48 and net6.0; 401 re-issues once and 503 keeps retrying on all three runtimes. Consumer tests need no reflection. 40 calls in flight or waiting at `Dispose` all end with `ObjectDisposedException`. Public surface identical on the four target frameworks; against the first dump only the 11 constructors, `ConnectFailed` and the `StatusCode` type differ. |

### Found by the rerun

The bot rerun added a harder case, the bot starting while the token endpoint is down for 15 s, and found three more
problems in the realtime client. All fixed:

- **A set that could not be declared was forgotten (BOT-13).** `SetSubscriptionsAsync` threw `connect-failed`, the
  client kept retrying and came up `Connected` with no subscriptions: 0 of 46 order events arrived, and the connection
  looked healthy. `remembered` was only set by an ack. The last requested set is now the desired state: every connection
  declares it until the server has answered a declaration of it (an ack, or a refusal of the whole declaration, which
  keeps the previous set).
- **With `Orders()` and no `AccountSeq`, a failed account lookup meant the connection loop never started (BOT-12)**: 0
  connections and no events in 35 s. The request is recorded and the loop started before the lookup; the loop resolves
  the account itself.
- **A connection that froze in its first minute was never detected (BOT-15)**: the answer check arms on the first
  `pong`, and the first `PING` went out after one `PingInterval`. A `PING` is now sent as soon as a session starts.
- With the account lookup now inside the connection loop, an account that cannot be chosen (several accounts and none
  configured) would reconnect forever; it stops the client with the new code `account-failed`.

Checked with the bot suite on a third snapshot (16 min, no scenario failed): with the token endpoint down for the
first 15 s the client comes up `Connected` at 15.2 s (no `AccountSeq`) and 16.5 s (`AccountSeq` set) and delivers 74 of
75 and 84 of 88 order events (0 before); a connection frozen 2 s after it opened, with the default settings, is ended
at 70 s (never before); the server that never answers `PING` is still left alone (118 `PING`s, 0 disconnects); the soak
is unchanged (116 disconnects, one token, re-declared after 765 ms median). The platform suite and the 14 README code
blocks were also run again on that snapshot; the generated-API suite was not (nothing it covers changed except the
`"NaN"` message, which has a unit test).

Tests: the `Bot12_`, `Bot13_` and `Bot15_` tests in `DogfoodRound1RealtimeTests.cs`. The cost of the first fix: a first
`SetSubscriptionsAsync` on a new connection is declared twice (by the loop, then by the caller), about 250 ms slower.

Also from the reruns: the README order sample treated 409 `request-in-progress` on a resend as "rejected" (BOT-14); two
new README samples missed a `using` (PLAT-15); the one silent retry with a re-issued token was not mentioned next to
`ConnectFailed` (PLAT-16); the 60 s group hold after a long `Retry-After` was not stated (BOT-16); `"NaN"` was reported
as "does not fit System.Decimal" by the fix for DATA-11 (DATA-15). All fixed.

Left for later from the reruns: pacing has no margin, so under load arrivals at the server can be closer than the
interval and a 1 request per second group can show 2 requests in a 1 s window (DATA-14; present before the round, the
429 it could cause is retried); empty optional strings, whitespace-only symbols and empty items inside a comma-separated
string still reach the wire (DATA-16; the server answers 400).

## Left as-is (with reasons)

1. **Cancel and modify are still retried on network errors and 5xx (BOT-4).** Without the retry the caller is in the
   same place (outcome unknown, resync needed) and loses the automatic recovery from failures before processing.
   Documented instead.
2. **Response models keep `[JsonRequired]` (PLAT-11).** A response missing a field the document calls required fails
   the call instead of leaving a price or quantity at 0. Only about 8 of the 42 operations have been seen live, so a
   server that deviates from its document would make an endpoint unusable until a new release; that risk is accepted
   and documented.
3. **No logging or diagnostics hook (BOT-9, PLAT-3).** Retries and token requests are visible through an
   `IHttpClientFactory` client's logs, reconnect attempts through `ConnectFailed`. A hook is additive and can come later.
4. **No trimming or native AOT support (PLAT-2).** JSON goes through reflection; a trimmed app fails on its first
   call. The README gives the workaround that was verified for trimming. A source-generated context is additive.
5. **Generated methods carry no `<param>` docs, range hints or range checks (DATA-13, PLAT-12)**, and required
   properties of request bodies are not checked client-side (DATA-4). The server answers 400.
6. **Helpers stay at five.** Pagers for transactions, candles and conditional orders (a page can be empty while
   `hasNext` is true) and string constants next to the enum structs were suggested; both are additive.
7. **Nothing stops a third realtime client (BOT-11).** Three clients on one account evict each other in a loop; the
   XML doc of `CreateRealtime` now says so.
8. **The handshake status stays internal (PLAT-9)**, request ids of successful responses are not exposed (DATA-12),
   there is no overall per-call deadline option (BOT-7), fractions beyond 28 digits are rounded silently (DATA-11).
9. **netstandard consumers get System.Text.Json 10.x (PLAT-10).** An app pinned to 8.x fails restore with NU1605.

## Not verified

- Native AOT (no C++ linker on the machine).
- Anything that needs the live service: whether the server answers `PING` with a pong (the reason for the arming rule
  of bug 1), whether `auth-revoked` and `server-shutdown` end with a close frame, real `Retry-After` values, whether
  `GetOrderAsync` shows `PARTIAL_FILLED` for a finished order, real 403 handshake bodies.
- Linux and macOS hosts, Mono and Unity; the netstandard2.1 asset ran only on .NET 6.
- Half-open detection against real TCP behavior: the fake simulated it at the application level.

## Test results

After the fixes: `dotnet build -c Release` with 0 warnings and 0 errors. `dotnet test -c Release --no-build`: net10.0
219 passed, net48 218 passed (one test is net8.0+ only), net8.0 (roll-forward) 219 passed. Before the round: 154.
Regenerating with `tools/generate.cs` twice gives identical output.

## Assets

- Consumers and their reports: `%TEMP%\dogfood-TossInvestSharp\bot`, `data`, `platform` (`REPORT.md` for the first run,
  `RERUN.md` for the second). Rerun commands: `dotnet run --project Bot -c Release -- scenarios`, `bash run.sh`,
  `bash run-all.sh`.
- Snapshots: `%TEMP%\dogfood-TossInvestSharp\_lib` (commit d292e29), `_lib2` (the round 1 fixes) and `_lib3` (plus the
  fixes for the rerun findings).
