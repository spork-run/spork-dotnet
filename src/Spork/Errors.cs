#nullable enable
using System;
using System.Text.Json;

namespace Spork
{
    /// <summary>A non-2xx HTTP response from the Spork API.</summary>
    public sealed class SporkApiException : Exception
    {
        public SporkApiException(int status, string code, string message, string? requestId = null,
            int? retryAfterSeconds = null, JsonElement? details = null, string? rawBody = null, ErrorResponse? error = null)
            : base($"spork api error [{status} {code}]: {message}")
        {
            Status = status;
            Code = code;
            ApiMessage = message;
            RequestId = requestId;
            RetryAfterSeconds = retryAfterSeconds;
            Details = details;
            RawBody = rawBody;
            Error = error;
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

        /// <summary>
        /// The typed error body, when the API returned one: refunds (<c>CreditsRefunded</c>), the failed <c>JobId</c>,
        /// <c>RequiredCredits</c> on 402, spend-cap and concurrency details.
        /// </summary>
        public ErrorResponse? Error { get; }

        /// <summary>Job created before the failure, if any (from the error body).</summary>
        public string? JobId => Error?.JobId;

        /// <summary>True for transient failures (429 or 5xx) that are safe to retry with backoff.</summary>
        public bool IsRetryable => Status == 429 || Status == 500 || Status == 502 || Status == 503 || Status == 504;

        /// <summary>True when rate or concurrency limits were hit (HTTP 429).</summary>
        public bool IsRateLimited => Status == 429;

        /// <summary>True when the workspace ran out of credits (HTTP 402).</summary>
        public bool IsInsufficientCredits => Status == 402;

        /// <summary>True when an API key's per-call or daily spend cap blocked the call (<c>spend_cap_exceeded</c>).</summary>
        public bool IsSpendCapExceeded => Code == "spend_cap_exceeded";
    }

    /// <summary>Raw bytes returned by the <c>*BinaryAsync</c> methods and <see cref="SporkClient.DownloadJobAsync"/>.</summary>
    public sealed class BinaryResult
    {
        public byte[] Data { get; set; } = Array.Empty<byte>();
        public string ContentType { get; set; } = "application/octet-stream";
        public string? JobId { get; set; }
        public int CreditsCharged { get; set; }
        public string? ResultUrl { get; set; }

        /// <summary>Spendable credits left after this call (<c>X-Credits-Remaining</c>), when the API sent it.</summary>
        public long? CreditsRemaining { get; set; }

        /// <summary>True when the API replayed a previous result for the same <c>Idempotency-Key</c> (no new charge).</summary>
        public bool IdempotentReplay { get; set; }

        /// <summary>True when the page was still loading at the wait limit (<c>X-Partial-Load</c>).</summary>
        public bool PartialLoad { get; set; }
    }

    /// <summary>Raw text, SRT or VTT returned by the <c>TranscribeRawAsync</c> methods.</summary>
    public sealed class RawTextResult
    {
        public string Text { get; set; } = "";
        public string ContentType { get; set; } = "text/plain; charset=utf-8";
        public string? JobId { get; set; }
        public int CreditsCharged { get; set; }

        /// <summary>Spendable credits left after this call (<c>X-Credits-Remaining</c>), when the API sent it.</summary>
        public long? CreditsRemaining { get; set; }

        /// <summary>True when the API replayed a previous result for the same <c>Idempotency-Key</c> (no new charge).</summary>
        public bool IdempotentReplay { get; set; }
    }
}
