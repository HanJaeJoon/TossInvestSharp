# TossInvestSharp

[토스증권 Open API](https://developers.tossinvest.com/docs)를 .NET에서 쓰기 위한 비공식 클라이언트입니다.

- 토스증권, 비바리퍼블리카와 관계없는 개인 프로젝트이며 두 회사의 보증이나 지원을 받지 않습니다.
- 아직 NuGet에 배포하지 않았습니다(0.1.0 미출시). 지금은 저장소를 받아 프로젝트 참조로 씁니다.
- 대상 프레임워크: `netstandard2.0`, `netstandard2.1`, `net8.0`, `net10.0`
- 런타임 의존성: netstandard 대상에서만 `System.Text.Json`을 참조합니다. `net8.0`, `net10.0`에는 의존성이 없습니다.

```xml
<ItemGroup>
  <ProjectReference Include="..\TossInvestSharp\src\TossInvestSharp\TossInvestSharp.csproj" />
</ItemGroup>
```

## 시작하기 전에

- 토스증권 WTS의 Open API 설정에서 `client_id`와 `client_secret`을 발급받습니다.
- 같은 화면에서 API를 호출할 서버의 공인 IP를 허용 IP로 등록합니다. 호출할 때마다 IP가 바뀌는 환경에서는 등록한 IP와 달라져 차단되므로 고정 IP가 필요합니다.
- 발급 절차와 조건은 바뀔 수 있으니 [공식 문서](https://developers.tossinvest.com/docs)를 따르세요.
- **Open API에는 샌드박스(모의 투자 환경)가 없습니다.** 이 라이브러리로 하는 모든 호출은 실제 계좌에 대한 실제 요청이고, 주문은 실제로 체결됩니다.

## 빠른 시작

클라이언트를 만듭니다. 키는 코드에 적지 말고 환경 변수나 비밀 저장소에서 읽으세요.

```csharp
using TossInvestSharp;
using TossInvestSharp.Models;

using var client = new TossInvestClient(new TossInvestOptions
{
    ClientId = Environment.GetEnvironmentVariable("TOSS_CLIENT_ID")!,
    ClientSecret = Environment.GetEnvironmentVariable("TOSS_CLIENT_SECRET")!,
    // AccountNo = "123-45-678901", // 계좌가 둘 이상일 때만 필요
});
```

계좌 단위 호출(잔고, 주문 등)에는 계좌 지정이 필요합니다.

- 자격 증명에 계좌가 하나뿐이면 아무것도 지정하지 않아도 그 계좌를 씁니다.
- 계좌가 여러 개면 `AccountNo`(계좌번호, 숫자만 비교하므로 `-` 유무는 상관없음)나 `AccountSeq`를 지정합니다.
- `AccountSeq`를 지정하면 그대로 쓰고, 아니면 첫 계좌 단위 호출 때 계좌 목록을 한 번 조회해 기억합니다.

현재가 조회:

```csharp
var prices = await client.Market.GetPricesAsync(new[] { "005930", "000660" });
foreach (var p in prices)
    Console.WriteLine($"{p.Symbol} {p.LastPrice} {p.Currency.Value}");
```

보유 종목 조회:

```csharp
var holdings = await client.Account.GetHoldingsAsync();
Console.WriteLine($"평가금액 합계: {holdings.MarketValue.Amount.Krw}원");
foreach (var item in holdings.Items)
    Console.WriteLine($"{item.Name} {item.Quantity}주, 평균 {item.AveragePurchasePrice}, 현재 {item.LastPrice}");
```

지정가 매수 주문을 내고 취소하기:

```csharp
var created = await client.Orders.CreateOrderAsync(new OrderCreateRequest
{
    ClientOrderId = Guid.NewGuid().ToString("N"),
    Symbol = "005930",
    Side = OrderSide.Buy,
    OrderType = OrderType.Limit,
    Quantity = 1,
    Price = 50000m,
});

var order = await client.Orders.GetOrderAsync(created.OrderId);
Console.WriteLine($"{order.OrderId} {order.Status.Value}, 체결 {order.Execution.FilledQuantity}");

if (order.Status.IsOpen)
    await client.Orders.CancelOrderAsync(created.OrderId);
```

`ClientOrderId`는 선택이지만, 응답을 못 받았을 때 같은 주문을 안전하게 다시 보내려면 지정해 두는 편이 좋습니다([재시도와 요청 간격](#재시도와-요청-간격) 참고).

## 자격 증명당 클라이언트 하나

한 `client_id`에서 유효한 액세스 토큰은 하나뿐이고, 새 토큰을 발급하면 이전 토큰은 무효가 됩니다. 그래서:

- `TossInvestClient`는 `client_id`마다 하나만 만들어 프로세스 전체에서 공유합니다. 인스턴스는 스레드 안전합니다.
- 같은 자격 증명으로 인스턴스를 둘 만들거나 다른 프로세스에서 동시에 쓰면 서로의 토큰을 계속 무효로 만듭니다. 이 라이브러리는 401을 받으면 토큰을 한 번 재발급해 다시 시도하므로, 두 쪽이 번갈아 재발급하며 요청이 실패합니다.
- DI를 쓴다면 싱글턴으로 등록합니다.

```csharp
services.AddSingleton(_ => new TossInvestClient(new TossInvestOptions
{
    ClientId = clientId,
    ClientSecret = clientSecret,
}));
```

`HttpClient`를 직접 넘기는 생성자 `TossInvestClient(TossInvestOptions, HttpClient)`도 있습니다. 이때 `HttpClient`의 수명은 호출한 쪽이 관리하고, `HttpClient.Timeout`은 `RequestTimeout`보다 길게 둡니다.

## API 구성

| 속성 | 내용 |
|---|---|
| `client.Market` | 시세, 호가, 캔들, 종목 정보, 환율, 장 운영일, 순위, 지수, 업종 |
| `client.Account` | 계좌 목록, 보유 종목, 거래 내역 |
| `client.Orders` | 주문 생성, 정정, 취소, 조회, 매수 가능 금액, 매도 가능 수량, 수수료 |
| `client.ConditionalOrders` | 조건 주문 생성, 정정, 취소, 조회 |

- 메서드 이름은 공식 OpenAPI 명세의 `operationId`를 따릅니다(`getHoldings` -> `GetHoldingsAsync`). 모든 메서드는 마지막 인자로 `CancellationToken`을 받습니다.
- 요청, 응답 모델과 열거형은 `TossInvestSharp.Models` 네임스페이스에 있습니다.
- 금액, 수량, 비율은 `decimal`, 시각은 `DateTimeOffset`, 날짜는 `DateTime`입니다.
- 열거형은 C# `enum`이 아니라 문자열을 감싼 구조체입니다. 명세는 새 값이 추가될 수 있으니 모르는 값도 받아들이라고 요구하므로, 이 버전이 모르는 값이 와도 예외 없이 `Value`에 원문을 그대로 남깁니다.

```csharp
if (order.Status == OrderStatus.Filled)
    Console.WriteLine("전량 체결");
else if (order.Status.IsClosed)
    Console.WriteLine($"종료: {order.Status.Value}");

var future = new OrderStatus("SOMETHING_NEW");
Console.WriteLine(future.Value);   // SOMETHING_NEW
Console.WriteLine(future.IsOpen);  // True
```

`switch`로 분기할 때는 `default` 분기를 꼭 두세요.

## 헬퍼

토스증권 API를 쓰면서 반복해서 필요했던 처리만 생성된 메서드 옆에 더했습니다.

| 멤버 | 하는 일 |
|---|---|
| `Orders.GetClosedOrdersAsync(symbol, from, to, pageSize)` | 종료된 주문을 `nextCursor`를 따라 끝까지 넘기며 `IAsyncEnumerable<Order>`로 돌려줍니다. 페이지는 필요할 때 요청하므로 열거를 멈추면 요청도 멈춥니다. |
| `Orders.FindClosedOrderAsync(orderId, symbol, from, maxPages)` | 종료된 주문 목록에서 `orderId`를 찾습니다. 기본으로 100건짜리 5페이지까지 보고, 없으면 `null`입니다. |
| `OrderStatus.IsOpen`, `OrderStatus.IsClosed` | `FILLED`, `CANCELED`, `REJECTED`, `REPLACED`, `CANCEL_REJECTED`, `REPLACE_REJECTED`는 종료, 나머지(모르는 값 포함)는 미종료입니다. |
| `Market.GetPricesAsync(IEnumerable<string>)`, `Market.GetStocksAsync(IEnumerable<string>)` | 종목 코드 목록을 200개씩 나눠 차례로 요청하고 결과를 순서대로 합칩니다. 쉼표로 이은 `string`을 받는 원래 메서드도 그대로 있습니다. |
| `Market.IsBusinessDayAsync(market, date)` | 장 운영일 API로 한국(`MarketCountry.Kr`)이나 미국(`MarketCountry.Us`) 시장이 그날 열리는지 알려줍니다. |

```csharp
await foreach (var order in client.Orders.GetClosedOrdersAsync(from: new DateTime(2026, 11, 1), to: new DateTime(2026, 11, 28)))
    Console.WriteLine($"{order.OrderedAt:yyyy-MM-dd HH:mm} {order.Symbol} {order.Side.Value} {order.Status.Value}");

// 단건 조회가 PENDING으로 남아 있으면 종료 주문 목록에서 다시 찾는다.
var detail = await client.Orders.GetOrderAsync(orderId);
if (detail.Status == OrderStatus.Pending)
    detail = await client.Orders.FindClosedOrderAsync(orderId, symbol: detail.Symbol, from: detail.OrderedAt.Date) ?? detail;

bool open = await client.Market.IsBusinessDayAsync(MarketCountry.Kr, DateTime.Today);
```

## 오류 처리

라이브러리가 일부러 던지는 예외는 모두 `TossInvestException`을 상속합니다. 주문에서는 "주문이 들어갔는가"가 가장 중요하므로 예외별로 정리하면 다음과 같습니다.

| 예외 | 의미 | 주문 |
|---|---|---|
| `TossNotSentException` | 요청이 클라이언트를 떠나지 않았습니다(계좌 조회 실패 등). `IsRetryable`이 `true`면 나중에 다시 보내 볼 만합니다. | 들어가지 않음 |
| `TossTokenException` | `TossNotSentException`의 하위 형식. 재시도 후에도 토큰 발급에 실패했습니다(`StatusCode`, `Error`, `ErrorDescription`). | 들어가지 않음 |
| `TossApiException` | API가 오류 상태로 응답했습니다. `StatusCode`, `Code`(오류 코드), `ApiMessage`, `RequestId`, `ErrorData`(오류의 부가 정보), `RetryAfter`, `Body`를 담습니다. | 서버가 거절함 |
| `HttpRequestException`, `IOException`, `TimeoutException` | 네트워크 오류나 시간 초과로 응답을 받지 못했습니다. 감싸지 않고 그대로 던집니다. | **알 수 없음**, 들어갔을 수 있음 |
| `TossInvestException`(기본 형식 그대로) | 성공 응답을 받았지만 해석하지 못했습니다. 본문이 비었거나 `result`가 `null`인 경우도 여기에 해당합니다. | **서버는 처리함** |

```csharp
try
{
    var created = await client.Orders.CreateOrderAsync(request);
    Console.WriteLine($"주문 접수: {created.OrderId}");
}
catch (TossNotSentException ex)
{
    // 요청이 나가지 않았다. 주문은 생기지 않았다 (TossTokenException 포함).
    Console.WriteLine($"전송 안 됨 (재시도 가능: {ex.IsRetryable}): {ex.Message}");
}
catch (TossApiException ex)
{
    // API가 오류로 응답했다.
    Console.WriteLine($"{(int)ex.StatusCode} {ex.Code} {ex.ApiMessage} requestId={ex.RequestId} data={ex.ErrorData}");
}
catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is TimeoutException)
{
    // 응답을 못 받았다. 주문이 들어갔을 수도 있다.
    Console.WriteLine($"결과 불명: {ex.Message}. 주문 내역을 확인할 것");
}
catch (TossInvestException ex)
{
    // 서버는 요청을 처리했지만 응답을 읽지 못했다.
    Console.WriteLine($"처리됨, 응답 해석 실패: {ex.Message}");
}
```

`TossInvestException`은 기본 형식이라 마지막에 잡아야 합니다. 호출한 쪽의 `CancellationToken`으로 취소하면 `OperationCanceledException`이 그대로 나옵니다. 주문 생성 요청을 보낸 뒤에 취소했다면 이때도 주문 결과는 알 수 없습니다.

## 재시도와 요청 간격

재시도 횟수는 `TossInvestOptions.MaxRetries`(기본 4, 첫 시도 제외)이고, 대기 시간은 0.5초에서 시작해 두 배씩 늘려 최대 8초까지이며 무작위 편차를 섞습니다. 시도당 시간 제한은 `RequestTimeout`(기본 15초), 토큰 발급은 `TokenTimeout`(기본 10초)입니다.

| 실패 | 재시도 |
|---|---|
| 429 | 항상. `Retry-After`만큼(없으면 2초 이상) 기다립니다. 처리 전에 거절된 요청이라 주문도 다시 보냅니다. |
| 5xx, 네트워크 오류, 시간 초과 | 다시 보내도 안전한 호출만. **주문 생성(`CreateOrderAsync`)과 조건 주문 생성(`CreateConditionalOrderAsync`)은 다시 보내지 않습니다.** 조회와 주문 정정, 취소는 다시 보냅니다. 정정은 가격과 수량을 절댓값으로 지정하므로 반복해도 주문이 늘거나 두 번 바뀌지 않습니다. |
| 401 | 토큰을 재발급해 한 호출에 한 번만 다시 보냅니다. 오류 코드가 `edge-blocked`, `login-user-not-found`면 다시 보내지 않습니다. |
| 그 밖의 4xx | 다시 보내지 않습니다. |

주문 생성에서 5xx나 네트워크 오류가 나면 서버가 이미 주문을 받았을 수 있어서 자동으로 다시 보내지 않습니다. 응답을 받지 못했을 때 공식 [FAQ](https://developers.tossinvest.com/docs/faq)가 안내하는 방법은 처음 요청과 같은 `clientOrderId`, 같은 내용으로 10분 안에 다시 보내는 것입니다. 이 경우 서버는 새 주문을 만들지 않고 처음 결과를 돌려줍니다. 라이브러리는 이 재전송을 스스로 하지 않으니 필요하면 호출하는 쪽에서 직접 하세요. `clientOrderId`를 지정하지 않은 주문은 다시 보낼 때마다 새 주문이 됩니다.

요청 간격은 API 명세의 Rate Limits Group별로 따로 맞춥니다. 기본 한도는 공식 문서의 표를 따르고, 응답의 `X-RateLimit-Limit` 헤더를 받으면 그 값으로 바꿉니다. 429를 받으면 같은 그룹의 다른 요청도 함께 늦춥니다. 한도는 클라이언트 인스턴스 안에서만 조율하므로, 같은 자격 증명을 여러 프로세스에서 쓰면 한도를 넘을 수 있습니다.

## 실시간(WebSocket)

> 실제 서비스에서는 연결, 구독 선언, 180초를 넘기는 연결 유지까지 확인했습니다(2026-11-29). 체결, 호가, 주문 이벤트 수신과 재연결은 아직 가짜 WebSocket 테스트로만 검증했습니다. 전체 범위는 [실제 API로 확인한 범위](#실제-api로-확인한-범위)에 있습니다.

실시간 체결, 호가와 내 계좌의 주문 이벤트를 WebSocket으로 받습니다. 형식은 `TossInvestSharp.Realtime` 네임스페이스에 있고, 이벤트에 담긴 `Trade`, `OrderbookResponse`, `Order`는 REST와 같은 모델입니다.

### 만들기

```csharp
using TossInvestSharp.Realtime;

await using var realtime = client.CreateRealtime();
```

- `TossInvestClient.CreateRealtime()`으로 만들면 REST 클라이언트와 같은 토큰과 계좌 설정을 씁니다. 토큰을 새로 발급하면 이전 토큰이 무효가 되므로, 실시간 쪽이 토큰을 따로 받으면 REST 호출이 실패합니다. 반드시 같은 `TossInvestClient`에서 만드세요.
- 연결은 첫 `SetSubscriptionsAsync` 호출 때 맺습니다. 설정은 `TossRealtimeOptions`(핑 간격, 응답 대기 시간, 재연결 최대 대기, 시세 버퍼 크기)로 바꿀 수 있습니다.
- 계좌당 동시 연결은 2개까지이고, 세 번째 연결이 생기면 가장 오래된 연결이 끊깁니다. 프로세스당 실시간 클라이언트는 하나만 두세요.
- 다 쓰면 `await using`이나 `DisposeAsync()`로 닫습니다. 연결 자리를 바로 돌려주기 위해서도 필요하고, `TossInvestClient`보다 먼저 닫아야 합니다.

### 구독 선언

`SetSubscriptionsAsync`는 구독 목록을 **통째로 바꿉니다.** 하나를 더하거나 빼려면 유지할 구독까지 전부 다시 넘깁니다. 빈 목록을 넘기면 모두 해지합니다.

```csharp
var result = await realtime.SetSubscriptionsAsync(new[]
{
    RealtimeSubscription.Trades(MarketCountry.Kr, "005930", "000660"),
    RealtimeSubscription.Orderbook(MarketCountry.Us, "AAPL"),
    RealtimeSubscription.Orders(),
}, stoppingToken);

foreach (var r in result.Rejected)
    Console.WriteLine($"구독 거절: {r.Target} {r.Code} {r.Message}");
```

- `result.Subscribed`는 지금 구독 중인 대상(`trade:kr:005930`, `personal:order:3` 등), `result.Rejected`는 서버가 거절한 대상과 사유 코드(`stock-not-found` 등)입니다.
- 거절된 대상은 클라이언트가 기억하는 구독 목록에서 빠지므로, 재연결 때 다시 선언하지 않습니다.
- 선언 전체가 거절되거나 응답 전에 연결이 끊기면 `TossRealtimeException`(`Code`에 사유)이, 응답이 `AckTimeout` 안에 오지 않으면 `TimeoutException`이 납니다.
- `RealtimeSubscription.ConditionalOrders()`로 조건 주문 이벤트도 받을 수 있습니다.

### 이벤트 읽기

```csharp
await foreach (var e in realtime.ReadAllAsync(stoppingToken))
{
    switch (e)
    {
        case TradeEvent t:
            Console.WriteLine($"{t.Symbol} 체결 {t.Trade.Price} x {t.Trade.Volume}");
            break;
        case OrderbookEvent o:
            Console.WriteLine($"{o.Symbol} 매도1 {o.Orderbook.Asks.FirstOrDefault()?.Price} 매수1 {o.Orderbook.Bids.FirstOrDefault()?.Price}");
            break;
        case OrderEvent oe:
            Console.WriteLine($"주문 {oe.Order.OrderId} {oe.Event.Value} 체결 {oe.Order.Execution.FilledQuantity}");
            break;
        case ConnectionEvent { State: RealtimeConnectionState.Reconnected }:
            // 끊긴 동안의 이벤트는 다시 오지 않는다. REST로 주문 상태를 다시 맞춘다.
            var open = await client.Orders.GetOrdersAsync(OrderStatusFilter.Open, cancellationToken: stoppingToken);
            Console.WriteLine($"재연결, 미체결 {open.Orders.Count}건 재확인");
            break;
        case ConnectionEvent c:
            Console.WriteLine($"연결 상태: {c.State} {c.Error?.Message}");
            break;
        case UnknownEvent u:
            Console.WriteLine($"알 수 없는 메시지: {u.Json}");
            break;
    }
}
```

`ReadAllAsync`는 한 번에 한 곳에서만 읽을 수 있고, 클라이언트를 닫으면 이미 쌓인 이벤트를 다 내준 뒤 끝납니다. 이 버전이 모르는 메시지나 읽지 못한 메시지는 버리지 않고 `UnknownEvent`로 원문을 넘깁니다.

### 설계할 때 감안할 점

- **자동 재연결**: 연결이 끊기면 1초, 2초, 4초 식으로 간격을 늘리며(최대 `MaxReconnectDelay`, 기본 30초) 다시 연결하고, 기억한 구독 목록을 다시 선언합니다. 끊길 때 `ConnectionEvent`(`Disconnected`), 다시 선언까지 마치면 `ConnectionEvent`(`Reconnected`)가 옵니다. 새 연결의 이벤트가 `Reconnected`보다 먼저 올 수 있습니다.
- **끊긴 동안의 이벤트는 다시 오지 않습니다.** `Reconnected`를 받으면 REST(`GetOrdersAsync`, `GetConditionalOrdersAsync`의 미체결과 종료 목록)로 주문 상태를 다시 맞추세요. 실시간 주문 이벤트만 믿고 상태를 관리하면 끊긴 사이의 체결을 놓칩니다.
- **시세는 유실될 수 있습니다.** 읽는 쪽이 느려 쌓인 체결, 호가 이벤트가 `MarketDataBufferSize`(기본 10000)를 넘으면 오래된 것부터 버립니다. 주문, 조건 주문 이벤트는 버리지 않고 계속 쌓입니다.
- **토큰 갱신 때 한 번 끊깁니다.** 토큰이 새로 발급되거나 만료되면 서버가 그 토큰으로 맺은 연결을 닫고, 클라이언트는 현재 토큰으로 다시 연결합니다. 토큰 만료 즈음에 `Disconnected`, `Reconnected` 한 쌍이 오는 것이 정상입니다.
- **멈추는 경우**: 연결 시도가 403으로 거절되면 다시 연결하지 않고 멈추며, `ReadAllAsync`가 `TossRealtimeException`(`Code`가 `forbidden`)을 던집니다. 허용 IP 설정을 확인하세요. 토큰을 끝내 발급받을 수 없을 때(`client_id`나 `client_secret`이 틀렸거나 토큰 발급에서 IP가 거부된 경우, 즉 `IsRetryable`이 `false`인 `TossTokenException`)도 재연결을 멈추고, `ReadAllAsync`와 대기 중이거나 이후에 부르는 `SetSubscriptionsAsync`가 `TossRealtimeException`(`Code`가 `token-failed`, `InnerException`에 `TossTokenException`)을 던집니다. 응답 없음, 429, 5xx처럼 일시적인 토큰 발급 실패는 재연결 간격에 맞춰 계속 다시 시도합니다. 연결이 안 되는 동안 `SetSubscriptionsAsync`를 부르면 기다리던 연결 시도가 실패할 때 `TossRealtimeException`(`connect-failed`)이 나지만, 클라이언트는 계속 재연결을 시도합니다.

## 알아 두면 좋은 점

- 주문 상세 조회 응답에는 `clientOrderId`가 없고 주문 생성 응답에만 있습니다. 주문은 `orderId`로 맞춰 보세요.
- 체결 직후에는 주문의 `commission`(수수료)이 0으로 나오고 나중에 채워질 수 있습니다(2026-10-07 작성자의 실거래에서 확인).
- 주문 단건 조회가 이미 끝난 주문을 `PENDING`으로 보여 줄 때가 있습니다. 이때는 `FindClosedOrderAsync`로 종료 주문 목록에서 찾습니다.
- 캔들은 최신 것부터 옵니다.
- 취소(`CANCELED`), 거부(`REJECTED`), 정정(`REPLACED`)된 주문에도 일부 체결이 있을 수 있습니다. 상태만 보지 말고 `Execution.FilledQuantity`도 확인하세요.
- 그 밖의 운영 정보(장 운영 시간, 수수료, 오류 상황별 대응 등)는 공식 [FAQ](https://developers.tossinvest.com/docs/faq)를 참고하세요.

## 실제 API로 확인한 범위

Open API에는 샌드박스가 없어서 자동 테스트는 가짜 HTTP 처리기와 가짜 WebSocket으로만 돌립니다. 실제 서비스에는 `tools/LiveCheck`로 붙여 봤고, 2026-11-29 기준으로 확인한 범위는 다음과 같습니다.

- 확인함: 토큰 발급, 현재가와 캔들 조회, 장 운영일 판정, 계좌 목록과 보유 종목 조회, 매수 가능 금액, 미체결 주문 조회, 종료 주문 페이지 넘기기, WebSocket 연결과 구독 선언, 180초를 넘기는 연결 유지
- 아직 확인하지 못함: 주문 생성, 정정, 취소와 조건 주문, 실시간 체결, 호가, 주문 이벤트 수신, 토큰이 무효가 된 뒤의 재연결, 429 응답 처리

같은 점검을 직접 돌릴 수 있습니다. 허용 IP로 등록한 곳에서 실행하고, 같은 자격 증명을 쓰는 다른 프로세스가 있으면 서로의 토큰을 무효로 만드니 먼저 멈추세요.

```sh
TOSS_CLIENT_ID=... TOSS_CLIENT_SECRET=... dotnet run --project tools/LiveCheck
```

`--order <종목> [가격]`을 주지 않으면 조회만 합니다. 이 옵션을 주면 **실제 지정가 매수 주문 1주**를 냈다가 취소하며, 가격을 생략하면 그날의 하한가로 주문합니다.

## 명세에서 다시 생성하기

`src/TossInvestSharp/Generated/`의 모델과 엔드포인트 코드는 저장소 안의 생성기로 공식 OpenAPI 명세에서 만듭니다. 생성기는 .NET 10 SDK의 파일 기반 앱입니다.

```sh
dotnet run tools/generate.cs              # spec/openapi.json을 읽고, 없으면 내려받는다
dotnet run tools/generate.cs -- --fetch   # 현재 명세를 새로 내려받아 생성한다
```

- 명세 파일은 저장소에 넣지 않습니다(`spec/`은 git에서 제외). 생성된 코드만 커밋합니다.
- 생성된 파일(`*.g.cs`)은 손으로 고치지 않습니다. 고칠 것이 있으면 생성기를 바꾸고 다시 생성합니다.
- 생성기가 처리하지 못하는 구조가 명세에 새로 생기면 조용히 넘어가지 않고 위치를 알려 주며 실패합니다.

## 면책과 라이선스

- 이 라이브러리는 실제 돈이 오가는 주문을 냅니다. 버그나 API 변경으로 생긴 손실에 대해 작성자는 책임지지 않으며, 사용에 따른 위험은 사용자가 집니다.
- Open API 이용 약관과 데이터 이용 정책을 지키는 것은 사용자의 책임입니다. API로 받은 데이터를 어떤 용도로 쓸 수 있고 다른 사람에게 넘길 수 있는지는 공식 [FAQ](https://developers.tossinvest.com/docs/faq)의 데이터 이용 정책 항목을 확인하세요.
- 라이선스: MIT
