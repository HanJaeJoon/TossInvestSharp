using System.Net;
using System.Net.Http;
using System.Text.Json;
using TossInvestSharp.Models;
using TossInvestSharp.Tests.Fakes;

namespace TossInvestSharp.Tests.Generated
{
    public class EndpointTests
    {
        private const string Account = "X-Tossinvest-Account";

        private const string FullOrder =
            "{\"orderId\":\"ord-1\",\"symbol\":\"005930\",\"side\":\"SELL\",\"orderType\":\"LIMIT\",\"timeInForce\":\"DAY\","
            + "\"status\":\"PARTIAL_FILLED\",\"price\":\"71500\",\"quantity\":\"10\",\"orderAmount\":null,\"currency\":\"KRW\","
            + "\"orderedAt\":\"2026-11-27T09:00:05\",\"canceledAt\":null,"
            + "\"execution\":{\"filledQuantity\":\"4\",\"averageFilledPrice\":\"71500\",\"filledAmount\":\"286000\","
            + "\"commission\":\"42.9\",\"tax\":\"0\",\"filledAt\":\"2026-11-27T09:00:06.25\",\"settlementDate\":\"2026-12-01\"}}";

        private readonly FakeHttpHandler handler = new FakeHttpHandler();
        private readonly FakeTime time = new FakeTime();

        private TossInvestClient Client() => time.CreateClient(handler, o => o.AccountSeq = 7);

        [Fact]
        public async Task GetPrices_sends_symbols_and_reads_the_array()
        {
            handler.OnResult("/api/v1/prices",
                "[{\"symbol\":\"005930\",\"timestamp\":\"2026-11-27T15:30:00+09:00\",\"lastPrice\":\"71500\",\"currency\":\"KRW\"},"
                + "{\"symbol\":\"AAPL\",\"timestamp\":null,\"lastPrice\":\"230.15\",\"currency\":\"USD\"}]");
            using var client = Client();

            var prices = await client.Market.GetPricesAsync("005930,AAPL");

            var call = Assert.Single(handler.To("/api/v1/prices"));
            Assert.Equal(HttpMethod.Get, call.Method);
            Assert.Equal("?symbols=005930%2CAAPL", call.Uri.Query);
            Assert.Null(call.Header(Account));
            Assert.Equal(2, prices.Count);
            Assert.Equal(71500m, prices[0].LastPrice);
            Assert.Equal(new DateTimeOffset(2026, 11, 27, 15, 30, 0, TimeSpan.FromHours(9)), prices[0].Timestamp);
            Assert.Equal(Currency.Krw, prices[0].Currency);
            Assert.Equal("AAPL", prices[1].Symbol);
            Assert.Equal(230.15m, prices[1].LastPrice);
            Assert.Null(prices[1].Timestamp);
            Assert.Equal(Currency.Usd, prices[1].Currency);
        }

        [Fact]
        public async Task GetCandles_formats_enum_and_date_time_and_leaves_out_null_parameters()
        {
            handler.OnResult("/api/v1/candles",
                "{\"candles\":[{\"timestamp\":\"2026-11-27T15:29:00+09:00\",\"openPrice\":\"71400\",\"highPrice\":\"71600\","
                + "\"lowPrice\":\"71300\",\"closePrice\":\"71500\",\"volume\":\"12345\",\"currency\":\"KRW\"}],"
                + "\"nextBefore\":\"2026-11-27T15:28:00+09:00\"}");
            using var client = Client();

            var page = await client.Market.GetCandlesAsync(
                "005930", CandleInterval.OneMinute, count: 2, before: new DateTimeOffset(2026, 11, 27, 15, 30, 0, TimeSpan.FromHours(9)));
            await client.Market.GetCandlesAsync("AAPL", CandleInterval.OneDay);

            var calls = handler.To("/api/v1/candles");
            Assert.Equal("?symbol=005930&interval=1m&count=2&before=2026-11-27T15%3A30%3A00%2B09%3A00", calls[0].Uri.Query);
            Assert.Equal("?symbol=AAPL&interval=1d", calls[1].Uri.Query);
            var candle = Assert.Single(page.Candles);
            Assert.Equal(71600m, candle.HighPrice);
            Assert.Equal(12345m, candle.Volume);
            Assert.Equal(new DateTimeOffset(2026, 11, 27, 15, 28, 0, TimeSpan.FromHours(9)), page.NextBefore);
        }

