using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Spork;
using Xunit;

namespace Spork.Tests
{
    /// <summary>Checks the generated models and constants against openapi.snapshot.json.</summary>
    public class SpecTests
    {
        private static JsonDocument LoadSpec()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "openapi.snapshot.json"))) dir = dir.Parent;
            Assert.NotNull(dir);
            return JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir!.FullName, "openapi.snapshot.json")));
        }

        private static readonly Assembly Sdk = typeof(SporkClient).Assembly;

        [Fact]
        public void EveryJsonResponseExampleDeserializesIntoItsModel()
        {
            using var spec = LoadSpec();
            var checkedCount = 0;
            foreach (var path in spec.RootElement.GetProperty("paths").EnumerateObject())
            {
                foreach (var op in path.Value.EnumerateObject())
                {
                    if (!op.Value.TryGetProperty("responses", out var responses)) continue;
                    foreach (var resp in responses.EnumerateObject())
                    {
                        if (!resp.Value.TryGetProperty("content", out var content)) continue;
                        if (!content.TryGetProperty("application/json", out var json)) continue;
                        if (!json.TryGetProperty("example", out var example)) continue;
                        if (!json.TryGetProperty("schema", out var schema) || !schema.TryGetProperty("$ref", out var r)) continue;
                        var name = r.GetString()!.Split('/').Last();
                        var type = Sdk.GetType("Spork." + name);
                        if (type == null) continue; // schema not exposed by the SDK
                        var value = JsonSerializer.Deserialize(example.GetRawText(), type, SporkClient.Json);
                        Assert.NotNull(value);
                        checkedCount++;
                    }
                }
            }
            Assert.True(checkedCount >= 10, $"only {checkedCount} examples checked");
        }

        [Fact]
        public void GeneratedModelsCoverEverySpecProperty()
        {
            using var spec = LoadSpec();
            var schemas = spec.RootElement.GetProperty("components").GetProperty("schemas");
            foreach (var schema in schemas.EnumerateObject())
            {
                var type = Sdk.GetType("Spork." + schema.Name);
                if (type == null || !schema.Value.TryGetProperty("properties", out var props)) continue;
                var names = new HashSet<string>(type.GetProperties()
                    .Select(p => p.GetCustomAttribute<System.Text.Json.Serialization.JsonPropertyNameAttribute>()?.Name)
                    .Where(n => n != null)!);
                foreach (var p in props.EnumerateObject())
                {
                    Assert.True(names.Contains(p.Name), $"{schema.Name}.{p.Name} missing from the generated model");
                }
            }
        }

        [Fact]
        public void ConstantsCoverRequestEnums()
        {
            using var spec = LoadSpec();
            var schemas = spec.RootElement.GetProperty("components").GetProperty("schemas");
            string[] Enum(string schema, string prop)
            {
                var s = schemas.GetProperty(schema).GetProperty("properties").GetProperty(prop);
                if (s.TryGetProperty("items", out var items)) s = items;
                return s.GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).ToArray();
            }
            string[] Consts(Type t) => t.GetFields().Select(f => (string)f.GetRawConstantValue()!).ToArray();

            Assert.Equal(Enum("TestWebhookRequest", "webhook_format"), Consts(typeof(WebhookFormats)));
            Assert.Equal(Enum("GenerateImageRequest", "resolution"), Consts(typeof(Resolutions)));
            Assert.Equal(Enum("HtmlToPdfRequest", "media"), Consts(typeof(MediaTypes)));
            Assert.Equal(Enum("TransformImageRequest", "watermark_position"), Consts(typeof(WatermarkPositions)));
            Assert.Equal(Enum("RemoveBackgroundRequest", "size"), Consts(typeof(BgRemoveSizes)));
            Assert.Equal(Enum("RemoveBackgroundRequest", "type"), Consts(typeof(BgRemoveSubjects)));
            Assert.Equal(Enum("GetBalanceResponse", "tier"), Consts(typeof(Tiers)));
            Assert.Equal("4k", BgRemoveSizes.Size4K);
            Assert.Equal("50MP", BgRemoveSizes.Size50MP);
            Assert.Equal("google_chat", WebhookFormats.GoogleChat);
        }

        [Fact]
        public void ErrorResponseIsGenerated()
        {
            var e = JsonSerializer.Deserialize<ErrorResponse>("{\"error\":\"insufficient_credits\",\"message\":\"m\",\"required_credits\":5}", SporkClient.Json)!;
            Assert.Equal("insufficient_credits", e.Error);
            Assert.Equal(5, e.RequiredCredits);
        }
    }
}
