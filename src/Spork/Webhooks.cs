#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Spork
{
    /// <summary>
    /// A signed Spork webhook (the <c>spork</c> format):
    /// <c>{"id": "...", "event": "job.succeeded", "timestamp": "...", "data": {...}}</c>.
    /// </summary>
    public sealed class WebhookEvent
    {
        /// <summary>Delivery ID (same as the <c>webhook-id</c> header). Use it to de-duplicate retries.</summary>
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        /// <summary>One of <see cref="WebhookEvents"/>: <c>job.succeeded</c> or <c>webhook.test</c>.</summary>
        [JsonPropertyName("event")]
        public string Event { get; set; } = "";

        /// <summary>ISO-8601 UTC time the delivery was signed.</summary>
        [JsonPropertyName("timestamp")]
        public string? Timestamp { get; set; }

        /// <summary>Event payload.</summary>
        [JsonPropertyName("data")]
        public WebhookEventData? Data { get; set; }

        /// <summary>
        /// Re-read <see cref="Data"/> as a typed model. For <c>job.succeeded</c> the payload is the tool's JSON
        /// response plus <c>tool</c>, so e.g. <c>evt.DataAs&lt;ScreenshotWebsiteResponse&gt;()</c> gives every
        /// tool-specific field.
        /// </summary>
        public T? DataAs<T>() where T : class
        {
            if (Data == null) return null;
            var raw = JsonSerializer.SerializeToUtf8Bytes(Data, SporkClient.Json);
            return JsonSerializer.Deserialize<T>(raw, SporkClient.Json);
        }
    }

    /// <summary>Event types sent in <see cref="WebhookEvent.Event"/>. New values may be added by the API.</summary>
    public static class WebhookEvents
    {
        /// <summary>A tool call that carried <c>webhook_url</c> finished successfully.</summary>
        public const string JobSucceeded = "job.succeeded";

        /// <summary>A ping sent by <see cref="SporkClient.TestWebhookAsync(string, string?, System.Threading.CancellationToken)"/>.</summary>
        public const string WebhookTest = "webhook.test";
    }

    /// <summary>
    /// Payload of a webhook event: for <c>job.succeeded</c>, the tool's JSON response plus <c>tool</c>;
    /// for <c>webhook.test</c>, <c>message</c> and <c>account_id</c>. Other fields are kept in <see cref="Extra"/>.
    /// </summary>
    public sealed class WebhookEventData
    {
        [JsonPropertyName("job_id")]
        public string? JobId { get; set; }

        /// <summary>Tool slug, one of <see cref="Tools"/>.</summary>
        [JsonPropertyName("tool")]
        public string? Tool { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        /// <summary>Signed 24-hour result URL, when the job stored a file.</summary>
        [JsonPropertyName("url")]
        public string? Url { get; set; }

        [JsonPropertyName("expires_at")]
        public string? ExpiresAt { get; set; }

        [JsonPropertyName("content_type")]
        public string? ContentType { get; set; }

        [JsonPropertyName("credits_used")]
        public long? CreditsUsed { get; set; }

        /// <summary>Spendable credits after the job.</summary>
        [JsonPropertyName("balance_remaining")]
        public long? BalanceRemaining { get; set; }

        [JsonPropertyName("latency_ms")]
        public double? LatencyMs { get; set; }

        /// <summary><c>webhook.test</c> only: the ping message.</summary>
        [JsonPropertyName("message")]
        public string? Message { get; set; }

        /// <summary><c>webhook.test</c> only: your account ID.</summary>
        [JsonPropertyName("account_id")]
        public string? AccountId { get; set; }

        /// <summary>Tool-specific and future fields.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    /// <summary>Thrown by <see cref="SporkWebhooks.ParseEvent(byte[], Func{string, string?}, string, long, long?)"/> on a bad signature.</summary>
    public sealed class SporkWebhookSignatureException : Exception
    {
        public SporkWebhookSignatureException() : base("Spork: invalid or expired Standard Webhooks signature.") { }
    }

    /// <summary>Verify <a href="https://www.standardwebhooks.com/">Standard Webhooks</a> signatures on Spork deliveries.</summary>
    public static class SporkWebhooks
    {
        public const string HeaderId = "webhook-id";
        public const string HeaderTimestamp = "webhook-timestamp";
        public const string HeaderSignature = "webhook-signature";

        private const int MaxIdLength = 256;
        private const int MaxSignatureHeaderLength = 4096;

        /// <summary>
        /// Verify a delivery. Pass the raw request body bytes, a header lookup
        /// (e.g. <c>name =&gt; Request.Headers[name]</c>) and your <c>whsec_...</c> secret.
        /// </summary>
        /// <param name="toleranceSeconds">Max clock skew; 0 means the default 300 seconds.</param>
        /// <param name="nowUnixSeconds">Override "now" (tests).</param>
        public static bool Verify(byte[] rawBody, Func<string, string?> getHeader, string webhookSecret, long toleranceSeconds = 300, long? nowUnixSeconds = null)
        {
            if (rawBody == null || getHeader == null) return false;
            return Verify(rawBody, getHeader(HeaderId), getHeader(HeaderTimestamp), getHeader(HeaderSignature), webhookSecret, toleranceSeconds, nowUnixSeconds);
        }

        /// <summary>Verify a delivery whose body you have as a string (it must be the exact bytes received, UTF-8).</summary>
        public static bool Verify(string rawBody, Func<string, string?> getHeader, string webhookSecret, long toleranceSeconds = 300, long? nowUnixSeconds = null)
            => rawBody != null && Verify(Encoding.UTF8.GetBytes(rawBody), getHeader, webhookSecret, toleranceSeconds, nowUnixSeconds);

        /// <summary>Verify a delivery from the three Standard Webhooks header values.</summary>
        public static bool Verify(byte[] rawBody, string? webhookId, string? webhookTimestamp, string? webhookSignature, string webhookSecret, long toleranceSeconds = 300, long? nowUnixSeconds = null)
        {
            if (rawBody == null || string.IsNullOrEmpty(webhookSecret) || toleranceSeconds < 0) return false;
            if (toleranceSeconds == 0) toleranceSeconds = 300;
            var id = (webhookId ?? "").Trim();
            var ts = (webhookTimestamp ?? "").Trim();
            var sig = (webhookSignature ?? "").Trim();
            if (!IsSafeId(id) || ts.Length == 0 || sig.Length == 0 || sig.Length > MaxSignatureHeaderLength) return false;
            foreach (var c in ts)
            {
                if (c < '0' || c > '9') return false;
            }
            if (!long.TryParse(ts, NumberStyles.None, CultureInfo.InvariantCulture, out var tsValue) || tsValue <= 0) return false;

            var now = nowUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var diff = now >= tsValue ? (ulong)(now - tsValue) : (ulong)(tsValue - now);
            if (diff > (ulong)toleranceSeconds) return false;

            var candidates = new List<byte[]>();
            foreach (var part in sig.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var comma = part.IndexOf(',');
                if (comma < 0 || part.Substring(0, comma) != "v1") continue;
                var decoded = DecodeBase64Strict(part.Substring(comma + 1));
                if (decoded != null && decoded.Length == 32)
                {
                    candidates.Add(decoded);
                    if (candidates.Count >= 5) break;
                }
            }
            if (candidates.Count == 0) return false;

            byte[] expected;
            using (var mac = new HMACSHA256(DecodeSecret(webhookSecret)))
            {
                var prefix = Encoding.UTF8.GetBytes(id + "." + ts + ".");
                mac.TransformBlock(prefix, 0, prefix.Length, null, 0);
                mac.TransformFinalBlock(rawBody, 0, rawBody.Length);
                expected = mac.Hash!;
            }
            var ok = false;
            foreach (var c in candidates) ok |= FixedTimeEquals(c, expected);
            return ok;
        }

        /// <summary>Verify then deserialize a delivery. Throws <see cref="SporkWebhookSignatureException"/> on a bad signature.</summary>
        public static WebhookEvent ParseEvent(byte[] rawBody, Func<string, string?> getHeader, string webhookSecret, long toleranceSeconds = 300, long? nowUnixSeconds = null)
        {
            if (!Verify(rawBody, getHeader, webhookSecret, toleranceSeconds, nowUnixSeconds)) throw new SporkWebhookSignatureException();
            var text = Encoding.UTF8.GetString(rawBody).Trim();
            if (text.Length == 0 || text[0] != '{') throw new FormatException("Spork: webhook payload must be a JSON object.");
            return JsonSerializer.Deserialize<WebhookEvent>(text, SporkClient.Json) ?? throw new FormatException("Spork: empty webhook payload.");
        }

        /// <summary>Verify then deserialize a delivery whose body you have as a string.</summary>
        public static WebhookEvent ParseEvent(string rawBody, Func<string, string?> getHeader, string webhookSecret, long toleranceSeconds = 300, long? nowUnixSeconds = null)
            => ParseEvent(Encoding.UTF8.GetBytes(rawBody ?? ""), getHeader, webhookSecret, toleranceSeconds, nowUnixSeconds);

        private static bool IsSafeId(string id)
        {
            if (id.Length == 0 || id.Length > MaxIdLength) return false;
            foreach (var c in id)
            {
                if (c <= 0x20 || c == 0x7f) return false;
            }
            return true;
        }

        private static byte[] DecodeSecret(string secret)
        {
            if (secret.StartsWith("whsec_", StringComparison.Ordinal))
            {
                var decoded = DecodeBase64Strict(secret.Substring(6));
                if (decoded != null) return decoded;
            }
            return Encoding.UTF8.GetBytes(secret);
        }

        private static byte[]? DecodeBase64Strict(string s)
        {
            if (s.Length == 0 || s.Length % 4 != 0) return null;
            foreach (var c in s)
            {
                var ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '+' || c == '/' || c == '=';
                if (!ok) return null;
            }
            try
            {
                var b = Convert.FromBase64String(s);
                return b.Length == 0 ? null : b;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            var diff = 0;
            for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
