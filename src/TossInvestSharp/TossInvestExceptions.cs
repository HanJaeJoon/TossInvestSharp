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
        internal TossApiException(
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
        internal TossTokenException(int statusCode, string? error, string? errorDescription, string body, Exception? innerException = null)
            : base(FormatMessage(statusCode, error, errorDescription, innerException), IsRetryableStatus(statusCode), innerException)
        {
            StatusCode = statusCode;
            Error = error;
            ErrorDescription = errorDescription;
            Body = body;
        }

        /// <summary>The HTTP status of the token response, or 0 when no HTTP response was received.</summary>
        public int StatusCode { get; }

        /// <summary>The OAuth2 <c>error</c> field, for example <c>access_denied</c>.</summary>
        public string? Error { get; }

        /// <summary>The OAuth2 <c>error_description</c> field.</summary>
        public string? ErrorDescription { get; }

        /// <summary>The raw response body (empty when there was no response).</summary>
        public string Body { get; }

        internal static bool IsRetryableStatus(int status) => status == 0 || status == 429 || status >= 500;

        private static string FormatMessage(int status, string? error, string? description, Exception? inner)
        {
            if (status == 0)
                return "Token issuance failed: no HTTP response" + (inner is null ? "." : $" ({inner.GetType().Name}: {inner.Message}).");
            var text = $"Token issuance failed with status {status}";
            if (error is not null)
                text += ": " + error;
            if (!string.IsNullOrEmpty(description))
                text += " - " + description;
            return text;
        }
    }
}
