using System.Net;
using System.Text.Json;

namespace TossInvestSharp.Internal
{
    /// <summary>
    /// OAuth 2.0 client-credentials token cache (ported from the source's <c>TokenManager</c>):
    /// <c>POST {base}/oauth2/token</c>, form-encoded. A client has exactly one valid token, since issuing a new one revokes
    /// the previous one, so everything that talks to the API with these credentials must share one instance.
    /// </summary>
    internal sealed class TokenManager
    {
        /// <summary>
        /// The cached token counts as expired this long before <c>expires_in</c>, to avoid 401s at the boundary; half of
        /// <c>expires_in</c> when that is shorter, so a short-lived token is still cached.
        /// </summary>
        internal static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(60);

        /// <summary>After an issue fails (retries included), the same failure is rethrown this long without a new attempt.</summary>
        internal static readonly TimeSpan FailureCooldown = TimeSpan.FromSeconds(10);

        private readonly object gate = new object();
        private readonly HttpClient http;
        private readonly Uri tokenUri;
        private readonly string clientId;
        private readonly string clientSecret;
        private readonly TimeSpan timeout;
        private readonly int maxRetries;
        private readonly TransportClock clock;
        private readonly CancellationToken disposed;

        private string? token;
        private TimeSpan expiresAt;
        private Task<string>? issuing;
        private TossTokenException? lastFailure;
        private TimeSpan lastFailureAt;

        internal TokenManager(
            HttpClient http, Uri baseAddress, string clientId, string clientSecret, TimeSpan timeout, int maxRetries,
            TransportClock clock, CancellationToken disposed)
        {
            this.http = http;
            tokenUri = new Uri(baseAddress.AbsoluteUri.TrimEnd('/') + "/oauth2/token");
            this.clientId = clientId;
            this.clientSecret = clientSecret;
            this.timeout = timeout;
            this.maxRetries = maxRetries;
            this.clock = clock;
            this.disposed = disposed;
        }

        /// <summary>
        /// Returns the cached token, or issues one. Concurrent callers share one in-flight issue; cancelling one caller
        /// stops only its wait. Throws <see cref="TossTokenException"/> when issuance fails.
        /// </summary>
        internal Task<string> GetTokenAsync(CancellationToken cancellationToken)
        {
            if (disposed.IsCancellationRequested)
                return Task.FromException<string>(TossTransport.Disposed());
            Task<string> task;
            lock (gate)
            {
                var now = clock.Now();
                if (token is not null && now < expiresAt)
                    return Task.FromResult(token);
                if (issuing is null)
                {
                    if (lastFailure is not null && now - lastFailureAt < FailureCooldown)
                        return Task.FromException<string>(new TossTokenException(lastFailure, FailureCooldown - (now - lastFailureAt)));
                    var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    issuing = source.Task;
                    // Observed here so a failure nobody awaits (every caller cancelled) is not an unobserved exception.
                    _ = source.Task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                    _ = Task.Run(() => IssueAsync(source));
                }
                task = issuing;
            }
            return Tasks.WaitAsync(task, cancellationToken);
        }

        /// <summary>
        /// Drops the cached token after it got a 401, so the next <see cref="GetTokenAsync"/> issues a new one. Does nothing
        /// when the cache already holds a different (newer) token.
        /// </summary>
        internal void Invalidate(string staleToken)
        {
            lock (gate)
            {
                if (token == staleToken)
                {
                    token = null;
                    expiresAt = TimeSpan.Zero;
                }
            }
        }

        private async Task IssueAsync(TaskCompletionSource<string> source)
        {
            try
            {
                var (accessToken, expiresIn) = await IssueWithRetryAsync().ConfigureAwait(false);
                lock (gate)
                {
                    token = accessToken;
                    expiresAt = clock.Now() + expiresIn - TimeSpan.FromTicks(Math.Min(ExpiryMargin.Ticks, expiresIn.Ticks / 2));
                    lastFailure = null;
                    issuing = null;
                }
                source.SetResult(accessToken);
            }
            catch (Exception ex)
            {
                if (disposed.IsCancellationRequested)
                {
                    lock (gate)
                        issuing = null;
                    source.SetException(TossTransport.Disposed());
                    return;
                }
                var failure = ex as TossTokenException ?? new TossTokenException(null, null, null, "", ex);
                lock (gate)
                {
                    lastFailure = failure;
                    lastFailureAt = clock.Now();
                    issuing = null;
                }
                source.SetException(failure);
            }
        }

        private async Task<(string Token, TimeSpan ExpiresIn)> IssueWithRetryAsync()
        {
            for (var retry = 1; ; retry++)
            {
                try
                {
                    return await IssueOnceAsync().ConfigureAwait(false);
                }
                catch (TossTokenException ex) when (ex.IsRetryable && retry <= maxRetries)
                {
                    var wait = Backoff.Compute(retry, clock.Jitter());
                    if (ex.RetryAfter is TimeSpan retryAfter)
                    {
                        if (retryAfter > TossTransport.MaxRetryAfter)
                            throw;
                        if (retryAfter > wait)
                            wait = retryAfter;
                    }
                    await clock.Delay(wait, disposed).ConfigureAwait(false);
                }
            }
        }

        private async Task<(string Token, TimeSpan ExpiresIn)> IssueOnceAsync()
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(disposed);
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenUri)
            {
                Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("grant_type", "client_credentials"),
                    new KeyValuePair<string, string>("client_id", clientId),
                    new KeyValuePair<string, string>("client_secret", clientSecret),
                }),
            };
            request.Headers.Accept.ParseAdd("application/json");

            HttpStatusCode status;
            string body;
            try
            {
                clock.ScheduleTimeout(attempt, timeout);
                using var response = await http.SendAsync(request, attempt.Token).ConfigureAwait(false);
                status = response.StatusCode;
                body = response.Content is null ? "" : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    ReadOAuthError(body, out var error, out var description);
                    throw new TossTokenException(status, error, description, body)
                    {
                        RetryAfter = (int)status == 429 ? response.Headers.RetryAfter?.Delta : null,
                    };
                }
            }
            catch (OperationCanceledException ex)
            {
                throw new TossTokenException(null, null, null, "", new TimeoutException($"Token request timed out after {timeout}.", ex));
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is IOException)
            {
                throw new TossTokenException(null, null, null, "", ex);
            }

            if (TryReadToken(body, out var accessToken, out var expiresIn))
                return (accessToken, expiresIn);
            // The body is not kept: a malformed success may still carry a token.
            throw new TossTokenException(status, null, "the token response has no access_token or expires_in", "");
        }

        private static bool TryReadToken(string body, out string accessToken, out TimeSpan expiresIn)
        {
            accessToken = "";
            expiresIn = TimeSpan.Zero;
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("access_token", out var tokenElement) || tokenElement.ValueKind != JsonValueKind.String
                    || !root.TryGetProperty("expires_in", out var expiresElement) || expiresElement.ValueKind != JsonValueKind.Number
                    || !expiresElement.TryGetInt64(out var seconds))
                    return false;
                accessToken = tokenElement.GetString()!;
                expiresIn = TimeSpan.FromSeconds(seconds);
                return accessToken.Length > 0;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static void ReadOAuthError(string body, out string? error, out string? description)
        {
            error = null;
            description = null;
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return;
                if (document.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
                    error = e.GetString();
                if (document.RootElement.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String)
                    description = d.GetString();
            }
            catch (JsonException)
            {
                // Not the OAuth2 shape (for example a gateway error page); Body keeps it.
            }
        }
    }
}
