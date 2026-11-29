using System.Net;
using TossInvestSharp.Models;
using TossInvestSharp.Tests.Fakes;

namespace TossInvestSharp.Tests.Helpers
{
    public class HelperTests
    {
        private readonly FakeHttpHandler handler = new FakeHttpHandler();
        private readonly FakeTime time = new FakeTime();

        private TossInvestClient Client() => time.CreateClient(handler, o => o.AccountSeq = 7);

        private static string Order(string orderId, string status = "FILLED") =>
            $"{{\"orderId\":\"{orderId}\",\"symbol\":\"005930\",\"side\":\"BUY\",\"orderType\":\"LIMIT\",\"timeInForce\":\"DAY\","
            + $"\"status\":\"{status}\",\"price\":\"95000\",\"quantity\":\"10\",\"orderAmount\":null,\"currency\":\"KRW\","
            + "\"orderedAt\":\"2026-06-29T09:00:00+09:00\",\"canceledAt\":null,"
            + "\"execution\":{\"filledQuantity\":\"3\",\"averageFilledPrice\":\"95000\",\"filledAmount\":\"285000\","
            + "\"commission\":null,\"tax\":null,\"filledAt\":null,\"settlementDate\":null}}";

        private static string OrderPage(string? nextCursor, bool hasNext, params string[] orderIds) =>
            "{\"orders\":[" + string.Join(",", orderIds.Select(id => Order(id))) + "],"
            + $"\"nextCursor\":{(nextCursor is null ? "null" : "\"" + nextCursor + "\"")},\"hasNext\":{(hasNext ? "true" : "false")}}}";

        private IReadOnlyList<string> OrderQueries() => handler.To("/api/v1/orders").Select(r => r.Uri.Query).ToList();

        // ---- GetClosedOrdersAsync

        [Fact]
        public async Task GetClosedOrders_follows_the_cursor_until_the_last_page()
        {
            handler.OnSequence("/api/v1/orders",
                () => FakeHttpHandler.Result(OrderPage("c2", true, "o1", "o2")),
                () => FakeHttpHandler.Result(OrderPage("c3", true, "o3")),
                () => FakeHttpHandler.Result(OrderPage(null, false, "o4")));
            using var client = Client();

            var ids = new List<string>();
            await foreach (var order in client.Orders.GetClosedOrdersAsync("005930", from: new DateTime(2026, 10, 20)))
                ids.Add(order.OrderId);

            Assert.Equal(new[] { "o1", "o2", "o3", "o4" }, ids);
            Assert.Equal(
                new[]
                {
                    "?status=CLOSED&symbol=005930&from=2026-10-20&limit=100",
                    "?status=CLOSED&symbol=005930&from=2026-10-20&cursor=c2&limit=100",
                    "?status=CLOSED&symbol=005930&from=2026-10-20&cursor=c3&limit=100",
                },
                OrderQueries());
            Assert.All(handler.To("/api/v1/orders"), r => Assert.Equal("7", r.Header("X-Tossinvest-Account")));
        }

        [Fact]
        public async Task GetClosedOrders_stops_on_a_null_cursor_even_when_hasNext_is_true()
        {
            handler.OnResult("/api/v1/orders", OrderPage(null, true, "o1"));
            using var client = Client();

            var count = 0;
            await foreach (var _ in client.Orders.GetClosedOrdersAsync(pageSize: 20))
                count++;

            Assert.Equal(1, count);
            Assert.Equal(new[] { "?status=CLOSED&limit=20" }, OrderQueries());
        }

        [Fact]
        public async Task GetClosedOrders_requests_no_more_pages_once_the_caller_stops()
        {
            handler.OnSequence("/api/v1/orders",
                () => FakeHttpHandler.Result(OrderPage("c2", true, "o1", "o2")),
                () => FakeHttpHandler.Result(OrderPage("c3", true, "o3")));
            using var client = Client();

            await foreach (var order in client.Orders.GetClosedOrdersAsync())
            {
                if (order.OrderId == "o2")
                    break;
            }

            Assert.Single(handler.To("/api/v1/orders"));
        }

        [Fact]
        public void GetClosedOrders_rejects_a_page_size_outside_the_spec()
        {
            using var client = Client();

            Assert.Throws<ArgumentOutOfRangeException>(() => client.Orders.GetClosedOrdersAsync(pageSize: 101));
            Assert.Throws<ArgumentOutOfRangeException>(() => client.Orders.GetClosedOrdersAsync(pageSize: 0));
        }

        // ---- FindClosedOrderAsync (source test: findClosedOrder)

        [Fact]
        public async Task FindClosedOrder_finds_the_order_on_a_later_page()
        {
            handler.OnSequence("/api/v1/orders",
                () => FakeHttpHandler.Result(OrderPage("c2", true, "o1")),
                () => FakeHttpHandler.Result(OrderPage(null, false, "o2")));
            using var client = Client();

            var order = await client.Orders.FindClosedOrderAsync("o2", "005930", new DateTime(2026, 6, 29));

            Assert.NotNull(order);
            Assert.Equal("o2", order!.OrderId);
            Assert.Equal(3m, order.Execution.FilledQuantity);
            Assert.Equal(
                new[]
                {
                    "?status=CLOSED&symbol=005930&from=2026-06-29&limit=100",
                    "?status=CLOSED&symbol=005930&from=2026-06-29&cursor=c2&limit=100",
                },
                OrderQueries());
        }

        [Fact]
        public async Task FindClosedOrder_returns_null_when_the_order_is_not_listed()
        {
            handler.OnSequence("/api/v1/orders",
                () => FakeHttpHandler.Result(OrderPage("c2", true, "o1")),
                () => FakeHttpHandler.Result(OrderPage(null, false, "o2")));
            using var client = Client();

            Assert.Null(await client.Orders.FindClosedOrderAsync("zz", "005930", new DateTime(2026, 6, 29)));
            Assert.Equal(2, handler.To("/api/v1/orders").Count);
        }

        [Fact]
        public async Task FindClosedOrder_searches_at_most_maxPages_pages()
        {
            var page = 0;
            handler.On("/api/v1/orders", () =>
            {
                page++;
                return FakeHttpHandler.Result(OrderPage("c" + (page + 1), true, "p" + page));
            });
            using var client = Client();

            Assert.Null(await client.Orders.FindClosedOrderAsync("p4", maxPages: 3));
            Assert.Equal(3, handler.To("/api/v1/orders").Count);
            Assert.Equal("p4", (await client.Orders.FindClosedOrderAsync("p4", maxPages: 1))?.OrderId);
        }

        // ---- OrderStatus.IsOpen / IsClosed

        [Theory]
        [InlineData("PENDING", true)]
        [InlineData("PENDING_CANCEL", true)]
        [InlineData("PENDING_REPLACE", true)]
        [InlineData("PARTIAL_FILLED", true)]
        [InlineData("FILLED", false)]
        [InlineData("CANCELED", false)]
        [InlineData("REJECTED", false)]
        [InlineData("CANCEL_REJECTED", false)]
        [InlineData("REPLACE_REJECTED", false)]
        [InlineData("REPLACED", false)]
        [InlineData("SOMETHING_NEW", true)]
        [InlineData("filled", true)]
        [InlineData("", true)]
        public void OrderStatus_open_and_closed(string value, bool open)
        {
            var status = new OrderStatus(value);

            Assert.Equal(open, status.IsOpen);
            Assert.Equal(!open, status.IsClosed);
        }

        [Fact]
        public void Default_OrderStatus_is_open()
        {
            Assert.True(default(OrderStatus).IsOpen);
        }

        // ---- GetPricesAsync / GetStocksAsync over many symbols (source: getNxtStatus chunking)

        [Fact]
        public async Task GetPrices_splits_201_symbols_into_two_requests_in_order()
        {
            var symbols = Enumerable.Range(0, 201).Select(i => "S" + i.ToString("000")).ToList();
            handler.On("/api/v1/prices", r =>
            {
                var requested = Uri.UnescapeDataString(r.Uri.Query.Substring("?symbols=".Length)).Split(',');
                return FakeHttpHandler.Result("[" + string.Join(",", requested.Select(s =>
                    $"{{\"symbol\":\"{s}\",\"timestamp\":null,\"lastPrice\":\"1\",\"currency\":\"KRW\"}}")) + "]");
            });
            using var client = Client();

            var prices = await client.Market.GetPricesAsync(symbols);

            var calls = handler.To("/api/v1/prices");
            Assert.Equal(2, calls.Count);
            Assert.Equal(string.Join("%2C", symbols.Take(200)), calls[0].Uri.Query.Substring("?symbols=".Length));
            Assert.Equal("?symbols=S200", calls[1].Uri.Query);
            Assert.Equal(symbols, prices.Select(p => p.Symbol));
        }

        [Fact]
        public async Task GetStocks_with_no_symbols_sends_nothing()
        {
            using var client = Client();

            Assert.Empty(await client.Market.GetStocksAsync(new List<string>()));
            Assert.Empty(await client.Market.GetPricesAsync(Array.Empty<string>()));
            Assert.DoesNotContain(handler.Requests, r => r.Path != "/oauth2/token");
        }

        [Fact]
        public async Task GetStocks_sends_the_joined_symbols()
        {
            handler.OnResult("/api/v1/stocks", "[]");
            using var client = Client();

            await client.Market.GetStocksAsync(new[] { "005930", "AAPL" });

            Assert.Equal("?symbols=005930%2CAAPL", Assert.Single(handler.To("/api/v1/stocks")).Uri.Query);
        }

        // ---- IsBusinessDayAsync (source tests: market-calendar)

        private const string Session = "{\"startTime\":\"2026-03-25T09:30:00-04:00\",\"endTime\":\"2026-03-25T16:00:00-04:00\"}";

        private void Calendar(string market, string todayJson) =>
            handler.OnResult("/api/v1/market-calendar/" + market,
                $"{{\"today\":{todayJson},\"previousBusinessDay\":{{\"date\":\"2026-01-01\"}},\"nextBusinessDay\":{{\"date\":\"2026-01-01\"}}}}");

        [Fact]
        public async Task IsBusinessDay_queries_the_requested_date_and_reads_KR_integrated_and_US_regularMarket()
        {
            Calendar("KR", "{\"date\":\"2026-01-01\",\"integrated\":null}");
            Calendar("US", "{\"date\":\"2026-03-25\",\"regularMarket\":" + Session + "}");
            using var client = Client();

            Assert.False(await client.Market.IsBusinessDayAsync(MarketCountry.Kr, new DateTime(2026, 1, 1)));
            Assert.True(await client.Market.IsBusinessDayAsync(MarketCountry.Us, new DateTime(2026, 3, 25)));

            var kr = Assert.Single(handler.To("/api/v1/market-calendar/KR"));
            Assert.Equal("?date=2026-01-01", kr.Uri.Query);
            Assert.Null(kr.Header("X-Tossinvest-Account"));
            Assert.Equal("?date=2026-03-25", Assert.Single(handler.To("/api/v1/market-calendar/US")).Uri.Query);
        }

        [Fact]
        public async Task IsBusinessDay_is_true_for_a_KR_regular_session()
        {
            Calendar("KR", "{\"date\":\"2026-11-10\",\"integrated\":{\"preMarket\":null,\"regularMarket\":" + Session + ",\"afterMarket\":null}}");
            using var client = Client();

            Assert.True(await client.Market.IsBusinessDayAsync(MarketCountry.Kr, new DateTime(2026, 11, 10)));
        }

        [Theory]
        [InlineData("KR", "{\"date\":\"2026-11-10\",\"regularMarket\":" + Session + "}")]
        [InlineData("KR", "{\"date\":\"2026-11-10\",\"integrated\":{\"preMarket\":" + Session + "}}")]
        [InlineData("US", "{\"date\":\"2026-11-10\"}")]
        public async Task IsBusinessDay_throws_when_the_session_key_is_missing(string market, string todayJson)
        {
            Calendar(market, todayJson);
            using var client = Client();

            await Assert.ThrowsAsync<TossInvestException>(() =>
                client.Market.IsBusinessDayAsync(new MarketCountry(market), new DateTime(2026, 11, 10)));
        }

        [Fact]
        public async Task IsBusinessDay_is_false_only_for_an_explicit_null_session()
        {
            Calendar("KR", "{\"date\":\"2026-11-10\",\"integrated\":{\"regularMarket\":null}}");
            Calendar("US", "{\"date\":\"2026-11-26\",\"regularMarket\":null}");
            using var client = Client();

            Assert.False(await client.Market.IsBusinessDayAsync(MarketCountry.Kr, new DateTime(2026, 11, 10)));
            Assert.False(await client.Market.IsBusinessDayAsync(MarketCountry.Us, new DateTime(2026, 11, 26)));
        }

        [Fact]
        public async Task IsBusinessDay_throws_when_the_answer_is_for_another_date()
        {
            Calendar("KR", "{\"date\":\"2026-01-02\",\"integrated\":null}");
            using var client = Client();

            var ex = await Assert.ThrowsAsync<TossInvestException>(() =>
                client.Market.IsBusinessDayAsync(MarketCountry.Kr, new DateTime(2026, 1, 1)));
            Assert.Contains("2026-01-02", ex.Message);
        }

        [Fact]
        public async Task IsBusinessDay_rejects_other_markets_without_a_request()
        {
            using var client = Client();

            await Assert.ThrowsAsync<ArgumentException>(() => client.Market.IsBusinessDayAsync(new MarketCountry("JP"), new DateTime(2026, 1, 1)));
            await Assert.ThrowsAsync<ArgumentException>(() => client.Market.IsBusinessDayAsync(default, new DateTime(2026, 1, 1)));
            Assert.Empty(handler.Requests);
        }

        [Fact]
        public async Task IsBusinessDay_surfaces_api_errors()
        {
            handler.On("/api/v1/market-calendar/US", () => FakeHttpHandler.Error(HttpStatusCode.BadRequest, "invalid-date"));
            using var client = Client();

            var ex = await Assert.ThrowsAsync<TossApiException>(() => client.Market.IsBusinessDayAsync(MarketCountry.Us, new DateTime(2026, 1, 1)));
            Assert.Equal("invalid-date", ex.Code);
        }
    }
}