        [Fact]
        public async Task GetHoldings_sends_the_account_header_and_reads_nested_decimals()
        {
            handler.OnResult("/api/v1/holdings",
                "{\"totalPurchaseAmount\":{\"krw\":\"1430000\",\"usd\":null},"
                + "\"marketValue\":{\"amount\":{\"krw\":\"1500000.5\",\"usd\":\"1071.43\"},\"amountAfterCost\":{\"krw\":\"1497000\",\"usd\":null}},"
                + "\"profitLoss\":{\"amount\":{\"krw\":\"70000\",\"usd\":null},\"amountAfterCost\":{\"krw\":\"67000\",\"usd\":null},\"rate\":\"4.9\",\"rateAfterCost\":\"4.69\"},"
                + "\"dailyProfitLoss\":{\"amount\":{\"krw\":\"-5000\",\"usd\":null},\"rate\":\"-0.33\"},"
                + "\"items\":[{\"symbol\":\"005930\",\"name\":\"Sample\",\"marketCountry\":\"KR\",\"currency\":\"KRW\",\"quantity\":\"20\","
                + "\"lastPrice\":\"75000\",\"averagePurchasePrice\":\"71500\","
                + "\"marketValue\":{\"purchaseAmount\":\"1430000\",\"amount\":\"1500000\",\"amountAfterCost\":\"1497000\"},"
                + "\"profitLoss\":{\"amount\":\"70000\",\"amountAfterCost\":\"67000\",\"rate\":\"4.9\",\"rateAfterCost\":\"4.69\"},"
                + "\"dailyProfitLoss\":{\"amount\":\"-5000\",\"rate\":\"-0.33\"},\"cost\":{\"commission\":\"215\",\"tax\":null}}]}");
            using var client = Client();

            var holdings = await client.Account.GetHoldingsAsync();

            var call = Assert.Single(handler.To("/api/v1/holdings"));
            Assert.Equal("7", call.Header(Account));
            Assert.Equal("", call.Uri.Query);
            Assert.Equal(1430000m, holdings.TotalPurchaseAmount.Krw);
            Assert.Null(holdings.TotalPurchaseAmount.Usd);
            Assert.Equal(1500000.5m, holdings.MarketValue.Amount.Krw);
            Assert.Equal(1071.43m, holdings.MarketValue.Amount.Usd);
            Assert.Equal(-0.33m, holdings.DailyProfitLoss.Rate);
            var item = Assert.Single(holdings.Items);
            Assert.Equal(MarketCountry.Kr, item.MarketCountry);
            Assert.Equal(20m, item.Quantity);
            Assert.Equal(1430000m, item.MarketValue.PurchaseAmount);
            Assert.Equal(4.69m, item.ProfitLoss.RateAfterCost);
            Assert.Equal(215m, item.Cost.Commission);
            Assert.Null(item.Cost.Tax);
        }

        [Fact]
        public async Task CreateOrder_quantity_based_sends_strings_and_wire_values_and_omits_nulls()
        {
            handler.OnResult("/api/v1/orders", "{\"orderId\":\"ord-1\",\"clientOrderId\":\"my-1\"}");
            using var client = Client();

            var created = await client.Orders.CreateOrderAsync(new OrderCreateRequest
            {
                ClientOrderId = "my-1",
                Symbol = "005930",
                Side = OrderSide.Buy,
                OrderType = OrderType.Limit,
                TimeInForce = TimeInForce.Day,
                Quantity = 10m,
                Price = 71500.00m,
            });

            var call = Assert.Single(handler.To("/api/v1/orders"));
            Assert.Equal(HttpMethod.Post, call.Method);
            Assert.Equal("7", call.Header(Account));
            Assert.Equal(
                "{\"clientOrderId\":\"my-1\",\"symbol\":\"005930\",\"side\":\"BUY\",\"orderType\":\"LIMIT\",\"timeInForce\":\"DAY\","
                + "\"quantity\":\"10\",\"price\":\"71500\"}",
                call.Body);
            Assert.Equal("ord-1", created.OrderId);
            Assert.Equal("my-1", created.ClientOrderId);
        }

