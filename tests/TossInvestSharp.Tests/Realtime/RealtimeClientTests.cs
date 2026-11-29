using System.Net.WebSockets;
using TossInvestSharp.Models;
using TossInvestSharp.Realtime;
using TossInvestSharp.Tests.Fakes;
using static TossInvestSharp.Realtime.RealtimeSubscription;

namespace TossInvestSharp.Tests.Realtime
{
    public class RealtimeClientTests
    {
        private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

        [Fact]
        public async Task Declaration_has_an_id_element_merged_types_and_the_account_seq_as_a_string()
        {
            await using var h = new RealtimeHarness();

            var result = await h.SubscribeAsync(
                Trades(MarketCountry.Us, "AAPL", "TSLA"), Orderbook(MarketCountry.Kr, "005930"), Orders(), ConditionalOrders(),
                Trades(MarketCountry.Us, "AAPL"));

            var socket = h.Connector.Sockets.Single();
            const string Topics = ",{\"type\":\"trade:us\",\"codes\":[\"AAPL\",\"TSLA\"]},{\"type\":\"orderbook:kr\",\"codes\":[\"005930\"]},"
                + "{\"type\":\"personal:order\",\"codes\":[\"3\"]},{\"type\":\"personal:conditional-order\",\"codes\":[\"3\"]}]";
            // The connection loop declares the requested set first, then the waiting call declares it again.
            Assert.Equal(new[] { "[{\"id\":\"1\"}" + Topics, "[{\"id\":\"2\"}" + Topics }, socket.Declarations);
            Assert.Equal(new[] { "tok" }, h.Connector.Tokens);
            Assert.Equal(
                new[] { "trade:us:AAPL", "trade:us:TSLA", "orderbook:kr:005930", "personal:order:3", "personal:conditional-order:3" },
                result.Subscribed);
            Assert.Empty(result.Rejected);
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
        }

        [Fact]
        public async Task Account_seq_comes_from_the_transport_account_lookup()
        {
            await using var h = new RealtimeHarness(configureClient: o =>
            {
                o.AccountSeq = null;
                o.AccountNo = "123-45-678901";
            });
            h.Http.OnResult("/api/v1/accounts", "[{\"accountNo\":\"12345678901\",\"accountSeq\":7,\"accountType\":\"BROKERAGE\"}]");

            await h.SubscribeAsync(Orders());

            Assert.Equal("[{\"id\":\"2\"},{\"type\":\"personal:order\",\"codes\":[\"7\"]}]", h.Connector.Sockets.Single().Declarations.Last());
            Assert.Single(h.Http.TokenRequests); // REST and WebSocket share one token
        }

        [Fact]
        public async Task The_ack_echoing_the_declaration_id_becomes_the_result()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            h.Connector.Respond = null;

            var task = h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL", "NOPE"));
            var socket = h.Connector.Sockets[0];
            var id = FakeConnector.IdOf(await socket.WaitForSentAsync(s => s.StartsWith("[") && s.Contains("NOPE"), "the declaration"));
            socket.Push("{\"type\":\"subscriptions\",\"id\":\"someone-else\",\"subscribed\":[],\"rejected\":[]}");
            await socket.WaitForIdleAsync();
            Assert.False(task.IsCompleted);

            socket.Push("{\"type\":\"subscriptions\",\"id\":\"" + id + "\",\"subscribed\":[\"trade:us:AAPL\"],"
                + "\"rejected\":[{\"target\":\"trade:us:NOPE\",\"code\":\"stock-not-found\",\"message\":\"not found\"}]}");
            var result = await task;

            Assert.Equal(new[] { "trade:us:AAPL" }, result.Subscribed);
            var rejection = Assert.Single(result.Rejected);
            Assert.Equal("trade:us:NOPE", rejection.Target);
            Assert.Equal("stock-not-found", rejection.Code);
            Assert.Equal("not found", rejection.Message);
        }

        [Fact]
        public async Task Rejected_targets_are_not_declared_again_after_a_reconnect()
        {
            await using var h = new RealtimeHarness();
            h.Connector.Respond = d => FakeConnector.Ack(d, t => t.EndsWith(":NOPE", StringComparison.Ordinal) ? "stock-not-found" : null);
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL", "NOPE"), Orderbook(MarketCountry.Us, "NOPE"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);

            h.Connector.Sockets[0].ServerClose();
            await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);

