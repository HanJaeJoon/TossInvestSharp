using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using TossInvestSharp.Tests.Fakes;

namespace TossInvestSharp.Tests.Http
{
    public class TransportTests
    {
        private const string Accounts =
            "[{\"accountNo\":\"99900099999\",\"accountSeq\":3,\"accountType\":\"BROKERAGE\"},"
            + "{\"accountNo\":\"12345678901\",\"accountSeq\":7,\"accountType\":\"BROKERAGE\"}]";

        private readonly FakeHttpHandler handler = new FakeHttpHandler();
        private readonly FakeTime time = new FakeTime();

        private static Task<JsonElement> Get(
            TossInvestClient client, string path, string group = "MARKET_DATA", bool account = false,
            CancellationToken cancellationToken = default) =>
            client.Transport.SendAsync<JsonElement>(HttpMethod.Get, path, group, null, null, account, nonIdempotent: false, cancellationToken);

        private static Task<JsonElement> PlaceOrder(TossInvestClient client) =>
            client.Transport.SendAsync<JsonElement>(
                HttpMethod.Post, "/api/v1/orders", "ORDER", null, new { symbol = "005930" }, account: true, nonIdempotent: true, CancellationToken.None);

        [Fact]
        public async Task Timeouts_are_armed_on_token_and_api_requests()
        {
            handler.OnResult("/api/v1/prices", "[]");
            using var client = time.CreateClient(handler);

            await Get(client, "/api/v1/prices");

            Assert.Equal(new[] { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15) }, time.Timeouts);
        }

        [Fact]
        public async Task Request_timeout_out_of_retries_is_TimeoutException()
        {
            handler.On("/api/v1/prices", (_, ct) => FakeHttpHandler.Hang(ct));
            time.Expire = t => t == TimeSpan.FromSeconds(15);
            using var client = time.CreateClient(handler, o => o.MaxRetries = 2);

            await Assert.ThrowsAsync<TimeoutException>(() => Get(client, "/api/v1/prices"));

            Assert.Equal(3, handler.To("/api/v1/prices").Count);
        }

        [Fact]
        public async Task Unwraps_the_result_envelope_and_sends_the_bearer_token()
        {
            handler.OnResult("/api/v1/prices", "[{\"symbol\":\"005930\",\"lastPrice\":\"72000\"}]");
            using var client = time.CreateClient(handler);

            var result = await Get(client, "/api/v1/prices");

            Assert.Equal("72000", result[0].GetProperty("lastPrice").GetString());
            var call = Assert.Single(handler.To("/api/v1/prices"));
            Assert.Equal("Bearer tok", call.Authorization);
            Assert.Equal("application/json", call.Header("Accept"));
            Assert.Null(call.Header("X-Tossinvest-Account"));
        }

        [Fact]
        public async Task Escapes_query_values_and_serializes_the_body()
        {
            handler.OnResult("/api/v1/orders", "{}");
            using var client = time.CreateClient(handler, o => o.AccountSeq = 1);

            await client.Transport.SendAsync(
                HttpMethod.Post, "/api/v1/orders", "ORDER",
                new[] { new KeyValuePair<string, string>("symbols", "005930,AAPL"), new KeyValuePair<string, string>("q", "a b&c") },
                new OrderBody { Symbol = "005930", Price = 71500.00m }, account: true, nonIdempotent: true, CancellationToken.None);

            var call = Assert.Single(handler.To("/api/v1/orders"));
            Assert.Equal("?symbols=005930%2CAAPL&q=a%20b%26c", call.Uri.Query);
            Assert.Equal("{\"symbol\":\"005930\",\"price\":\"71500\"}", call.Body);
            Assert.Equal("application/json", call.ContentType);
        }

