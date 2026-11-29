using System.Net;
using System.Net.Http;
using System.Text;

namespace TossInvestSharp.Tests.Fakes
{
    /// <summary>A request as the fake handler saw it, with the body read out.</summary>
    internal sealed class RecordedRequest
    {
        public RecordedRequest(HttpRequestMessage message, string? body)
        {
            Method = message.Method;
            Uri = message.RequestUri!;
            Body = body;
            Headers = message.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            ContentType = message.Content?.Headers.ContentType?.ToString();
        }

        public HttpMethod Method { get; }

        public Uri Uri { get; }

        public string Path => Uri.AbsolutePath;

        public string? Body { get; }

        public string? ContentType { get; }

        public IReadOnlyDictionary<string, string> Headers { get; }

        public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

        public string? Authorization => Header("Authorization");
    }

    /// <summary>
    /// Fake <see cref="HttpMessageHandler"/>: records every request and answers with the first matching route.
    /// By default <c>POST /oauth2/token</c> answers a token (<c>tok</c>, 3600 s), so a test only routes what it cares about.
    /// Unrouted requests get 404.
    /// </summary>
    internal sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly object gate = new object();
        private readonly List<(Func<RecordedRequest, bool> Match, Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> Respond)> routes =
            new List<(Func<RecordedRequest, bool>, Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>>)>();
        private readonly List<RecordedRequest> requests = new List<RecordedRequest>();
        private Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> tokenRoute;

        public FakeHttpHandler()
        {
            tokenRoute = (_, _) => Task.FromResult(Token("tok"));
        }

        public IReadOnlyList<RecordedRequest> Requests
        {
            get { lock (gate) return requests.ToList(); }
        }

        public IReadOnlyList<RecordedRequest> To(string path) => Requests.Where(r => r.Path == path).ToList();

        public IReadOnlyList<RecordedRequest> TokenRequests => To("/oauth2/token");

        /// <summary>Replaces the token endpoint's answer.</summary>
        public FakeHttpHandler OnToken(Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> respond)
        {
            tokenRoute = respond;
            return this;
        }

        public FakeHttpHandler OnToken(Func<HttpResponseMessage> respond) => OnToken((_, _) => Task.FromResult(respond()));

        /// <summary>Answers every request to <paramref name="path"/> (any method).</summary>
        public FakeHttpHandler On(string path, Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> respond)
        {
            lock (gate)
                routes.Add((r => r.Path == path, respond));
            return this;
        }

        public FakeHttpHandler On(string path, Func<RecordedRequest, HttpResponseMessage> respond) =>
            On(path, (r, _) => Task.FromResult(respond(r)));

        public FakeHttpHandler On(string path, Func<HttpResponseMessage> respond) => On(path, (_, _) => Task.FromResult(respond()));

        /// <summary>Answers requests to <paramref name="path"/> with the queued responses in order; the last one repeats.</summary>
        public FakeHttpHandler OnSequence(string path, params Func<HttpResponseMessage>[] responses)
        {
            var next = 0;
            return On(path, () => responses[Math.Min(Interlocked.Increment(ref next) - 1, responses.Length - 1)]());
        }

        /// <summary>Answers <paramref name="path"/> with <c>{"result": resultJson}</c>.</summary>
        public FakeHttpHandler OnResult(string path, string resultJson) => On(path, () => Result(resultJson));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            var recorded = new RecordedRequest(request, body);
            Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>>? respond;
            lock (gate)
            {
                requests.Add(recorded);
                respond = recorded.Path == "/oauth2/token"
                    ? tokenRoute
                    : routes.Where(r => r.Match(recorded)).Select(r => r.Respond).FirstOrDefault();
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (respond is null)
                return Json(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"edge-blocked\"}}");
            var response = await respond(recorded, cancellationToken).ConfigureAwait(false);
            response.RequestMessage = request;
            return response;
        }

        public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        public static HttpResponseMessage Result(string resultJson) => Json(HttpStatusCode.OK, "{\"result\":" + resultJson + "}");

        public static HttpResponseMessage Token(string accessToken, long expiresIn = 3600) =>
            Json(HttpStatusCode.OK, $"{{\"access_token\":\"{accessToken}\",\"token_type\":\"Bearer\",\"expires_in\":{expiresIn}}}");

        public static HttpResponseMessage Error(HttpStatusCode status, string code, string? requestId = null, string message = "") =>
            Json(status, $"{{\"error\":{{\"requestId\":{(requestId is null ? "null" : "\"" + requestId + "\"")},\"code\":\"{code}\",\"message\":\"{message}\"}}}}");

        /// <summary>A response that never comes: waits until the request is cancelled (a timeout or the caller).</summary>
        public static async Task<HttpResponseMessage> Hang(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("unreachable");
        }
    }
}
