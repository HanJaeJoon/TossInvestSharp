// Live check of TossInvestSharp against the real Toss Securities Open API (there is no sandbox).
// Every call is a read unless --order or --conditional is given. Run it from an IP on the Open API allow list.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using TossInvestSharp;
using TossInvestSharp.Models;
using TossInvestSharp.Realtime;

var clientId = Environment.GetEnvironmentVariable("TOSS_CLIENT_ID");
var clientSecret = Environment.GetEnvironmentVariable("TOSS_CLIENT_SECRET");
var seconds = 20;
var realtimeEnabled = true;
string? orderSymbol = null;
string? closedSymbol = null;
string? conditionalSymbol = null;
decimal orderPrice = 0;
var modify = false;
var revoke = false;
var rateLimit = false;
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
    else if (args[i] == "--modify")
        modify = true;
    else if (args[i] == "--conditional" && i + 1 < args.Length)
        conditionalSymbol = args[++i];
    else if (args[i] == "--closed" && i + 1 < args.Length)
        closedSymbol = args[++i];
    else if (args[i] == "--revoke")
        revoke = true;
    else if (args[i] == "--rate-limit")
        rateLimit = true;
    else
        usage = true;
}
usage |= modify && (orderSymbol is null || orderPrice > 0);
usage |= revoke && !realtimeEnabled;
if (usage)
{
    Console.WriteLine("""
        Usage: TOSS_CLIENT_ID=... TOSS_CLIENT_SECRET=... [TOSS_ACCOUNT_NO=...] LiveCheck [options]
          --seconds <n>             how long to read realtime events (default 20; 200 proves the keepalive past the 180 s idle limit)
          --no-realtime             skip the WebSocket part
          --order <symbol> [price]  ALSO place a REAL limit buy of 1 share, then cancel it. Without a price it uses
                                    the day's lower limit price, which cannot fill unless the stock is limit-down.
                                    A market without price limits (US) needs an explicit price far below the market.
          --modify                  with --order and no price (KRX only): raise the order by one tick before canceling it
          --conditional <symbol>    ALSO create a REAL conditional order (buy 1 share when the price falls to the day's
                                    lower limit), modify it and cancel it
          --closed <symbol>         read today's newest closed order of the symbol three ways (closed list, single lookup, FindClosedOrderAsync)
          --revoke                  issue a second token while connected: the first one is revoked, the WebSocket must
                                    reconnect and a REST call must recover from the 401
          --rate-limit              send a few extra account-list requests so that the client's own request gets a real 429
        Without --order and --conditional nothing is ordered. Account numbers and balances are never printed.
        A process using the same client id elsewhere (a trading daemon) and this check revoke each other's token: stop it first.
        """);
    return 2;
}

var options = new TossInvestOptions
{
    ClientId = clientId!,
    ClientSecret = clientSecret!,
    AccountNo = Environment.GetEnvironmentVariable("TOSS_ACCOUNT_NO"),
};
// The client hides 401 and 429 behind its retries: only a handler under it can show that they happened.
var observer = revoke || rateLimit ? new Observer(new SocketsHttpHandler()) : null;
using var http = observer is null ? null : new HttpClient(observer);
using var client = http is null ? new TossInvestClient(options) : new TossInvestClient(options, http);

var kstToday = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9)).Date;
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
    $"KR {kstToday:yyyy-MM-dd}: {await client.Market.IsBusinessDayAsync(MarketCountry.Kr, kstToday)}");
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

// Realtime starts before the orders so their own events can be seen on the personal channels.
TossRealtimeClient? realtime = null;
Task? reading = null;
var counts = new ConcurrentDictionary<string, int>();
var orderEvents = new ConcurrentQueue<(string Id, string Text)>();
var conditionalEvents = new ConcurrentQueue<(string Id, string Text)>();
var connectionTrail = new ConcurrentQueue<string>();
var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var marketEventsAfterReconnect = 0;
string? placedOrderId = null;
string? modifiedOrderId = null;
var conditionalIds = new List<string>();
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
            RealtimeSubscription.ConditionalOrders(),
        });
        if (result.Rejected.Count > 0)
            throw new InvalidOperationException("rejected: " + string.Join(", ", result.Rejected.Select(r => $"{r.Target.Split(':')[0]} {r.Code}")));
        reading = ReadEventsAsync(realtime, TimeSpan.FromSeconds(seconds));
        return $"{result.Subscribed.Count} target(s) subscribed";
    });
}

