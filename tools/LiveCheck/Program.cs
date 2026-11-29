// Live check of TossInvestSharp against the real Toss Securities Open API (there is no sandbox).
// Every call is a read unless --order is given. Run it from an IP on the Open API allow list.
using System.Diagnostics;
using TossInvestSharp;
using TossInvestSharp.Models;
using TossInvestSharp.Realtime;

var clientId = Environment.GetEnvironmentVariable("TOSS_CLIENT_ID");
var clientSecret = Environment.GetEnvironmentVariable("TOSS_CLIENT_SECRET");
var seconds = 20;
var realtimeEnabled = true;
string? orderSymbol = null;
decimal orderPrice = 0;
var usage = string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret);
for (var i = 0; i < args.Length && !usage; i++)
{
    if (args[i] == "--seconds" && i + 1 < args.Length && int.TryParse(args[i + 1], out seconds) && seconds > 0)
        i++;
    else if (args[i] == "--no-realtime")
        realtimeEnabled = false;
    else if (args[i] == "--order" && i + 1 < args.Length)
    {
        orderSymbol = args[++i];
        if (i + 1 < args.Length && decimal.TryParse(args[i + 1], out orderPrice) && orderPrice > 0)
            i++;
    }
    else
        usage = true;
}
if (usage)
{
    Console.WriteLine("""
        Usage: TOSS_CLIENT_ID=... TOSS_CLIENT_SECRET=... [TOSS_ACCOUNT_NO=...] LiveCheck [options]
          --seconds <n>             how long to read realtime events (default 20; 200 proves the keepalive past the 180 s idle limit)
          --no-realtime             skip the WebSocket part
          --order <symbol> [price]  ALSO place a REAL limit buy of 1 share, then cancel it. Without a price it uses
                                    the day's lower limit price, which cannot fill unless the stock is limit-down.
                                    A market without price limits (US) needs an explicit price far below the market.
        Without --order nothing is ordered. Account numbers and balances are never printed.
        A process using the same client id elsewhere (a trading daemon) and this check revoke each other's token: stop it first.
        """);
    return 2;
}

using var client = new TossInvestClient(new TossInvestOptions
{
    ClientId = clientId!,
    ClientSecret = clientSecret!,
    AccountNo = Environment.GetEnvironmentVariable("TOSS_ACCOUNT_NO"),
});

var failures = 0;
async Task Step(string name, Func<Task<string>> run)
{
    var watch = Stopwatch.StartNew();
    try
    {
        var detail = await run();
        Console.WriteLine($"[ OK ] {name} ({watch.ElapsedMilliseconds} ms) {detail}");
    }
    catch (Exception ex)
    {
        failures++;
        var extra = ex switch
        {
            TossApiException api => $" status={(int)api.StatusCode} code={api.Code} requestId={api.RequestId}",
            TossTokenException token => $" status={(int?)token.StatusCode} error={token.Error}",
            TossRealtimeException realtime => $" code={realtime.Code}",
            _ => "",
        };
        Console.WriteLine($"[FAIL] {name} ({watch.ElapsedMilliseconds} ms) {ex.GetType().Name}: {ex.Message}{extra}");
    }
}

await Step("token and prices", async () =>
{
    var prices = await client.Market.GetPricesAsync(new[] { "005930", "AAPL" });
    return string.Join(", ", prices.Select(p => $"{p.Symbol} {p.LastPrice} {p.Currency}"));
});
await Step("daily candles", async () =>
{
    var page = await client.Market.GetCandlesAsync("005930", CandleInterval.OneDay, count: 3);
    return $"{page.Candles.Count} candles, newest {page.Candles[0].Timestamp:yyyy-MM-dd}";
});
await Step("business day (raw calendar JSON)", async () =>
{
    var today = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9)).Date;
    return $"KR {today:yyyy-MM-dd}: {await client.Market.IsBusinessDayAsync(MarketCountry.Kr, today)}";
});
await Step("accounts", async () => $"{(await client.Account.GetAccountsAsync()).Count} account(s)");
await Step("holdings (account header)", async () => $"{(await client.Account.GetHoldingsAsync()).Items.Count} position(s)");
await Step("buying power", async () => $"{(await client.Orders.GetBuyingPowerAsync(Currency.Krw)).Currency} read");
await Step("open orders", async () => $"{(await client.Orders.GetOrdersAsync(OrderStatusFilter.Open)).Orders.Count} open");
await Step("closed orders across pages", async () =>
{
    var read = 0;
    await foreach (var _ in client.Orders.GetClosedOrdersAsync(pageSize: 5))
    {
        if (++read >= 12)
            break;
    }
    return $"{read} read with page size 5";
});

