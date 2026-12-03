using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TossInvestSharp.Internal
{
    /// <summary>
    /// Every API call goes through here (ported from the source's <c>TossHttpClient.request</c>): account resolution,
    /// per Rate Limits Group pacing, the bearer token, retry and <c>{ "result": ... }</c> envelope unwrapping.
    /// </summary>
    internal sealed class TossTransport
    {
        internal const string AccountHeader = "X-Tossinvest-Account";

        /// <summary>Pacer penalty and minimum wait after a 429 without <c>Retry-After</c>, as in the source.</summary>
        internal static readonly TimeSpan DefaultRateLimitPenalty = TimeSpan.FromSeconds(2);

        /// <summary>
        /// The longest <c>Retry-After</c> a call waits on. A longer one fails the call at once and penalizes the group for
        /// this long only, so one 429 (for example from an edge) cannot freeze a group for everyone.
        /// </summary>
        internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

        /// <summary>Requests per second for a group missing from <see cref="DefaultLimits"/> (the source's 250 ms).</summary>
        internal const int UnknownGroupLimit = 4;

        /// <summary>Requests per second per Rate Limits Group, from the docs table. <c>X-RateLimit-Limit</c> overrides them.</summary>
        internal static readonly IReadOnlyDictionary<string, int> DefaultLimits = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["AUTH"] = 5,
            ["ACCOUNT"] = 1,
            ["ASSET"] = 5,
            ["TRANSACTION"] = 5,
            ["STOCK"] = 5,
            ["STOCK_ALL"] = 1,
            ["STOCK_TRADING_TREND"] = 10,
            ["MARKET_INFO"] = 3,
            ["MARKET_DATA"] = 15,
            ["MARKET_DATA_CHART"] = 20,
            ["RANKING"] = 5,
            ["MARKET_INDICATOR_PRICE"] = 10,
            ["MARKET_INDICATOR"] = 10,
            ["MARKET_INDICATOR_CHART"] = 5,
            ["SECTOR"] = 5,
            ["SECTOR_RANKING"] = 5,
            ["ORDER"] = 10,
            ["ORDER_HISTORY"] = 5,
            ["ORDER_INFO"] = 6,
            ["CONDITIONAL_ORDER"] = 5,
            ["CONDITIONAL_ORDER_HISTORY"] = 10,
        };

        private readonly object gate = new object();
        private readonly Dictionary<string, RequestPacer> pacers = new Dictionary<string, RequestPacer>(StringComparer.Ordinal);
        private readonly HttpClient http;
        private readonly string baseAddress;
        private readonly string? accountNo;
        private readonly long? accountSeq;
        private readonly TimeSpan requestTimeout;
        private readonly int maxRetries;
        private readonly bool retryRateLimitedOrders;
        private readonly TransportClock clock;
        private readonly CancellationTokenSource disposeSource = new CancellationTokenSource();
        private Task<long>? accountLookup;

        internal TossTransport(TossInvestOptions options, HttpClient http, TransportClock clock)
        {
            this.http = http;
            this.clock = clock;
            baseAddress = options.BaseAddress.AbsoluteUri.TrimEnd('/');
            accountNo = options.AccountNo;
            accountSeq = options.AccountSeq;
            requestTimeout = options.RequestTimeout;
            maxRetries = options.MaxRetries;
            retryRateLimitedOrders = options.RetryRateLimitedOrders;
            Tokens = new TokenManager(http, options.BaseAddress, options.ClientId, options.ClientSecret, options.TokenTimeout, options.MaxRetries, clock, disposeSource.Token);
        }

        internal TokenManager Tokens { get; }

        /// <summary>The time source of this transport; the realtime client shares it.</summary>
        internal TransportClock Clock => clock;

        /// <summary>
        /// Marks the owning client disposed: later calls throw <see cref="ObjectDisposedException"/>, and calls in flight
        /// or waiting end with it instead of being retried. Idempotent.
        /// </summary>
        internal void Dispose() => disposeSource.Cancel();

        /// <summary>Throws <see cref="ObjectDisposedException"/> once the owning <see cref="TossInvestClient"/> was disposed.</summary>
        internal void ThrowIfDisposed()
        {
            if (disposeSource.IsCancellationRequested)
                throw Disposed();
        }

        internal static ObjectDisposedException Disposed() => new ObjectDisposedException(nameof(TossInvestClient));

        /// <summary>The pacer of a Rate Limits Group, created on first use.</summary>
        internal RequestPacer GetPacer(string rateLimitGroup)
        {
            lock (gate)
            {
                if (!pacers.TryGetValue(rateLimitGroup, out var pacer))
                {
                    var limit = DefaultLimits.TryGetValue(rateLimitGroup, out var known) ? known : UnknownGroupLimit;
                    pacer = new RequestPacer(TimeSpan.FromTicks(TimeSpan.TicksPerSecond / limit), clock);
                    pacers.Add(rateLimitGroup, pacer);
                }
                return pacer;
            }
        }

        internal async Task<T> SendAsync<T>(
            HttpMethod method, string path, string rateLimitGroup, IReadOnlyList<KeyValuePair<string, string>>? query,
            object? body, bool account, bool nonIdempotent, CancellationToken cancellationToken)
        {
            var (_, text) = await SendCoreAsync(method, path, rateLimitGroup, query, body, account, nonIdempotent, cancellationToken).ConfigureAwait(false);
            try
            {
                // No typed call has an optional payload, so a missing one is an error here, not a null for the caller.
                if (string.IsNullOrWhiteSpace(text))
                    throw new JsonException("The response body is empty.");
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("result", out var result))
                    throw new JsonException("The response has no \"result\" property.");
                if (result.ValueKind == JsonValueKind.Null)
                    throw new JsonException("The response \"result\" is null.");
                return result.Deserialize<T>(TossJson.Options) ?? throw new JsonException("The response \"result\" is null.");
            }
            catch (JsonException ex)
            {
                throw new TossInvestException(
                    $"Could not parse the response of {method} {path}; the server did process the request: {ex.Message}", ex);
            }
        }

        internal Task SendAsync(
            HttpMethod method, string path, string rateLimitGroup, IReadOnlyList<KeyValuePair<string, string>>? query,
            object? body, bool account, bool nonIdempotent, CancellationToken cancellationToken) =>
            SendCoreAsync(method, path, rateLimitGroup, query, body, account, nonIdempotent, cancellationToken);

        /// <summary>
        /// The accountSeq for the <c>X-Tossinvest-Account</c> header: <see cref="TossInvestOptions.AccountSeq"/>, or looked up
        /// once with <c>GET /api/v1/accounts</c> and cached. Concurrent callers share one lookup; a failed one is retried by
        /// the next caller.
        /// </summary>
        internal Task<long> ResolveAccountSeqAsync(CancellationToken cancellationToken)
        {
            if (disposeSource.IsCancellationRequested)
                return Task.FromException<long>(Disposed());
            if (accountSeq is long seq)
                return Task.FromResult(seq);
            Task<long> lookup;
            lock (gate)
            {
                if (accountLookup is null || accountLookup.IsFaulted || accountLookup.IsCanceled)
                    accountLookup = Task.Run(LookupAccountSeqAsync);
                lookup = accountLookup;
            }
            return Tasks.WaitAsync(lookup, cancellationToken);
        }

        private async Task<long> LookupAccountSeqAsync()
        {
            var accounts = await SendAsync<List<AccountEntry>>(
                HttpMethod.Get, "/api/v1/accounts", "ACCOUNT", null, null, account: false, nonIdempotent: false, CancellationToken.None).ConfigureAwait(false);
            if (accounts.Count == 0)
                throw new TossNotSentException("The account list of these credentials is empty.", isRetryable: false);
            var wanted = DigitsOnly(accountNo);
            AccountEntry? chosen;
            if (wanted.Length > 0)
                chosen = accounts.Find(a => DigitsOnly(a.AccountNo) == wanted);
            else
                chosen = accounts.Count == 1 ? accounts[0] : null;
            if (chosen is not null)
                return chosen.AccountSeq;
            throw new TossNotSentException(
                wanted.Length > 0
                    ? $"No account matches TossInvestOptions.AccountNo ({accounts.Count} accounts available)."
                    : $"The credentials have {accounts.Count} accounts: set TossInvestOptions.AccountNo or AccountSeq.",
                isRetryable: false);
        }

        private static string DigitsOnly(string? text)
        {
            var digits = new StringBuilder();
            foreach (var c in text ?? "")
            {
                if (c >= '0' && c <= '9')
                    digits.Append(c);
            }
            return digits.ToString();
        }

        private async Task<(HttpStatusCode Status, string Body)> SendCoreAsync(
            HttpMethod method, string path, string rateLimitGroup, IReadOnlyList<KeyValuePair<string, string>>? query,
            object? body, bool account, bool nonIdempotent, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposeSource.Token);
            try
            {
                return await SendWithRetryAsync(method, path, rateLimitGroup, query, body, account, nonIdempotent, linked.Token).ConfigureAwait(false);
            }
            catch (Exception) when (disposeSource.IsCancellationRequested)
            {
                // Whatever the disposal interrupted (a wait, the token, the attempt, a disposed HttpClient) is not retried.
                throw Disposed();
            }
        }

        private async Task<(HttpStatusCode Status, string Body)> SendWithRetryAsync(
            HttpMethod method, string path, string rateLimitGroup, IReadOnlyList<KeyValuePair<string, string>>? query,
            object? body, bool account, bool nonIdempotent, CancellationToken cancellationToken)
        {
            // Resolved before the retry loop; a failure here means the request itself was never sent.
            string? accountHeader = null;
            if (account)
            {
                try
                {
                    accountHeader = (await ResolveAccountSeqAsync(cancellationToken).ConfigureAwait(false)).ToString(CultureInfo.InvariantCulture);
                }
                catch (Exception ex) when (!(ex is TossTokenException) && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    // A configuration error stays one; a transport failure of the lookup is worth retrying.
                    var retryable = !(ex is TossNotSentException notSent && !notSent.IsRetryable);
                    throw new TossNotSentException($"Account lookup failed, so {method} {path} was not sent.", retryable, ex);
                }
            }

            var uri = BuildUri(path, query);
            var payload = body is null ? null : JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), TossJson.Options);
            var pacer = GetPacer(rateLimitGroup);
            var authRetried = false;

            for (var retry = 1; ; retry++)
            {
                await pacer.AcquireAsync(cancellationToken).ConfigureAwait(false);
                var token = await Tokens.GetTokenAsync(cancellationToken).ConfigureAwait(false);
                Exception failure;
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    using var request = new HttpRequestMessage(method, uri);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    request.Headers.Accept.ParseAdd("application/json");
                    if (accountHeader is not null)
                        request.Headers.TryAddWithoutValidation(AccountHeader, accountHeader);
                    if (payload is not null)
                    {
                        request.Content = new ByteArrayContent(payload);
                        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    }
                    clock.ScheduleTimeout(attempt, requestTimeout);
                    using var response = await http.SendAsync(request, attempt.Token).ConfigureAwait(false);
                    UpdateLimit(pacer, response);
                    var text = response.Content is null ? "" : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                        return (response.StatusCode, text);
                    failure = CreateApiException(response, text);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException ex)
                {
                    failure = new TimeoutException($"{method} {path} timed out after {requestTimeout}.", ex);
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is IOException)
                {
                    failure = ex;
                }

                var wait = Backoff.Compute(retry, clock.Jitter());
                bool retryable;
                if (failure is TossApiException api)
                {
                    switch ((int)api.StatusCode)
                    {
                        case 401:
                            // Re-issuing revokes the token of any other holder of these credentials, so only once per call.
                            retryable = !authRetried && api.Code != "edge-blocked" && api.Code != "login-user-not-found";
                            if (retryable && retry <= maxRetries)
                            {
                                authRetried = true;
                                Tokens.Invalidate(token);
                            }
                            break;
                        case 429:
                            // The limit is per client and group, so every waiter of the group backs off, even when this call
                            // gives up. Rejected before processing, so retrying is safe for orders too; RetryRateLimitedOrders lets the caller own it.
                            var penalty = api.RetryAfter ?? DefaultRateLimitPenalty;
                            if (penalty > MaxRetryAfter)
                            {
                                pacer.Penalize(MaxRetryAfter);
                                retryable = false;
                                break;
                            }
                            pacer.Penalize(penalty);
                            if (penalty > wait)
                                wait = penalty;
                            retryable = !nonIdempotent || retryRateLimitedOrders;
                            break;
                        default:
                            retryable = (int)api.StatusCode >= 500 && !nonIdempotent;
                            break;
                    }
                }
                else
                {
                    // Network errors and timeouts: an order may have been accepted with only the response lost.
                    retryable = !nonIdempotent;
                }

                if (!retryable || retry > maxRetries)
                    ExceptionDispatchInfo.Capture(failure).Throw();
                await clock.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }

        private Uri BuildUri(string path, IReadOnlyList<KeyValuePair<string, string>>? query)
        {
            var url = new StringBuilder(baseAddress).Append(path);
            if (query is not null)
            {
                var separator = '?';
                foreach (var pair in query)
                {
                    url.Append(separator).Append(Uri.EscapeDataString(pair.Key)).Append('=').Append(Uri.EscapeDataString(pair.Value));
                    separator = '&';
                }
            }
            return new Uri(url.ToString());
        }

        private static void UpdateLimit(RequestPacer pacer, HttpResponseMessage response)
        {
            // The docs say limits change without notice; the header carries the current one.
            if (response.Headers.TryGetValues("X-RateLimit-Limit", out var values)
                && int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
                && limit >= 1)
                pacer.SetRequestsPerSecond(limit);
        }

        private static TossApiException CreateApiException(HttpResponseMessage response, string body)
        {
            string? code = null, requestId = null, message = null;
            JsonElement? data = null;
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("error", out var error)
                    && error.ValueKind == JsonValueKind.Object)
                {
                    code = StringProperty(error, "code");
                    requestId = StringProperty(error, "requestId");
                    message = StringProperty(error, "message");
                    if (error.TryGetProperty("data", out var d) && d.ValueKind != JsonValueKind.Null)
                        data = d.Clone();
                }
            }
            catch (JsonException)
            {
                // Not the error envelope (for example a gateway page); Body keeps it.
            }
            if (requestId is null && response.Headers.TryGetValues("X-Request-Id", out var ids))
                requestId = ids.FirstOrDefault();
            return new TossApiException(response.StatusCode, code, requestId, message, data, response.Headers.RetryAfter?.Delta, body);
        }

        private static string? StringProperty(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private sealed class AccountEntry
        {
            [JsonPropertyName("accountNo")]
            public string? AccountNo { get; set; }

            [JsonPropertyName("accountSeq")]
            public long AccountSeq { get; set; }

            [JsonPropertyName("accountType")]
            public string? AccountType { get; set; }
        }
    }
}