if (orderSymbol is not null)
{
    await Step($"REAL order: limit buy 1 {orderSymbol}{(modify ? ", modify" : "")}, then cancel", async () =>
    {
        if (orderPrice == 0)
        {
            orderPrice = (await client.Market.GetPriceLimitAsync(orderSymbol)).LowerLimitPrice
                ?? throw new InvalidOperationException($"{orderSymbol} has no lower limit price: pass a price, nothing was ordered");
        }
        // One KRX tick above the lower limit is as far from filling as the order itself.
        var modifyPrice = orderPrice + (orderPrice < 2000 ? 1 : orderPrice < 5000 ? 5 : orderPrice < 20000 ? 10 : orderPrice < 50000 ? 50
            : orderPrice < 200000 ? 100 : orderPrice < 500000 ? 500 : 1000);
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
        placedOrderId = created.OrderId;
        var live = created.OrderId;
        try
        {
            await Task.Delay(1000);
            var placed = await client.Orders.GetOrderAsync(created.OrderId);
            var modifyNote = "";
            if (modify)
            {
                // KR orders require the quantity in a modify request (US orders forbid it).
                var modified = await client.Orders.ModifyOrderAsync(created.OrderId, new OrderModifyRequest
                {
                    OrderType = OrderType.Limit,
                    Quantity = 1,
                    Price = modifyPrice,
                });
                modifiedOrderId = live = modified.OrderId;
                await Task.Delay(1000);
                var afterModify = await client.Orders.GetOrderAsync(live);
                modifyNote = $"; modify to {modifyPrice} returned {(live == created.OrderId ? "the same id" : "a new id")}, single lookup {afterModify.Status} at {afterModify.Price}";
            }
            await client.Orders.CancelOrderAsync(live);
            await Task.Delay(1500);
            // The single lookup keeps reporting a finished order as PENDING (seen live 2026-11-30): the closed list decides.
            var ends = new List<string>();
            foreach (var id in new[] { created.OrderId, live }.Distinct())
            {
                var single = await client.Orders.GetOrderAsync(id);
                var closed = single.Status.IsClosed ? single : await client.Orders.FindClosedOrderAsync(id, orderSymbol, kstToday);
                if ((closed ?? single).Execution.FilledQuantity != 0)
                    throw new InvalidOperationException($"{(closed ?? single).Execution.FilledQuantity} share(s) FILLED");
                if (closed is null)
                    throw new InvalidOperationException($"the single lookup says {single.Status} and the closed list does not have the order yet");
                ends.Add($"{(id == created.OrderId ? "placed" : "modified")} order: single lookup {single.Status}, closed list {closed.Status}");
            }
            var stillOpen = (await client.Orders.GetOrdersAsync(OrderStatusFilter.Open, orderSymbol)).Orders.Count(o => o.OrderId == created.OrderId || o.OrderId == live);
            if (stillOpen != 0)
                throw new InvalidOperationException("the open list still has the order");
            return $"placed as {placed.Status}{modifyNote}; after cancel: {string.Join("; ", ends)}";
        }
        catch (Exception ex)
        {
            // The order exists: try to cancel whatever is still open, and never leave it unsaid.
            var cleanup = new List<string>();
            foreach (var id in new[] { created.OrderId, live }.Distinct())
            {
                try
                {
                    await client.Orders.CancelOrderAsync(id);
                    cleanup.Add("a cancel was sent");
                }
                catch (Exception cancel)
                {
                    cleanup.Add($"a cancel was refused with {(cancel as TossApiException)?.Code ?? cancel.GetType().Name}");
                }
            }
            throw new InvalidOperationException(
                $"order {live} was placed and MAY STILL BE OPEN OR FILLED, check the app ({string.Join(", ", cleanup)}): {ex.Message}", ex);
        }
    });
}