        [Fact]
        public async Task Matches_the_account_number_by_digits_and_caches_the_accountSeq()
        {
            handler.OnResult("/api/v1/accounts", Accounts).OnResult("/api/v1/buying-power", "{\"cashBuyingPower\":\"5000000\"}");
            using var client = time.CreateClient(handler, o => o.AccountNo = "123-45-678901");

            await Get(client, "/api/v1/buying-power", "ORDER_INFO", account: true);
            await Get(client, "/api/v1/buying-power", "ORDER_INFO", account: true);

            Assert.All(handler.To("/api/v1/buying-power"), c => Assert.Equal("7", c.Header("X-Tossinvest-Account")));
            var lookup = Assert.Single(handler.To("/api/v1/accounts"));
            Assert.Null(lookup.Header("X-Tossinvest-Account"));
        }

        [Fact]
        public async Task Selects_the_only_account_when_no_account_is_configured()
        {
            handler.OnResult("/api/v1/accounts", "[{\"accountNo\":\"55500055555\",\"accountSeq\":1,\"accountType\":\"BROKERAGE\"}]")
                .OnResult("/api/v1/sellable-quantity", "{\"sellableQuantity\":\"10\"}");
            using var client = time.CreateClient(handler, o => o.AccountNo = null);

            await Get(client, "/api/v1/sellable-quantity", "ORDER_INFO", account: true);

            Assert.Equal("1", Assert.Single(handler.To("/api/v1/sellable-quantity")).Header("X-Tossinvest-Account"));
        }

        [Fact]
        public async Task Uses_AccountSeq_without_a_lookup()
        {
            handler.OnResult("/api/v1/holdings", "{}");
            using var client = time.CreateClient(handler, o => o.AccountSeq = 42);

            await Get(client, "/api/v1/holdings", "ASSET", account: true);

            Assert.Equal("42", Assert.Single(handler.To("/api/v1/holdings")).Header("X-Tossinvest-Account"));
            Assert.Empty(handler.To("/api/v1/accounts"));
        }

        [Fact]
        public async Task Account_lookup_failure_is_TossNotSentException_and_sends_nothing()
        {
            handler.OnResult("/api/v1/accounts", Accounts);
            using var client = time.CreateClient(handler, o => o.AccountNo = "000-00-000000");

            var ex = await Assert.ThrowsAsync<TossNotSentException>(() => PlaceOrder(client));

            Assert.False(ex.IsRetryable);
            Assert.IsType<TossNotSentException>(ex.InnerException);
            Assert.DoesNotContain("12345678901", ex.ToString());
            Assert.Empty(handler.To("/api/v1/orders"));
        }

        [Fact]
        public async Task Account_lookup_api_error_is_wrapped_and_a_later_call_looks_up_again()
        {
            handler.OnSequence(
                "/api/v1/accounts",
                () => FakeHttpHandler.Error(HttpStatusCode.Forbidden, "forbidden"),
                () => FakeHttpHandler.Result(Accounts));
            handler.OnResult("/api/v1/orders", "{\"orderId\":\"o1\"}");
            using var client = time.CreateClient(handler);

            var ex = await Assert.ThrowsAsync<TossNotSentException>(() => PlaceOrder(client));
            Assert.Equal(HttpStatusCode.Forbidden, Assert.IsType<TossApiException>(ex.InnerException).StatusCode);

            await PlaceOrder(client);
            Assert.Equal("7", Assert.Single(handler.To("/api/v1/orders")).Header("X-Tossinvest-Account"));
        }

        [Fact]
        public async Task Token_failure_during_account_lookup_passes_through()
        {
            handler.OnToken(() => FakeHttpHandler.Json(HttpStatusCode.Forbidden, "{\"error\":\"access_denied\"}"));
            using var client = time.CreateClient(handler);

            var ex = await Assert.ThrowsAsync<TossTokenException>(() => PlaceOrder(client));

            Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        }

        [Fact]
        public async Task Reissues_the_token_after_401_and_retries_once()
        {
            var issued = 0;
            handler.OnToken(() => FakeHttpHandler.Token("tok" + Interlocked.Increment(ref issued)));
            handler.On("/api/v1/prices", r => r.Authorization == "Bearer tok2"
                ? FakeHttpHandler.Result("[]")
                : FakeHttpHandler.Error(HttpStatusCode.Unauthorized, "token-revoked"));
            using var client = time.CreateClient(handler);

            await Get(client, "/api/v1/prices");

            Assert.Equal(2, handler.TokenRequests.Count);
            var calls = handler.To("/api/v1/prices");
            Assert.Equal(2, calls.Count);
            Assert.Equal("Bearer tok2", calls[1].Authorization);
        }

