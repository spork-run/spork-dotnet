using System;
using System.Collections.Generic;
using System.IO;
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
    /// <summary>HttpContent whose body fails mid-read and records disposal.</summary>
    internal sealed class FailingContent : HttpContent
    {
        public bool Disposed { get; private set; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new IOException("connection reset");
        protected override bool TryComputeLength(out long length) { length = -1; return false; }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }

    public class TransportTests
    {
        private static (SporkClient, FakeHandler) Make(Action<SporkClientOptions>? configure = null)
        {
            var h = new FakeHandler();
            var o = new SporkClientOptions { ApiKey = "spork_live_test", HttpClient = new HttpClient(h), MaxRetries = 2 };
            configure?.Invoke(o);
            return (new SporkClient(o), h);
        }

        [Fact]
        public async Task ResponseIsDisposedWhenBodyReadFailsAndGetIsRetried()
        {
            var (c, h) = Make();
            var failing = new FailingContent();
            h.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = failing })
             .Json(200, "{\"jobs\":[],\"next_cursor\":null}");
            var r = await c.ListJobsAsync();
            Assert.Empty(r.Jobs);
            Assert.True(failing.Disposed);
            Assert.Equal(2, h.Requests.Count);
        }

        [Fact]
        public async Task DeleteIsRetriedOnTransientStatus()
        {
            var (c, h) = Make();
            h.Json(502, "{\"error\":\"bad_gateway\",\"message\":\"x\"}").Json(200, "{\"job_id\":\"job_1\",\"purged\":true}");
            await c.DeleteJobAsync("job_1");
            Assert.Equal(2, h.Requests.Count);
            Assert.All(h.Requests, x => Assert.Equal(HttpMethod.Delete, x.Request.Method));
        }

        [Fact]
        public async Task BinaryResultExposesRemainingCreditsAndReplay()
        {
            var (c, h) = Make();
            h.Enqueue(_ =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1 }) };
                r.Headers.Add("X-Credits-Charged", "0");
                r.Headers.Add("X-Credits-Remaining", "1999");
                r.Headers.Add("X-Result-Url", "");
                r.Headers.Add("Idempotent-Replayed", "true");
                r.Headers.Add("X-Partial-Load", "true");
                return r;
            });
            var b = await c.ScreenshotBinaryAsync(new ScreenshotWebsiteRequest { Url = "https://example.com", Store = false });
            Assert.Equal(1999, b.CreditsRemaining);
            Assert.True(b.IdempotentReplay);
            Assert.True(b.PartialLoad);
            Assert.Null(b.ResultUrl);

            h.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1 }) });
            var b2 = await c.ScreenshotBinaryAsync(new ScreenshotWebsiteRequest { Url = "https://example.com" });
            Assert.Null(b2.CreditsRemaining);
            Assert.False(b2.IdempotentReplay);
            Assert.False(b2.PartialLoad);
        }

        [Fact]
        public async Task ErrorBodyIsTypedAndRetryAfterFallsBackToBody()
        {
            var (c, h) = Make();
            h.Json(429, "{\"error\":\"concurrency_limit\",\"message\":\"busy\",\"active_jobs\":2,\"max_concurrent\":2,\"limit_scope\":\"browser\",\"retry_after_seconds\":7}");
            var ex = await Assert.ThrowsAsync<SporkApiException>(() => c.ScreenshotAsync(new ScreenshotWebsiteRequest { Url = "https://example.com" }));
            Assert.Equal(7, ex.RetryAfterSeconds);
            Assert.Equal("browser", ex.Error!.LimitScope);
            Assert.Equal(2, ex.Error.MaxConcurrent);

            h.Json(500, "{\"error\":\"provider_error\",\"message\":\"boom\",\"job_id\":\"job_9\",\"credits_used\":0,\"credits_refunded\":3}");
            ex = await Assert.ThrowsAsync<SporkApiException>(() => c.HtmlToPdfAsync(new HtmlToPdfRequest { Html = "x" }));
            Assert.Equal("job_9", ex.JobId);
            Assert.Equal(3, ex.Error!.CreditsRefunded);

            h.Json(403, "{\"error\":\"spend_cap_exceeded\",\"message\":\"cap\",\"cap_credits\":5}");
            ex = await Assert.ThrowsAsync<SporkApiException>(() => c.HtmlToPdfAsync(new HtmlToPdfRequest { Html = "x" }));
            Assert.True(ex.IsSpendCapExceeded);

            h.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>bad gateway</html>") });
            ex = await Assert.ThrowsAsync<SporkApiException>(() => c.HtmlToPdfAsync(new HtmlToPdfRequest { Html = "x" }));
            Assert.Null(ex.Error);
            Assert.Equal("http_502", ex.Code);
        }

        [Fact]
        public async Task ListAllJobsFollowsCursorsAndStopsOnRepeat()
        {
            var (c, h) = Make();
            h.Json(200, "{\"jobs\":[{\"job_id\":\"job_1\"},{\"job_id\":\"job_2\"}],\"next_cursor\":\"c1\"}")
             .Json(200, "{\"jobs\":[{\"job_id\":\"job_3\"}],\"next_cursor\":\"c2\"}")
             .Json(200, "{\"jobs\":[],\"next_cursor\":null}");
            var ids = new List<string>();
            await foreach (var j in c.ListAllJobsAsync(new ListJobsParams { Limit = 2, Status = JobStatuses.Succeeded })) ids.Add(j.JobId);
            Assert.Equal(new[] { "job_1", "job_2", "job_3" }, ids);
            Assert.Equal("/v1/jobs?limit=2&status=succeeded", h.Requests[0].Request.RequestUri!.PathAndQuery);
            Assert.Equal("/v1/jobs?limit=2&status=succeeded&cursor=c1", h.Requests[1].Request.RequestUri!.PathAndQuery);
            Assert.Equal(3, h.Requests.Count);

            var (c2, h2) = Make();
            h2.Json(200, "{\"jobs\":[{\"job_id\":\"a\"}],\"next_cursor\":\"same\"}").Json(200, "{\"jobs\":[{\"job_id\":\"b\"}],\"next_cursor\":\"same\"}");
            var n = 0;
            await foreach (var _ in c2.ListAllJobsAsync()) n++;
            Assert.Equal(2, n);
            Assert.Equal(2, h2.Requests.Count);
        }

        [Fact]
        public async Task UploadsExtraFilesFromStreamsWithSafeNames()
        {
            var (c, h) = Make();
            h.Json(200, "{\"job_id\":\"job_1\",\"status\":\"succeeded\"}").Json(200, "{\"job_id\":\"job_2\",\"status\":\"succeeded\"}");
            var image = await SporkFile.FromStreamAsync(new MemoryStream(new byte[] { 9, 9 }), "caf\u00e9 photo.jpg");
            Assert.Equal("image/jpeg", image.ContentType);
            var bg = new SporkFile(new byte[] { 7 }, "../bg.webp");

            await c.RemoveBackgroundFileAsync(image, new RemoveBackgroundRequest { Size = BgRemoveSizes.Size4K }, bg);
            var body = h.Requests[0].Body;
            Assert.Contains("name=\"image_file\"; filename=\"caf_ photo.jpg\"", body);
            Assert.Contains("Content-Type: image/jpeg", body);
            Assert.Contains("name=\"bg_image_file\"; filename=\".._bg.webp\"", body);
            Assert.Contains("Content-Type: image/webp", body);
            Assert.Contains("name=\"size\"\r\n\r\n4k", body);
            Assert.DoesNotContain("=?utf-8?", body);

            await c.ImageTransformFileAsync(new SporkFile(new byte[] { 1 }, "a.png"), new TransformImageRequest { WatermarkPosition = WatermarkPositions.BottomRight }, new SporkFile(new byte[] { 2 }, "logo.png"));
            body = h.Requests[1].Body;
            Assert.Contains("name=\"watermark_file\"; filename=\"logo.png\"", body);
            Assert.Contains("name=\"watermark_position\"\r\n\r\nbottom-right", body);
        }

        [Fact]
        public async Task FileOverloadsGuessContentTypeAndRejectNull()
        {
            var (c, h) = Make();
            h.Json(200, "{\"job_id\":\"job_1\",\"status\":\"succeeded\",\"text\":\"hi\"}");
            await c.TranscribeFileAsync(new byte[] { 1, 2 }, "call.MP3");
            Assert.Contains("Content-Type: audio/mpeg", h.Requests[0].Body);
            Assert.Contains("name=\"file\"; filename=\"call.MP3\"", h.Requests[0].Body);
            await Assert.ThrowsAsync<ArgumentNullException>(() => c.TranscribeFileAsync((byte[])null!, "x.mp3"));
            await Assert.ThrowsAsync<ArgumentNullException>(() => c.TranscribeFileAsync((SporkFile)null!));
            Assert.Equal("application/octet-stream", SporkFile.GuessContentType("a\"b"));
            Assert.Equal("upload", SporkClient.SafeFileName("\r\n"));
        }

        [Fact]
        public async Task FromPathReadsFileNameAndBytes()
        {
            var path = Path.Combine(Path.GetTempPath(), "spork-test-" + Guid.NewGuid().ToString("N") + ".wav");
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            try
            {
                var f = await SporkFile.FromPathAsync(path);
                Assert.Equal(new byte[] { 1, 2, 3 }, f.Data);
                Assert.Equal(Path.GetFileName(path), f.FileName);
                Assert.Equal("audio/wav", f.ContentType);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public async Task TestWebhookSendsTypedRequest()
        {
            var (c, h) = Make();
            h.Json(200, "{\"delivered\":true}").Json(200, "{\"delivered\":true}");
            await c.TestWebhookAsync("https://example.com/hook", WebhookFormats.Slack);
            using (var doc = JsonDocument.Parse(h.Requests[0].Body))
            {
                Assert.Equal("https://example.com/hook", doc.RootElement.GetProperty("webhook_url").GetString());
                Assert.Equal("slack", doc.RootElement.GetProperty("webhook_format").GetString());
            }
            await c.TestWebhookAsync(new TestWebhookRequest { WebhookUrl = "https://example.com/hook" });
            Assert.Equal("{\"webhook_url\":\"https://example.com/hook\"}", h.Requests[1].Body);
            await Assert.ThrowsAsync<ArgumentException>(() => c.TestWebhookAsync(" "));
        }

        [Fact]
        public async Task BatchRethrowsTheOriginalException()
        {
            var boom = new InvalidOperationException("boom");
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SporkBatch.RunAsync(new[] { 1, 2, 3 }, (i, ct) => i == 2 ? Task.FromException<int>(boom) : Task.FromResult(i), concurrency: 1));
            Assert.Same(boom, ex);
        }
    }
}
