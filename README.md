# Spork.Run (.NET)

[![CI](https://github.com/spork-run/spork-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/spork-run/spork-dotnet/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Spork.Run?color=2557d6)](https://www.nuget.org/packages/Spork.Run)
[![Dependencies](https://img.shields.io/badge/dependencies-System.Text.Json-2557d6.svg)](https://spork.run/sdk/dotnet)
[![.NET](https://img.shields.io/badge/.NET-8%2B%20%C2%B7%20Framework%204.6.2%2B%20%C2%B7%20netstandard2.0-141413.svg)](https://spork.run/sdk/dotnet)
[![License: MIT](https://img.shields.io/badge/license-MIT-16a34a.svg)](./LICENSE)

<p>
  <a href="https://spork.run/sdk/dotnet">
    <img src="https://spork.run/og/sdk-dotnet.png" alt="Spork .NET SDK (Spork.Run)" width="720" />
  </a>
</p>

.NET SDK for the [Spork API](https://spork.run): **HTML to PDF**, **website screenshots**, **URL to Markdown**, **structured JSON extraction**, **background removal**, **image transforms**, **Whisper audio transcription (SRT/VTT)** and **FLUX.2 image generation**, all on one prepaid credit balance.

You don't need PuppeteerSharp, Playwright, headless Chrome, wkhtmltopdf or ImageMagick in your app or container.

- **Runs everywhere:** targets `netstandard2.0`, so it works on .NET 10/9/8, .NET Framework 4.6.2+, Unity and Xamarin/MAUI. The only dependency is `System.Text.Json`.
- **Typed API:** request and response classes plus constants are generated from `https://api.spork.run/openapi.json` (`scripts/generate.py`).
- **Bring your own HttpClient:** works with `IHttpClientFactory`, Polly or OpenTelemetry handlers. The SDK never touches the client's default headers.
- **Safe retries:** retries `429` (numeric and HTTP-date `Retry-After` up to 30 s), `502`/`503`/`504`, timeouts and network errors with jitter. It only retries `GET`/`DELETE` or calls that carry an `Idempotency-Key`, so a paid call is never charged twice.
- **Webhooks:** verifies [Standard Webhooks](https://www.standardwebhooks.com/) signatures in constant time and parses the event envelope.

## Install

```bash
dotnet add package Spork.Run
```

## Quickstart

```csharp
using Spork;

using var spork = new SporkClient(); // reads SPORK_API_KEY

var balance = await spork.GetBalanceAsync();
Console.WriteLine($"{balance.TotalAvailableCredits} credits ({balance.Tier})");

// Screenshot -> signed 24h URL on cdn.sporkrun.com
var shot = await spork.ScreenshotAsync(new ScreenshotWebsiteRequest
{
    Url = "https://example.com",
    FullPage = true,
    ViewportPreset = ViewportPresets.Desktop,
});
Console.WriteLine(shot.Url);

// HTML to PDF -> raw bytes
var pdf = await spork.HtmlToPdfBinaryAsync(new HtmlToPdfRequest
{
    Html = "<h1>Invoice #1042</h1>",
    Format = "letter",
    Margin = new PdfMargin { Top = "20mm", Bottom = "20mm" },
});
await File.WriteAllBytesAsync("invoice.pdf", pdf.Data);

// URL to Markdown (for RAG / LLM context)
var md = await spork.UrlToMarkdownAsync(new UrlToMarkdownRequest { Url = "https://example.com" });
Console.WriteLine(md.Markdown);
```

New accounts get 1,000 free credits, no card required. 1 credit = $0.005. Get a key at [spork.run](https://spork.run).

## ASP.NET Core and IHttpClientFactory

```csharp
builder.Services.AddHttpClient("spork", c => c.Timeout = TimeSpan.FromSeconds(90))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

builder.Services.AddSingleton(sp => new SporkClient(new SporkClientOptions
{
    ApiKey = builder.Configuration["Spork:ApiKey"],
    HttpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("spork"),
}));
```

## File uploads, idempotency and errors

```csharp
var bytes = await File.ReadAllBytesAsync("product.jpg");
var cutout = await spork.RemoveBackgroundFileBinaryAsync(bytes, "product.jpg", "image/jpeg");

// Streams and paths work too, plus the second file some tools accept
// (bg_image_file for background removal, watermark_file for image transforms).
var photo = await SporkFile.FromPathAsync("product.jpg");            // content type from the extension
await using var logoStream = File.OpenRead("logo.png");
var logo = await SporkFile.FromStreamAsync(logoStream, "logo.png");
var branded = await spork.ImageTransformFileBinaryAsync(photo,
    new TransformImageRequest { WatermarkPosition = WatermarkPositions.BottomRight }, watermark: logo);
Console.WriteLine($"{branded.CreditsCharged} credits, {branded.CreditsRemaining} left");

var key = SporkClient.NewIdempotencyKey(); // reuse the same key on retry
try
{
    var t = await spork.TranscribeFileAsync(audio, "call.mp3", "audio/mpeg",
        new TranscribeAudioRequest { Timestamps = TranscribeTimestamps.Segment },
        new RequestOptions { IdempotencyKey = key });
}
catch (SporkApiException e) when (e.IsInsufficientCredits)
{
    // 402: top up at https://spork.run
}
catch (SporkApiException e) when (e.IsRateLimited)
{
    await Task.Delay(TimeSpan.FromSeconds(e.RetryAfterSeconds ?? 1));
}
catch (SporkApiException e)
{
    // e.Error is the typed body: JobId, CreditsRefunded, RequiredCredits, CapCredits, LimitScope, ...
    Console.WriteLine($"{e.Code} (request {e.RequestId}, refunded {e.Error?.CreditsRefunded ?? 0})");
}
```

Set `AutoIdempotencyKey = true` in `SporkClientOptions` to give every tool call a key automatically, which makes them all safe to retry.

## Paging through jobs

```csharp
await foreach (var job in spork.ListAllJobsAsync(new ListJobsParams { Tool = Tools.Screenshot }))
    Console.WriteLine($"{job.JobId} {job.Status} {job.CreditsUsed}");
```

## Batching

```csharp
var urls = new[] { "https://a.com", "https://b.com", "https://c.com" };

// Fail-fast: the first error cancels the rest and is rethrown.
var pages = await SporkBatch.RunAsync(urls,
    (url, ct) => spork.UrlToMarkdownAsync(new UrlToMarkdownRequest { Url = url }, cancellationToken: ct),
    concurrency: 4);

// Settled: every item's result or exception, in input order.
var results = await SporkBatch.RunSettledAsync(urls,
    (url, ct) => spork.ScreenshotAsync(new ScreenshotWebsiteRequest { Url = url }, cancellationToken: ct));
```

## Verify webhook signatures

```csharp
app.MapPost("/webhooks/spork", async (HttpRequest req) =>
{
    using var ms = new MemoryStream();
    await req.Body.CopyToAsync(ms); // verify the exact raw bytes
    try
    {
        var evt = SporkWebhooks.ParseEvent(ms.ToArray(), name => req.Headers[name].ToString(),
            builder.Configuration["Spork:WebhookSecret"]!);
        if (evt.Event == WebhookEvents.JobSucceeded && evt.Data?.Tool == Tools.Screenshot)
        {
            var shot = evt.DataAs<ScreenshotWebsiteResponse>(); // the tool's full JSON response
            Console.WriteLine($"{shot?.JobId} -> {shot?.Url}");
        }
        return Results.Ok();
    }
    catch (SporkWebhookSignatureException)
    {
        return Results.Unauthorized();
    }
});
```

## All methods

| Tool | Methods | Endpoint |
| --- | --- | --- |
| Screenshot | `ScreenshotAsync`, `ScreenshotBinaryAsync` | `POST /v1/screenshot` |
| HTML to PDF | `HtmlToPdfAsync`, `HtmlToPdfBinaryAsync` | `POST /v1/pdf` |
| URL to Markdown | `UrlToMarkdownAsync` | `POST /v1/markdown` |
| URL to JSON | `UrlToJsonAsync` | `POST /v1/extract` |
| Background removal | `RemoveBackground[File][Binary]Async` | `POST /v1/bg-remove` |
| Image transform | `ImageTransform[File][Binary]Async` | `POST /v1/image` |
| Transcription | `Transcribe[File][Raw]Async` | `POST /v1/transcribe` |
| Image generation | `GenerateImageAsync`, `GenerateImageBinaryAsync` | `POST /v1/image-generate` |
| Account (free) | `GetBalanceAsync`, `EstimateCostAsync`, `GetUsageAsync`, `GetBillingPacksAsync` | `/v1/balance`, `/v1/estimate`, `/v1/usage`, `/v1/billing/packs` |
| Jobs (free) | `ListJobsAsync`, `ListAllJobsAsync`, `GetJobAsync`, `DownloadJobAsync`, `DeleteJobAsync` | `/v1/jobs` |
| Webhooks | `GetWebhookSecretAsync`, `RotateWebhookSecretAsync`, `TestWebhookAsync`, `ListWebhookDeliveriesAsync` | `/v1/webhooks/*` |

Failures and detected anti-bot blocks are refunded automatically. Credit packs are valid for 12 months, and every top-up extends that by 365 days.

## Regenerating models

```bash
node .github/scripts/schema-drift.mjs --update   # refresh openapi.snapshot.json from the live API
python scripts/generate.py openapi.snapshot.json src/Spork/Generated
dotnet test
```

## Links

- SDK page: https://spork.run/sdk/dotnet
- API docs: https://spork.run/docs
- OpenAPI: https://api.spork.run/openapi.json
- Other SDKs: [TypeScript](https://github.com/spork-run/spork-js) · [Python](https://github.com/spork-run/spork-python) · [Go](https://github.com/spork-run/spork-go) · [PHP](https://github.com/spork-run/spork-php) · [Ruby](https://github.com/spork-run/spork-ruby) · [Rust](https://github.com/spork-run/spork-rust)