// Realtime starts before the order so the order's own events can be seen on the personal:order channel.
TossRealtimeClient? realtime = null;
Task? reading = null;
var counts = new SortedDictionary<string, int>();
string? disconnect = null;
if (realtimeEnabled)
{
    await Step("realtime subscribe", async () =>
    {
        realtime = client.CreateRealtime();
        var result = await realtime.SetSubscriptionsAsync(new[]
        {
            RealtimeSubscription.Trades(MarketCountry.Us, "AAPL"),
            RealtimeSubscription.Trades(MarketCountry.Kr, "005930"),
            RealtimeSubscription.Orderbook(MarketCountry.Kr, "005930"),
            RealtimeSubscription.Orders(),
        });
        if (result.Rejected.Count > 0)
            throw new InvalidOperationException("rejected: " + string.Join(", ", result.Rejected.Select(r => $"{r.Target.Split(':')[0]} {r.Code}")));
        reading = ReadEventsAsync(realtime, TimeSpan.FromSeconds(seconds));
        return $"{result.Subscribed.Count} target(s) subscribed";
    });
}

if (orderSymbol is not null)
{
    await Step($"REAL order: limit buy 1 {orderSymbol}, then cancel", async () =>
    {
        if (orderPrice == 0)
        {
            orderPrice = (await client.Market.GetPriceLimitAsync(orderSymbol)).LowerLimitPrice
                ?? throw new InvalidOperationException($"{orderSymbol} has no lower limit price: pass a price, nothing was ordered");
        }
        Console.WriteLine($"       ordering at {orderPrice}");
        var created = await client.Orders.CreateOrderAsync(new OrderCreateRequest
        {
            ClientOrderId = "livecheck-" + Guid.NewGuid().ToString("N").Substring(0, 20),
            Symbol = orderSymbol,
            Side = OrderSide.Buy,
            OrderType = OrderType.Limit,
            Quantity = 1,
            Price = orderPrice,
        });
        try
        {
            await Task.Delay(1000);
            var placed = await client.Orders.GetOrderAsync(created.OrderId);
            await client.Orders.CancelOrderAsync(created.OrderId);
            await Task.Delay(1500);
            var after = await client.Orders.GetOrderAsync(created.OrderId);
            if (after.Execution.FilledQuantity != 0)
                throw new InvalidOperationException($"{after.Execution.FilledQuantity} share(s) FILLED");
            return $"placed as {placed.Status}, after cancel {after.Status}";
        }
        catch (Exception ex)
        {
            // The order exists: never leave that unsaid.
            throw new InvalidOperationException($"order {created.OrderId} was placed and MAY STILL BE OPEN OR FILLED, check the app: {ex.Message}", ex);
        }
    });
}

if (reading is not null)
{
    await Step($"realtime events for {seconds} s", async () =>
    {
        await reading;
        var summary = counts.Count == 0 ? "no events (market closed?)" : string.Join(", ", counts.Select(c => $"{c.Key} x{c.Value}"));
        if (disconnect is not null)
            throw new InvalidOperationException($"the connection dropped ({disconnect}); {summary}");
        return summary;
    });
}
if (realtime is not null)
    await realtime.DisposeAsync();

Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;

async Task ReadEventsAsync(TossRealtimeClient source, TimeSpan window)
{
    using var stop = new CancellationTokenSource(window);
    var unknownShown = 0;
    try
    {
        await foreach (var e in source.ReadAllAsync(stop.Token))
        {
            var key = e is ConnectionEvent connection ? "Connection." + connection.State : e.GetType().Name;
            counts[key] = counts.GetValueOrDefault(key) + 1;
            if (e is ConnectionEvent { State: RealtimeConnectionState.Disconnected } dropped)
                disconnect ??= dropped.Error?.Message ?? "closed by the server";
            if (e is OrderEvent order)
                Console.WriteLine($"       order event {order.Event} -> status {order.Order.Status}");
            if (e is UnknownEvent unknown && unknownShown++ < 3)
                Console.WriteLine($"       unknown frame: {(unknown.Json.Length > 160 ? unknown.Json.Substring(0, 160) + "..." : unknown.Json)}");
        }
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested)
    {
    }
}