if (conditionalSymbol is not null)
{
    await Step($"REAL conditional order: buy 1 {conditionalSymbol} at the lower limit price, modify, then cancel", async () =>
    {
        var limit = (await client.Market.GetPriceLimitAsync(conditionalSymbol)).LowerLimitPrice
            ?? throw new InvalidOperationException($"{conditionalSymbol} has no lower limit price: nothing was created");
        // Watches for the price falling to the lower limit and would then buy at it: cannot happen unless the stock is limit-down.
        var leg = new ConditionRequest { OrderSide = OrderSide.Buy, TriggerPrice = limit, OrderPrice = limit };
        Console.WriteLine($"       conditional order with trigger and price {limit}");
        var created = await client.ConditionalOrders.CreateConditionalOrderAsync(new ConditionalOrderCreateRequest
        {
            Symbol = conditionalSymbol,
            Type = ConditionalOrderType.Single,
            Quantity = 1,
            OrderType = OrderType.Limit,
            ExpireDate = kstToday.AddDays(1),
            First = leg,
        });
        string? live = created.ConditionalOrderId;
        conditionalIds.Add(live);
        try
        {
            var detail = await client.ConditionalOrders.GetConditionalOrderAsync(live);
            var modified = await client.ConditionalOrders.ModifyConditionalOrderAsync(live, new ConditionalOrderModifyRequest
            {
                Type = ConditionalOrderType.Single,
                Quantity = 1,
                OrderType = OrderType.Limit,
                ExpireDate = kstToday.AddDays(2),
                First = leg,
            });
            var newId = modified.ConditionalOrderId != live;
            live = modified.ConditionalOrderId;
            conditionalIds.Add(live);
            var afterModify = await client.ConditionalOrders.GetConditionalOrderAsync(live);
            await client.ConditionalOrders.CancelConditionalOrderAsync(live);
            var canceled = live;
            live = null;
            await Task.Delay(1500);
            var watching = (await client.ConditionalOrders.GetConditionalOrdersAsync(OrderStatusFilter.Open, conditionalSymbol))
                .ConditionalOrders.Count(c => conditionalIds.Contains(c.ConditionalOrderId));
            if (watching != 0)
                throw new InvalidOperationException("THE OPEN LIST STILL HAS THE CONDITIONAL ORDER after the cancel, check the app");
            string after;
            try
            {
                after = (await client.ConditionalOrders.GetConditionalOrderAsync(canceled)).Status.ToString();
            }
            catch (TossApiException gone)
            {
                after = $"{(int)gone.StatusCode} {gone.Code}";
            }
            return $"created as {detail.Status} ({detail.First.Type} {detail.First.Status}); modify returned {(newId ? "a new id" : "the same id")}, "
                + $"then {afterModify.Status} until {afterModify.ExpireDate:yyyy-MM-dd}; after cancel: gone from the open list, single lookup {after}";
        }
        catch (Exception ex) when (live is not null)
        {
            string cleanup;
            try
            {
                await client.ConditionalOrders.CancelConditionalOrderAsync(live);
                cleanup = "it was canceled";
            }
            catch (Exception cancel)
            {
                cleanup = $"the cancel FAILED ({cancel.Message}): IT MAY STILL BE WATCHING, check the app";
            }
            throw new InvalidOperationException($"failed after the conditional order was created; {cleanup}: {ex.Message}", ex);
        }
    });
}

