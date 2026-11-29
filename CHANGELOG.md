# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- `TossInvestClient` and `TossInvestOptions`: client id and secret, account selection by `AccountNo` or `AccountSeq`
  (the only account is used when neither is set), per-attempt request and token timeouts, retry count, and an
  optional caller-owned `HttpClient`.
- Access token management: issued on first use, renewed before expiry, shared by concurrent callers, re-issued once
  after a 401.
- REST API generated from the official OpenAPI spec 1.2.31: `Market`, `Account`, `Orders` and `ConditionalOrders`,
  with models and string-backed enums (unknown values are kept) in `TossInvestSharp.Models`.
- Helpers: `Orders.GetClosedOrdersAsync` (closed-order paging as `IAsyncEnumerable<Order>`),
  `Orders.FindClosedOrderAsync`, `OrderStatus.IsOpen` and `IsClosed`, `Market.GetPricesAsync` and
  `Market.GetStocksAsync` overloads that split symbol lists into requests of 200, and `Market.IsBusinessDayAsync`.
- Error hierarchy: `TossInvestException`, `TossApiException` (status, code, request id, error data, `Retry-After`),
  `TossNotSentException` and `TossTokenException` for requests that never left the client.
- Retry with jittered exponential backoff: 429 always (honoring `Retry-After`); 5xx, network errors and timeouts only
  for calls that are safe to repeat, so order and conditional-order creation are never retried on them.
- Request pacing per Rate Limits Group, with default limits from the official documentation, updated from the
  `X-RateLimit-Limit` header.
- Realtime WebSocket client (`TossInvestClient.CreateRealtime`, namespace `TossInvestSharp.Realtime`) sharing the REST
  client's token: trades, orderbooks, order and conditional-order events read with `ReadAllAsync`; the subscription set
  is replaced as a whole by `SetSubscriptionsAsync`, which reports rejected targets; automatic reconnect with backoff
  and re-declaration, reported by `ConnectionEvent`; market data dropped oldest-first past a buffer size, order events
  never dropped; unknown frames kept as `UnknownEvent`. Tested against fakes only.

[Unreleased]: https://github.com/HanJaeJoon/TossInvestSharp/commits/main