        [Fact]
        public async Task CreateOrder_amount_based_sends_only_the_amount()
        {
            handler.OnResult("/api/v1/orders", "{\"orderId\":\"ord-2\",\"clientOrderId\":null}");
            using var client = Client();

            var created = await client.Orders.CreateOrderAsync(new OrderCreateRequest
            {
                Symbol = "AAPL",
                Side = OrderSide.Buy,
                OrderType = OrderType.Market,
                OrderAmount = 150.5m,
                ConfirmHighValueOrder = true,
            });

            Assert.Equal(
                "{\"symbol\":\"AAPL\",\"side\":\"BUY\",\"orderType\":\"MARKET\",\"confirmHighValueOrder\":true,\"orderAmount\":\"150.5\"}",
                Assert.Single(handler.To("/api/v1/orders")).Body);
            Assert.Null(created.ClientOrderId);
        }

        [Fact]
        public async Task CreateOrder_is_not_retried_on_500()
        {
            handler.OnSequence("/api/v1/orders",
                () => FakeHttpHandler.Error(HttpStatusCode.InternalServerError, "internal-error"),
                () => FakeHttpHandler.Result("{\"orderId\":\"ord-dup\"}"));
            using var client = Client();

            var ex = await Assert.ThrowsAsync<TossApiException>(() => client.Orders.CreateOrderAsync(new OrderCreateRequest
            {
                Symbol = "005930", Side = OrderSide.Buy, OrderType = OrderType.Market, Quantity = 1m,
            }));

            Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
            Assert.Single(handler.To("/api/v1/orders"));
        }

        [Fact]
        public async Task CancelOrder_sends_an_empty_object_to_the_escaped_path()
        {
            handler.OnResult("/api/v1/orders/ord%201%2F2/cancel", "{\"orderId\":\"ord 1/2\"}");
            using var client = Client();

            var result = await client.Orders.CancelOrderAsync("ord 1/2");

            var call = Assert.Single(handler.Requests, r => r.Path != "/oauth2/token");
            Assert.Equal(HttpMethod.Post, call.Method);
            Assert.Equal("/api/v1/orders/ord%201%2F2/cancel", call.Path);
            Assert.Equal("{}", call.Body);
            Assert.Equal("7", call.Header(Account));
            Assert.Equal("ord 1/2", result.OrderId);
        }

        [Fact]
        public async Task GetOrders_sends_the_filter_cursor_limit_and_dates()
        {
            handler.OnResult("/api/v1/orders", "{\"orders\":[" + FullOrder + "],\"nextCursor\":\"c3\",\"hasNext\":true}");
            using var client = Client();

            var page = await client.Orders.GetOrdersAsync(
                OrderStatusFilter.Closed, from: new DateTime(2026, 11, 1), to: new DateTime(2026, 11, 28), cursor: "c2", limit: 50);

            var call = Assert.Single(handler.To("/api/v1/orders"));
            Assert.Equal("?status=CLOSED&from=2026-11-01&to=2026-11-28&cursor=c2&limit=50", call.Uri.Query);
            Assert.Equal("7", call.Header(Account));
            Assert.Equal("ord-1", Assert.Single(page.Orders).OrderId);
            Assert.Equal("c3", page.NextCursor);
            Assert.True(page.HasNext);
        }

        [Fact]
        public async Task GetOrder_reads_a_full_order()
        {
            handler.OnResult("/api/v1/orders/ord-9",
                "{\"orderId\":\"ord-9\",\"symbol\":\"AAPL\",\"side\":\"BUY\",\"orderType\":\"MARKET\",\"timeInForce\":\"DAY\","
                + "\"status\":\"PENDING_SOMETHING_NEW\",\"price\":null,\"quantity\":\"0\",\"orderAmount\":\"100\",\"currency\":\"USD\","
                + "\"orderedAt\":\"2026-11-27T23:30:00\",\"canceledAt\":\"2026-11-27T14:31:00Z\","
                + "\"execution\":{\"filledQuantity\":\"0.4\",\"averageFilledPrice\":\"230.15\",\"filledAmount\":\"92.06\","
                + "\"commission\":\"0.09\",\"tax\":null,\"filledAt\":\"2026-11-27T23:30:01.5\",\"settlementDate\":null}}");
            using var client = Client();

            var order = await client.Orders.GetOrderAsync("ord-9");

            Assert.Equal("7", Assert.Single(handler.To("/api/v1/orders/ord-9")).Header(Account));
            Assert.Equal("PENDING_SOMETHING_NEW", order.Status.Value);
            Assert.Equal(new OrderStatus("PENDING_SOMETHING_NEW"), order.Status);
            Assert.Null(order.Price);
            Assert.Equal(100m, order.OrderAmount);
            Assert.Equal(OrderSide.Buy, order.Side);
            Assert.Equal(OrderType.Market, order.OrderType);
            Assert.Equal(TimeInForce.Day, order.TimeInForce);
            Assert.Equal(Currency.Usd, order.Currency);
            Assert.Equal(new DateTimeOffset(2026, 11, 27, 23, 30, 0, TimeSpan.FromHours(9)), order.OrderedAt);
            Assert.Equal(new DateTimeOffset(2026, 11, 27, 14, 31, 0, TimeSpan.Zero), order.CanceledAt);
            Assert.Equal(0.4m, order.Execution.FilledQuantity);
            Assert.Equal(230.15m, order.Execution.AverageFilledPrice);
            Assert.Null(order.Execution.Tax);
            Assert.Equal(new DateTimeOffset(2026, 11, 27, 23, 30, 1, 500, TimeSpan.FromHours(9)), order.Execution.FilledAt);
            Assert.Null(order.Execution.SettlementDate);
        }