        [Fact]
        public async Task A_second_401_fails_without_reissue_ping_pong()
        {
            handler.On("/api/v1/prices", () => FakeHttpHandler.Error(HttpStatusCode.Unauthorized, "invalid-token"));
            using var client = time.CreateClient(handler);

            var ex = await Assert.ThrowsAsync<TossApiException>(() => Get(client, "/api/v1/prices"));

            Assert.Contains("401", ex.Message);
            Assert.Equal(2, handler.To("/api/v1/prices").Count);
            Assert.Equal(2, handler.TokenRequests.Count);
        }

        [Theory]
        [InlineData("edge-blocked")]
        [InlineData("login-user-not-found")]
        public async Task A_401_that_reissuing_cannot_fix_is_not_retried(string code)
        {
            handler.On("/api/v1/prices", () => FakeHttpHandler.Error(HttpStatusCode.Unauthorized, code));
            using var client = time.CreateClient(handler);

            var ex = await Assert.ThrowsAsync<TossApiException>(() => Get(client, "/api/v1/prices"));

            Assert.Equal(code, ex.Code);
            Assert.Single(handler.To("/api/v1/prices"));
            Assert.Single(handler.TokenRequests);
        }

        [Fact]
        public async Task Token_4xx_is_not_retried_and_exposes_the_body()
        {
            const string body = "{\"error\":\"access_denied\",\"error_description\":\"ip not allowed\"}";
            handler.OnToken(() => FakeHttpHandler.Json(HttpStatusCode.Forbidden, body));
            handler.On("/api/v1/prices", () => FakeHttpHandler.Json(HttpStatusCode.InternalServerError, "unreachable"));
            using var client = time.CreateClient(handler);

            var ex = await Assert.ThrowsAsync<TossTokenException>(() => Get(client, "/api/v1/prices"));

            Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
            Assert.Equal("access_denied", ex.Error);
            Assert.Equal("ip not allowed", ex.ErrorDescription);
            Assert.Equal(body, ex.Body);
            Assert.False(ex.IsRetryable);
            Assert.Contains("ip not allowed", ex.Message);
            Assert.DoesNotContain("secret", ex.Message);
            Assert.Single(handler.TokenRequests);
            Assert.Empty(handler.To("/api/v1/prices"));
        }

        [Fact]
        public async Task Order_creation_is_not_retried_on_5xx()
        {
            handler.OnResult("/api/v1/accounts", Accounts);
            handler.On("/api/v1/orders", () => FakeHttpHandler.Json(HttpStatusCode.BadGateway, "bad gateway"));
            using var client = time.CreateClient(handler);

            var ex = await Assert.ThrowsAsync<TossApiException>(() => PlaceOrder(client));

            Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
            Assert.Equal("bad gateway", ex.Body);
            Assert.Single(handler.To("/api/v1/orders"));
        }

        [Fact]
        public async Task Order_creation_is_not_retried_on_network_errors()
        {
            handler.OnResult("/api/v1/accounts", Accounts);
            handler.On("/api/v1/orders", () => throw new HttpRequestException("connection reset"));
            using var client = time.CreateClient(handler);

            await Assert.ThrowsAsync<HttpRequestException>(() => PlaceOrder(client));

            Assert.Single(handler.To("/api/v1/orders"));
        }

        [Fact]
        public async Task Order_creation_is_retried_on_429()
        {
            handler.OnResult("/api/v1/accounts", Accounts);
            handler.OnSequence(
                "/api/v1/orders",
                () => FakeHttpHandler.Error((HttpStatusCode)429, "rate-limit-exceeded"),
                () => FakeHttpHandler.Result("{\"orderId\":\"ord-2\"}"));
            using var client = time.CreateClient(handler);

            var result = await PlaceOrder(client);

            Assert.Equal("ord-2", result.GetProperty("orderId").GetString());
            Assert.Equal(2, handler.To("/api/v1/orders").Count);
        }