if (revoke && reading is not null)
{
    await Step("WebSocket after the token was revoked", async () =>
    {
        var watch = Stopwatch.StartNew();
        // A client has one valid token: issuing one from a second client revokes the token the connection was opened with.
        using (var second = new TossInvestClient(new TossInvestOptions { ClientId = clientId!, ClientSecret = clientSecret! }))
            await second.Market.GetPricesAsync(new[] { "005930" });
        if (await Task.WhenAny(reconnected.Task, Task.Delay(TimeSpan.FromSeconds(45))) != reconnected.Task)
        {
            throw new InvalidOperationException(connectionTrail.Any(c => c.StartsWith("Disconnected"))
                ? $"no Reconnected within 45 s: {string.Join(" > ", connectionTrail)}"
                : "the server kept the connection open for 45 s after the token was revoked, so nothing was tested");
        }
        var elapsed = watch.ElapsedMilliseconds;
        await Task.Delay(3000);
        var after = Volatile.Read(ref marketEventsAfterReconnect);
        if (after == 0)
            throw new InvalidOperationException($"reconnected, but no market event in the 3 s after it: {string.Join(" > ", connectionTrail)}");
        return $"{string.Join(" > ", connectionTrail)}; reconnected {elapsed} ms after the second token; {after} market event(s) in the next 3 s";
    });
}

if (closedSymbol is not null)
{
    await Step($"newest closed {closedSymbol} order of today", async () =>
    {
        Order? newest = null;
        await foreach (var order in client.Orders.GetClosedOrdersAsync(closedSymbol, from: kstToday))
        {
            if (newest is null || order.OrderedAt > newest.OrderedAt)
                newest = order;
        }
        if (newest is null)
            return "none";
        var single = await client.Orders.GetOrderAsync(newest.OrderId);
        var found = await client.Orders.FindClosedOrderAsync(newest.OrderId, closedSymbol, kstToday);
        return $"{newest.Side} {newest.OrderType} x{newest.Quantity} at {newest.Price}, ordered {newest.OrderedAt.ToOffset(TimeSpan.FromHours(9)):HH:mm:ss} KST, "
            + $"filled {newest.Execution.FilledQuantity}: closed list {newest.Status}, single lookup {single.Status}, FindClosedOrderAsync {found?.Status.ToString() ?? "null"}";
    });
}

if (reading is not null)
{
    await Step($"realtime events for {seconds} s", async () =>
    {
        await reading;
        string Label(string id, string? first, string? second) => id == first ? "placed" : id == second ? "modified" : "other";
        foreach (var e in orderEvents)
            Console.WriteLine($"       order event {e.Text} [{Label(e.Id, placedOrderId, modifiedOrderId)}]");
        foreach (var e in conditionalEvents)
            Console.WriteLine($"       conditional order event {e.Text} [{Label(e.Id, conditionalIds.ElementAtOrDefault(0), conditionalIds.ElementAtOrDefault(1))}]");
        var summary = counts.IsEmpty ? "no events (market closed?)" : string.Join(", ", counts.OrderBy(c => c.Key).Select(c => $"{c.Key} x{c.Value}"));
        // shortcut: reads a private field, because whether the live server answers PING is otherwise invisible; prints "unknown" if the field is renamed.
        var pong = typeof(TossRealtimeClient).GetField("pongSeen", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(realtime) as bool?;
        summary += $"; PING answered with a pong: {(pong is null ? "unknown" : pong.Value ? "yes" : "NO")}";
        if (!revoke && connectionTrail.Any(c => c.StartsWith("Disconnected")))
            throw new InvalidOperationException($"the connection dropped ({string.Join(" > ", connectionTrail)}); {summary}");
        if (placedOrderId is not null && !orderEvents.Any(e => e.Id == placedOrderId))
            throw new InvalidOperationException($"no order event arrived for the order that was placed; {summary}");
        if (conditionalIds.Count > 0 && !conditionalEvents.Any(e => conditionalIds.Contains(e.Id)))
            throw new InvalidOperationException($"no conditional order event arrived for the conditional order that was created; {summary}");
        return summary;
    });
}
if (realtime is not null)
    await realtime.DisposeAsync();

if (revoke)
{
    await Step("REST call after the token was revoked", async () =>
    {
        using (var second = new TossInvestClient(new TossInvestOptions { ClientId = clientId!, ClientSecret = clientSecret! }))
            await second.Market.GetPricesAsync(new[] { "005930" });
        observer!.Start();
        await client.Orders.GetBuyingPowerAsync(Currency.Krw);
        var seen = observer.Stop();
        if (!seen.Any(s => s.EndsWith(" 401")))
            throw new InvalidOperationException($"no 401 was seen, so the revoked-token path did not run: {string.Join(", ", seen)}");
        return string.Join(", ", seen);
    });
}

if (rateLimit)
{
    await Step("429 from a real burst, then the retry", async () =>
    {
        observer!.Start(burstPath: "/api/v1/accounts");
        var watch = Stopwatch.StartNew();
        await client.Account.GetAccountsAsync();
        var elapsed = watch.ElapsedMilliseconds;
        var seen = observer.Stop();
        if (!seen.Any(s => !s.StartsWith("extra ") && s.Contains(" 429")))
            throw new InvalidOperationException($"the client's own request was never answered with 429: {string.Join(", ", seen)}");
        return $"{string.Join(", ", seen)}; the call returned after {elapsed} ms";
    });
}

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
            counts.AddOrUpdate(e is ConnectionEvent state ? "Connection." + state.State : e.GetType().Name, 1, (_, n) => n + 1);
            switch (e)
            {
                case ConnectionEvent connection:
                    var error = connection.Error is TossRealtimeException coded ? coded.Code : connection.Error?.GetType().Name;
                    connectionTrail.Enqueue(connection.State + (error is null ? "" : $"({error})"));
                    if (connection.State == RealtimeConnectionState.Reconnected)
                        reconnected.TrySetResult();
                    break;
                case TradeEvent or OrderbookEvent when reconnected.Task.IsCompleted:
                    Interlocked.Increment(ref marketEventsAfterReconnect);
                    break;
                case OrderEvent order:
                    orderEvents.Enqueue((order.Order.OrderId, $"{order.Event} -> status {order.Order.Status}"));
                    break;
                case ConditionalOrderEvent conditional:
                    conditionalEvents.Enqueue((conditional.ConditionalOrder.ConditionalOrderId, $"{conditional.Event} -> status {conditional.ConditionalOrder.Status}"));
                    break;
                case UnknownEvent unknown when unknownShown++ < 3:
                    Console.WriteLine($"       unknown frame: {(unknown.Json.Length > 160 ? unknown.Json.Substring(0, 160) + "..." : unknown.Json)}");
                    break;
            }
        }
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested)
    {
    }
}

