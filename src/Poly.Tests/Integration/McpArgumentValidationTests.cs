using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;

using ModelContextProtocol.Server;

using Poly.Mcp;
using Poly.Mcp.Surface;

namespace Poly.Tests.Integration;

/// <summary>
/// The caller-error filter in process: each tool's published <c>inputSchema</c> maps to an argument spec, the
/// validator reports the first defect, and the exception boundary keeps binder failures apart from defects.
/// The wire proof is <c>Poly.IntegrationTests.Mcp.McpProtocolTests</c>.
/// </summary>
public class McpArgumentValidationTests {
    /// <summary>N1: a missing workspace is reported only when every other argument is well-formed.</summary>
    [Test]
    public async Task Validator_MissingWorkspace_DoesNotMaskAnotherDefect() {
        var spec = ArgumentSpecCatalog.For(ToolFor("poly_simulate"));
        var outcome = ArgumentValidator.Validate("poly_simulate",
            Args(("steps", JsonSerializer.SerializeToElement(42))), spec, ArgumentLimits.Registry);

        await Assert.That(outcome.InsertEmptyWorkspace).IsFalse()
            .Because("a wrong-typed steps must be reported, not masked by the missing-workspace insert");
        await Assert.That(outcome.Verdict?.ErrorCode).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(outcome.Verdict!.Value.Message).Contains("steps");
    }

    /// <summary>
    /// A1: only the SDK binder's two shapes are caller errors. A bare ArgumentException from a
    /// tool body is a real defect and must stay loud.
    /// </summary>
    [Test]
    public async Task Boundary_MapsBinderExceptionsToInvalidArgument_KeepsInternalErrorForDefects() {
        // The exact shape the SDK binder throws (#533: "… (Parameter 'arguments')").
        await AssertCodeAsync(
            new ArgumentException("The arguments dictionary is missing a value for the required parameter 'workspace'.", "arguments"),
            "INVALID_ARGUMENT");
        await AssertCodeAsync(new JsonException("The JSON value could not be converted to System.Boolean."), "INVALID_ARGUMENT");
        await AssertCodeAsync(new ArgumentException("boom"), "INTERNAL_ERROR");
        await AssertCodeAsync(new InvalidOperationException("boom"), "INTERNAL_ERROR");
        await AssertCodeAsync(new NullReferenceException("boom"), "INTERNAL_ERROR");
    }

    /// <summary>A6: the Handle seam logs a binder failure at Warning naming the tool.</summary>
    [Test]
    public async Task BinderFailure_IsLoggedAsAWarning_NamingTheTool() {
        var logger = new RecordingLogger();
        var result = ToolExceptionBoundary.Handle(
            new ArgumentException("The arguments dictionary is missing a value for the required parameter 'workspace'.", "arguments"),
            "poly_define",
            logger);

        await Assert.That(result.StructuredContent!.Value.GetProperty("errorCode").GetString()).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(logger.Entries[0].Message).Contains("poly_define");

        var defect = new RecordingLogger();
        ToolExceptionBoundary.Handle(new InvalidOperationException("boom"), "poly_define", defect);
        await Assert.That(defect.Entries[0].Level).IsEqualTo(LogLevel.Error);
    }

    [Test]
    public async Task LimitExceeded_IsInvalidArgumentNamingTheLimit() {
        var spec = new[] {
            new ArgumentSpec("poly", new HashSet<string>(StringComparer.Ordinal) { "string" }, Required: false),
            new ArgumentSpec("steps", new HashSet<string>(StringComparer.Ordinal) { "array" }, Required: false),
        };
        var limits = new Dictionary<(string Tool, string Argument), ArgumentLimit> {
            [("poly_define", "poly")] = new(MaxChars: 8, MaxItems: null),
            [("poly_define", "steps")] = new(MaxChars: null, MaxItems: 2),
        };

        var characters = ArgumentValidator.Validate("poly_define",
            Args(("poly", JsonSerializer.SerializeToElement(new string('x', 40)))), spec, limits);
        await Assert.That(characters.Verdict!.Value.ErrorCode).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(characters.Verdict!.Value.Message).Contains("poly");
        await Assert.That(characters.Verdict!.Value.Message).Contains("40");
        await Assert.That(characters.Verdict!.Value.Message).Contains("8");

        // MaxItems is measured on the raw JSON array, before any binder sees it.
        var items = ArgumentValidator.Validate("poly_define",
            Args(("steps", JsonSerializer.SerializeToElement(new[] { 1, 2, 3 }))), spec, limits);
        await Assert.That(items.Verdict!.Value.ErrorCode).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(items.Verdict!.Value.Message).Contains("3");
        await Assert.That(items.Verdict!.Value.Message).Contains("2");

        // The shipped registry is empty: a 1 MB document is not rejected.
        var big = ArgumentValidator.Validate("poly_define",
            Args(("poly", JsonSerializer.SerializeToElement(new string('x', 1 << 20)))), spec, ArgumentLimits.Registry);
        await Assert.That(big.Verdict.HasValue).IsFalse()
            .Because("G-09 owns the first registry entry; until it lands the registry rejects nothing");
    }