        [Fact]
        public async Task CancelConditionalOrder_sends_DELETE_and_accepts_204()
        {
            handler.On("/api/v1/conditional-orders/cond-1", () => new HttpResponseMessage(HttpStatusCode.NoContent));
            using var client = Client();

            await client.ConditionalOrders.CancelConditionalOrderAsync("cond-1");

            var call = Assert.Single(handler.To("/api/v1/conditional-orders/cond-1"));
            Assert.Equal(HttpMethod.Delete, call.Method);
            Assert.Equal("7", call.Header(Account));
            Assert.Null(call.Body);
        }

        [Fact]
        public async Task GetTransactions_joins_the_array_parameter_with_commas()
        {
            handler.OnResult("/api/v1/transactions",
                "{\"transactions\":[{\"transactionType\":\"DIVIDEND\",\"marketCountry\":\"US\",\"currency\":\"USD\",\"symbol\":\"AAPL\","
                + "\"assetClass\":\"STOCK\",\"isinCode\":null,\"quantity\":null,\"filledPrice\":null,\"amount\":\"1.25\",\"commission\":\"0\","
                + "\"tax\":\"0.19\",\"netAmount\":\"1.06\",\"exchangeRate\":null,\"settlementDate\":\"2026-11-20\",\"settled\":true,"
                + "\"transactionTime\":null,\"isCancellation\":false}],\"nextCursor\":null,\"hasNext\":false}");
            using var client = Client();

            var page = await client.Account.GetTransactionsAsync(new[] { TransactionType.Buy, TransactionType.Dividend }, limit: 10);

            var call = Assert.Single(handler.To("/api/v1/transactions"));
            Assert.Equal("?transactionTypes=BUY%2CDIVIDEND&limit=10", call.Uri.Query);
            var tx = Assert.Single(page.Transactions);
            Assert.Equal(TransactionType.Dividend, tx.TransactionType);
            Assert.Equal(AssetClass.Stock, tx.AssetClass);
            Assert.Equal(0.19m, tx.Tax);
            Assert.Equal(new DateTime(2026, 11, 20), tx.SettlementDate);
            Assert.Null(page.NextCursor);
        }

        [Fact]
        public async Task Missing_required_field_is_TossInvestException()
        {
            handler.OnResult("/api/v1/prices", "[{\"symbol\":\"005930\",\"timestamp\":null,\"currency\":\"KRW\"}]");
            using var client = Client();

            var ex = await Assert.ThrowsAsync<TossInvestException>(() => client.Market.GetPricesAsync("005930"));

            Assert.IsType<JsonException>(ex.InnerException);
            Assert.Contains("lastPrice", ex.Message);
        }

        [Fact]
        public async Task Error_response_is_TossApiException_with_its_code()
        {
            handler.On("/api/v1/stocks", () => FakeHttpHandler.Error(HttpStatusCode.BadRequest, "invalid-symbols", "req-1", "bad"));
            using var client = Client();

            var ex = await Assert.ThrowsAsync<TossApiException>(() => client.Market.GetStocksAsync("??"));

            Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
            Assert.Equal("invalid-symbols", ex.Code);
            Assert.Equal("req-1", ex.RequestId);
            Assert.Single(handler.To("/api/v1/stocks"));
        }
    }
}
