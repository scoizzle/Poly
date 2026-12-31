using System.Text.Json;
using System.Text.Json.Nodes;

using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Mcp;

/// <summary>
/// Every tool's structuredContent must satisfy the outputSchema the same server publishes in
/// tools/list. A refusal envelope is validated too, because clients validate both success and error
/// results. The validator is intentionally small and test-only: it supports the JSON Schema keywords
/// these schemas use (type unions, enum, properties/required, items, oneOf, additionalProperties).
/// </summary>
public class OutputSchemaValidationTests {
    private const string Valid = """
        domain SchemaPost
        Product: public entity {
          Total: Number range(0, 100)
          Note: Text optional
        }
        """;

    [Test]
    public async Task EveryTool_HappyAndRefusal_StructuredContentValidatesAgainstPublishedOutputSchema() {
        var root = HostingTestSupport.TempDir();
        var app = Path.Combine(root, "App");
        Directory.CreateDirectory(app);
        await File.WriteAllTextAsync(Path.Combine(app, "C.cs"), """
            namespace Demo;
            public class C {
                public float F(long x) => x;
                public int G() => 1;
            }
            """);

        using var host = await PolyProcess.McpAsync(TimeSpan.FromSeconds(60), options: ["--code-root", root]);
        await host.InitializeAsync();
        var tools = await host.ToolsListAsync();
        var schemas = tools.ToDictionary(
            static tool => tool["name"]!.GetValue<string>(),
            static tool => JsonSerializer.SerializeToElement(tool["outputSchema"]));

        async Task<JsonObject> Call(string tool, JsonObject arguments) {
            var response = await host.CallAsync("tools/call", new JsonObject {
                ["name"] = tool,
                ["arguments"] = arguments,
            });
            var result = response["result"] ?? throw new InvalidOperationException($"No result for {tool}: {response.ToJsonString()}");
            var structured = result["structuredContent"]
                ?? throw new InvalidOperationException($"{tool} returned no structuredContent: {response.ToJsonString()}");
            var value = JsonSerializer.SerializeToElement(structured);
            var errors = SchemaValidator.Validate(schemas[tool], value);
            await Assert.That(errors).IsEmpty()
                .Because($"{tool}: {string.Join("; ", errors)}\nstructuredContent={structured.ToJsonString()}");
            return structured.AsObject();
        }

        // poly_define: apply, edit (data.applied is an array) and refusal.
        await Call("poly_define", new JsonObject { ["poly"] = Valid });
        await Call("poly_define", new JsonObject {
            ["edit"] = """[{"op":"add","parent":"Product","dsl":"Qty: Number default(1)"}]""",
        });
        await Call("poly_define", new JsonObject { ["poly"] = "domain Bad\nBroken: entity {" });

        // poly_check: whole model and element-refusal.
        await Call("poly_check", new JsonObject());
        await Call("poly_check", new JsonObject { ["select"] = "Missing" });

        // poly_inspect: overview and element-refusal.
        await Call("poly_inspect", new JsonObject());
        await Call("poly_inspect", new JsonObject { ["select"] = "Missing" });

        // poly_export: inline content and unknown-format refusal.
        await Call("poly_export", new JsonObject { ["format"] = "dsl", ["inline"] = true });
        await Call("poly_export", new JsonObject { ["format"] = "bogus" });

        // poly_simulate: a scenario and malformed-steps refusal.
        await Call("poly_simulate", new JsonObject { ["steps"] = """[{"op":"list","entity":"Product"}]""" });
        await Call("poly_simulate", new JsonObject { ["steps"] = "not-json" });

        // poly_analyze: findings page and path-refusal envelope.
        await Call("poly_analyze", new JsonObject { ["path"] = "App/C.cs" });
        await Call("poly_analyze", new JsonObject { ["path"] = "../outside.cs" });

        // poly_impact: resolved symbol and path-refusal envelope.
        await Call("poly_impact", new JsonObject { ["symbol"] = "C.G", ["path"] = "App/C.cs" });
        await Call("poly_impact", new JsonObject { ["symbol"] = "C.G", ["path"] = "../outside.cs" });
    }