            Assert.Equal("[{\"id\":\"3\"},{\"type\":\"trade:us\",\"codes\":[\"AAPL\"]}]", h.Connector.Sockets[1].Declarations.Single());
        }

        [Fact]
        public async Task An_error_frame_for_a_declaration_throws_and_keeps_the_previous_set()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            h.Connector.Respond = d =>
                "{\"type\":\"error\",\"error\":{\"code\":\"too-many-topics\",\"message\":\"too many\"},\"id\":\"" + FakeConnector.IdOf(d) + "\"}";
            h.Time.Advance(Second);

            var ex = await Assert.ThrowsAsync<TossRealtimeException>(() => h.SubscribeAsync(Trades(MarketCountry.Us, "TSLA")));

            Assert.Equal("too-many-topics", ex.Code);
            h.Connector.Respond = FakeConnector.AckAll;
            h.Connector.Sockets[0].ServerClose();
            await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);
            Assert.Equal("[{\"id\":\"4\"},{\"type\":\"trade:us\",\"codes\":[\"AAPL\"]}]", h.Connector.Sockets[1].Declarations.Single());
        }

        [Fact]
        public async Task No_ack_within_the_ack_timeout_is_a_timeout()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.Time.FireAsync(TimeSpan.FromSeconds(10)); // the answer wait of the first PING
            h.Connector.Respond = null;

            var task = h.SubscribeAsync(Trades(MarketCountry.Us, "TSLA"));
            await h.Connector.Sockets[0].WaitForSentAsync(s => s.Contains("TSLA"), "the declaration");
            await h.Time.FireAsync(TimeSpan.FromSeconds(10));

            await Assert.ThrowsAsync<TimeoutException>(() => task);
        }

        [Fact]
        public async Task Declarations_are_spaced_by_250_ms()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            h.Time.AutoFire = TimeSpan.Zero;

            var second = h.SubscribeAsync(Trades(MarketCountry.Us, "TSLA"));
            await h.Time.FireAsync(TimeSpan.FromMilliseconds(250));
            await second;

            Assert.Equal(3, h.Connector.Sockets[0].Declarations.Count);
        }

        [Fact]
        public async Task Ping_is_sent_at_once_then_on_the_interval_and_pong_is_ignored()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            var socket = h.Connector.Sockets[0];

            await socket.WaitForSentAsync(s => s == "PING", "the first PING");
            socket.Push("{\"type\":\"pong\"}");
            await h.Time.FireAsync(TimeSpan.FromSeconds(60));
            await Wait.UntilAsync(() => socket.Sent.Count(s => s == "PING") == 2, "the second PING");
            await h.Time.FireAsync(TimeSpan.FromSeconds(60));
            await Wait.UntilAsync(() => socket.Sent.Count(s => s == "PING") == 3, "the third PING");

            socket.Push(TradeFrame);
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            await h.NextAsync<TradeEvent>(); // no event for the pong
        }

        [Fact]
        public async Task Trade_and_orderbook_frames_are_parsed_into_the_rest_models()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"), Orderbook(MarketCountry.Kr, "005930"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            var socket = h.Connector.Sockets[0];

            socket.Push(TradeFrame);
            socket.Push("{\"type\":\"message\",\"topic\":\"orderbook:kr:005930\",\"data\":{\"timestamp\":\"2026-06-18T13:30:00\",\"currency\":\"KRW\","
                + "\"asks\":[{\"price\":\"71500\",\"volume\":\"5\"}],\"bids\":[{\"price\":\"71400\",\"volume\":\"10\"},{\"price\":\"71300\",\"volume\":\"0.5\"}]}}");

            var trade = await h.NextAsync<TradeEvent>();
            Assert.Equal(MarketCountry.Us, trade.Market);
            Assert.Equal("AAPL", trade.Symbol);
            Assert.Equal(243.26m, trade.Trade.Price);
            Assert.Equal(8m, trade.Trade.Volume);
            Assert.Equal(new DateTimeOffset(2026, 6, 18, 23, 30, 0, TimeSpan.FromHours(9)), trade.Trade.Timestamp);
            Assert.Equal(Currency.Usd, trade.Trade.Currency);

            var book = await h.NextAsync<OrderbookEvent>();
            Assert.Equal(MarketCountry.Kr, book.Market);
            Assert.Equal("005930", book.Symbol);
            Assert.Equal(TimeSpan.FromHours(9), book.Orderbook.Timestamp!.Value.Offset); // no offset means Korea time
            Assert.Equal(new DateTime(2026, 6, 18, 4, 30, 0), book.Orderbook.Timestamp.Value.UtcDateTime);
            Assert.Equal(71500m, book.Orderbook.Asks.Single().Price);
            Assert.Equal(0.5m, book.Orderbook.Bids[1].Volume);
        }

        [Fact]
        public async Task Order_frames_are_parsed_and_unknown_event_values_are_kept()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Orders());
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            var socket = h.Connector.Sockets[0];

            socket.Push(OrderFrame("FILL"));
            socket.Push(OrderFrame("SOMETHING_NEW"));

            var fill = await h.NextAsync<OrderEvent>();
            Assert.Equal(OrderEventType.Fill, fill.Event);
            Assert.Equal(3, fill.AccountSeq);
            Assert.Equal("order-1", fill.Order.OrderId);
            Assert.Equal(OrderStatus.Filled, fill.Order.Status);
            Assert.Equal(100.5m, fill.Order.Price);
            Assert.Null(fill.Order.OrderAmount);
            Assert.Equal(new DateTimeOffset(2026, 6, 23, 9, 30, 0, TimeSpan.FromHours(9)), fill.Order.OrderedAt);
            Assert.Equal(1.23m, fill.Order.Execution.Commission);
            Assert.Null(fill.Order.Execution.FilledAt);
            Assert.Equal(new DateTime(2026, 6, 25), fill.Order.Execution.SettlementDate);

            var unknown = await h.NextAsync<OrderEvent>();
            Assert.Equal("SOMETHING_NEW", unknown.Event.Value);
            Assert.NotEqual(OrderEventType.Fill, unknown.Event);
        }

        [Fact]
        public async Task Conditional_order_frames_are_parsed_including_a_canceled_status()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(ConditionalOrders());
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);

            h.Connector.Sockets[0].Push(
                "{\"type\":\"message\",\"topic\":\"personal:conditional-order:3\",\"data\":{\"event\":\"CANCELED\",\"accountSeq\":\"3\","
                + "\"conditionalOrder\":{\"conditionalOrderId\":\"co-1\",\"type\":\"OCO\",\"status\":\"CANCELED\",\"symbol\":\"005930\","
                + "\"market\":\"KR\",\"quantity\":\"1\",\"orderType\":\"LIMIT\",\"expireDate\":\"2026-07-31\","
                + "\"first\":{\"type\":\"STOP\",\"status\":\"CANCELED\",\"orderSide\":\"SELL\",\"triggerPrice\":\"80000\",\"targetProfitRate\":null,"
                + "\"orderPrice\":\"80000\",\"triggeredOrderId\":null},"
                + "\"second\":{\"type\":\"STOP\",\"status\":\"CANCELED\",\"orderSide\":\"SELL\",\"triggerPrice\":\"68000\",\"targetProfitRate\":null,"
                + "\"orderPrice\":\"67000\",\"triggeredOrderId\":null},\"createdAt\":\"2026-06-30T10:00:00+09:00\"}}}");

            var item = await h.NextAsync<ConditionalOrderEvent>();
            Assert.Equal(ConditionalOrderEventType.Canceled, item.Event);
            Assert.Equal(3, item.AccountSeq);
            var order = item.ConditionalOrder;
            Assert.Equal(ConditionalOrderStatus.Canceled, order.Status);
            Assert.Equal("CANCELED", order.Status.Value);
            Assert.Equal(ConditionalOrderType.Oco, order.Type);
            Assert.Equal(MarketCountry.Kr, order.Market);
            Assert.Equal(new DateTime(2026, 7, 31), order.ExpireDate);
            Assert.Equal(80000m, order.First.TriggerPrice);
            Assert.Equal(67000m, order.Second!.OrderPrice);
            Assert.Null(order.First.TargetProfitRate);
            Assert.Equal(new DateTimeOffset(2026, 6, 30, 10, 0, 0, TimeSpan.FromHours(9)), order.CreatedAt);
        }

        [Fact]
        public async Task Unknown_or_unreadable_frames_become_unknown_events()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            var socket = h.Connector.Sockets[0];
            var frames = new[]
            {
                "{\"type\":\"news\",\"headline\":\"x\"}",
                "{\"type\":\"message\",\"topic\":\"news:kr:1\",\"data\":{}}",
                "{\"type\":\"message\",\"topic\":\"personal:order:3\",\"data\":{\"event\":\"FILL\"}}",
                "{\"type\":\"error\",\"error\":{\"code\":\"something-new\",\"message\":\"?\"}}",
                "not json",
            };

            foreach (var frame in frames)
                socket.Push(frame);

            foreach (var frame in frames)
                Assert.Equal(frame, (await h.NextAsync<UnknownEvent>()).Json);
        }

        [Fact]
        public async Task A_closed_socket_is_disposed_then_the_client_reconnects_and_declares_again()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"), Orders());
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);

            h.Connector.Sockets[0].ServerClose();
            var disconnected = await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            Assert.Null(disconnected.Error);
            Assert.True(h.Connector.Sockets[0].Disposed);
            Assert.Single(h.Connector.Tokens); // nothing opens before the backoff
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);

            Assert.Equal(new[] { "connect 0", "dispose 0", "connect 1" }, h.Connector.Events);
            Assert.Equal(
                "[{\"id\":\"3\"},{\"type\":\"trade:us\",\"codes\":[\"AAPL\"]},{\"type\":\"personal:order\",\"codes\":[\"3\"]}]",
                h.Connector.Sockets[1].Declarations.Single());
            h.Connector.Sockets[1].Push(TradeFrame);
            await h.NextAsync<TradeEvent>();
        }

        [Fact]
        public async Task A_failed_socket_reports_the_error_and_reconnects()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);

            h.Connector.Sockets[0].Fail();
            var disconnected = await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            Assert.IsType<WebSocketException>(disconnected.Error);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);
        }

        [Fact]
        public async Task Server_shutdown_reconnects_with_the_same_token()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);

            h.Connector.Sockets[0].Push("{\"type\":\"error\",\"error\":{\"code\":\"server-shutdown\",\"message\":\"restarting\"}}");
            var disconnected = await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            Assert.Equal("server-shutdown", Assert.IsType<TossRealtimeException>(disconnected.Error).Code);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);

            Assert.Equal(new[] { "tok", "tok" }, h.Connector.Tokens);
            Assert.Single(h.Http.TokenRequests);
            Assert.Single(h.Connector.Sockets[1].Declarations);
        }

        [Fact]
        public async Task Auth_revoked_invalidates_the_token_and_reconnects_with_a_new_one()
        {
            await using var h = new RealtimeHarness();
            var issued = 0;
            h.Http.OnToken(() => FakeHttpHandler.Token("tok" + Interlocked.Increment(ref issued)));
            await h.SubscribeAsync(Orders());
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);

            h.Connector.Sockets[0].Push("{\"type\":\"error\",\"error\":{\"code\":\"auth-revoked\",\"message\":\"token is no longer valid\"}}");
            var disconnected = await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            Assert.Equal("auth-revoked", Assert.IsType<TossRealtimeException>(disconnected.Error).Code);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Reconnected);

            Assert.Equal(new[] { "tok1", "tok2" }, h.Connector.Tokens);
            Assert.Equal(new[] { "connect 0", "dispose 0", "connect 1" }, h.Connector.Events);
        }

        [Fact]
        public async Task A_401_handshake_invalidates_the_token_and_retries_at_once()
        {
            await using var h = new RealtimeHarness();
            var issued = 0;
            h.Http.OnToken(() => FakeHttpHandler.Token("tok" + Interlocked.Increment(ref issued)));
            h.Connector.Failure = attempt => attempt == 0 ? FakeConnector.Handshake(401) : null;

            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));

            Assert.Equal(new[] { "tok1", "tok2" }, h.Connector.Tokens);
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
        }

        [Fact]
        public async Task An_unknown_handshake_status_invalidates_at_most_once_per_cycle_and_backs_off()
        {
            await using var h = new RealtimeHarness();
            var issued = 0;
            h.Http.OnToken(() => FakeHttpHandler.Token("tok" + Interlocked.Increment(ref issued)));
            h.Connector.Failure = attempt => attempt < 3 ? FakeConnector.Handshake(null) : null;

            var ex = await Assert.ThrowsAsync<TossRealtimeException>(() => h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL")));
            Assert.Equal("connect-failed", ex.Code);
            Assert.Equal(new[] { "tok1", "tok2" }, h.Connector.Tokens);

            await h.NextConnectionAsync(RealtimeConnectionState.ConnectFailed);
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.ConnectFailed);
            await h.Time.FireAsync(TimeSpan.FromSeconds(2));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);

            Assert.Equal(new[] { "tok1", "tok2", "tok2", "tok2" }, h.Connector.Tokens);
            Assert.Equal(2, h.Http.TokenRequests.Count);
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
        }

        [Fact]
        public async Task Market_data_past_the_buffer_drops_the_oldest_and_keeps_order_events()
        {
            await using var h = new RealtimeHarness(o => o.MarketDataBufferSize = 2);
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"), Orders());
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            var socket = h.Connector.Sockets[0];

            socket.Push(TradeFrameAt("1"));
            socket.Push(OrderFrame("PENDING"));
            socket.Push(TradeFrameAt("2"));
            socket.Push(TradeFrameAt("3"));
            socket.Push(OrderFrame("FILL"));
            await socket.WaitForIdleAsync();

            Assert.Equal(OrderEventType.Pending, (await h.NextAsync<OrderEvent>()).Event);
            Assert.Equal(2m, (await h.NextAsync<TradeEvent>()).Trade.Price);
            Assert.Equal(3m, (await h.NextAsync<TradeEvent>()).Trade.Price);
            Assert.Equal(OrderEventType.Fill, (await h.NextAsync<OrderEvent>()).Event);
        }

        [Fact]
        public async Task A_403_handshake_is_fatal()
        {
            await using var h = new RealtimeHarness();
            h.Connector.Failure = _ => FakeConnector.Handshake(403);

            var ex = await Assert.ThrowsAsync<TossRealtimeException>(() => h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL")));

            Assert.Equal("forbidden", ex.Code);
            Assert.Equal("forbidden", (await Assert.ThrowsAsync<TossRealtimeException>(() => h.NextAsync())).Code);
            Assert.Equal("forbidden", (await Assert.ThrowsAsync<TossRealtimeException>(() => h.SubscribeAsync(Orders()))).Code);
            Assert.Single(h.Connector.Tokens);
            Assert.Empty(h.Time.Pending);
        }

        [Fact]
        public async Task A_403_handshake_on_reconnect_stops_the_client()
        {
            await using var h = new RealtimeHarness();
            h.Connector.Failure = attempt => attempt > 0 ? FakeConnector.Handshake(403) : null;
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);

            h.Connector.Sockets[0].ServerClose();
            await h.NextConnectionAsync(RealtimeConnectionState.Disconnected);
            await h.Time.FireAsync(Second);

            Assert.Equal("forbidden", (await Assert.ThrowsAsync<TossRealtimeException>(() => h.NextAsync())).Code);
            Assert.Equal(2, h.Connector.Tokens.Count);
        }

        [Fact]
        public async Task A_non_retryable_token_failure_is_fatal()
        {
            await using var h = new RealtimeHarness();
            h.Http.OnToken(() => FakeHttpHandler.Json(System.Net.HttpStatusCode.Unauthorized, "{\"error\":\"invalid_client\"}"));

            var ex = await Assert.ThrowsAsync<TossRealtimeException>(() => h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL")));

            Assert.Equal("token-failed", ex.Code);
            Assert.Equal(401, (int?)Assert.IsType<TossTokenException>(ex.InnerException).StatusCode);
            Assert.Equal("token-failed", (await Assert.ThrowsAsync<TossRealtimeException>(() => h.NextAsync())).Code);
            Assert.Equal("token-failed", (await Assert.ThrowsAsync<TossRealtimeException>(() => h.SubscribeAsync(Orders()))).Code);
            Assert.Single(h.Http.TokenRequests);
            Assert.Empty(h.Connector.Tokens);
            Assert.Empty(h.Time.Pending);
        }

        [Fact]
        public async Task A_retryable_token_failure_backs_off_and_reconnects()
        {
            await using var h = new RealtimeHarness(configureClient: o => o.MaxRetries = 0);
            var calls = 0;
            h.Http.OnToken(() => Interlocked.Increment(ref calls) == 1
                ? FakeHttpHandler.Json(System.Net.HttpStatusCode.ServiceUnavailable, "{}")
                : FakeHttpHandler.Token("tok"));

            var ex = await Assert.ThrowsAsync<TossRealtimeException>(() => h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL")));
            Assert.Equal("connect-failed", ex.Code);
            Assert.Equal(503, (int?)Assert.IsType<TossTokenException>(ex.InnerException).StatusCode);

            Assert.Same(ex, (await h.NextConnectionAsync(RealtimeConnectionState.ConnectFailed)).Error);
            h.Time.Advance(TimeSpan.FromSeconds(10)); // past the token manager's failure cooldown
            await h.Time.FireAsync(Second);
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            Assert.Equal(2, h.Http.TokenRequests.Count);
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
        }

        [Fact]
        public async Task A_declaration_pending_when_the_socket_closes_fails_with_connection_closed()
        {
            await using var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            h.Connector.Respond = null;

            var task = h.SubscribeAsync(Trades(MarketCountry.Us, "TSLA"));
            var socket = h.Connector.Sockets[0];
            await socket.WaitForSentAsync(s => s.Contains("TSLA"), "the declaration");
            socket.ServerClose();

            Assert.Equal("connection-closed", (await Assert.ThrowsAsync<TossRealtimeException>(() => task)).Code);
        }

        [Fact]
        public async Task DisposeAsync_closes_the_socket_and_ends_ReadAllAsync()
        {
            var h = new RealtimeHarness();
            await h.SubscribeAsync(Trades(MarketCountry.Us, "AAPL"));
            await h.NextConnectionAsync(RealtimeConnectionState.Connected);
            var next = h.Events.MoveNextAsync().AsTask();

            await h.DisposeAsync();

            Assert.False(await next);
            Assert.True(h.Connector.Sockets[0].Disposed);
            Assert.Equal(new[] { "connect 0", "close 0", "dispose 0" }, h.Connector.Events);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => h.SubscribeAsync(Orders()));
            Assert.Empty(h.Time.Pending);
        }

        [Fact]
        public async Task DisposeAsync_before_connecting_ends_ReadAllAsync()
        {
            var h = new RealtimeHarness();
            var next = h.Events.MoveNextAsync().AsTask();

            await h.DisposeAsync();

            Assert.False(await next);
            Assert.Empty(h.Connector.Tokens);
        }

        [Fact]
        public async Task ReadAllAsync_allows_one_reader_at_a_time()
        {
            await using var h = new RealtimeHarness();
            var first = h.Events.MoveNextAsync();

            await using var second = h.Realtime.ReadAllAsync().GetAsyncEnumerator();
            await Assert.ThrowsAsync<InvalidOperationException>(() => second.MoveNextAsync().AsTask());
        }

        [Fact]
        public void Options_are_validated()
        {
            using var client = new TossInvestClient(new TossInvestOptions { ClientId = "id", ClientSecret = "secret" });
            Assert.Throws<ArgumentException>(() => client.CreateRealtime(new TossRealtimeOptions { Address = new Uri("https://example.com") }));
            Assert.Throws<ArgumentException>(() => client.CreateRealtime(new TossRealtimeOptions { PingInterval = TimeSpan.Zero }));
            Assert.Throws<ArgumentException>(() => client.CreateRealtime(new TossRealtimeOptions { MarketDataBufferSize = 0 }));
            Assert.Throws<ArgumentException>(() => Trades(MarketCountry.Us));
            Assert.Throws<ArgumentException>(() => Trades(default, "AAPL"));
        }

        private const string TradeFrame =
            "{\"type\":\"message\",\"topic\":\"trade:us:AAPL\",\"data\":{\"price\":\"243.26\",\"volume\":\"8\",\"timestamp\":\"2026-06-18T23:30:00.000+09:00\",\"currency\":\"USD\"}}";

        private static string TradeFrameAt(string price) =>
            "{\"type\":\"message\",\"topic\":\"trade:us:AAPL\",\"data\":{\"price\":\"" + price + "\",\"volume\":\"1\",\"timestamp\":\"2026-06-18T23:30:00+09:00\",\"currency\":\"USD\"}}";

        private static string OrderFrame(string @event) =>
            "{\"type\":\"message\",\"topic\":\"personal:order:3\",\"data\":{\"event\":\"" + @event + "\",\"accountSeq\":\"3\",\"order\":{"
            + "\"orderId\":\"order-1\",\"symbol\":\"AAPL\",\"side\":\"BUY\",\"orderType\":\"LIMIT\",\"timeInForce\":\"DAY\",\"status\":\"FILLED\","
            + "\"price\":\"100.5\",\"quantity\":\"10\",\"orderAmount\":null,\"currency\":\"USD\",\"orderedAt\":\"2026-06-23T09:30:00.000+09:00\","
            + "\"canceledAt\":null,\"execution\":{\"filledQuantity\":\"10\",\"averageFilledPrice\":\"100\",\"filledAmount\":\"1000\","
            + "\"commission\":\"1.23\",\"tax\":\"0\",\"settlementDate\":\"2026-06-25\"}}}}";
    }
}
