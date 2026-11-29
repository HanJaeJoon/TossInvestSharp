using System.Net;
using System.Net.Http;
using TossInvestSharp.Tests.Fakes;

namespace TossInvestSharp.Tests.Http
{
    public class TokenManagerTests
    {
        private readonly FakeHttpHandler handler = new FakeHttpHandler();
        private readonly FakeTime time = new FakeTime();

        [Fact]
        public async Task Posts_the_client_credentials_form()
        {
            using var client = time.CreateClient(handler);

            Assert.Equal("tok", await client.Transport.Tokens.GetTokenAsync(CancellationToken.None));

            var request = Assert.Single(handler.TokenRequests);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://openapi.tossinvest.com/oauth2/token", request.Uri.AbsoluteUri);
            Assert.Equal("application/x-www-form-urlencoded", request.ContentType);
            Assert.Equal("grant_type=client_credentials&client_id=id&client_secret=secret", request.Body);
        }

        [Fact]
        public async Task Caches_the_token_until_60_seconds_before_expiry()
        {
            var issued = 0;
            handler.OnToken(() => FakeHttpHandler.Token("tok" + Interlocked.Increment(ref issued), expiresIn: 3600));
            using var client = time.CreateClient(handler);
            var tokens = client.Transport.Tokens;

            Assert.Equal("tok1", await tokens.GetTokenAsync(CancellationToken.None));
            time.Advance(TimeSpan.FromSeconds(3539));
            Assert.Equal("tok1", await tokens.GetTokenAsync(CancellationToken.None));
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal("tok2", await tokens.GetTokenAsync(CancellationToken.None));
        }

        [Fact]
        public async Task Concurrent_callers_share_one_issue_and_one_caller_can_stop_waiting()
        {
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            handler.OnToken(async (_, _) =>
            {
                await release.Task.ConfigureAwait(false);
                return FakeHttpHandler.Token("shared");
            });
            using var client = time.CreateClient(handler);
            var tokens = client.Transport.Tokens;
            using var cts = new CancellationTokenSource();

            var cancelled = tokens.GetTokenAsync(cts.Token);
            var first = tokens.GetTokenAsync(CancellationToken.None);
            var second = tokens.GetTokenAsync(CancellationToken.None);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            release.SetResult(true);

            Assert.Equal("shared", await first);
            Assert.Equal("shared", await second);
            Assert.Single(handler.TokenRequests);
        }

        [Fact]
        public async Task Invalidate_clears_only_the_stale_token()
        {
            var issued = 0;
            handler.OnToken(() => FakeHttpHandler.Token("tok" + Interlocked.Increment(ref issued)));
            using var client = time.CreateClient(handler);
            var tokens = client.Transport.Tokens;

            await tokens.GetTokenAsync(CancellationToken.None);
            tokens.Invalidate("some-older-token");
            Assert.Equal("tok1", await tokens.GetTokenAsync(CancellationToken.None));
            tokens.Invalidate("tok1");
            Assert.Equal("tok2", await tokens.GetTokenAsync(CancellationToken.None));
        }

        [Fact]
        public async Task A_failed_issue_is_rethrown_for_10_seconds_without_a_new_attempt()
        {
            handler.OnToken(() => FakeHttpHandler.Json(HttpStatusCode.Forbidden, "{\"error\":\"access_denied\"}"));
            using var client = time.CreateClient(handler);
            var tokens = client.Transport.Tokens;

            var first = await Assert.ThrowsAsync<TossTokenException>(() => tokens.GetTokenAsync(CancellationToken.None));
            time.Advance(TimeSpan.FromSeconds(9));
            var second = await Assert.ThrowsAsync<TossTokenException>(() => tokens.GetTokenAsync(CancellationToken.None));
            Assert.Same(first, second.InnerException);
            Assert.Single(handler.TokenRequests);

            time.Advance(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAsync<TossTokenException>(() => tokens.GetTokenAsync(CancellationToken.None));
            Assert.Equal(2, handler.TokenRequests.Count);
        }

        [Fact]
        public async Task Retries_429_and_5xx_with_backoff()
        {
            var calls = 0;
            handler.OnToken(() => Interlocked.Increment(ref calls) switch
            {
                1 => FakeHttpHandler.Json((HttpStatusCode)429, "{}"),
                2 => FakeHttpHandler.Json(HttpStatusCode.BadGateway, "bad gateway"),
                _ => FakeHttpHandler.Token("tok"),
            });
            using var client = time.CreateClient(handler);

            Assert.Equal("tok", await client.Transport.Tokens.GetTokenAsync(CancellationToken.None));

            Assert.Equal(3, handler.TokenRequests.Count);
            Assert.Equal(new[] { TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500) }, time.Delays);
        }

        [Fact]
        public async Task Network_errors_and_timeouts_have_no_status_and_are_retried()
        {
            var calls = 0;
            handler.OnToken((_, ct) => Interlocked.Increment(ref calls) == 1
                ? throw new HttpRequestException("connection refused")
                : FakeHttpHandler.Hang(ct));
            time.Expire = t => t == TimeSpan.FromSeconds(10);
            using var client = time.CreateClient(handler, o => o.MaxRetries = 1);

            var ex = await Assert.ThrowsAsync<TossTokenException>(() => client.Transport.Tokens.GetTokenAsync(CancellationToken.None));

            Assert.Null(ex.StatusCode);
            Assert.True(ex.IsRetryable);
            Assert.IsType<TimeoutException>(ex.InnerException);
            Assert.Equal(2, handler.TokenRequests.Count);
        }

        [Theory]
        [InlineData("{\"access_token\":\"leak\"}")]
        [InlineData("{\"access_token\":\"leak\",\"expires_in\":\"3600\"}")]
        [InlineData("{\"access_token\":\"leak\",\"expires_in\":null}")]
        public async Task A_malformed_success_is_not_retried_and_keeps_no_body(string body)
        {
            handler.OnToken(() => FakeHttpHandler.Json(HttpStatusCode.OK, body));
            using var client = time.CreateClient(handler);

            var ex = await Assert.ThrowsAsync<TossTokenException>(() => client.Transport.Tokens.GetTokenAsync(CancellationToken.None));

            Assert.Equal(HttpStatusCode.OK, ex.StatusCode);
            Assert.False(ex.IsRetryable);
            Assert.Equal("", ex.Body);
            Assert.DoesNotContain("leak", ex.Message);
            Assert.Single(handler.TokenRequests);
        }
    }
}
