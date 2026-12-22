#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Spork
{
    /// <summary>Options for <see cref="SporkClient"/>.</summary>
    public sealed class SporkClientOptions
    {
        /// <summary>API key (<c>spork_live_...</c>). Falls back to the <c>SPORK_API_KEY</c> environment variable.</summary>
        public string? ApiKey { get; set; }

        /// <summary>API base URL. Defaults to <see cref="SporkApi.DefaultBaseUrl"/>.</summary>
        public string BaseUrl { get; set; } = SporkApi.DefaultBaseUrl;

        /// <summary>Per-request timeout for the SDK-owned <see cref="System.Net.Http.HttpClient"/>. Default 60 seconds.</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

        /// <summary>Retries for GETs and idempotent tool calls on 429/502/503/504 and network errors (0-5, default 2).</summary>
        public int MaxRetries { get; set; } = 2;

        /// <summary>Generate an <c>Idempotency-Key</c> for every tool call so they can be retried safely. Default false.</summary>
        public bool AutoIdempotencyKey { get; set; }

        /// <summary>
        /// Bring your own <see cref="System.Net.Http.HttpClient"/> (e.g. from <c>IHttpClientFactory</c>).
        /// You own its lifetime, timeout and redirect policy. The SDK never changes its default headers.
        /// </summary>
        public HttpClient? HttpClient { get; set; }

        /// <summary>Custom handler (proxy, tracing) for the SDK-owned client. Ignored when <see cref="HttpClient"/> is set.</summary>
        public HttpMessageHandler? HttpMessageHandler { get; set; }
    }

    /// <summary>Per-call options.</summary>
    public sealed class RequestOptions
    {
        /// <summary>Reuse the same key when retrying a paid call to avoid being charged twice (8-128 chars).</summary>
        public string? IdempotencyKey { get; set; }
    }

    /// <summary>Filters for <see cref="SporkClient.ListJobsAsync"/>.</summary>
    public sealed class ListJobsParams
    {
        /// <summary>Page size, 1-50 (default 25).</summary>
        public int? Limit { get; set; }
        /// <summary>One of <see cref="Tools"/>.</summary>
        public string? Tool { get; set; }
        /// <summary>One of <see cref="JobStatuses"/>.</summary>
        public string? Status { get; set; }
        /// <summary>Cursor from the previous page's <c>next_cursor</c>.</summary>
        public string? Cursor { get; set; }
    }

    /// <summary>
    /// Client for the Spork API. Thread-safe; create one and reuse it.
    /// </summary>
    public sealed class SporkClient : IDisposable
    {
        /// <summary>SDK version sent in the User-Agent header.</summary>
        public const string SdkVersion = "0.4.0";
        private const string SdkHeader = "spork-dotnet/" + SdkVersion;

        private static readonly HashSet<string> IdempotentToolPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            Endpoints.BgRemove, Endpoints.Image, Endpoints.Pdf, Endpoints.Screenshot,
            Endpoints.Markdown, Endpoints.Extract, Endpoints.Transcribe, Endpoints.ImageGenerate,
        };

        internal static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = false,
        };

        private readonly string _apiKey;
        private readonly string _baseUrl;
        private readonly HttpClient _http;
        private readonly bool _ownsHttp;
        private readonly int _maxRetries;
        private readonly bool _autoIdempotencyKey;

        /// <summary>Create a client with an API key (or <c>null</c> to read <c>SPORK_API_KEY</c>).</summary>
        public SporkClient(string? apiKey = null) : this(new SporkClientOptions { ApiKey = apiKey }) { }

        /// <summary>Create a client from options.</summary>
        public SporkClient(SporkClientOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            var key = (options.ApiKey ?? "").Trim(' ', '\t');
            if (key.Length == 0) key = (Environment.GetEnvironmentVariable("SPORK_API_KEY") ?? "").Trim();
            if (key.Length == 0) throw new ArgumentException("Spork: apiKey must be non-empty (or set SPORK_API_KEY).", nameof(options));
            if (HasControlChars(key)) throw new ArgumentException("Spork: apiKey must not contain control characters.", nameof(options));
            _apiKey = key;

            var baseUrl = (options.BaseUrl ?? SporkApi.DefaultBaseUrl).Trim(' ', '\t').TrimEnd('/');
            if (HasControlChars(baseUrl)
                || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed)
                || (parsed.Scheme != "https" && parsed.Scheme != "http"))
            {
                throw new ArgumentException("Spork: baseUrl must be a valid https:// or http:// URL.", nameof(options));
            }
            _baseUrl = baseUrl;
            _maxRetries = Math.Max(0, Math.Min(5, options.MaxRetries));
            _autoIdempotencyKey = options.AutoIdempotencyKey;

            if (options.HttpClient != null)
            {
                _http = options.HttpClient;
                _ownsHttp = false;
            }
            else
            {
                var handler = options.HttpMessageHandler ?? new HttpClientHandler { AllowAutoRedirect = false };
                _http = new HttpClient(handler, disposeHandler: options.HttpMessageHandler == null) { Timeout = options.Timeout };
                _ownsHttp = true;
            }
        }

        /// <summary>Returns a fresh random UUID v4 for use as an <c>Idempotency-Key</c>.</summary>
        public static string NewIdempotencyKey()
        {
            var b = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            b[6] = (byte)((b[6] & 0x0f) | 0x40);
            b[8] = (byte)((b[8] & 0x3f) | 0x80);
            var hex = BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
            return $"{hex.Substring(0, 8)}-{hex.Substring(8, 4)}-{hex.Substring(12, 4)}-{hex.Substring(16, 4)}-{hex.Substring(20)}";
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_ownsHttp) _http.Dispose();
        }

        // ---------------------------------------------------------------- account & jobs (0 credits)

        /// <summary>Spendable credits, tier, expiry and spend caps. Free.</summary>
        public Task<GetBalanceResponse> GetBalanceAsync(CancellationToken cancellationToken = default)
            => SendJsonAsync<GetBalanceResponse>(HttpMethod.Get, Endpoints.Balance, null, null, null, cancellationToken);

        /// <summary>Preview the cost of one call or a multi-tool workload. Free.</summary>
        public Task<EstimateCostResponse> EstimateCostAsync(EstimateCostRequest request, CancellationToken cancellationToken = default)
            => SendJsonAsync<EstimateCostResponse>(HttpMethod.Post, Endpoints.Estimate, Require(request), null, null, cancellationToken);

        /// <summary>List recent jobs, newest first.</summary>
        public Task<ListJobsResponse> ListJobsAsync(ListJobsParams? parameters = null, CancellationToken cancellationToken = default)
        {
            var limit = Math.Min(50, parameters?.Limit is int l && l > 0 ? l : 25);
            var q = new StringBuilder("?limit=").Append(limit.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(parameters?.Tool)) q.Append("&tool=").Append(Uri.EscapeDataString(parameters!.Tool!));
            if (!string.IsNullOrEmpty(parameters?.Status)) q.Append("&status=").Append(Uri.EscapeDataString(parameters!.Status!));
            if (!string.IsNullOrEmpty(parameters?.Cursor)) q.Append("&cursor=").Append(Uri.EscapeDataString(parameters!.Cursor!));
            return SendJsonAsync<ListJobsResponse>(HttpMethod.Get, Endpoints.Jobs + q, null, null, null, cancellationToken);
        }

        /// <summary>
        /// Enumerate every job matching <paramref name="parameters"/>, newest first, fetching pages lazily
        /// (<c>Limit</c> is the page size; <c>Cursor</c> is the starting point).
        /// </summary>
        public async IAsyncEnumerable<ListJobsJob> ListAllJobsAsync(ListJobsParams? parameters = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var page = new ListJobsParams { Limit = parameters?.Limit, Tool = parameters?.Tool, Status = parameters?.Status, Cursor = parameters?.Cursor };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                var r = await ListJobsAsync(page, cancellationToken).ConfigureAwait(false);
                foreach (var job in r.Jobs) yield return job;
                var next = r.NextCursor;
                // Stop on the last page, and guard against a cursor that does not advance.
                if (string.IsNullOrEmpty(next) || r.Jobs.Count == 0 || !seen.Add(next!)) yield break;
                page.Cursor = next;
            }
        }

        /// <summary>Inspect a job and mint a fresh 24-hour download URL.</summary>
        public Task<GetJobResponse> GetJobAsync(string jobId, CancellationToken cancellationToken = default)
            => SendJsonAsync<GetJobResponse>(HttpMethod.Get, JobPath(jobId), null, null, null, cancellationToken);

        /// <summary>Delete a job's stored output artifact.</summary>
        public Task<PurgeJobResponse> DeleteJobAsync(string jobId, CancellationToken cancellationToken = default)
            => SendJsonAsync<PurgeJobResponse>(HttpMethod.Delete, JobPath(jobId), null, null, null, cancellationToken);

        /// <summary>Download a job's output bytes.</summary>
        public Task<BinaryResult> DownloadJobAsync(string jobId, CancellationToken cancellationToken = default)
            => SendBinaryAsync(HttpMethod.Get, JobPath(jobId) + "/download", null, null, null, cancellationToken);

        /// <summary>Credit usage over the last 1-30 days.</summary>
        public Task<UsageResponse> GetUsageAsync(int days = 30, CancellationToken cancellationToken = default)
        {
            days = days < 1 ? 30 : Math.Min(30, days);
            return SendJsonAsync<UsageResponse>(HttpMethod.Get, Endpoints.Usage + "?days=" + days.ToString(CultureInfo.InvariantCulture), null, null, null, cancellationToken);
        }

        /// <summary>Credit packs, subscriptions and per-tool prices.</summary>
        public Task<BillingPacksResponse> GetBillingPacksAsync(CancellationToken cancellationToken = default)
            => SendJsonAsync<BillingPacksResponse>(HttpMethod.Get, Endpoints.BillingPacks, null, null, null, cancellationToken);

        // ---------------------------------------------------------------- tools

        /// <summary>Remove an image background (by URL or base64). Returns a signed result URL.</summary>
        public Task<RemoveBackgroundResponse> RemoveBackgroundAsync(RemoveBackgroundRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendJsonAsync<RemoveBackgroundResponse>(HttpMethod.Post, Endpoints.BgRemove, Require(request), "json", options, cancellationToken);

        /// <summary>Remove an image background and return the PNG bytes.</summary>
        public Task<BinaryResult> RemoveBackgroundBinaryAsync(RemoveBackgroundRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendBinaryAsync(HttpMethod.Post, Endpoints.BgRemove, Require(request), "binary", options, cancellationToken);

        /// <summary>Remove the background from an uploaded file. Other request fields are sent as form fields.</summary>
        public Task<RemoveBackgroundResponse> RemoveBackgroundFileAsync(byte[] file, string fileName, string? contentType = null, RemoveBackgroundRequest? fields = null, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => RemoveBackgroundFileAsync(new SporkFile(file, fileName, contentType), fields, null, options, cancellationToken);

        /// <summary>Remove the background from an uploaded file and return the image bytes.</summary>
        public Task<BinaryResult> RemoveBackgroundFileBinaryAsync(byte[] file, string fileName, string? contentType = null, RemoveBackgroundRequest? fields = null, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => RemoveBackgroundFileBinaryAsync(new SporkFile(file, fileName, contentType), fields, null, options, cancellationToken);

        /// <summary>Remove the background from an uploaded image, optionally compositing it onto an uploaded background image (<c>bg_image_file</c>).</summary>
        /// <param name="image">The image (<c>image_file</c>). Use <see cref="SporkFile.FromStreamAsync"/> or <see cref="SporkFile.FromPathAsync"/> for streams and files.</param>
        /// <param name="fields">Other request fields, sent as form fields.</param>
        /// <param name="backgroundImage">Optional replacement background (<c>bg_image_file</c>).</param>
        public Task<RemoveBackgroundResponse> RemoveBackgroundFileAsync(SporkFile image, RemoveBackgroundRequest? fields = null, SporkFile? backgroundImage = null, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendMultipartJsonAsync<RemoveBackgroundResponse>(Endpoints.BgRemove, Files("image_file", image, "bg_image_file", backgroundImage), fields, "json", options, cancellationToken);

        /// <summary>Like <see cref="RemoveBackgroundFileAsync(SporkFile, RemoveBackgroundRequest?, SporkFile?, RequestOptions?, CancellationToken)"/> but returns the image bytes.</summary>
        public Task<BinaryResult> RemoveBackgroundFileBinaryAsync(SporkFile image, RemoveBackgroundRequest? fields = null, SporkFile? backgroundImage = null, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendMultipartBinaryAsync(Endpoints.BgRemove, Files("image_file", image, "bg_image_file", backgroundImage), fields, "binary", "application/octet-stream, image/*", options, cancellationToken);

        /// <summary>Resize, crop, convert, compress or watermark an image.</summary>
        public Task<TransformImageResponse> ImageTransformAsync(TransformImageRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendJsonAsync<TransformImageResponse>(HttpMethod.Post, Endpoints.Image, Require(request), "json", options, cancellationToken);

        /// <summary>Transform an image and return the bytes.</summary>
        public Task<BinaryResult> ImageTransformBinaryAsync(TransformImageRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendBinaryAsync(HttpMethod.Post, Endpoints.Image, Require(request), "binary", options, cancellationToken);

        /// <summary>Transform an uploaded image file.</summary>
        public Task<TransformImageResponse> ImageTransformFileAsync(byte[] file, string fileName, string? contentType = null, TransformImageRequest? fields = null, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => ImageTransformFileAsync(new SporkFile(file, fileName, contentType), fields, null, options, cancellationToken);

        /// <summary>Transform an uploaded image file and return the bytes.</summary>
        public Task<BinaryResult> ImageTransformFileBinaryAsync(byte[] file, string fileName, string? contentType = null, TransformImageRequest? fields = null, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => ImageTransformFileBinaryAsync(new SporkFile(file, fileName, contentType), fields, null, options, cancellationToken);

        /// <summary>Transform an uploaded image, optionally overlaying an uploaded watermark (<c>watermark_file</c>).</summary>
        /// <param name="image">The image (<c>image_file</c>).</param>
        /// <param name="fields">Other request fields, sent as form fields.</param>
        /// <param name="watermark">Optional watermark image (<c>watermark_file</c>); position it with the <c>Watermark*</c> fields.</param>
        public Task<TransformImageResponse> ImageTransformFileAsync(SporkFile image, TransformImageRequest? fields = null, SporkFile? watermark = null, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendMultipartJsonAsync<TransformImageResponse>(Endpoints.Image, Files("image_file", image, "watermark_file", watermark), fields, "json", options, cancellationToken);

        /// <summary>Like <see cref="ImageTransformFileAsync(SporkFile, TransformImageRequest?, SporkFile?, RequestOptions?, CancellationToken)"/> but returns the image bytes.</summary>
        public Task<BinaryResult> ImageTransformFileBinaryAsync(SporkFile image, TransformImageRequest? fields = null, SporkFile? watermark = null, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendMultipartBinaryAsync(Endpoints.Image, Files("image_file", image, "watermark_file", watermark), fields, "binary", "application/octet-stream, image/*", options, cancellationToken);

        /// <summary>Render a URL or raw HTML to PDF. Returns a signed result URL.</summary>
        public Task<HtmlToPdfResponse> HtmlToPdfAsync(HtmlToPdfRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendJsonAsync<HtmlToPdfResponse>(HttpMethod.Post, Endpoints.Pdf, Require(request), "json", options, cancellationToken);

        /// <summary>Render a URL or raw HTML to PDF and return the PDF bytes.</summary>
        public Task<BinaryResult> HtmlToPdfBinaryAsync(HtmlToPdfRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendBinaryAsync(HttpMethod.Post, Endpoints.Pdf, Require(request), "binary", options, cancellationToken);

        /// <summary>Screenshot a web page. Returns a signed result URL.</summary>
        public Task<ScreenshotWebsiteResponse> ScreenshotAsync(ScreenshotWebsiteRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendJsonAsync<ScreenshotWebsiteResponse>(HttpMethod.Post, Endpoints.Screenshot, Require(request), "json", options, cancellationToken);

        /// <summary>Screenshot a web page and return the image bytes.</summary>
        public Task<BinaryResult> ScreenshotBinaryAsync(ScreenshotWebsiteRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendBinaryAsync(HttpMethod.Post, Endpoints.Screenshot, Require(request), "binary", options, cancellationToken);

        /// <summary>Convert a web page or document URL to clean Markdown.</summary>
        public Task<UrlToMarkdownResponse> UrlToMarkdownAsync(UrlToMarkdownRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendJsonAsync<UrlToMarkdownResponse>(HttpMethod.Post, Endpoints.Markdown, Require(request), null, options, cancellationToken);

        /// <summary>Extract structured JSON from a web page with a prompt and/or JSON Schema.</summary>
        public Task<UrlToJsonResponse> UrlToJsonAsync(UrlToJsonRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendJsonAsync<UrlToJsonResponse>(HttpMethod.Post, Endpoints.Extract, Require(request), null, options, cancellationToken);

        /// <summary>Transcribe or translate audio from a URL with Whisper.</summary>
        public Task<TranscribeAudioResponse> TranscribeAsync(TranscribeAudioRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendJsonAsync<TranscribeAudioResponse>(HttpMethod.Post, Endpoints.Transcribe, Require(request), "json", options, cancellationToken);

        /// <summary>Transcribe audio and return raw text, SRT or VTT (set <c>ResponseFormat</c>).</summary>
        public async Task<RawTextResult> TranscribeRawAsync(TranscribeAudioRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
        {
            var body = EncodeJson(Require(request), "raw")!;
            var r = await ExecuteAsync(HttpMethod.Post, Endpoints.Transcribe, () => JsonContent(body), "text/plain, text/vtt, application/x-subrip", options, cancellationToken).ConfigureAwait(false);
            return DecodeRawText(r);
        }

        /// <summary>Transcribe an uploaded audio file.</summary>
        public Task<TranscribeAudioResponse> TranscribeFileAsync(byte[] file, string fileName, string? contentType = null, TranscribeAudioRequest? fields = null, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => TranscribeFileAsync(new SporkFile(file, fileName, contentType), fields, options, cancellationToken);

        /// <summary>Transcribe an uploaded audio file and return raw text, SRT or VTT.</summary>
        public Task<RawTextResult> TranscribeFileRawAsync(byte[] file, string fileName, string? contentType = null, TranscribeAudioRequest? fields = null, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => TranscribeFileRawAsync(new SporkFile(file, fileName, contentType), fields, options, cancellationToken);

        /// <summary>Transcribe an uploaded audio file (<c>file</c>).</summary>
        public Task<TranscribeAudioResponse> TranscribeFileAsync(SporkFile audio, TranscribeAudioRequest? fields = null, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendMultipartJsonAsync<TranscribeAudioResponse>(Endpoints.Transcribe, Files("file", audio, null, null), fields, "json", options, cancellationToken);

        /// <summary>Transcribe an uploaded audio file and return raw text, SRT or VTT (set <c>ResponseFormat</c>).</summary>
        public async Task<RawTextResult> TranscribeFileRawAsync(SporkFile audio, TranscribeAudioRequest? fields = null, RequestOptions? options = null, CancellationToken cancellationToken = default)
        {
            var files = Files("file", audio, null, null);
            var parts = FormFields(fields);
            var r = await ExecuteAsync(HttpMethod.Post, Endpoints.Transcribe, () => Multipart(files, parts, "raw"), "text/plain, text/vtt, application/x-subrip", options, cancellationToken).ConfigureAwait(false);
            return DecodeRawText(r);
        }

        /// <summary>Generate an image with FLUX.2. Returns a signed result URL.</summary>
        public Task<GenerateImageResponse> GenerateImageAsync(GenerateImageRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendJsonAsync<GenerateImageResponse>(HttpMethod.Post, Endpoints.ImageGenerate, Require(request), "json", options, cancellationToken);

        /// <summary>Generate an image with FLUX.2 and return the bytes.</summary>
        public Task<BinaryResult> GenerateImageBinaryAsync(GenerateImageRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
            => SendBinaryAsync(HttpMethod.Post, Endpoints.ImageGenerate, Require(request), "binary", options, cancellationToken);

        // ---------------------------------------------------------------- webhooks

        /// <summary>Get the workspace webhook signing secret.</summary>
        public Task<WebhookSecretResponse> GetWebhookSecretAsync(CancellationToken cancellationToken = default)
            => SendJsonAsync<WebhookSecretResponse>(HttpMethod.Get, Endpoints.WebhookSecret, null, null, null, cancellationToken);

        /// <summary>Rotate the workspace webhook signing secret.</summary>
        public Task<RotateWebhookSecretResponse> RotateWebhookSecretAsync(CancellationToken cancellationToken = default)
            => SendJsonAsync<RotateWebhookSecretResponse>(HttpMethod.Post, Endpoints.WebhookSecretRotate, new Dictionary<string, object>(), null, null, cancellationToken);

        /// <summary>Send a signed <c>webhook.test</c> event to a URL.</summary>
        /// <param name="webhookUrl">Your HTTPS receiver.</param>
        /// <param name="webhookFormat">Optional: one of <see cref="WebhookFormats"/> (default <c>auto</c>).</param>
        public Task<TestWebhookResponse> TestWebhookAsync(string webhookUrl, string? webhookFormat = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(webhookUrl)) throw new ArgumentException("webhookUrl must be non-empty.", nameof(webhookUrl));
            return TestWebhookAsync(new TestWebhookRequest { WebhookUrl = webhookUrl, WebhookFormat = string.IsNullOrEmpty(webhookFormat) ? null : webhookFormat }, cancellationToken);
        }

        /// <summary>Send a signed <c>webhook.test</c> event to a URL.</summary>
        public Task<TestWebhookResponse> TestWebhookAsync(TestWebhookRequest request, CancellationToken cancellationToken = default)
            => SendJsonAsync<TestWebhookResponse>(HttpMethod.Post, Endpoints.WebhookTest, Require(request), null, null, cancellationToken);

        /// <summary>Recent webhook delivery attempts (1-100, default 25).</summary>
        public Task<ListWebhookDeliveriesResponse> ListWebhookDeliveriesAsync(int limit = 25, CancellationToken cancellationToken = default)
        {
            limit = limit < 1 ? 25 : Math.Min(100, limit);
            return SendJsonAsync<ListWebhookDeliveriesResponse>(HttpMethod.Get, Endpoints.WebhookDeliveries + "?limit=" + limit.ToString(CultureInfo.InvariantCulture), null, null, null, cancellationToken);
        }

        // ---------------------------------------------------------------- transport

        private static T Require<T>(T value) where T : class
            => value ?? throw new ArgumentNullException("request");

        private static string JobPath(string jobId)
        {
            if (string.IsNullOrWhiteSpace(jobId)) throw new ArgumentException("jobId must be non-empty.", nameof(jobId));
            return Endpoints.Jobs + "/" + Uri.EscapeDataString(jobId);
        }

        private static bool HasControlChars(string s)
        {
            foreach (var c in s)
            {
                if (c < 0x20 || c == 0x7f) return true;
            }
            return false;
        }

        /// <summary>Serialize a request, adding <c>"response": mode</c> when mode is set.</summary>
        internal static byte[]? EncodeJson(object? payload, string? mode)
        {
            if (payload == null) return null;
            var raw = JsonSerializer.SerializeToUtf8Bytes(payload, payload.GetType(), Json);
            if (mode == null) return raw;
            using var doc = JsonDocument.Parse(raw);
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        if (p.NameEquals("response")) continue;
                        p.WriteTo(w);
                    }
                }
                w.WriteString("response", mode);
                w.WriteEndObject();
            }
            return ms.ToArray();
        }

        /// <summary>Flatten a request object's top-level JSON fields into multipart form values.</summary>
        internal static List<KeyValuePair<string, string>> FormFields(object? fields)
        {
            var list = new List<KeyValuePair<string, string>>();
            if (fields == null) return list;
            var raw = JsonSerializer.SerializeToUtf8Bytes(fields, fields.GetType(), Json);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return list;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.NameEquals("response")) continue;
                string value;
                switch (p.Value.ValueKind)
                {
                    case JsonValueKind.Null:
                    case JsonValueKind.Undefined:
                        continue;
                    case JsonValueKind.String:
                        value = p.Value.GetString() ?? "";
                        break;
                    case JsonValueKind.True:
                        value = "true";
                        break;
                    case JsonValueKind.False:
                        value = "false";
                        break;
                    default:
                        value = p.Value.GetRawText();
                        break;
                }
                list.Add(new KeyValuePair<string, string>(p.Name, value));
            }
            return list;
        }

        private static string CleanHeaderValue(string s) => s.Replace("\"", "").Replace("\r", "").Replace("\n", "");

        /// <summary>
        /// Multipart file names go in a quoted header. .NET would MIME-encode non-ASCII names
        /// (<c>=?utf-8?B?...?=</c>), which servers do not decode, so keep them plain ASCII.
        /// </summary>
        internal static string SafeFileName(string? name)
        {
            var sb = new StringBuilder();
            foreach (var c in CleanHeaderValue(name ?? ""))
            {
                if (c == '\\' || c == '/') sb.Append('_');
                else if (c < 0x20 || c > 0x7e) sb.Append('_');
                else sb.Append(c);
            }
            var safe = sb.ToString().Trim();
            return safe.Length == 0 ? "upload" : safe;
        }

        private static List<KeyValuePair<string, SporkFile>> Files(string field, SporkFile file, string? extraField, SporkFile? extra)
        {
            if (file == null) throw new ArgumentNullException(nameof(file));
            var list = new List<KeyValuePair<string, SporkFile>> { new KeyValuePair<string, SporkFile>(field, file) };
            if (extraField != null && extra != null) list.Add(new KeyValuePair<string, SporkFile>(extraField, extra));
            return list;
        }

        internal static HttpContent Multipart(List<KeyValuePair<string, SporkFile>> files, List<KeyValuePair<string, string>> fields, string mode)
        {
            var form = new MultipartFormDataContent();
            foreach (var f in files)
            {
                var fileContent = new ByteArrayContent(f.Value.Data);
                fileContent.Headers.TryAddWithoutValidation("Content-Type", CleanHeaderValue(f.Value.ContentType));
                fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
                {
                    Name = "\"" + f.Key + "\"",
                    FileName = "\"" + SafeFileName(f.Value.FileName) + "\"",
                };
                form.Add(fileContent);
            }
            foreach (var kv in fields)
            {
                var part = new StringContent(kv.Value, Encoding.UTF8);
                part.Headers.ContentType = null;
                part.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"" + CleanHeaderValue(kv.Key) + "\"" };
                form.Add(part);
            }
            var modePart = new StringContent(mode, Encoding.UTF8);
            modePart.Headers.ContentType = null;
            modePart.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"response\"" };
            form.Add(modePart);
            return form;
        }

        private static HttpContent JsonContent(byte[] body)
        {
            var c = new ByteArrayContent(body);
            c.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return c;
        }

        private async Task<T> SendJsonAsync<T>(HttpMethod method, string path, object? payload, string? mode, RequestOptions? options, CancellationToken ct)
        {
            var body = EncodeJson(payload, mode);
            var r = await ExecuteAsync(method, path, body == null ? null : () => JsonContent(body), "application/json", options, ct).ConfigureAwait(false);
            return DecodeJson<T>(r);
        }

        private async Task<BinaryResult> SendBinaryAsync(HttpMethod method, string path, object? payload, string? mode, RequestOptions? options, CancellationToken ct)
        {
            var body = EncodeJson(payload, mode);
            var r = await ExecuteAsync(method, path, body == null ? null : () => JsonContent(body), "application/octet-stream, image/*, application/pdf", options, ct).ConfigureAwait(false);
            return DecodeBinary(r);
        }

        private async Task<T> SendMultipartJsonAsync<T>(string path, List<KeyValuePair<string, SporkFile>> files, object? fields, string mode, RequestOptions? options, CancellationToken ct)
        {
            var parts = FormFields(fields);
            var r = await ExecuteAsync(HttpMethod.Post, path, () => Multipart(files, parts, mode), "application/json", options, ct).ConfigureAwait(false);
            return DecodeJson<T>(r);
        }

        private async Task<BinaryResult> SendMultipartBinaryAsync(string path, List<KeyValuePair<string, SporkFile>> files, object? fields, string mode, string accept, RequestOptions? options, CancellationToken ct)
        {
            var parts = FormFields(fields);
            var r = await ExecuteAsync(HttpMethod.Post, path, () => Multipart(files, parts, mode), accept, options, ct).ConfigureAwait(false);
            return DecodeBinary(r);
        }

        internal readonly struct RawResponse
        {
            public RawResponse(int status, HttpResponseMessage headersFrom, byte[] body)
            {
                Status = status;
                Body = body;
                ContentType = headersFrom.Content?.Headers?.ContentType?.ToString();
                RequestId = Header(headersFrom, "X-Request-Id");
                RetryAfter = headersFrom.Headers.RetryAfter;
                JobId = Header(headersFrom, "X-Job-Id");
                CreditsCharged = Header(headersFrom, "X-Credits-Charged");
                ResultUrl = Header(headersFrom, "X-Result-Url");
                CreditsRemaining = Header(headersFrom, "X-Credits-Remaining");
                IdempotentReplay = string.Equals(Header(headersFrom, "Idempotent-Replayed"), "true", StringComparison.OrdinalIgnoreCase);
                PartialLoad = string.Equals(Header(headersFrom, "X-Partial-Load"), "true", StringComparison.OrdinalIgnoreCase);
            }

            public int Status { get; }
            public byte[] Body { get; }
            public string? ContentType { get; }
            public string? RequestId { get; }
            public RetryConditionHeaderValue? RetryAfter { get; }
            public string? JobId { get; }
            public string? CreditsCharged { get; }
            public string? ResultUrl { get; }
            public string? CreditsRemaining { get; }
            public bool IdempotentReplay { get; }
            public bool PartialLoad { get; }

            private static string? Header(HttpResponseMessage r, string name)
            {
                if (r.Headers.TryGetValues(name, out var v)) return v.FirstOrDefault();
                if (r.Content != null && r.Content.Headers.TryGetValues(name, out var cv)) return cv.FirstOrDefault();
                return null;
            }
        }

        private async Task<RawResponse> ExecuteAsync(HttpMethod method, string path, Func<HttpContent>? content, string accept, RequestOptions? options, CancellationToken ct)
        {
            var q = path.IndexOf('?');
            var cleanPath = q >= 0 ? path.Substring(0, q) : path;
            var isTool = IdempotentToolPaths.Contains(cleanPath);
            var idemKey = options?.IdempotencyKey?.Trim() ?? "";
            if (idemKey.Length == 0 && _autoIdempotencyKey && method == HttpMethod.Post && isTool) idemKey = NewIdempotencyKey();
            if (HasControlChars(idemKey)) throw new ArgumentException("IdempotencyKey must not contain control characters.");

            // GET and DELETE are idempotent; a paid POST is only retried when it carries an Idempotency-Key.
            var canRetry = method == HttpMethod.Get || method == HttpMethod.Delete || (idemKey.Length > 0 && isTool);
            var attempts = canRetry ? 1 + _maxRetries : 1;
            var url = _baseUrl + path;

            for (var i = 0; ; i++)
            {
                var last = i == attempts - 1;
                using var req = new HttpRequestMessage(method, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                req.Headers.TryAddWithoutValidation("Accept", accept);
                req.Headers.TryAddWithoutValidation("User-Agent", SdkHeader);
                req.Headers.TryAddWithoutValidation("X-Spork-SDK", SdkHeader);
                if (idemKey.Length > 0) req.Headers.TryAddWithoutValidation("Idempotency-Key", idemKey);
                if (content != null) req.Content = content();

                HttpResponseMessage? resp = null;
                byte[] body;
                try
                {
                    resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                    body = resp.Content == null ? Array.Empty<byte>() : await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (canRetry && !last && !ct.IsCancellationRequested && (ex is HttpRequestException || ex is IOException || ex is TaskCanceledException))
                {
                    // TaskCanceledException without our token being cancelled is an HttpClient timeout.
                    resp?.Dispose();
                    await Task.Delay(BackoffDelay(i, null), ct).ConfigureAwait(false);
                    continue;
                }
                catch
                {
                    resp?.Dispose();
                    throw;
                }

                using (resp)
                {
                    var status = (int)resp.StatusCode;
                    var raw = new RawResponse(status, resp, body);
                    var transient = status == 429 || status == 502 || status == 503 || status == 504;
                    if (!canRetry || last || !transient) return raw;
                    var retryAfter = ParseRetryAfter(raw.RetryAfter);
                    if (retryAfter > 30) return raw;
                    await Task.Delay(BackoffDelay(i, retryAfter), ct).ConfigureAwait(false);
                }
            }
        }

        internal static int? ParseRetryAfter(RetryConditionHeaderValue? v)
        {
            if (v == null) return null;
            if (v.Delta is TimeSpan d) return Math.Max(0, (int)d.TotalSeconds);
            if (v.Date is DateTimeOffset date) return Math.Max(0, (int)(date - DateTimeOffset.UtcNow).TotalSeconds);
            return null;
        }

        private static readonly ThreadLocal<Random> Jitter = new ThreadLocal<Random>(() => new Random(Guid.NewGuid().GetHashCode()));

        internal static TimeSpan BackoffDelay(int attempt, int? retryAfterSeconds)
        {
            var jitter = TimeSpan.FromMilliseconds(Jitter.Value!.Next(400));
            if (retryAfterSeconds is int s && s > 0) return TimeSpan.FromSeconds(s) + jitter;
            var ms = Math.Min(4000, 300 * (1 << Math.Min(attempt, 10)));
            return TimeSpan.FromMilliseconds(ms) + jitter;
        }

        internal static SporkApiException DecodeError(RawResponse r)
        {
            string? code = null, message = null;
            JsonElement? details = null;
            ErrorResponse? error = null;
            try
            {
                using var doc = JsonDocument.Parse(r.Body);
                details = doc.RootElement.Clone();
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) code = e.GetString();
                    if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString();
                    try
                    {
                        error = doc.RootElement.Deserialize<ErrorResponse>(Json);
                    }
                    catch (JsonException) { }
                    catch (InvalidOperationException) { }
                }
            }
            catch (JsonException) { }
            var retryAfter = ParseRetryAfter(r.RetryAfter);
            if (retryAfter == null && error?.RetryAfterSeconds is long bodyRetry && bodyRetry >= 0) retryAfter = (int)Math.Min(int.MaxValue, bodyRetry);
            var rawBody = Encoding.UTF8.GetString(r.Body);
            if (rawBody.Length > 2000) rawBody = rawBody.Substring(0, 2000);
            return new SporkApiException(
                r.Status,
                string.IsNullOrEmpty(code) ? "http_" + r.Status.ToString(CultureInfo.InvariantCulture) : code!,
                string.IsNullOrEmpty(message) ? $"Spork API error (HTTP {r.Status})" : message!,
                r.RequestId,
                retryAfter,
                details,
                rawBody,
                error);
        }

        internal static T DecodeJson<T>(RawResponse r)
        {
            if (r.Status < 200 || r.Status >= 300) throw DecodeError(r);
            try
            {
                var v = r.Body.Length == 0 ? default : JsonSerializer.Deserialize<T>(r.Body, Json);
                return v ?? throw new JsonException("empty body");
            }
            catch (JsonException)
            {
                throw new SporkApiException(r.Status, "invalid_response", "Non-JSON response on 2xx status.", r.RequestId);
            }
        }

        private static int Credits(string? v)
            => int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

        private static long? LongOrNull(string? v)
            => long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : (long?)null;

        internal static BinaryResult DecodeBinary(RawResponse r)
        {
            if (r.Status < 200 || r.Status >= 300) throw DecodeError(r);
            return new BinaryResult
            {
                Data = r.Body,
                ContentType = string.IsNullOrEmpty(r.ContentType) ? "application/octet-stream" : r.ContentType!,
                JobId = r.JobId,
                CreditsCharged = Credits(r.CreditsCharged),
                ResultUrl = string.IsNullOrEmpty(r.ResultUrl) ? null : r.ResultUrl,
                CreditsRemaining = LongOrNull(r.CreditsRemaining),
                IdempotentReplay = r.IdempotentReplay,
                PartialLoad = r.PartialLoad,
            };
        }

        internal static RawTextResult DecodeRawText(RawResponse r)
        {
            if (r.Status < 200 || r.Status >= 300) throw DecodeError(r);
            return new RawTextResult
            {
                Text = Encoding.UTF8.GetString(r.Body),
                ContentType = string.IsNullOrEmpty(r.ContentType) ? "text/plain; charset=utf-8" : r.ContentType!,
                JobId = r.JobId,
                CreditsCharged = Credits(r.CreditsCharged),
                CreditsRemaining = LongOrNull(r.CreditsRemaining),
                IdempotentReplay = r.IdempotentReplay,
            };
        }
    }
}
