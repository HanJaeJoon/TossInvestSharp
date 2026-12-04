# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.2.0] - 2026-12-04

### Added

- `TossInvestOptions.RetryRateLimitedOrders` (default `true`, the 0.1.0 behaviour). When `false`, a 429 on order
  creation (`Orders.CreateOrderAsync`) or conditional-order creation (`ConditionalOrders.CreateConditionalOrderAsync`)
  throws the `TossApiException` at once, with `RetryAfter` set, instead of waiting and retrying; the rate limit group
  still backs off for the other callers. Every other call keeps retrying 429.

## [0.1.0] - 2026-11-30

### Added

- `TossInvestClient` and `TossInvestOptions`: client id and secret, account selection by `AccountNo` or `AccountSeq`
  (the only account is used when neither is set), per-attempt request and token timeouts, retry count, and an
  optional caller-owned `HttpClient`. After `Dispose`, calls (also those in flight) throw `ObjectDisposedException`.
- Access token management: issued on first use, renewed before expiry, shared by concurrent callers, re-issued once
  after a 401; a failed issue is not repeated for 10 seconds.
- REST API generated from the official OpenAPI spec 1.2.31: `Market`, `Account`, `Orders` and `ConditionalOrders`,
  with models and string-backed enums (unknown values are kept) in `TossInvestSharp.Models`. Required strings, path
  arguments and enum arguments are checked before a request is sent.
- Helpers: `Orders.GetClosedOrdersAsync` (closed-order paging as `IAsyncEnumerable<Order>`),
  `Orders.FindClosedOrderAsync`, `OrderStatus.IsOpen` and `IsClosed`, `Market.GetPricesAsync` and
  `Market.GetStocksAsync` overloads that split symbol lists into requests of 200, and `Market.IsBusinessDayAsync`.
- Error hierarchy: `TossInvestException`, `TossApiException` (status, code, request id, error data, `Retry-After`),
  `TossNotSentException` and `TossTokenException` for requests that never left the client (`IsRetryable` is false
  for configuration errors).
- Retry with jittered exponential backoff: 429 always (honoring `Retry-After` up to 60 seconds; a longer one fails at
  once); 5xx, network errors and timeouts only for calls that are safe to repeat, so order and conditional-order
  creation are never retried on them.
- Request pacing per Rate Limits Group, with default limits from the official documentation, updated from the
  `X-RateLimit-Limit` header.
- Realtime WebSocket client (`TossInvestClient.CreateRealtime`, namespace `TossInvestSharp.Realtime`) sharing the REST
  client's token: trades, orderbooks, order and conditional-order events read with `ReadAllAsync`; the subscription set
  is replaced as a whole by `SetSubscriptionsAsync`, which reports rejected targets; automatic reconnect with backoff
  and re-declaration, reported by `ConnectionEvent` (`Connected`, `Disconnected`, `ConnectFailed`, `Reconnected`); a
  connection that stops answering `PING` is dropped and reconnected; market data dropped oldest-first past a buffer
  size, order events never dropped; unknown frames kept as `UnknownEvent`.
- Public constructors on the event, subscription-result and exception types, so consumers can build them in tests.

[Unreleased]: https://github.com/HanJaeJoon/TossInvestSharp/compare/v0.2.0...HEAD
[0.2.0]: https://github.com/HanJaeJoon/TossInvestSharp/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/HanJaeJoon/TossInvestSharp/releases/tag/v0.1.0