    /// <summary>The test-only JSON Schema subset used by Poly's published output schemas.</summary>
    private static class SchemaValidator {
        public static List<string> Validate(JsonElement schema, JsonElement value) {
            var errors = new List<string>();
            Check(schema, value, "$", errors);
            return errors;
        }

        private static void Check(JsonElement schema, JsonElement value, string path, List<string> errors) {
            if (schema.ValueKind != JsonValueKind.Object)
                return;

            if (schema.TryGetProperty("oneOf", out var oneOf) && oneOf.ValueKind == JsonValueKind.Array) {
                var matches = 0;
                foreach (var branch in oneOf.EnumerateArray()) {
                    var branchErrors = new List<string>();
                    Check(branch, value, path, branchErrors);
                    if (branchErrors.Count == 0)
                        matches++;
                }
                if (matches != 1)
                    errors.Add($"{path}: expected exactly one oneOf branch, matched {matches}");
            }

            if (schema.TryGetProperty("type", out var type)) {
                string[] types = type.ValueKind switch {
                    JsonValueKind.String => [type.GetString()!],
                    JsonValueKind.Array => type.EnumerateArray().Select(static item => item.GetString()!).ToArray(),
                    _ => [],
                };
                if (types.Length > 0 && !types.Any(candidate => MatchesType(candidate, value))) {
                    errors.Add($"{path}: expected {string.Join("|", types)}, got {Describe(value)}");
                    return;
                }
            }

            if (schema.TryGetProperty("enum", out var allowed) && allowed.ValueKind == JsonValueKind.Array
                && !allowed.EnumerateArray().Any(candidate => JsonEquals(candidate, value))) {
                errors.Add($"{path}: value {value.GetRawText()} is not in enum");
            }

            if (value.ValueKind == JsonValueKind.Object) {
                if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array) {
                    foreach (var name in required.EnumerateArray()) {
                        var property = name.GetString()!;
                        if (!value.TryGetProperty(property, out _))
                            errors.Add($"{path}.{property}: required property missing");
                    }
                }
                var hasProperties = schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object;
                if (hasProperties) {
                    foreach (var property in properties.EnumerateObject()) {
                        if (value.TryGetProperty(property.Name, out var propertyValue))
                            Check(property.Value, propertyValue, $"{path}.{property.Name}", errors);
                    }
                }
                if (schema.TryGetProperty("additionalProperties", out var additional)) {
                    if (additional.ValueKind == JsonValueKind.False) {
                        foreach (var actual in value.EnumerateObject()) {
                            if (!hasProperties || !properties.TryGetProperty(actual.Name, out _))
                                errors.Add($"{path}.{actual.Name}: additional property not allowed");
                        }
                    }
                    else if (additional.ValueKind == JsonValueKind.Object) {
                        foreach (var actual in value.EnumerateObject()) {
                            if (!hasProperties || !properties.TryGetProperty(actual.Name, out _))
                                Check(additional, actual.Value, $"{path}.{actual.Name}", errors);
                        }
                    }
                }
            }

            if (value.ValueKind == JsonValueKind.Array
                && schema.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object) {
                var index = 0;
                foreach (var item in value.EnumerateArray()) {
                    Check(items, item, $"{path}[{index}]", errors);
                    index++;
                }
            }
        }

        private static bool MatchesType(string type, JsonElement value) => type switch {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number
                && (value.TryGetInt64(out _) || (value.TryGetDecimal(out var number) && decimal.Truncate(number) == number)),
            _ => true,
        };

        private static bool JsonEquals(JsonElement left, JsonElement right) {
            if (left.ValueKind != right.ValueKind)
                return false;
            return left.ValueKind switch {
                JsonValueKind.String => left.GetString() == right.GetString(),
                JsonValueKind.Number => left.GetDecimal() == right.GetDecimal(),
                JsonValueKind.True or JsonValueKind.False => left.GetBoolean() == right.GetBoolean(),
                JsonValueKind.Null => true,
                _ => left.GetRawText() == right.GetRawText(),
            };
        }

        private static string Describe(JsonElement value) => value.ValueKind switch {
            JsonValueKind.Object => "object",
            JsonValueKind.Array => "array",
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Null => "null",
            _ => value.ValueKind.ToString(),
        };
    }
}
