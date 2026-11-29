using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using TossInvestSharp.Internal;
using TossInvestSharp.Tests.Fakes;

namespace TossInvestSharp.Tests.Http
{
    /// <summary>Regressions for the transport findings of dogfooding round 1 (ids BOT-n, DATA-n, PLAT-n).</summary>
    public class DogfoodRound1TransportTests
    {
        private const string TwoAccounts =
            "[{\"accountNo\":\"99900099999\",\"accountSeq\":3,\"accountType\":\"BROKERAGE\"},"
            + "{\"accountNo\":\"12345678901\",\"accountSeq\":7,\"accountType\":\"BROKERAGE\"}]";

        private readonly FakeHttpHandler handler = new FakeHttpHandler();
        private readonly FakeTime time = new FakeTime();

        private static Task<JsonElement> Get(TossInvestClient client, string path = "/api/v1/prices", bool account = false) =>
            client.Transport.SendAsync<JsonElement>(HttpMethod.Get, path, "MARKET_DATA", null, null, account, nonIdempotent: false, CancellationToken.None);

        private static HttpResponseMessage RateLimited(int retryAfterSeconds)
        {
            var response = FakeHttpHandler.Error((HttpStatusCode)429, "rate-limit-exceeded");
            response.Headers.Add("Retry-After", retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return response;
        }

        private static async Task<T> Within<T>(Task<T> task)
        {
            Assert.Same(task, await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10))));
            return await task;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Bot10_Data6_Plat8_CallsAfterDisposeThrowObjectDisposedException(bool ownsHttpClient)
        {
            handler.OnResult("/api/v1/prices", "[]");
            var client = time.CreateClient(handler, ownsHttpClient: ownsHttpClient);
            await Get(client);
            var sent = handler.Requests.Count;

            client.Dispose();
            client.Dispose();

            Assert.Equal(nameof(TossInvestClient), Assert.Throws<ObjectDisposedException>(() => client.Transport.ThrowIfDisposed()).ObjectName);
            Assert.Equal(nameof(TossInvestClient), (await Assert.ThrowsAsync<ObjectDisposedException>(() => Get(client))).ObjectName);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => Get(client, account: true));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => client.Transport.Tokens.GetTokenAsync(CancellationToken.None));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => client.Transport.ResolveAccountSeqAsync(CancellationToken.None));
            Assert.Equal(sent, handler.Requests.Count);
        }

        [Theory]
        [InlineData("pacer", true)]
        [InlineData("pacer", false)]
        [InlineData("backoff", true)]
        [InlineData("backoff", false)]
        [InlineData("token", true)]
        [InlineData("token", false)]
        [InlineData("attempt", true)]
        [InlineData("attempt", false)]
        public async Task Bot10_Data6_DisposeEndsAWaitingCallWithoutRetry(string stage, bool ownsHttpClient)
        {
            var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new TransportClock(
                () => TimeSpan.FromHours(1),
                (delay, ct) =>
                {
                    if (delay <= TimeSpan.Zero)
                        return Task.CompletedTask;
                    waiting.TrySetResult(true);
                    return Task.Delay(Timeout.Infinite, ct);
                },
                (_, _) => { },
                () => 0);
            switch (stage)
            {
                case "pacer":
                    handler.OnResult("/api/v1/prices", "[]");
                    break;
                case "backoff":
                    handler.On("/api/v1/prices", () => FakeHttpHandler.Error(HttpStatusCode.ServiceUnavailable, "unavailable"));
                    break;
                case "token":
                    handler.OnToken((_, ct) =>
                    {
                        waiting.TrySetResult(true);
                        return FakeHttpHandler.Hang(ct);
                    });
                    break;
                default:
                    handler.On("/api/v1/prices", (_, ct) =>
                    {
                        waiting.TrySetResult(true);
                        return FakeHttpHandler.Hang(ct);
                    });
                    break;
            }
            var client = FakeTime.CreateClient(handler, clock, ownsHttpClient: ownsHttpClient);
            if (stage == "pacer")
                await Get(client); // the next call of the group now waits for its slot

            var call = Get(client);
            await Within(waiting.Task);
            var sent = handler.Requests.Count;
            client.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => Within(call));
            Assert.Equal(sent, handler.Requests.Count);
        }

        [Theory]
        [InlineData("[]", null)]
        [InlineData(TwoAccounts, null)]
        [InlineData(TwoAccounts, "000-00-000000")]
        public async Task Bot3_AccountConfigurationErrorIsNotRetryable(string accounts, string? accountNo)
        {
            handler.OnResult("/api/v1/accounts", accounts);
            using var client = time.CreateClient(handler, o => o.AccountNo = accountNo);

            var ex = await Assert.ThrowsAsync<TossNotSentException>(() => Get(client, account: true));

            Assert.False(ex.IsRetryable);
            Assert.False(Assert.IsType<TossNotSentException>(ex.InnerException).IsRetryable);
            Assert.Empty(handler.To("/api/v1/prices"));
        }

        [Fact]
        public async Task Bot3_AccountLookupTransportFailureStaysRetryableAndIsNotCached()
        {
            handler.OnSequence(
                "/api/v1/accounts",
                () => FakeHttpHandler.Error(HttpStatusCode.InternalServerError, "internal"),
                () => FakeHttpHandler.Result(TwoAccounts));
            handler.OnResult("/api/v1/prices", "[]");
            using var client = time.CreateClient(handler, o => o.MaxRetries = 0);

            var ex = await Assert.ThrowsAsync<TossNotSentException>(() => Get(client, account: true));
            Assert.True(ex.IsRetryable);
            Assert.IsType<TossApiException>(ex.InnerException);

            await Get(client, account: true);
            Assert.Equal("7", Assert.Single(handler.To("/api/v1/prices")).Header("X-Tossinvest-Account"));
        }

        [Fact]
        public void Data13_ConstructorRejectsAnAccountNoWithoutDigitsAndANonPositiveAccountSeq()
        {
            static TossInvestOptions Options(Action<TossInvestOptions> configure)
            {
                var options = new TossInvestOptions { ClientId = "i", ClientSecret = "s" };
                configure(options);
                return options;
            }

            Assert.Throws<ArgumentException>(() => new TossInvestClient(Options(o => o.AccountNo = "abc")));
            Assert.Throws<ArgumentException>(() => new TossInvestClient(Options(o => o.AccountNo = " ")));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TossInvestClient(Options(o => o.AccountSeq = 0)));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TossInvestClient(Options(o => o.AccountSeq = -1)));
            new TossInvestClient(Options(o => o.AccountNo = "")).Dispose();
            new TossInvestClient(Options(o => o.AccountNo = "123-45")).Dispose();
            new TossInvestClient(Options(o => o.AccountSeq = 1)).Dispose();
        }

        [Fact]
        public async Task Data1_ARetryAfterAboveTheCapFailsAtOnceAndPenalizesTheGroupForTheCapOnly()
        {
            handler.OnSequence("/api/v1/prices", () => RateLimited(3600), () => FakeHttpHandler.Result("[]"));
            using var client = time.CreateClient(handler);

            var ex = await Assert.ThrowsAsync<TossApiException>(() => Get(client));
            Assert.Equal(TimeSpan.FromSeconds(3600), ex.RetryAfter);
            Assert.Single(handler.To("/api/v1/prices"));
            Assert.Empty(time.Delays);

            await Get(client);
            Assert.Equal(new[] { TimeSpan.FromSeconds(60) }, time.Delays);
        }

        [Fact]
        public async Task Data1_ARetryAfterAtTheCapIsStillWaitedOn()
        {
            handler.OnSequence("/api/v1/prices", () => RateLimited(60), () => FakeHttpHandler.Result("[]"));
            using var client = time.CreateClient(handler);

            await Get(client);

            Assert.Equal(new[] { TimeSpan.FromSeconds(60) }, time.Delays);
            Assert.Equal(2, handler.To("/api/v1/prices").Count);
        }

        [Fact]
        public async Task Bot5_Data8_AShortLivedTokenIsCachedForHalfItsLife()
        {
            var issued = 0;
            handler.OnToken(() => FakeHttpHandler.Token("tok" + Interlocked.Increment(ref issued), expiresIn: 20));
            using var client = time.CreateClient(handler);
            var tokens = client.Transport.Tokens;

            Assert.Equal("tok1", await tokens.GetTokenAsync(CancellationToken.None));
            time.Advance(TimeSpan.FromSeconds(9));
            Assert.Equal("tok1", await tokens.GetTokenAsync(CancellationToken.None));
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal("tok2", await tokens.GetTokenAsync(CancellationToken.None));
        }

        [Fact]
        public async Task Data8_ATokenRetryAfterIsHonored()
        {
            var calls = 0;
            handler.OnToken(() => Interlocked.Increment(ref calls) == 1 ? RateLimited(3) : FakeHttpHandler.Token("tok"));
            using var client = time.CreateClient(handler);

            Assert.Equal("tok", await client.Transport.Tokens.GetTokenAsync(CancellationToken.None));

            Assert.Equal(new[] { TimeSpan.FromSeconds(3) }, time.Delays);
        }

        [Fact]
        public async Task Data8_ATokenRetryAfterAboveTheCapFailsAtOnce()
        {
            handler.OnToken(() => RateLimited(3600));
            using var client = time.CreateClient(handler);

            var ex = await Assert.ThrowsAsync<TossTokenException>(() => client.Transport.Tokens.GetTokenAsync(CancellationToken.None));

            Assert.True(ex.IsRetryable);
            Assert.Single(handler.TokenRequests);
            Assert.Empty(time.Delays);
        }

        [Fact]
        public async Task Bot6_Data8_AFailureDuringTheCooldownSaysItWasCached()
        {
            handler.OnToken(() => FakeHttpHandler.Json(HttpStatusCode.InternalServerError, "{\"error\":\"server_error\",\"error_description\":\"down\"}"));
            using var client = time.CreateClient(handler, o => o.MaxRetries = 0);
            var tokens = client.Transport.Tokens;

            var first = await Assert.ThrowsAsync<TossTokenException>(() => tokens.GetTokenAsync(CancellationToken.None));
            time.Advance(TimeSpan.FromSeconds(6));
            var cached = await Assert.ThrowsAsync<TossTokenException>(() => tokens.GetTokenAsync(CancellationToken.None));

            Assert.Same(first, cached.InnerException);
            Assert.Equal(first.StatusCode, cached.StatusCode);
            Assert.Equal("server_error", cached.Error);
            Assert.Equal("down", cached.ErrorDescription);
            Assert.Equal(first.Body, cached.Body);
            Assert.True(cached.IsRetryable);
            Assert.StartsWith(first.Message, cached.Message);
            Assert.EndsWith("(token issuance is paused for 4 s after this failure; this call sent no request)", cached.Message);
            Assert.Single(handler.TokenRequests);
        }

        [Fact]
        public async Task Data5_ALoweredLimitAppliesToTheVeryNextRequest()
        {
            handler.On("/api/v1/prices", () =>
            {
                var response = FakeHttpHandler.Result("[]");
                response.Headers.Add("X-RateLimit-Limit", "1");
                return response;
            });
            using var client = time.CreateClient(handler);

            await Get(client);
            await Get(client);
            await Get(client);

            Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1) }, time.Delays);
        }

        [Theory]
        [InlineData("\"999999999999999999999999999999\"")]
        [InlineData("\"-999999999999999999999999999999.5\"")]
        [InlineData("1e30")]
        public void Data11_ANumberThatDoesNotFitSystemDecimalSaysSo(string json)
        {
            var ex = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<decimal>(json, TossJson.Options));

            Assert.Contains("does not fit System.Decimal", ex.Message);
        }

        [Theory]
        [InlineData("\"12a\"")]
        [InlineData("\"NaN\"")] // DATA-15: double.TryParse accepts these two
        [InlineData("\"Infinity\"")]
        public void Data11_ANonNumericStringIsStillNotADecimal(string json) =>
            Assert.Contains("is not a decimal", Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<decimal>(json, TossJson.Options)).Message);

        [Fact]
        public async Task Bot8_Data7_TokenStatusCodeIsAnHttpStatusCodeOrNullWithoutAResponse()
        {
            var calls = 0;
            handler.OnToken(() => Interlocked.Increment(ref calls) == 1
                ? throw new HttpRequestException("connection refused")
                : FakeHttpHandler.Json(HttpStatusCode.Forbidden, "{\"error\":\"access_denied\"}"));
            using var client = time.CreateClient(handler, o => o.MaxRetries = 0);
            var tokens = client.Transport.Tokens;

            var none = await Assert.ThrowsAsync<TossTokenException>(() => tokens.GetTokenAsync(CancellationToken.None));
            Assert.Null(none.StatusCode);
            Assert.True(none.IsRetryable);
            Assert.Contains("no HTTP response", none.Message);

            time.Advance(TimeSpan.FromSeconds(10));
            var forbidden = await Assert.ThrowsAsync<TossTokenException>(() => tokens.GetTokenAsync(CancellationToken.None));
            HttpStatusCode? status = forbidden.StatusCode;
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.False(forbidden.IsRetryable);
            Assert.StartsWith("Token issuance failed with status 403: access_denied", forbidden.Message);
        }

        [Fact]
        public void Plat4_ApiAndTokenExceptionsHavePublicConstructors()
        {
            Assert.NotEmpty(typeof(TossApiException).GetConstructors());
            Assert.NotEmpty(typeof(TossTokenException).GetConstructors());

            using var data = JsonDocument.Parse("{\"minPrice\":\"100\"}");
            var api = new TossApiException(
                (HttpStatusCode)429, "rate-limit-exceeded", "req-1", "slow down", data.RootElement, TimeSpan.FromSeconds(3), "{}");
            Assert.Equal((HttpStatusCode)429, api.StatusCode);
            Assert.Equal("rate-limit-exceeded", api.Code);
            Assert.Equal("req-1", api.RequestId);
            Assert.Equal("slow down", api.ApiMessage);
            Assert.Equal("100", api.ErrorData!.Value.GetProperty("minPrice").GetString());
            Assert.Equal(TimeSpan.FromSeconds(3), api.RetryAfter);
            Assert.Equal("{}", api.Body);
            Assert.Equal("Toss API returned 429 (rate-limit-exceeded): slow down [requestId req-1]", api.Message);

            var inner = new HttpRequestException("refused");
            var token = new TossTokenException(null, null, null, "", inner);
            Assert.Null(token.StatusCode);
            Assert.True(token.IsRetryable);
            Assert.Same(inner, token.InnerException);
            var denied = new TossTokenException(HttpStatusCode.BadRequest, "invalid_client", "bad secret", "{}");
            Assert.False(denied.IsRetryable);
            Assert.Equal("invalid_client", denied.Error);
            Assert.Equal("bad secret", denied.ErrorDescription);
            Assert.Equal("{}", denied.Body);
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void Plat7_TheOwnedHttpClientRecyclesPooledConnections()
        {
            using var http = TossInvestClient.CreateHttpClient();

            var field = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var sockets = Assert.IsType<SocketsHttpHandler>(field.GetValue(http));
            Assert.Equal(TimeSpan.FromMinutes(15), sockets.PooledConnectionLifetime);
            Assert.Equal(Timeout.InfiniteTimeSpan, http.Timeout);
        }
#endif

        [Fact]
        public void Plat13_PackageTagsHaveNoSpacesAndTheDescriptionMentionsRealtime()
        {
            var project = XDocument.Load(Path.Combine(RepoRoot(), "src", "TossInvestSharp", "TossInvestSharp.csproj"));
            string Property(string name) => project.Descendants(name).Single().Value;

            var tags = Property("PackageTags").Split(';');
            Assert.All(tags, tag => Assert.Matches("^[A-Za-z]+$", tag));
            Assert.Contains("WebSocket", tags);
            Assert.Contains("WebSocket", Property("Description"));
        }

        private static string RepoRoot([CallerFilePath] string thisFile = "") =>
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", ".."));
    }
}
