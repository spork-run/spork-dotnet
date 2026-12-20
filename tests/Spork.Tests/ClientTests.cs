using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Spork;
using Xunit;

namespace Spork.Tests
{
    internal sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = new();

        public FakeHandler Enqueue(Func<HttpRequestMessage, HttpResponseMessage> f) { _responses.Enqueue(f); return this; }

        public FakeHandler Json(int status, string json, Action<HttpResponseMessage>? configure = null)
            => Enqueue(_ =>
            {
                var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
                configure?.Invoke(r);
                return r;
            });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync();
            Requests.Add((request, body));
            if (_responses.Count == 0) throw new InvalidOperationException("no fake response queued");
            return _responses.Dequeue()(request);
        }
    }

    public class ClientTests
    {
        private static (SporkClient, FakeHandler) Make(Action<SporkClientOptions>? configure = null)
        {
            var h = new FakeHandler();
            var o = new SporkClientOptions { ApiKey = "spork_live_test", HttpClient = new HttpClient(h), MaxRetries = 2 };
            configure?.Invoke(o);
            return (new SporkClient(o), h);
        }

        [Fact]
        public void RequiresApiKey()
        {
            var prev = Environment.GetEnvironmentVariable("SPORK_API_KEY");
            Environment.SetEnvironmentVariable("SPORK_API_KEY", null);
            try
            {
                Assert.Throws<ArgumentException>(() => new SporkClient(new SporkClientOptions()));
                Assert.Throws<ArgumentException>(() => new SporkClient("bad\nkey"));
                Assert.Throws<ArgumentException>(() => new SporkClient(new SporkClientOptions { ApiKey = "k", BaseUrl = "ftp://x" }));
            }
            finally
            {
                Environment.SetEnvironmentVariable("SPORK_API_KEY", prev);
            }
        }

        [Fact]
        public async Task SendsAuthHeadersAndDecodesBalance()
        {
            var (c, h) = Make();
            h.Json(200, "{\"account_id\":\"acc_1\",\"tier\":\"free\",\"balance_credits\":1000,\"monthly_credits\":0,\"total_available_credits\":1000,\"reserved_credits\":0,\"credits_expires_at\":null,\"usd_value\":5,\"max_credits_per_call\":null,\"daily_credit_limit\":null,\"allowed_tools\":null,\"scopes\":[\"tools:run\"],\"limits\":{\"max_concurrent_jobs\":2,\"max_concurrent_browser_jobs\":1,\"rpm\":30}}");
            var b = await c.GetBalanceAsync();
            Assert.Equal(1000, b.TotalAvailableCredits);
            Assert.Equal("free", b.Tier);
            Assert.Null(b.MaxCreditsPerCall);
            Assert.Equal(30, b.Limits!.Rpm);
            var req = h.Requests.Single().Request;
            Assert.Equal("https://api.spork.run/v1/balance", req.RequestUri!.ToString());
            Assert.Equal("Bearer spork_live_test", req.Headers.Authorization!.ToString());
            Assert.StartsWith("spork-dotnet/", req.Headers.GetValues("X-Spork-SDK").Single());
        }

        [Fact]
        public async Task ToolCallSendsSnakeCaseOmitsNullsAndAddsResponseMode()
        {
            var (c, h) = Make();
            h.Json(200, "{\"job_id\":\"job_1\",\"url\":\"https://cdn.sporkrun.com/x.png\",\"credits_charged\":1}");
            var r = await c.ScreenshotAsync(new ScreenshotWebsiteRequest { Url = "https://example.com", FullPage = true, ViewportPreset = ViewportPresets.Mobile });
            Assert.Equal("job_1", r.JobId);
            using var doc = JsonDocument.Parse(h.Requests[0].Body);
            var root = doc.RootElement;
            Assert.Equal("https://example.com", root.GetProperty("url").GetString());
            Assert.True(root.GetProperty("full_page").GetBoolean());
            Assert.Equal("mobile", root.GetProperty("viewport_preset").GetString());
            Assert.Equal("json", root.GetProperty("response").GetString());
            Assert.False(root.TryGetProperty("width", out _));
            Assert.Equal(4, root.EnumerateObject().Count());
        }

        [Fact]
        public async Task ErrorsBecomeSporkApiException()
        {
            var (c, h) = Make();
            h.Json(402, "{\"error\":\"insufficient_credits\",\"message\":\"Out of credits.\"}", r => r.Headers.Add("X-Request-Id", "req_9"));
            var ex = await Assert.ThrowsAsync<SporkApiException>(() => c.HtmlToPdfAsync(new HtmlToPdfRequest { Html = "<h1>x</h1>" }));
            Assert.True(ex.IsInsufficientCredits);
            Assert.False(ex.IsRetryable);
            Assert.Equal("insufficient_credits", ex.Code);
            Assert.Equal("Out of credits.", ex.ApiMessage);
            Assert.Equal("req_9", ex.RequestId);
            Assert.Single(h.Requests);
        }

        [Fact]
        public async Task GetRetriesTransientFailures()
        {
            var (c, h) = Make();
            h.Json(503, "{\"error\":\"unavailable\"}").Json(200, "{\"jobs\":[],\"next_cursor\":null}");
            var r = await c.ListJobsAsync(new ListJobsParams { Limit = 99, Tool = Tools.Screenshot });
            Assert.Empty(r.Jobs);
            Assert.Equal(2, h.Requests.Count);
            Assert.Equal("/v1/jobs?limit=50&tool=screenshot", h.Requests[0].Request.RequestUri!.PathAndQuery);
        }

        [Fact]
        public async Task PaidCallWithoutIdempotencyKeyIsNotRetried()
        {
            var (c, h) = Make();
            h.Json(503, "{\"error\":\"unavailable\"}");
            var ex = await Assert.ThrowsAsync<SporkApiException>(() => c.UrlToMarkdownAsync(new UrlToMarkdownRequest { Url = "https://example.com" }));
            Assert.Equal(503, ex.Status);
            Assert.Single(h.Requests);
        }

        [Fact]
        public async Task AutoIdempotencyKeyRetriesWithSameKey()
        {
            var (c, h) = Make(o => o.AutoIdempotencyKey = true);
            h.Json(429, "{\"error\":\"rate_limited\"}", r => r.Headers.Add("Retry-After", "0"))
             .Json(200, "{\"job_id\":\"job_2\",\"markdown\":\"# hi\",\"credits_charged\":1}");
            var r = await c.UrlToMarkdownAsync(new UrlToMarkdownRequest { Url = "https://example.com" });
            Assert.Equal("job_2", r.JobId);
            var keys = h.Requests.Select(x => x.Request.Headers.GetValues("Idempotency-Key").Single()).ToList();
            Assert.Equal(2, keys.Count);
            Assert.Equal(keys[0], keys[1]);
            Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", keys[0]);
        }

        [Fact]
        public async Task BinaryResultReadsHeaders()
        {
            var (c, h) = Make();
            h.Enqueue(_ =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 0x25, 0x50, 0x44, 0x46 }) };
                r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
                r.Headers.Add("X-Job-Id", "job_3");
                r.Headers.Add("X-Credits-Charged", "2");
                return r;
            });
            var pdf = await c.HtmlToPdfBinaryAsync(new HtmlToPdfRequest { Url = "https://example.com" });
            Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf.Data));
            Assert.Equal("application/pdf", pdf.ContentType);
            Assert.Equal("job_3", pdf.JobId);
            Assert.Equal(2, pdf.CreditsCharged);
            Assert.Contains("\"response\":\"binary\"", h.Requests[0].Body);
        }

        [Fact]
        public async Task FileUploadSendsMultipartFields()
        {
            var (c, h) = Make();
            h.Json(200, "{\"job_id\":\"job_4\",\"url\":\"https://cdn.sporkrun.com/y.png\",\"credits_charged\":1}");
            await c.ImageTransformFileAsync(new byte[] { 1, 2, 3 }, "a\"b.png", "image/png", new TransformImageRequest { Width = 200, Format = ImageFormats.WebP });
            var req = h.Requests[0];
            Assert.StartsWith("multipart/form-data", req.Request.Content!.Headers.ContentType!.ToString());
            Assert.Contains("name=\"image_file\"; filename=\"ab.png\"", req.Body);
            Assert.Contains("name=\"width\"\r\n\r\n200", req.Body);
            Assert.Contains("name=\"format\"\r\n\r\nwebp", req.Body);
            Assert.Contains("name=\"response\"\r\n\r\njson", req.Body);
        }

        [Fact]
        public async Task BatchKeepsOrder()
        {
            var r = await SporkBatch.RunAsync(Enumerable.Range(0, 20), async (i, ct) => { await Task.Delay(20 - i, ct); return i * 2; }, concurrency: 4);
            Assert.Equal(Enumerable.Range(0, 20).Select(i => i * 2), r);
            var settled = await SporkBatch.RunSettledAsync(new[] { 1, 2, 3 }, (i, ct) => i == 2 ? Task.FromException<int>(new InvalidOperationException()) : Task.FromResult(i));
            Assert.True(settled[0].Succeeded);
            Assert.False(settled[1].Succeeded);
            Assert.Equal(3, settled[2].Value);
        }
    }

    public class WebhookTests
    {
        // Official Standard Webhooks test vector.
        private const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
        private const string Id = "msg_p5jXN8AQM9LWM0D4loKWxJek";
        private const long Ts = 1614265330;
        private const string Body = "{\"test\": 2432232314}";
        private const string Sig = "v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=";

        private static Func<string, string?> Headers(string id, string ts, string sig) => name => name switch
        {
            "webhook-id" => id,
            "webhook-timestamp" => ts,
            "webhook-signature" => sig,
            _ => null,
        };

        [Fact]
        public void VerifiesSpecVector()
        {
            Assert.True(SporkWebhooks.Verify(Body, Headers(Id, Ts.ToString(), Sig), Secret, nowUnixSeconds: Ts));
            Assert.True(SporkWebhooks.Verify(Body, Headers(Id, Ts.ToString(), "v1,bm90IHRoaXMgb25lIGF0IGFsbCBubyBubyBubyBubyE= " + Sig), Secret, nowUnixSeconds: Ts));
        }

        [Fact]
        public void RejectsTamperingAndStaleTimestamps()
        {
            Assert.False(SporkWebhooks.Verify(Body + " ", Headers(Id, Ts.ToString(), Sig), Secret, nowUnixSeconds: Ts));
            Assert.False(SporkWebhooks.Verify(Body, Headers(Id, Ts.ToString(), Sig), Secret, nowUnixSeconds: Ts + 301));
            Assert.False(SporkWebhooks.Verify(Body, Headers(Id + "x", Ts.ToString(), Sig), Secret, nowUnixSeconds: Ts));
            Assert.False(SporkWebhooks.Verify(Body, Headers(Id, Ts.ToString(), "v2" + Sig.Substring(2)), Secret, nowUnixSeconds: Ts));
            Assert.False(SporkWebhooks.Verify(Body, Headers(Id, "+" + Ts, Sig), Secret, nowUnixSeconds: Ts));
            Assert.False(SporkWebhooks.Verify(Body, Headers(Id, Ts.ToString(), Sig), "whsec_wrong", nowUnixSeconds: Ts));
        }

        [Fact]
        public void ParsesNestedSporkEnvelope()
        {
            var body = "{\"id\":\"wh_1\",\"event\":\"job.succeeded\",\"timestamp\":\"2026-12-20T00:00:00.000Z\",\"data\":{\"job_id\":\"job_5\",\"tool\":\"screenshot\",\"url\":\"https://cdn.sporkrun.com/z.png\",\"credits_used\":1,\"balance_remaining\":990,\"latency_ms\":812,\"output_bytes\":1234,\"something_new\":true}}";
            var bytes = Encoding.UTF8.GetBytes(body);
            using var mac = new System.Security.Cryptography.HMACSHA256(Convert.FromBase64String(Secret.Substring(6)));
            var sig = "v1," + Convert.ToBase64String(mac.ComputeHash(Encoding.UTF8.GetBytes($"wh_1.{Ts}.{body}")));
            var evt = SporkWebhooks.ParseEvent(bytes, Headers("wh_1", Ts.ToString(), sig), Secret, nowUnixSeconds: Ts);
            Assert.Equal("job.succeeded", evt.Event);
            Assert.Equal("wh_1", evt.Id);
            Assert.Equal("job_5", evt.Data!.JobId);
            Assert.Equal("screenshot", evt.Data.Tool);
            Assert.Equal(1, evt.Data.CreditsUsed);
            Assert.Equal(990, evt.Data.BalanceRemaining);
            Assert.Equal(WebhookEvents.JobSucceeded, evt.Event);
            Assert.True(evt.Data.Extra!["something_new"].GetBoolean());
            var shot = evt.DataAs<ScreenshotWebsiteResponse>()!;
            Assert.Equal("job_5", shot.JobId);
            Assert.Equal(1234, shot.OutputBytes);
            Assert.Equal(990, shot.BalanceRemaining);
            Assert.Throws<SporkWebhookSignatureException>(() => SporkWebhooks.ParseEvent(bytes, Headers("wh_1", Ts.ToString(), sig), "whsec_other", nowUnixSeconds: Ts));
        }
    }
}