        [Fact]
        public async Task Idempotent_calls_retry_5xx_and_network_errors_with_backoff()
        {
            handler.OnSequence(
                "/api/v1/prices",
                () => FakeHttpHandler.Json(HttpStatusCode.ServiceUnavailable, "down"),
                () => throw new HttpRequestException("reset"),
                () => FakeHttpHandler.Result("[]"));
            using var client = time.CreateClient(handler);

            await Get(client, "/api/v1/prices");

            Assert.Equal(3, handler.To("/api/v1/prices").Count);
            // Equal jitter at 0: half of 500 ms, then half of 1 s. The pacing interval has passed by then.
            Assert.Equal(new[] { TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500) }, time.Delays);
        }

        [Fact]
        public async Task Gives_up_after_MaxRetries()
        {
            handler.On("/api/v1/prices", () => FakeHttpHandler.Json(HttpStatusCode.InternalServerError, "boom"));
            using var client = time.CreateClient(handler, o => o.MaxRetries = 2);

            await Assert.ThrowsAsync<TossApiException>(() => Get(client, "/api/v1/prices"));

            Assert.Equal(3, handler.To("/api/v1/prices").Count);
        }

        [Fact]
        public async Task Other_4xx_is_not_retried()
        {
            handler.On("/api/v1/prices", () => FakeHttpHandler.Error((HttpStatusCode)422, "stock-restricted"));
            using var client = time.CreateClient(handler);

            await Assert.ThrowsAsync<TossApiException>(() => Get(client, "/api/v1/prices"));

            Assert.Single(handler.To("/api/v1/prices"));
        }

        [Fact]
        public async Task Parses_the_error_envelope()
        {
            handler.On("/api/v1/orders", () => FakeHttpHandler.Json(
                HttpStatusCode.BadRequest,
                "{\"error\":{\"requestId\":\"01HX\",\"code\":\"invalid-request\",\"message\":\"bad side\",\"data\":{\"field\":\"side\"}}}"));
            using var client = time.CreateClient(handler, o => o.AccountSeq = 1);

            var ex = await Assert.ThrowsAsync<TossApiException>(() => PlaceOrder(client));

            Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
            Assert.Equal("invalid-request", ex.Code);
            Assert.Equal("01HX", ex.RequestId);
            Assert.Equal("bad side", ex.ApiMessage);
            Assert.Equal("side", ex.ErrorData!.Value.GetProperty("field").GetString());
            Assert.Null(ex.RetryAfter);
            Assert.Contains("invalid-request", ex.Body);
            Assert.Contains("400", ex.Message);
        }

        [Fact]
        public async Task Falls_back_to_X_Request_Id_and_tolerates_a_body_that_is_not_the_envelope()
        {
            handler.On("/api/v1/prices", () =>
            {
                var response = FakeHttpHandler.Json(HttpStatusCode.NotFound, "<html>not found</html>");
                response.Headers.Add("X-Request-Id", "req-9");
                return response;
            });
            using var client = time.CreateClient(handler);

            var ex = await Assert.ThrowsAsync<TossApiException>(() => Get(client, "/api/v1/prices"));

            Assert.Null(ex.Code);
            Assert.Null(ex.ApiMessage);
            Assert.Null(ex.ErrorData);
            Assert.Equal("req-9", ex.RequestId);
            Assert.Equal("<html>not found</html>", ex.Body);
        }

        [Fact]
        public async Task A_429_waits_for_Retry_After_and_exposes_it()
        {
            handler.OnSequence(
                "/api/v1/prices",
                () =>
                {
                    var response = FakeHttpHandler.Error((HttpStatusCode)429, "rate-limit-exceeded");
                    response.Headers.Add("Retry-After", "3");
                    return response;
                },
                () => FakeHttpHandler.Result("[]"));
            using var client = time.CreateClient(handler);

            await Get(client, "/api/v1/prices");

            // Backoff would be 250 ms; Retry-After wins, and the pacer penalty has elapsed by then.
            Assert.Equal(new[] { TimeSpan.FromSeconds(3) }, time.Delays);
        }

        [Fact]
        public async Task A_429_without_Retry_After_waits_2_seconds()
        {
            handler.OnSequence(
                "/api/v1/prices",
                () => FakeHttpHandler.Error((HttpStatusCode)429, "rate-limit-exceeded"),
                () => FakeHttpHandler.Result("[]"));
            using var client = time.CreateClient(handler);

            await Get(client, "/api/v1/prices");

            Assert.Equal(new[] { TimeSpan.FromSeconds(2) }, time.Delays);
        }

        [Fact]
        public async Task Retry_After_is_exposed_when_retries_run_out()
        {
            handler.On("/api/v1/prices", () =>
            {
                var response = FakeHttpHandler.Error((HttpStatusCode)429, "rate-limit-exceeded");
                response.Headers.Add("Retry-After", "5");
                return response;
            });
            using var client = time.CreateClient(handler, o => o.MaxRetries = 0);

            var ex = await Assert.ThrowsAsync<TossApiException>(() => Get(client, "/api/v1/prices"));

            Assert.Equal(TimeSpan.FromSeconds(5), ex.RetryAfter);
        }

        [Fact]
        public async Task A_429_penalizes_the_group_pacer()
        {
            handler.OnSequence(
                "/api/v1/prices",
                () =>
                {
                    var response = FakeHttpHandler.Error((HttpStatusCode)429, "rate-limit-exceeded");
                    response.Headers.Add("Retry-After", "4");
                    return response;
                },
                () => FakeHttpHandler.Result("[]"));
            using var client = time.CreateClient(handler, o => o.MaxRetries = 0);

            await Assert.ThrowsAsync<TossApiException>(() => Get(client, "/api/v1/prices"));
            Assert.Empty(time.Delays);
            await Get(client, "/api/v1/prices", cancellationToken: CancellationToken.None);

            // The call that got the 429 gave up, but the next caller of the group still backs off by Retry-After.
            Assert.Equal(new[] { TimeSpan.FromSeconds(4) }, time.Delays);
        }

        [Fact]
        public async Task Paces_each_rate_limit_group_separately()
        {
            handler.OnResult("/api/v1/prices", "[]").OnResult("/api/v1/orders", "{}");
            using var client = time.CreateClient(handler, o => o.AccountSeq = 1);

            await Get(client, "/api/v1/prices");
            await PlaceOrder(client);
            await Get(client, "/api/v1/prices");
            await Get(client, "/api/v1/prices", "SOME_NEW_GROUP");
            await Get(client, "/api/v1/prices", "SOME_NEW_GROUP");

            // MARKET_DATA is 15/s; ORDER and a new group start fresh; an unknown group is 4/s (250 ms).
            var marketData = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 15);
            Assert.Equal(new[] { marketData, TimeSpan.FromMilliseconds(250) }, time.Delays);
        }

        [Fact]
        public async Task X_RateLimit_Limit_updates_the_group_interval()
        {
            handler.On("/api/v1/prices", () =>
            {
                var response = FakeHttpHandler.Result("[]");
                response.Headers.Add("X-RateLimit-Limit", "2");
                return response;
            });
            handler.On("/api/v1/candles", () =>
            {
                var response = FakeHttpHandler.Result("[]");
                response.Headers.Add("X-RateLimit-Limit", "0");
                return response;
            });
            using var client = time.CreateClient(handler);

            await Get(client, "/api/v1/prices");
            await Get(client, "/api/v1/candles", "MARKET_DATA_CHART");

            Assert.Equal(TimeSpan.FromMilliseconds(500), client.Transport.GetPacer("MARKET_DATA").Interval);
            Assert.Equal(TimeSpan.FromMilliseconds(50), client.Transport.GetPacer("MARKET_DATA_CHART").Interval);
        }

        [Fact]
        public async Task Caller_cancellation_is_not_retried()
        {
            using var cts = new CancellationTokenSource();
            handler.On("/api/v1/prices", (_, ct) =>
            {
                cts.Cancel();
                return FakeHttpHandler.Hang(ct);
            });
            using var client = time.CreateClient(handler);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Get(client, "/api/v1/prices", cancellationToken: cts.Token));

            Assert.Single(handler.To("/api/v1/prices"));
        }

        [Theory]
        [InlineData("not json")]
        [InlineData("{\"items\":[]}")]
        [InlineData("{\"result\":\"text\"}")]
        public async Task An_unparsable_success_body_is_TossInvestException_and_not_retried(string body)
        {
            handler.On("/api/v1/holdings", () => FakeHttpHandler.Json(HttpStatusCode.OK, body));
            using var client = time.CreateClient(handler, o => o.AccountSeq = 1);

            var ex = await Assert.ThrowsAsync<TossInvestException>(() =>
                client.Transport.SendAsync<List<string>>(HttpMethod.Get, "/api/v1/holdings", "ASSET", null, null, true, false, CancellationToken.None));

            Assert.IsAssignableFrom<JsonException>(ex.InnerException);
            Assert.Single(handler.To("/api/v1/holdings"));
        }

        [Theory]
        [InlineData(HttpStatusCode.OK, "")]
        [InlineData(HttpStatusCode.NoContent, "")]
        [InlineData(HttpStatusCode.OK, "{\"result\":null}")]
        public async Task A_typed_call_without_a_payload_is_TossInvestException_and_not_retried(HttpStatusCode status, string body)
        {
            handler.On("/api/v1/orders", () => FakeHttpHandler.Json(status, body));
            using var client = time.CreateClient(handler, o => o.AccountSeq = 1);

            var ex = await Assert.ThrowsAsync<TossInvestException>(() => PlaceOrder(client));

            Assert.IsAssignableFrom<JsonException>(ex.InnerException);
            Assert.Contains("the server did process the request", ex.Message);
            Assert.Single(handler.To("/api/v1/orders"));
        }

        [Fact]
        public async Task The_untyped_call_accepts_no_content_and_ignores_the_body()
        {
            handler.On("/api/v1/empty", () => new HttpResponseMessage(HttpStatusCode.NoContent));
            handler.On("/api/v1/ignored", () => FakeHttpHandler.Json(HttpStatusCode.OK, "not json"));
            using var client = time.CreateClient(handler);

            await client.Transport.SendAsync(HttpMethod.Delete, "/api/v1/empty", "ORDER", null, null, false, false, CancellationToken.None);
            await client.Transport.SendAsync(HttpMethod.Post, "/api/v1/ignored", "ORDER", null, null, false, false, CancellationToken.None);
        }

        [Theory]
        [InlineData("[]", "empty", false)]
        [InlineData("null", "null", true)]
        public async Task An_empty_or_null_account_list_is_TossNotSentException(string accounts, string expected, bool retryable)
        {
            handler.OnResult("/api/v1/accounts", accounts);
            using var client = time.CreateClient(handler);

            var ex = await Assert.ThrowsAsync<TossNotSentException>(() => PlaceOrder(client));

            // An empty list is a configuration error; an unparsable one is not.
            Assert.Equal(retryable, ex.IsRetryable);
            Assert.Contains(expected, ex.InnerException!.Message);
            Assert.Empty(handler.To("/api/v1/orders"));
        }

        [Fact]
        public void Constructor_validates_the_options()
        {
            Assert.Throws<ArgumentException>(() => new TossInvestClient(new TossInvestOptions { ClientSecret = "s" }));
            Assert.Throws<ArgumentException>(() => new TossInvestClient(new TossInvestOptions { ClientId = "i" }));
            Assert.Throws<ArgumentNullException>(() => new TossInvestClient(new TossInvestOptions { ClientId = "i", ClientSecret = "s" }, null!));
        }

        private sealed class OrderBody
        {
            [JsonPropertyName("symbol")]
            public string? Symbol { get; set; }

            [JsonPropertyName("price")]
            public decimal? Price { get; set; }

            [JsonPropertyName("quantity")]
            public decimal? Quantity { get; set; }
        }
    }
}
