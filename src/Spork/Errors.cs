#nullable enable
using System;
using System.Text.Json;

namespace Spork
{
    /// <summary>A non-2xx HTTP response from the Spork API.</summary>
    public sealed class SporkApiException : Exception
    {
        public SporkApiException(int status, string code, string message, string? requestId = null,
            int? retryAfterSeconds = null, JsonElement? details = null, string? rawBody = null)
            : base($"spork api error [{status} {code}]: {message}")
        {
            Status = status;
            Code = code;
            ApiMessage = message;
            RequestId = requestId;
            RetryAfterSeconds = retryAfterSeconds;
            Details = details;
            RawBody = rawBody;
        }

        /// <summary>HTTP status code.</summary>
        public int Status { get; }

        /// <summary>Machine-readable error code, e.g. <c>insufficient_credits</c>.</summary>
        public string Code { get; }

        /// <summary>Human-readable message from the API.</summary>
        public string ApiMessage { get; }

        /// <summary>Value of the <c>X-Request-Id</c> response header; quote it to support.</summary>
        public string? RequestId { get; }

        /// <summary>Seconds from the <c>Retry-After</c> header, when present.</summary>
        public int? RetryAfterSeconds { get; }

        /// <summary>The parsed JSON error body, when the body was JSON.</summary>
        public JsonElement? Details { get; }

        /// <summary>The raw response body (first 2,000 characters).</summary>
        public string? RawBody { get; }

        /// <summary>True for transient failures (429 or 5xx) that are safe to retry with backoff.</summary>
        public bool IsRetryable => Status == 429 || Status == 500 || Status == 502 || Status == 503 || Status == 504;

        /// <summary>True when rate or concurrency limits were hit (HTTP 429).</summary>
        public bool IsRateLimited => Status == 429;

        /// <summary>True when the workspace ran out of credits (HTTP 402).</summary>
        public bool IsInsufficientCredits => Status == 402;
    }

    /// <summary>Raw bytes returned by the <c>*BinaryAsync</c> methods and <see cref="SporkClient.DownloadJobAsync"/>.</summary>
    public sealed class BinaryResult
    {
        public byte[] Data { get; set; } = Array.Empty<byte>();
        public string ContentType { get; set; } = "application/octet-stream";
        public string? JobId { get; set; }
        public int CreditsCharged { get; set; }
        public string? ResultUrl { get; set; }
    }

    /// <summary>Raw text, SRT or VTT returned by the <c>TranscribeRawAsync</c> methods.</summary>
    public sealed class RawTextResult
    {
        public string Text { get; set; } = "";
        public string ContentType { get; set; } = "text/plain; charset=utf-8";
        public string? JobId { get; set; }
        public int CreditsCharged { get; set; }
    }
}