/// <summary>Records what the server answered while a step runs, and can repeat one request to exhaust its rate limit.</summary>
sealed class Observer(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private readonly ConcurrentQueue<string> seen = new();
    private volatile bool recording;
    private string? burstPath;

    public void Start(string? burstPath = null)
    {
        seen.Clear();
        this.burstPath = burstPath;
        recording = true;
    }

    public string[] Stop()
    {
        recording = false;
        return seen.ToArray();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Three segments at most, so that an order id in a path is never printed.
        var path = string.Join("/", request.RequestUri!.AbsolutePath.Split('/').Take(4));
        if (path == burstPath)
        {
            burstPath = null;
            // Copies of the request with the same token until the server refuses one: the request itself then meets an empty bucket.
            for (var i = 0; i < 12; i++)
            {
                using var copy = new HttpRequestMessage(request.Method, request.RequestUri);
                foreach (var header in request.Headers)
                    copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
                using var extra = await base.SendAsync(copy, cancellationToken);
                seen.Enqueue("extra " + Describe(request.Method, path, extra));
                if ((int)extra.StatusCode == 429)
                    break;
            }
        }
        var response = await base.SendAsync(request, cancellationToken);
        if (recording)
            seen.Enqueue(Describe(request.Method, path, response));
        return response;
    }

    private static string Describe(HttpMethod method, string path, HttpResponseMessage response)
    {
        string Header(string name) => response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : "none";
        var text = $"{method} {path} {(int)response.StatusCode}";
        return (int)response.StatusCode == 429
            ? $"{text} (Retry-After {Header("Retry-After")}, X-RateLimit-Limit {Header("X-RateLimit-Limit")}, Remaining {Header("X-RateLimit-Remaining")}, Reset {Header("X-RateLimit-Reset")})"
            : text;
    }
}
