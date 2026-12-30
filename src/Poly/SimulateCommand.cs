using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

using System.CommandLine;
using System.CommandLine.Help;

using Poly.Compilation;
using Poly.Diagnostics;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Runtime;

namespace Poly.Hosting;

/// <summary>
/// <c>poly simulate &lt;dir|file&gt; --steps &lt;json&gt;</c>: deterministic multi-domain workspace
/// simulation. Steps are a JSON array of objects with <c>op</c> plus that op's keys:
/// create {domain?, entity, properties?, as?}; invoke {domain?, instanceId, action, args?, as?};
/// drain {}; get {domain?, instanceId}; list {domain?, entity?}; reset {}. Domains default to
/// the primary (first topological) domain. A producer event observable dispatches synchronously
/// in the caller's execution context by default; pass --defer to simulate an external/cross-service
/// outbox relay that holds events until an explicit drain step.
/// </summary>
internal static class SimulateCommand {
    public static Command Create(PolyIo io) {
        var command = new Command("simulate",
            "Run a deterministic multi-domain workspace simulation scenario and print its trace.");
        command.Options.Add(new HelpOption());
        var path = PolyCommand.PathArgument(command, "path", "A .poly file or a directory of *.poly files workspace.");
        command.Arguments.Add(path);
        var steps = new Option<string>("--steps") {
            Description = "JSON array of scenario steps, or @file to read a JSON file.",
            Required = true,
        };
        command.Options.Add(steps);
        var seed = PolyCommand.SeedOption();
        command.Options.Add(seed);
        var target = PolyCommand.TargetOption();
        command.Options.Add(target);
        var defer = new Option<bool>("--defer") {
            Description = "Simulate an external/cross-service outbox relay: hold events until a drain step instead of synchronous in-context delivery.",
        };
        command.Options.Add(defer);
        var format = PolyCommand.FormatOption("Output format: text or json (default text).");
        command.Options.Add(format);
        var outFile = PolyCommand.OutOption("Write the output to this file instead of stdout.");
        command.Options.Add(outFile);

        command.SetAction(parseResult => {
            var stdout = parseResult.InvocationConfiguration.Output ?? Console.Out;
            var stderr = parseResult.InvocationConfiguration.Error ?? Console.Error;
            var pathValue = parseResult.GetValue(path);
            if (string.IsNullOrWhiteSpace(pathValue)) {
                stderr.WriteLine("poly: simulate needs a .poly file or workspace directory.");
                return 1;
            }
            IReadOnlyList<WorkspaceDocument> documents;
            try {
                if (Directory.Exists(pathValue)) {
                    documents = [.. Directory.EnumerateFiles(pathValue, "*.poly", SearchOption.TopDirectoryOnly)
                        .OrderBy(file => file, StringComparer.Ordinal)
                        .Select(file => new WorkspaceDocument(file, File.ReadAllText(file)))];
                }
                else if (File.Exists(pathValue)) {
                    documents = [new WorkspaceDocument(pathValue, File.ReadAllText(pathValue))];
                }
                else {
                    stderr.WriteLine($"poly: no such file or directory: {pathValue}");
                    return 1;
                }
            }
            catch (IOException ex) {
                stderr.WriteLine($"poly: cannot read '{pathValue}': {ex.Message}");
                return 1;
            }
            if (documents.Count == 0) {
                stderr.WriteLine("poly: no .poly files found.");
                return 1;
            }

            var stepsText = parseResult.GetValue(steps) ?? "";
            if (stepsText.Length > 1 && stepsText[0] == '@') {
                var stepsPath = stepsText[1..];
                if (!File.Exists(stepsPath)) {
                    stderr.WriteLine($"poly: no such steps file: {stepsPath}. Check the path after '@'.");
                    return 1;
                }
                try {
                    stepsText = File.ReadAllText(stepsPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    stderr.WriteLine($"poly: cannot read steps file '{stepsPath}': {ex.Message}");
                    return 1;
                }
            }
            else if (!stepsText.TrimStart().StartsWith('[') && File.Exists(stepsText)) {
                stderr.WriteLine($"poly: --steps got a file path '{stepsText}'; pass '@{stepsText}' to read a JSON file.");
                return 1;
            }
            JsonDocument parsedSteps;
            try {
                parsedSteps = JsonDocument.Parse(stepsText);
            }
            catch (JsonException ex) {
                stderr.WriteLine($"poly: invalid steps JSON: {ex.Message}. --steps must be JSON array text, or @file to read a JSON file.");
                return 1;
            }
            using var _ = parsedSteps;
            if (parsedSteps.RootElement.ValueKind != JsonValueKind.Array) {
                stderr.WriteLine("poly: steps must be a JSON array.");
                return 1;
            }

            var seedValue = PolyCommand.LastValue(parseResult, seed);
            var targetValue = PolyCommand.LastValue(parseResult, target);
            using var workspaceSpan = PolyTracing.Start("compile.workspace");
            workspaceSpan?.SetTag("documents", documents.Count);
            workspaceSpan?.SetTag("target", targetValue);
            WorkspaceCompileResult compiled;
            try {
                var compiler = Options.CreateWorkspaceCompiler(seedValue);
                compiled = compiler.Compile(documents, targetValue);
                workspaceSpan?.SetTag("domains", compiled.Documents.Count);
                workspaceSpan?.SetTag("failed", !compiled.Succeeded);
            }
            catch (Exception ex) {
                PolyTracing.RecordException(workspaceSpan, ex);
                throw;
            }
            if (!compiled.Succeeded) {
                foreach (var diagnostic in compiled.Diagnostics) {
                    if (diagnostic.IsError || diagnostic.IsWarning)
                        stderr.WriteLine($"{diagnostic.File}:{diagnostic.Line}:{diagnostic.Column}: " +
                            $"{(diagnostic.IsError ? "error" : "warning")} {diagnostic.Code}: {diagnostic.Message}");
                }
                return 1;
            }

            WorkspaceSimulator simulator;
            try {
                simulator = new WorkspaceSimulator(compiled) {
                    DeliveryMode = parseResult.GetValue(defer)
                        ? WorkspaceDeliveryMode.DeferredExternalRelay
                        : WorkspaceDeliveryMode.Synchronous,
                };
            }
            catch (InvalidOperationException ex) {
                stderr.WriteLine($"poly: {ex.Message}");
                return 1;
            }

            using var simSpan = PolyTracing.Start("simulate");
            simSpan?.SetTag("steps", parsedSteps.RootElement.GetArrayLength());
            simSpan?.SetTag("domains", simulator.DomainIds.Count);
            simSpan?.SetTag("delivery.mode", simulator.DeliveryMode.ToString());
            var trace = Run(simulator, parsedSteps.RootElement);
            simSpan?.SetTag("step.results", trace.Count);
            if (simSpan is not null && trace.FirstOrDefault(static step => !step.Ok) is { } failedStep)
                PolyTracing.RecordError(simSpan, $"step {failedStep.Index} failed: {failedStep.Message}");
            var json = (PolyCommand.LastValue(parseResult, format) ?? "text") == "json";
            var text = json
                ? JsonSerializer.Serialize(new {
                    ok = trace.All(step => step.Ok),
                    domains = simulator.DomainIds,
                    trace = trace.Select(step => new {
                        index = step.Index,
                        op = step.Op,
                        ok = step.Ok,
                        domain = step.Domain,
                        instanceId = step.InstanceId,
                        message = step.Message,
                        failure = step.Failure,
                        subscriptionFacts = step.SubscriptionFacts.Select(fact => new {
                            subscriptionId = fact.SubscriptionId,
                            producerDomain = fact.ProducerDomain,
                            producerEntity = fact.ProducerEntity,
                            producerKey = fact.ProducerKey,
                            version = fact.Version,
                            observableKind = fact.ObservableKind,
                            observableName = fact.ObservableName,
                            idempotencyKey = fact.IdempotencyKey,
                        }),
                        subscriptionDeliveries = step.SubscriptionDeliveries.Select(delivery => new {
                            subscriptionId = delivery.SubscriptionId,
                            producerDomain = delivery.ProducerDomain,
                            producerEntity = delivery.ProducerEntity,
                            producerKey = delivery.ProducerKey,
                            version = delivery.Version,
                            consumerDomain = delivery.ConsumerDomain,
                            consumerEntity = delivery.ConsumerEntity,
                            instanceId = delivery.InstanceId,
                            ok = delivery.Succeeded,
                            failure = delivery.Failure,
                        }),
                    }),
                }, new JsonSerializerOptions { WriteIndented = true })
                : RenderText(trace);

            var outPath = PolyCommand.LastValue(parseResult, outFile);
            if (!string.IsNullOrWhiteSpace(outPath)) {
                try {
                    File.WriteAllText(outPath, text);
                }
                catch (IOException ex) {
                    stderr.WriteLine($"poly: cannot write '{outPath}': {ex.Message}");
                    return 1;
                }
            }
            else {
                stdout.WriteLine(text);
            }
            return trace.All(step => step.Ok) ? 0 : 1;
        });
        return command;
    }

    private sealed record StepView(
        int Index,
        string Op,
        bool Ok,
        string Domain,
        string? InstanceId,
        string Message,
        ModuleFailure? Failure,
        IReadOnlyList<WorkspaceSubscriptionFact> SubscriptionFacts,
        IReadOnlyList<WorkspaceSubscriptionDelivery> SubscriptionDeliveries);

    private static List<StepView> Run(WorkspaceSimulator simulator, JsonElement steps) {
        var trace = new List<StepView>();
        var aliases = new Dictionary<string, (string Domain, string InstanceId)>(StringComparer.Ordinal);
        var primary = simulator.DomainIds[0];
        var index = 0;
        foreach (var step in steps.EnumerateArray()) {
            using var stepSpan = PolyTracing.Start("simulate.step");
            stepSpan?.SetTag("index", index);
            var op = step.TryGetProperty("op", out var opValue) ? opValue.GetString() ?? "" : "";
            var domain = step.TryGetProperty("domain", out var domainValue) && domainValue.ValueKind == JsonValueKind.String
                ? domainValue.GetString()!
                : primary;
            stepSpan?.SetTag("op", op);
            stepSpan?.SetTag("domain", domain);
            StepView view;
            try {
                view = op switch {
                    "create" => CreateStep(simulator, step, domain, index, aliases),
                    "invoke" => InvokeStep(simulator, step, domain, index, aliases),
                    "drain" => DrainStep(simulator, index, domain),
                    "reset" => ResetStep(simulator, index, domain),
                    "get" => GetStep(simulator, step, domain, index, aliases),
                    "list" => ListStep(simulator, step, domain, index),
                    _ => Failure(index, op, domain, null, $"Unknown step op '{op}'. Use create, invoke, drain, reset, get, or list."),
                };
            }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException or FormatException) {
                view = Failure(index, op, domain, null, ex.Message);
            }
            trace.Add(view);
            stepSpan?.SetTag("ok", view.Ok);
            index++;
        }
        return trace;
    }

