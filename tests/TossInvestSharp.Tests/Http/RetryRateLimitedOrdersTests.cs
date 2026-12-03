using System.Net;
using System.Net.Http;
using TossInvestSharp.Models;
using TossInvestSharp.Tests.Fakes;

namespace TossInvestSharp.Tests.Http
{
    public class RetryRateLimitedOrdersTests
    {
        private readonly FakeHttpHandler handler = new FakeHttpHandler();
        private readonly FakeTime time = new FakeTime();

        private TossInvestClient Client(bool retryRateLimitedOrders) =>
            time.CreateClient(handler, o =>
            {
                o.AccountSeq = 7;
                o.RetryRateLimitedOrders = retryRateLimitedOrders;
            });

        private static HttpResponseMessage RateLimited(int retryAfterSeconds)
        {
            var response = FakeHttpHandler.Error((HttpStatusCode)429, "rate-limit-exceeded");
            response.Headers.Add("Retry-After", retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return response;
        }

        private static OrderCreateRequest Order() => new OrderCreateRequest
        {
            Symbol = "005930", Side = OrderSide.Buy, OrderType = OrderType.Limit, Quantity = 1m, Price = 71500m,
        };

        private static ConditionalOrderCreateRequest ConditionalOrder() => new ConditionalOrderCreateRequest
        {
            Symbol = "005930",
            Type = ConditionalOrderType.Single,
            Quantity = 1m,
            OrderType = OrderType.Limit,
            ExpireDate = new DateTime(2026, 12, 31),
            First = new ConditionRequest { OrderSide = OrderSide.Sell, TriggerPrice = 70000m, OrderPrice = 69900m },
        };

        [Fact]
        public void The_option_defaults_to_true()
        {
            Assert.True(new TossInvestOptions().RetryRateLimitedOrders);
        }

        [Fact]
        public async Task Off_order_create_429_throws_after_one_attempt_and_penalizes_the_group()
        {
            handler.OnSequence("/api/v1/orders",
                () => RateLimited(4),
                () => FakeHttpHandler.Result("{\"orderId\":\"ord-2\"}"));
            handler.OnResult("/api/v1/orders/ord-1/cancel", "{\"orderId\":\"ord-1\"}");
            using var client = Client(retryRateLimitedOrders: false);

            var ex = await Assert.ThrowsAsync<TossApiException>(() => client.Orders.CreateOrderAsync(Order()));

            Assert.Equal((HttpStatusCode)429, ex.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(4), ex.RetryAfter);
            Assert.Single(handler.To("/api/v1/orders"));
            Assert.Empty(time.Delays);

            // The next ORDER call (here a cancel) still waits out the Retry-After.
            await client.Orders.CancelOrderAsync("ord-1");
            Assert.Equal(new[] { TimeSpan.FromSeconds(4) }, time.Delays);
        }

        [Fact]
        public async Task Off_conditional_order_create_429_throws_after_one_attempt()
        {
            handler.OnSequence("/api/v1/conditional-orders",
                () => RateLimited(3),
                () => FakeHttpHandler.Result("{\"conditionalOrderId\":\"cond-1\"}"));
            using var client = Client(retryRateLimitedOrders: false);

            var ex = await Assert.ThrowsAsync<TossApiException>(() => client.ConditionalOrders.CreateConditionalOrderAsync(ConditionalOrder()));

            Assert.Equal((HttpStatusCode)429, ex.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(3), ex.RetryAfter);
            Assert.Single(handler.To("/api/v1/conditional-orders"));
            Assert.Empty(time.Delays);
        }

        [Fact]
        public async Task Off_reads_and_cancel_still_retry_429()
        {
            handler.OnSequence("/api/v1/orders/ord-1", () => RateLimited(1), () => FakeHttpHandler.Result(
                "{\"orderId\":\"ord-1\",\"symbol\":\"005930\",\"side\":\"BUY\",\"orderType\":\"LIMIT\",\"timeInForce\":\"DAY\","
                + "\"status\":\"PENDING\",\"price\":\"71500\",\"quantity\":\"1\",\"orderAmount\":null,\"currency\":\"KRW\","
                + "\"orderedAt\":\"2026-11-27T09:00:05\",\"canceledAt\":null,\"execution\":null}"));
            handler.OnSequence("/api/v1/orders/ord-1/cancel", () => RateLimited(2), () => FakeHttpHandler.Result("{\"orderId\":\"ord-1\"}"));
            using var client = Client(retryRateLimitedOrders: false);

            await client.Orders.GetOrderAsync("ord-1");
            await client.Orders.CancelOrderAsync("ord-1");

            Assert.Equal(2, handler.To("/api/v1/orders/ord-1").Count);
            Assert.Equal(2, handler.To("/api/v1/orders/ord-1/cancel").Count);
            Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, time.Delays);
        }

        [Fact]
        public async Task On_order_and_conditional_order_create_retry_429()
        {
            handler.OnSequence("/api/v1/orders", () => RateLimited(1), () => FakeHttpHandler.Result("{\"orderId\":\"ord-2\"}"));
            handler.OnSequence("/api/v1/conditional-orders",
                () => RateLimited(1),
                () => FakeHttpHandler.Result("{\"conditionalOrderId\":\"cond-1\"}"));
            using var client = Client(retryRateLimitedOrders: true);

            Assert.Equal("ord-2", (await client.Orders.CreateOrderAsync(Order())).OrderId);
            Assert.Equal("cond-1", (await client.ConditionalOrders.CreateConditionalOrderAsync(ConditionalOrder())).ConditionalOrderId);

            Assert.Equal(2, handler.To("/api/v1/orders").Count);
            Assert.Equal(2, handler.To("/api/v1/conditional-orders").Count);
        }
    }
}
