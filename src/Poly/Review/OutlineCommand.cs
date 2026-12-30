using System.CommandLine;
using System.CommandLine.Help;

using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Queries;
using Poly.Extensions.Storage;
using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Hosting.Conversions;

namespace Poly.Hosting.Review;

/// <summary>
/// <c>poly outline</c>: a compact type/member/stage outline for a C# source package or a
/// <c>.poly</c> domain file. C# uses the same Roslyn package request as <c>poly conversions</c>
/// and <c>poly analyze</c>; a domain uses the loaded domain model, never a second parser.
/// </summary>
internal static class OutlineCommand {
    internal static Command Create() {
        var command = new Command("outline",
            "List types, members, stages and signatures for a C# source package or a .poly domain file.");
        command.Options.Add(new HelpOption());

        var path = PolyCommand.PathArgument(command, "path", "A C# file, .csproj or directory, or a .poly file or a directory of .poly files.");
        command.Arguments.Add(path);

        var format = PolyCommand.FormatOption("Output format: text or json (default text).");
        var symbol = PolyCommand.ValueOption("--symbol", "Only this symbol and its direct members (exact name or container name).");
        var framework = PolyCommand.ValueOption("--framework", "Target framework to evaluate a .csproj for; needed when it has several.");
        var references = PolyCommand.ValueOption("--reference", "Assembly, or directory of assemblies, a C# file or directory compiles against (repeatable).");
        var langVersion = PolyCommand.ValueOption("--lang-version", "C# language version of a file or directory.");
        var defines = PolyCommand.ValueOption("--define", "Preprocessor symbol for a file or directory (repeatable).");
        foreach (var option in (Option[])[format, symbol, framework, references, langVersion, defines])
            command.Options.Add(option);

        command.SetAction(async (parseResult, cancellationToken) => {
            var stdout = parseResult.InvocationConfiguration.Output;
            var stderr = parseResult.InvocationConfiguration.Error;
            var pathValue = parseResult.GetValue(path)!;
            var outputFormat = ReviewCommandSupport.Format(parseResult, format);
            var symbolValue = PolyCommand.LastValue(parseResult, symbol);
            try {
                IReadOnlyList<ReviewOutlineItem> items;
                if (IsPolyInput(pathValue)) {
                    items = OutlinePoly(pathValue, cancellationToken);
                }
                else {
                    var input = new PackageInput(pathValue) {
                        Language = PackageInput.CSharp,
                        Framework = PolyCommand.LastValue(parseResult, framework),
                        References = parseResult.GetValue(references) ?? [],
                        LangVersion = PolyCommand.LastValue(parseResult, langVersion),
                        Defines = parseResult.GetValue(defines) ?? [],
                    };
                    var request = await ReviewCommandSupport.CSharpRequestAsync(input, cancellationToken);
                    var outline = CSharpReviewQueries.Outline(request, cancellationToken);
                    items = [.. outline.Select(ReviewCommandSupport.ToReviewItem)];
                }
                if (symbolValue is not null)
                    items = [.. items.Where(item => MatchesSymbol(item, symbolValue))];
                stdout.Write(outputFormat == ReviewCommandSupport.JsonFormat
                    ? ReviewCommandSupport.OutlineJson(items)
                    : ReviewCommandSupport.OutlineText(items));
                return 0;
            }
            catch (PackageInputException ex) {
                return ReviewCommandSupport.UsageError(stderr, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException) {
                return ReviewCommandSupport.UsageError(stderr, ex.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                stderr.WriteLine("poly: cancelled.");
                return 2;
            }
        });
        return command;
    }

    private static bool IsPolyInput(string path) {
        if (File.Exists(path))
            return path.EndsWith(".poly", StringComparison.OrdinalIgnoreCase);
        if (!Directory.Exists(path))
            return false;
        var hasPoly = Directory.EnumerateFiles(path, "*.poly", SearchOption.TopDirectoryOnly).Any();
        var hasCSharp = Directory.EnumerateFiles(path, "*.cs", SearchOption.AllDirectories).Any()
            || Directory.EnumerateFiles(path, "*.csproj", SearchOption.AllDirectories).Any();
        return hasPoly && !hasCSharp;
    }

    private static IReadOnlyList<ReviewOutlineItem> OutlinePoly(string path, CancellationToken cancellationToken) {
        var items = new List<ReviewOutlineItem>();
        if (File.Exists(path)) {
            var compiler = Options.CreateCompiler(seed: null);
            var result = compiler.Analyze(File.ReadAllText(path), path, cancellationToken);
            var analyzed = RequireResult(result, path);
            AddDomain(items, path, analyzed);
            AddCommitGroups(items, [(analyzed, path)]);
            return items;
        }

        var documents = Directory.EnumerateFiles(path, "*.poly", SearchOption.TopDirectoryOnly)
            .OrderBy(static file => file, StringComparer.Ordinal)
            .Select(static file => new WorkspaceDocument(file, File.ReadAllText(file)))
            .ToList();
        if (documents.Count == 0)
            throw new PackageInputException($"no .poly files found: {path}");
        var workspace = Options.CreateWorkspaceCompiler(seed: null);
        var analyzedUnits = new List<(CompileResult Result, string File)>();
        foreach (var result in workspace.Analyze(documents, cancel: cancellationToken).Documents) {
            cancellationToken.ThrowIfCancellationRequested();
            var analyzed = RequireResult(result, result.File);
            AddDomain(items, result.File, analyzed);
            analyzedUnits.Add((analyzed, result.File));
        }
        AddCommitGroups(items, analyzedUnits);
        return items;
    }

    private static CompileResult RequireResult(CompileResult result, string file) {
        if (result.Domain is null || result.Diagnostics.Any(static diagnostic => diagnostic.IsError)) {
            var errors = string.Join("; ", result.Diagnostics.Where(static diagnostic => diagnostic.IsError)
                .Select(static diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));
            throw new PackageInputException($"{file}: cannot outline: {errors}");
        }
        return result;
    }

    private static void AddCommitGroups(
        List<ReviewOutlineItem> items,
        IReadOnlyList<(CompileResult Result, string File)> units) {
        var entriesById = new Dictionary<string, SubscriptionPlanEntry>(StringComparer.Ordinal);
        var groups = new List<(CommitGroupPlanEntry Group, string File)>();
        var producerFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (result, file) in units) {
            if (result.Domain is not { } domain || result.Analysis is null)
                continue;
            producerFiles.TryAdd(domain.Name, file);
            var subscriptionPlan = result.Analysis.GetMetadata<DomainSubscriptionPlanMetadata>(domain);
            if (subscriptionPlan is not null) {
                foreach (var entry in subscriptionPlan.Entries)
                    entriesById.TryAdd(entry.SubscriptionId, entry);
            }
            var commitPlan = result.Analysis.GetMetadata<CommitGroupPlanMetadata>(domain);
            if (commitPlan is null)
                continue;
            foreach (var group in commitPlan.CommitGroups)
                groups.Add((group, file));
        }
        foreach (var group in groups
                     .GroupBy(item => item.Group.CommitGroup, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal)) {
            var plans = group.Select(item => item.Group).ToList();
            var first = plans[0];
            var ordered = plans
                .SelectMany(plan => plan.SubscriptionIds)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .Select(id => entriesById.GetValueOrDefault(id))
                .Where(entry => entry is not null)
                .Select(entry => entry!)
                .ToList();
            var file = producerFiles.TryGetValue(first.ProducerDomainName, out var producerFile)
                ? producerFile
                : group.First().File;
            var steps = ordered.Select(entry => {
                var consumer = entry.ConsumerStageName is { Length: > 0 } stage
                    ? $"{entry.ConsumerDomainName}.{entry.ConsumerEntityName}.{stage}"
                    : $"{entry.ConsumerDomainName}.{entry.ConsumerEntityName}";
                var carried = entry.CarriedFields.Count == 0 ? "" : $" carried=[{string.Join(",", entry.CarriedFields)}]";
                return $"{entry.SubscriptionId} -> {consumer} via {entry.RelationshipName} " +
                    $"{entry.ObservableKind.ToString().ToLowerInvariant()} {entry.ObservableName} " +
                    $"boundary={entry.IsBoundary} requiresCycleBackstop={entry.RequiresCycleBackstop} " +
                    $"cycleTerminationProven={entry.CycleTerminationProven}{carried}";
            }).ToList();
            var boundary = plans.Any(plan => plan.IsBoundary);
            var reason = plans.Select(plan => plan.BoundaryReason)
                .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
            var requiresBackstop = plans.Any(plan => plan.RequiresCycleBackstop);
            var proven = plans.All(plan => plan.CycleTerminationProven);
            var crossesAggregateBoundary = plans.Any(plan => plan.CrossesAggregateBoundary);
            var crossWrites = plans
                .SelectMany(plan => plan.CrossAggregateWrites)
                .Select(write =>
                    $"{write.SubscriptionId} -> {write.TargetDomainName}.{write.TargetEntityName} " +
                    $"via {write.EffectKind} root={write.TargetAggregateRoot}")
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var signature = $"commit-group {group.Key} producer={first.ProducerDomainName}.{first.ProducerAggregateRoot} " +
                $"{first.ObservableKind.ToString().ToLowerInvariant()} {first.ObservableName} " +
                $"{(boundary ? "boundary" : "inline")}" +
                (reason is null ? "" : $" reason={reason}") +
                $" crossesAggregateBoundary={crossesAggregateBoundary}" +
                (crossWrites.Count == 0 ? "" : $" crossAggregateWrites=[{string.Join(" | ", crossWrites)}]") +
                $" requiresCycleBackstop={requiresBackstop} cycleTerminationProven={proven} " +
                $"steps=[{string.Join(" | ", steps)}]";
            items.Add(new ReviewOutlineItem(
                file, null, null, null, null, "commit-group", group.Key, signature,
                first.ProducerDomainName is { Length: > 0 } producerDomain
                    ? $"{producerDomain}.{first.ProducerAggregateRoot}"
                    : first.ProducerAggregateRoot,
                IsBoundary: boundary,
                BoundaryReason: reason,
                RequiresCycleBackstop: requiresBackstop,
                CycleTerminationProven: proven,
                SubscriberSteps: steps,
                ProducerAggregateRoot: first.ProducerAggregateRoot,
                CrossesAggregateBoundary: crossesAggregateBoundary,
                CrossAggregateWrites: crossWrites.Count == 0 ? null : crossWrites));
        }
    }

    private static bool MatchesSymbol(ReviewOutlineItem item, string symbol) {
        foreach (var value in new[] { item.Name, item.Container }) {
            if (value is null)
                continue;
            var normalized = StripGenericArguments(value);
            if (string.Equals(normalized, symbol, StringComparison.Ordinal)
                || normalized.EndsWith("." + symbol, StringComparison.Ordinal)
                || normalized.StartsWith(symbol + ".", StringComparison.Ordinal)
                || LastSegment(normalized) == symbol)
                return true;
        }
        return false;
    }

    private static string StripGenericArguments(string value) {
        var result = new System.Text.StringBuilder();
        var depth = 0;
        foreach (var ch in value) {
            if (ch == '<')
                depth++;
            else if (ch == '>')
                depth = Math.Max(0, depth - 1);
            else if (depth == 0)
                result.Append(ch);
        }
        return result.ToString();
    }

    private static string LastSegment(string value) {
        var at = value.LastIndexOf('.');
        return at < 0 ? value : value[(at + 1)..];
    }

    private static void AddDomain(List<ReviewOutlineItem> items, string file, CompileResult analyzed) {
        var domain = analyzed.Domain!;
        var commitPlan = analyzed.Analysis?.GetMetadata<CommitGroupPlanMetadata>(domain);
        var guardPlan = analyzed.Analysis?.GetSqlGuardPlan(domain);
        Add(file, "domain", domain.Name, $"domain {domain.Name}"
            + (domain.Extensions.Count == 0 ? "" : $" uses {string.Join(", ", domain.Extensions)}"), null);
        foreach (var type in domain.Types) {
            switch (type) {
                case Entity entity: {
                        Add(file, "entity", entity.Name,
                            $"{(entity.Visibility == Visibility.Public ? "public " : "")}entity {entity.Name}", domain.Name);
                        foreach (var property in entity.Properties)
                            Add(file, "property", property.Name, PropertySignature(property), entity.Name);
                        foreach (var navigation in entity.Navigations)
                            Add(file, "relationship", navigation.Name,
                                $"{navigation.Name}: {navigation.Target.TypeName} ({navigation.Cardinality})", entity.Name);
                        foreach (var policy in entity.Policies)
                            Add(file, "policy", policy.Name, $"policy {policy.Name}", entity.Name);
                        foreach (var action in entity.Actions)
                            AddAction(items, file, entity.Name, null, action, commitPlan);
                        foreach (var stage in entity.Stages) {
                            Add(file, "stage", stage.Name, $"stage {stage.Name}", entity.Name);
                            foreach (var action in stage.Actions)
                                AddAction(items, file, entity.Name, stage.Name, action, commitPlan);
                            foreach (var policy in stage.Policies)
                                Add(file, "policy", policy.Name, $"policy {policy.Name}", $"{entity.Name}.{stage.Name}");
                            foreach (var subscription in stage.Subscriptions)
                                Add(file, "subscription", subscription.RelationshipName,
                                    $"when {subscription.RelationshipName} {string.Join(", ", subscription.StageNames)}",
                                    $"{entity.Name}.{stage.Name}");
                        }
                        foreach (var subscription in entity.Subscriptions)
                            Add(file, "subscription", subscription.RelationshipName,
                                $"when {subscription.RelationshipName} {string.Join(", ", subscription.StageNames)}",
                                entity.Name);
                        break;
                    }
                case EnumType @enum: {
                        Add(file, "enum", @enum.Name, $"enum {@enum.Name} {{ {string.Join(", ", @enum.MemberNames)} }}", domain.Name);
                        foreach (var member in @enum.MemberNames)
                            Add(file, "enum-member", member, member, @enum.Name);
                        break;
                    }
                case Poly.DomainModeling.Ontology.ValueType value: {
                        Add(file, "value", value.Name,
                            $"{(value.Visibility == Visibility.Public ? "public " : "")}value {value.Name}", domain.Name);
                        foreach (var property in value.Properties)
                            Add(file, "property", property.Name, PropertySignature(property), value.Name);
                        break;
                    }
                case PrimitiveType:
                    // Built-in primitives are seeded by the loaded libraries; they are not authored outline entries.
                    break;
                case DomainType other:
                    Add(file, "type", other.Name, $"{other.Name}", domain.Name);
                    break;
            }
        }
        foreach (var function in domain.Functions) {
            var parameters = string.Join(", ", function.Parameters.Select(property => $"{property.Name}: {property.Type.TypeName}"));
            Add(file, "function", function.Name,
                $"function {function.Name}({parameters}) -> {function.ReturnType.TypeName}", domain.Name);
        }
        if (guardPlan is not null)
            AddSqlGuardRefusals(items, file, guardPlan);

        void Add(string file, string kind, string name, string signature, string? container) =>
            items.Add(new ReviewOutlineItem(file, null, null, null, null, kind, name, signature, container));
    }

    private static void AddSqlGuardRefusals(List<ReviewOutlineItem> items, string file, SqlGuardPlan plan) {
        foreach (var guard in plan.Guards) {
            if (guard.Refusal is not { } refusal)
                continue;
            var entity = guard.Entity.Name;
            var scope = guard.ActionName is { Length: > 0 } action
                ? $"{entity}.{action}" + (guard.StageName is { Length: > 0 } stage ? $".{stage}" : "")
                : entity + (guard.StageName is { Length: > 0 } policyStage ? $".{policyStage}" : "");
            var target = guard.PolicyName is { Length: > 0 } policy
                ? $"policy={policy}"
                : $"guard={guard.GuardName}";
            var signature = $"sql-guard-refusal {guard.SiteKind} entity={entity}" +
                (guard.ActionName is { Length: > 0 } actionName ? $" action={actionName}" : "") +
                (guard.StageName is { Length: > 0 } stageName ? $" stage={stageName}" : "") +
                $" {target} path={guard.ElementPath} reason={refusal.Kind} message={refusal.Message}";
            items.Add(new ReviewOutlineItem(
                file, null, null, null, null, "sql-guard-refusal", guard.GuardName, signature, scope,
                SiteKind: guard.SiteKind.ToString(),
                EntityName: entity,
                ActionName: guard.ActionName,
                StageName: guard.StageName,
                GuardName: guard.GuardName,
                ElementPath: guard.ElementPath,
                ReasonKind: refusal.Kind.ToString(),
                Message: refusal.Message));
        }
        foreach (var fact in plan.Facts) {
            if (fact.Refusal is not { } refusal)
                continue;
            var entity = fact.Entity.Name;
            var action = fact.Action.Name;
            var scope = $"{entity}.{action}" + (fact.StageName is { Length: > 0 } stage ? $".{stage}" : "");
            var factName = fact.Fact.ParameterName;
            var signature = $"sql-guard-refusal AggregateFact entity={entity} action={action}" +
                (fact.StageName is { Length: > 0 } stageName ? $" stage={stageName}" : "") +
                $" fact={factName} relationship={fact.Fact.RelationshipName} path={fact.ElementPath} " +
                $"reason={refusal.Kind} message={refusal.Message}";
            items.Add(new ReviewOutlineItem(
                file, null, null, null, null, "sql-guard-refusal", factName, signature, scope,
                SiteKind: nameof(SqlGuardSiteKind.AggregateFact),
                EntityName: entity,
                ActionName: action,
                StageName: fact.StageName,
                FactName: factName,
                ElementPath: fact.ElementPath,
                ReasonKind: refusal.Kind.ToString(),
                Message: refusal.Message));
        }
    }

    private static void AddAction(
        List<ReviewOutlineItem> items,
        string file,
        string entityName,
        string? stageName,
        Poly.DomainModeling.Ontology.Action action,
        CommitGroupPlanMetadata? commitPlan) {
        var parameters = string.Join(", ", action.Parameters.Select(parameter => $"{parameter.Name}: {parameter.Type.TypeName}"));
        var result = action.Result.Members.Count == 0 ? "" : $" -> {action.Result.Members[0].Type.TypeName}";
        var entityScope = stageName is null ? entityName : $"{entityName}.{stageName}";
        var writeFact = commitPlan?.FindActionWrite(entityName, action.Name, stageName);
        var crossWrites = writeFact?.Writes
            .Where(static write => write.CrossesAggregateBoundary)
            .Select(static write =>
                $"{write.DomainName}.{write.EntityName} via {write.EffectKind} root={write.AggregateRoot}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        items.Add(new ReviewOutlineItem(
            file, null, null, null, null, "action", action.Name,
            $"action {action.Name}({parameters}){result}", entityScope,
            CrossesAggregateBoundary: writeFact?.CrossesAggregateBoundary,
            CrossAggregateWrites: crossWrites is { Count: > 0 } ? crossWrites : null));
        AddActionInner(action);

        void AddActionInner(Poly.DomainModeling.Ontology.Action action) {
            foreach (var policy in action.Policies.Where(p => !p.IsInlineGuard))
                items.Add(new ReviewOutlineItem(file, null, null, null, null, "policy", policy.Name, $"policy {policy.Name}", $"{entityScope}.{action.Name}"));
        }
    }

    private static string PropertySignature(Property property) {
        var constraints = DomainPresentation.Constraints(property);
        return $"{property.Name}: {property.Type.TypeName}" + (constraints is null ? "" : $" {constraints}");
    }
}