    private static StepView CreateStep(
        WorkspaceSimulator simulator, JsonElement step, string domain, int index,
        Dictionary<string, (string, string)> aliases) {
        var entity = RequiredString(step, "entity");
        var properties = ReadObject(step, "properties");
        var result = simulator.Create(domain, entity, properties);
        if (result.Succeeded && result.InstanceId is { } id
            && step.TryGetProperty("as", out var alias) && alias.GetString() is { Length: > 0 } name)
            aliases[name] = (domain, id);
        return FromStep(index, "create", result);
    }

    private static StepView InvokeStep(
        WorkspaceSimulator simulator, JsonElement step, string domain, int index,
        Dictionary<string, (string, string)> aliases) {
        var (resolvedDomain, instanceId) = Resolve(step, "instanceId", domain, aliases);
        var action = RequiredString(step, "action");
        var args = ReadObject(step, "args");
        var result = simulator.Invoke(resolvedDomain, instanceId, action, args);
        if (result.Succeeded && step.TryGetProperty("as", out var alias) && alias.GetString() is { Length: > 0 } name
            && result.InstanceId is { } returned)
            aliases[name] = (resolvedDomain, returned);
        return FromStep(index, "invoke", result);
    }

    private static StepView DrainStep(WorkspaceSimulator simulator, int index, string domain) {
        var deliveries = simulator.Drain();
        var failed = deliveries.Count(delivery => !delivery.Succeeded);
        return new StepView(index, "drain", true, domain, null,
            deliveries.Count == 0
                ? "No pending external relay subscription facts."
                : $"Delivered {deliveries.Count - failed} receiver(s); {failed} failed.",
            null, [], deliveries);
    }