    /// <summary>
    /// S-a (N2): every parameter that is nullable in the signature has a published schema that
    /// accepts JSON null, so an explicit null on a nullable optional string is a valid call.
    /// </summary>
    [Test]
    public async Task ToolSignatures_NullableParameters_AcceptExplicitNull() {
        var nullability = new NullabilityInfoContext();
        foreach (var method in typeof(PolySurfaceTools).GetMethods()) {
            var attribute = method.GetCustomAttribute<McpServerToolAttribute>();
            if (attribute?.Name is null)
                continue;
            var spec = ArgumentSpecCatalog.For(ToolFor(attribute.Name));
            foreach (var parameter in method.GetParameters()) {
                if (nullability.Create(parameter).WriteState != NullabilityState.Nullable)
                    continue;
                var argument = spec.Single(candidate => candidate.Name == parameter.Name);
                await Assert.That(argument.JsonTypes.Contains("null")).IsTrue()
                    .Because($"{attribute.Name}.{parameter.Name} is nullable in the signature, so its published schema must accept null");
            }
        }
    }

    /// <summary>
    /// N2: an explicit null is valid on a nullable string and invalid on a non-nullable boolean,
    /// which is the line between "absent-like" and "wrong type".
    /// </summary>
    [Test]
    public async Task Validator_AcceptsNullOnANullableString_RejectsNullOnABoolean() {
        var check = ArgumentSpecCatalog.For(ToolFor("poly_check"));
        var accepted = ArgumentValidator.Validate("poly_check",
            Args(("select", JsonSerializer.SerializeToElement((string?)null))), check, ArgumentLimits.Registry);
        await Assert.That(accepted.Verdict.HasValue).IsFalse()
            .Because("poly_check.select is a nullable string; an explicit null is a valid whole-model check");

        var simulate = ArgumentSpecCatalog.For(ToolFor("poly_simulate"));
        var resetNull = ArgumentValidator.Validate("poly_simulate",
            Args(
                ("workspace", JsonSerializer.SerializeToElement("ws")),
                ("steps", JsonSerializer.SerializeToElement("[]")),
                ("reset", JsonSerializer.SerializeToElement((bool?)null))),
            simulate, ArgumentLimits.Registry);
        await Assert.That(resetNull.Verdict?.ErrorCode).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(resetNull.Verdict!.Value.Message).Contains("reset");
        await Assert.That(resetNull.Verdict!.Value.Message).Contains("boolean");

        var define = ArgumentSpecCatalog.For(ToolFor("poly_define"));
        var applyNull = ArgumentValidator.Validate("poly_define",
            Args(
                ("workspace", JsonSerializer.SerializeToElement("ws")),
                ("poly", JsonSerializer.SerializeToElement("domain V2")),
                ("apply", JsonSerializer.SerializeToElement((bool?)null))),
            define, ArgumentLimits.Registry);
        await Assert.That(applyNull.Verdict?.ErrorCode).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(applyNull.Verdict!.Value.Message).Contains("apply");
    }

    /// <summary>S-b (N3): two wrong types in one call report the first in parameter order.</summary>
    [Test]
    public async Task Validator_TwoWrongTypes_ReportsParameterOrder() {
        var spec = new[] {
            new ArgumentSpec("first", new HashSet<string>(StringComparer.Ordinal) { "string" }, Required: false),
            new ArgumentSpec("second", new HashSet<string>(StringComparer.Ordinal) { "string" }, Required: false),
        };
        var outcome = ArgumentValidator.Validate("synthetic",
            Args(("first", JsonSerializer.SerializeToElement(true)), ("second", JsonSerializer.SerializeToElement(true))),
            spec, ArgumentLimits.Registry);

        await Assert.That(outcome.Verdict!.Value.Message).Contains("first");
        await Assert.That(outcome.Verdict!.Value.Message).DoesNotContain("second");
    }

