using System.Net;
using System.Text.Json;

namespace TossInvestSharp
{
    /// <summary>
    /// Base of every exception this library throws on purpose. Thrown directly when a success response cannot be parsed:
    /// the server already processed that request, so it is never retried.
    /// </summary>
    public class TossInvestException : Exception
    {
        /// <summary>Creates the exception.</summary>
        public TossInvestException(string message) : base(message) { }

        /// <summary>Creates the exception with the exception that caused it.</summary>
        public TossInvestException(string message, Exception? innerException) : base(message, innerException) { }
    }

    /// <summary>The API answered with an error status.</summary>
    public sealed class TossApiException : TossInvestException
    {
        /// <summary>Creates the exception, for example to test error handling without a server.</summary>
        /// <param name="statusCode">The HTTP status of the response.</param>
        /// <param name="code">The error code of the error envelope, for example <c>invalid-token</c>.</param>
        /// <param name="requestId">The request id of the error envelope, or of the <c>X-Request-Id</c> header.</param>
        /// <param name="apiMessage">The message of the error envelope.</param>
        /// <param name="data">The hint object of the error envelope, when present.</param>
        /// <param name="retryAfter">The <c>Retry-After</c> header, when present.</param>
        /// <param name="body">The raw response body.</param>
        public TossApiException(
            HttpStatusCode statusCode, string? code, string? requestId, string? apiMessage, JsonElement? data,
            TimeSpan? retryAfter, string body)
            : base(FormatMessage(statusCode, code, requestId, apiMessage))
        {
            StatusCode = statusCode;
            Code = code;
            RequestId = requestId;
            ApiMessage = apiMessage;
            ErrorData = data;
            RetryAfter = retryAfter;
            Body = body;
        }

        /// <summary>The HTTP status of the response.</summary>
        public HttpStatusCode StatusCode { get; }

        /// <summary>The error code of the error envelope, for example <c>invalid-token</c>.</summary>
        public string? Code { get; }

        /// <summary>The request id of the error envelope, or of the <c>X-Request-Id</c> header.</summary>
        public string? RequestId { get; }

        /// <summary>The message of the error envelope, as the server wrote it.</summary>
        public string? ApiMessage { get; }

        /// <summary>The hint object of the error envelope, when present.</summary>
        public JsonElement? ErrorData { get; }

        /// <summary>The <c>Retry-After</c> header, when present.</summary>
        public TimeSpan? RetryAfter { get; }

        /// <summary>The raw response body.</summary>
        public string Body { get; }

        private static string FormatMessage(HttpStatusCode status, string? code, string? requestId, string? apiMessage)
        {
            var text = $"Toss API returned {(int)status} ({code ?? "no error code"})";
            if (!string.IsNullOrEmpty(apiMessage))
                text += ": " + apiMessage;
            if (!string.IsNullOrEmpty(requestId))
                text += $" [requestId {requestId}]";
            return text;
        }
    }

    /// <summary>The request never left the client, so the server did not process it (an order was definitely not placed).</summary>
    public class TossNotSentException : TossInvestException
    {
        /// <summary>Creates the exception.</summary>
        public TossNotSentException(string message, bool isRetryable, Exception? innerException = null)
            : base(message, innerException)
        {
            IsRetryable = isRetryable;
        }

        /// <summary>True when sending the same request later may succeed (a transient failure).</summary>
        public bool IsRetryable { get; }
    }

    /// <summary>Access token issuance failed (after the token retries), so the request was not sent.</summary>
    public sealed class TossTokenException : TossNotSentException
    {
        /// <summary>Creates the exception, for example to test error handling without a server.</summary>
        /// <param name="statusCode">The HTTP status of the token response, or null when no HTTP response was received.</param>
        /// <param name="error">The OAuth2 <c>error</c> field.</param>
        /// <param name="errorDescription">The OAuth2 <c>error_description</c> field.</param>
        /// <param name="body">The raw response body (empty when there was no response).</param>
        /// <param name="innerException">The exception that caused the failure, for example a network error.</param>
        public TossTokenException(HttpStatusCode? statusCode, string? error, string? errorDescription, string body, Exception? innerException = null)
            : base(FormatMessage(statusCode, error, errorDescription, innerException), IsRetryableStatus(statusCode), innerException)
        {
            StatusCode = statusCode;
            Error = error;
            ErrorDescription = errorDescription;
            Body = body;
        }

        /// <summary>A failure rethrown during the failure cooldown: same details, the cached failure as the inner exception.</summary>
        internal TossTokenException(TossTokenException cached, TimeSpan remaining)
            : base(
                $"{cached.Message} (token issuance is paused for {Math.Ceiling(remaining.TotalSeconds):0} s after this failure; this call sent no request)",
                cached.IsRetryable,
                cached)
        {
            StatusCode = cached.StatusCode;
            Error = cached.Error;
            ErrorDescription = cached.ErrorDescription;
            Body = cached.Body;
        }

        /// <summary>The HTTP status of the token response, or null when no HTTP response was received.</summary>
        public HttpStatusCode? StatusCode { get; }

        /// <summary>The OAuth2 <c>error</c> field, for example <c>access_denied</c>.</summary>
        public string? Error { get; }

        /// <summary>The OAuth2 <c>error_description</c> field.</summary>
        public string? ErrorDescription { get; }

        /// <summary>The raw response body (empty when there was no response).</summary>
        public string Body { get; }

        /// <summary>The <c>Retry-After</c> of a 429, honored by the token retry loop.</summary>
        internal TimeSpan? RetryAfter { get; init; }

        internal static bool IsRetryableStatus(HttpStatusCode? status) => status is null || (int)status == 429 || (int)status >= 500;

        private static string FormatMessage(HttpStatusCode? status, string? error, string? description, Exception? inner)
        {
            if (status is null)
                return "Token issuance failed: no HTTP response" + (inner is null ? "." : $" ({inner.GetType().Name}: {inner.Message}).");
            var text = $"Token issuance failed with status {(int)status}";
            if (error is not null)
                text += ": " + error;
            if (!string.IsNullOrEmpty(description))
                text += " - " + description;
            return text;
        }
    }
}