    private static StepView ResetStep(WorkspaceSimulator simulator, int index, string domain) {
        simulator.Reset();
        return new StepView(index, "reset", true, domain, null, "Workspace simulation state cleared.", null, [], []);
    }

    private static StepView GetStep(
        WorkspaceSimulator simulator, JsonElement step, string domain, int index,
        Dictionary<string, (string, string)> aliases) {
        var (resolvedDomain, instanceId) = Resolve(step, "instanceId", domain, aliases);
        var snapshot = simulator.FindInstance(resolvedDomain, instanceId);
        if (snapshot is null)
            return Failure(index, "get", resolvedDomain, instanceId,
                $"Instance '{instanceId}' not found in domain '{resolvedDomain}'.");
        var properties = snapshot.Properties
            .Where(pair => pair.Value is not IDictionary<string, object?>)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={System.Convert.ToString(pair.Value, CultureInfo.InvariantCulture)}");
        return new StepView(index, "get", true, resolvedDomain, instanceId,
            $"{snapshot.EntityName} [{snapshot.Stage ?? "(none)"}]: {string.Join(", ", properties)}",
            null, [], []);
    }

    private static StepView ListStep(WorkspaceSimulator simulator, JsonElement step, string domain, int index) {
        var entity = step.TryGetProperty("entity", out var entityValue) ? entityValue.GetString() : null;
        if (!simulator.DomainIds.Contains(domain, StringComparer.OrdinalIgnoreCase))
            return Failure(index, "list", domain, null, $"Domain '{domain}' is not in the workspace.");
        var instances = simulator.Instances(domain)
            .Where(instance => entity is null || string.Equals(instance.EntityName, entity, StringComparison.Ordinal))
            .Select(instance => $"{instance.EntityName}:{instance.Id}")
            .ToList();
        return new StepView(index, "list", true, domain, null,
            instances.Count == 0 ? "No instances." : string.Join(", ", instances), null, [], []);
    }