    /// <summary>
    /// N3: adjacent precedence pairs. Unknown beats a limit; a limit beats a missing required
    /// argument; a missing required argument beats a wrong kind; a wrong kind beats the
    /// missing-workspace insert, which is the last resort.
    /// </summary>
    [Test]
    public async Task Validator_ReportsTheFirstPrecedenceCategory() {
        var check = ArgumentSpecCatalog.For(ToolFor("poly_check"));
        var limits = new Dictionary<(string Tool, string Argument), ArgumentLimit> {
            [("poly_check", "select")] = new(MaxChars: 8, MaxItems: null),
            [("poly_export", "inline")] = new(MaxChars: 3, MaxItems: null),
        };

        var unknownAndLimit = ArgumentValidator.Validate("poly_check",
            Args(("select", JsonSerializer.SerializeToElement(new string('x', 40))), ("bogus", JsonSerializer.SerializeToElement(1))),
            check, limits);
        await Assert.That(unknownAndLimit.Verdict!.Value.ErrorCode).IsEqualTo("UNKNOWN_ARGUMENT");

        var export = ArgumentSpecCatalog.For(ToolFor("poly_export"));

        var limitAndMissing = ArgumentValidator.Validate("poly_export",
            Args(("workspace", JsonSerializer.SerializeToElement("ws")), ("inline", JsonSerializer.SerializeToElement("toolong"))),
            export, limits);
        await Assert.That(limitAndMissing.Verdict!.Value.ErrorCode).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(limitAndMissing.Verdict!.Value.Message).Contains("inline");

        var missingAndKind = ArgumentValidator.Validate("poly_export",
            Args(("workspace", JsonSerializer.SerializeToElement("ws")), ("inline", JsonSerializer.SerializeToElement("yes"))),
            export, ArgumentLimits.Registry);
        await Assert.That(missingAndKind.Verdict!.Value.ErrorCode).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(missingAndKind.Verdict!.Value.Message).Contains("format");

        // A valid workspace with a missing format takes the missing-required branch and names format.
        var missingFormat = ArgumentValidator.Validate("poly_export",
            Args(("workspace", JsonSerializer.SerializeToElement("ws"))), export, ArgumentLimits.Registry);
        await Assert.That(missingFormat.Verdict!.Value.ErrorCode).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(missingFormat.Verdict!.Value.Message).Contains("format");

        var simulate = ArgumentSpecCatalog.For(ToolFor("poly_simulate"));
        var kindBeforeWorkspace = ArgumentValidator.Validate("poly_simulate",
            Args(("steps", JsonSerializer.SerializeToElement(42))), simulate, ArgumentLimits.Registry);
        await Assert.That(kindBeforeWorkspace.Verdict!.Value.ErrorCode).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(kindBeforeWorkspace.Verdict!.Value.Message).Contains("steps");
        await Assert.That(kindBeforeWorkspace.InsertEmptyWorkspace).IsFalse();

        // Workspace is optional on every core tool, so a call with only its required arguments
        // passes the pre-binder validation and reaches the tool body's implicit default workspace.
        var onlyFormat = ArgumentValidator.Validate("poly_export",
            Args(("format", JsonSerializer.SerializeToElement("dsl"))), export, ArgumentLimits.Registry);
        await Assert.That(onlyFormat.Verdict.HasValue).IsFalse();
        await Assert.That(onlyFormat.InsertEmptyWorkspace).IsFalse();
    }

    /// <summary>N4: the schema map fails closed on every shape it cannot read.</summary>
    [Test]
    public async Task ArgumentSpecCatalog_ThrowsOnAnUnmappableSchema() {
        await Assert.That(() => ArgumentSpecCatalog.Map("noProperties",
            JsonDocument.Parse("""{"type":"object"}""").RootElement)).Throws<InvalidOperationException>();
        await Assert.That(() => ArgumentSpecCatalog.Map("noType",
            JsonDocument.Parse("""{"type":"object","properties":{"x":{"description":"x"}}}""").RootElement)).Throws<InvalidOperationException>();
        await Assert.That(() => ArgumentSpecCatalog.Map("unpublishedRequired",
            JsonDocument.Parse("""{"type":"object","properties":{"x":{"type":"string"}},"required":["y"]}""").RootElement)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Validator_RejectsEveryWrongJsonKind_WithTheExpectedType() {
        var tools = typeof(PolySurfaceTools).GetMethods()
            .Select(method => (Method: method, Attribute: method.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(pair => pair.Attribute?.Name is not null)
            .ToList();
        await Assert.That(tools.Count).IsEqualTo(5);

        foreach (var (method, attribute) in tools) {
            var tool = PolySurfaceTools.McpTools().Single(candidate => candidate.ProtocolTool.Name == attribute!.Name);
            var spec = ArgumentSpecCatalog.For(tool);
            foreach (var argument in spec) {
                var wrong = WrongValue(argument.JsonTypes);
                if (wrong is null)
                    continue;

                var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var required in spec.Where(required => required.Required))
                    arguments[required.Name] = ValidValue(required.JsonTypes);
                arguments[argument.Name] = wrong.Value;

                var outcome = ArgumentValidator.Validate(tool.ProtocolTool.Name, arguments, spec, ArgumentLimits.Registry);
                await Assert.That(outcome.Verdict?.ErrorCode).IsEqualTo("INVALID_ARGUMENT")
                    .Because($"{attribute!.Name}.{argument.Name} must reject {wrong.Value.ValueKind}");
                await Assert.That(outcome.Verdict!.Value.Message).Contains(argument.Name);
                await Assert.That(outcome.Verdict!.Value.Message).Contains(ExpectedWord(argument.JsonTypes));
            }
        }
    }

    /// <summary>Every advertised tool carries annotations with a title and an output schema: the wire's
    /// <c>tools/list</c> serializes these protocol tools as they are.</summary>
    [Test]
    public async Task McpTools_EachCarriesAnnotationsTitleAndOutputSchema() {
        var tools = PolySurfaceTools.McpTools().Select(tool => tool.ProtocolTool).ToList();

        await Assert.That(tools.Count).IsEqualTo(5);
        foreach (var tool in tools) {
            await Assert.That(tool.Annotations).IsNotNull().Because(tool.Name);
            await Assert.That(tool.Annotations!.Title).IsNotNull().Because(tool.Name);
            await Assert.That(tool.OutputSchema).IsNotNull().Because(tool.Name);
        }

        var expected = new Dictionary<string, (bool ReadOnly, bool Destructive, bool Idempotent, bool OpenWorld)> {
            ["poly_define"] = (false, true, false, false),
            ["poly_check"] = (true, false, true, false),
            ["poly_inspect"] = (true, false, true, false),
            ["poly_export"] = (false, true, true, false),
            ["poly_simulate"] = (false, true, false, false),
        };
        foreach (var tool in tools) {
            var want = expected[tool.Name];
            await Assert.That(tool.Annotations!.ReadOnlyHint).IsEqualTo(want.ReadOnly).Because(tool.Name);
            await Assert.That(tool.Annotations.DestructiveHint).IsEqualTo(want.Destructive).Because(tool.Name);
            await Assert.That(tool.Annotations.IdempotentHint).IsEqualTo(want.Idempotent).Because(tool.Name);
            await Assert.That(tool.Annotations.OpenWorldHint).IsEqualTo(want.OpenWorld).Because(tool.Name);
        }
    }

    private static async Task AssertCodeAsync(Exception exception, string code) {
        var result = ToolExceptionBoundary.Failure(exception);
        await Assert.That(result.StructuredContent!.Value.GetProperty("errorCode").GetString()).IsEqualTo(code)
            .Because($"{exception.GetType().Name}: {exception.Message}");
    }

    private static McpServerTool ToolFor(string name) =>
        PolySurfaceTools.McpTools().Single(tool => tool.ProtocolTool.Name == name);

    private static Dictionary<string, JsonElement> Args(params (string Name, JsonElement Value)[] entries) =>
        entries.ToDictionary(entry => entry.Name, entry => entry.Value, StringComparer.Ordinal);

    private static JsonElement? WrongValue(IReadOnlySet<string> types) {
        if (!types.Contains("string"))
            return JsonSerializer.SerializeToElement("wrong");
        if (!types.Contains("boolean"))
            return JsonSerializer.SerializeToElement(true);
        if (!types.Contains("number") && !types.Contains("integer"))
            return JsonSerializer.SerializeToElement(1);
        if (!types.Contains("object"))
            return JsonSerializer.SerializeToElement(new JsonObject());
        if (!types.Contains("array"))
            return JsonSerializer.SerializeToElement(new JsonArray());
        return null;
    }

    private static JsonElement ValidValue(IReadOnlySet<string> types) {
        if (types.Contains("string"))
            return JsonSerializer.SerializeToElement("x");
        if (types.Contains("boolean"))
            return JsonSerializer.SerializeToElement(true);
        if (types.Contains("number") || types.Contains("integer"))
            return JsonSerializer.SerializeToElement(1);
        if (types.Contains("object"))
            return JsonSerializer.SerializeToElement(new JsonObject());
        if (types.Contains("array"))
            return JsonSerializer.SerializeToElement(new JsonArray());
        return JsonSerializer.SerializeToElement((string?)null);
    }

    private static string ExpectedWord(IReadOnlySet<string> types) {
        if (types.Contains("string"))
            return "string";
        if (types.Contains("boolean"))
            return "boolean";
        if (types.Contains("number") || types.Contains("integer"))
            return "number";
        if (types.Contains("object"))
            return "object";
        if (types.Contains("array"))
            return "array";
        return "null";
    }

    private sealed class RecordingLogger : ILogger {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}