    private static (string Domain, string InstanceId) Resolve(
        JsonElement step, string property, string defaultDomain,
        Dictionary<string, (string Domain, string InstanceId)> aliases) {
        var raw = RequiredString(step, property);
        if (aliases.TryGetValue(raw, out var aliased))
            return aliased;
        return (defaultDomain, raw);
    }

    private static StepView FromStep(int index, string op, WorkspaceSimStep step) =>
        new(index, op, step.Succeeded && !step.HasSubscriptionDeliveryFailure, step.Domain, step.InstanceId,
            step.HasSubscriptionDeliveryFailure ? $"{step.Message} Subscription delivery failed." : step.Message ?? "",
            step.Failure, step.SubscriptionFacts, step.SubscriptionDeliveries);

    private static StepView Failure(int index, string op, string domain, string? instanceId, string message) =>
        new(index, op, false, domain, instanceId, message, null, [], []);

    private static string RequiredString(JsonElement step, string name) {
        if (!step.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidOperationException($"Step is missing string key '{name}'.");
        return value.GetString()!;
    }

    private static IReadOnlyDictionary<string, object?>? ReadObject(JsonElement step, string name) {
        if (!step.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"Step key '{name}' must be a JSON object.");
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            result[property.Name] = ConvertValue(property.Value);
        return result;
    }

    private static object? ConvertValue(JsonElement value) => value.ValueKind switch {
        JsonValueKind.Object => value.EnumerateObject()
            .ToDictionary(property => property.Name, property => ConvertValue(property.Value), StringComparer.Ordinal),
        JsonValueKind.Array => value.EnumerateArray().Select(ConvertValue).ToList(),
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var integer) ? integer : value.GetDecimal(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static string RenderText(IReadOnlyList<StepView> trace) {
        var lines = new List<string>();
        foreach (var step in trace) {
            lines.Add($"{step.Index}: {step.Op} [{step.Domain}] {(step.Ok ? "ok" : "failed")}: {step.Message}");
            if (step.Failure is { } failure)
                lines.Add($"   failure {failure.Kind} at {failure.ElementPath ?? "-"}: {failure.Message}");
            foreach (var fact in step.SubscriptionFacts) {
                lines.Add($"   subscription {fact.SubscriptionId} {fact.ProducerDomain}.{fact.ProducerEntity} " +
                    $"key={fact.ProducerKey} version={fact.Version} id={fact.FactId}");
            }
            foreach (var delivery in step.SubscriptionDeliveries) {
                lines.Add($"   delivery {delivery.SubscriptionId} -> " +
                    $"{delivery.ConsumerDomain}.{delivery.ConsumerEntity} " +
                    $"instance={delivery.InstanceId ?? "-"} {(delivery.Succeeded ? "ok" : "failed")}" +
                    (delivery.Message is null ? "" : $": {delivery.Message}"));
            }
        }
        return string.Join('\n', lines);
    }

}
