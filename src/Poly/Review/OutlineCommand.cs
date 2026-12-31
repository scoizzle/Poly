using System.CommandLine;
using System.CommandLine.Help;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.DomainModeling.Queries;
using Poly.Extensions.CSharp;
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
        if (!hasPoly)
            return false;
        var hasSource = false;
        var hasProject = false;
        foreach (var file in EnumerateInputFiles(path)) {
            if (file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) {
                hasProject = true;
                continue;
            }
            if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                continue;
            hasSource = true;
            if (!IsGeneratedCSharp(file))
                return false;
        }
        return hasSource || !hasProject;
    }

    /// <summary>Files under a directory, skipping build output and hidden trees the way the source loader does.</summary>
    private static IEnumerable<string> EnumerateInputFiles(string root) {
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(root));
        while (pending.TryPop(out var current)) {
            IEnumerable<string> entries;
            try {
                entries = Directory.EnumerateFiles(current);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                continue;
            }
            foreach (var file in entries)
                yield return file;
            IEnumerable<string> directories;
            try {
                directories = Directory.EnumerateDirectories(current);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                continue;
            }
            foreach (var directory in directories) {
                var name = Path.GetFileName(directory);
                if (IsExcludedDirectory(name))
                    continue;
                pending.Push(directory);
            }
        }
    }

    private static bool IsExcludedDirectory(string name) =>
        !string.IsNullOrEmpty(name)
        && (name is "node_modules"
            || name.StartsWith('.')
            || string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase));

    private static bool IsGeneratedCSharp(string file) {
        using var reader = new StreamReader(file);
        var firstLine = reader.ReadLine();
        return firstLine is not null
            && string.Equals(firstLine.TrimStart('\uFEFF').Trim(), "// <auto-generated/>", StringComparison.Ordinal);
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

    private static string VisibilityColon(Visibility visibility, string kind) {
        var mark = visibility switch {
            Visibility.Public => "public ",
            Visibility.Internal => "internal ",
            _ => "",
        };
        return kind.Length == 0 ? $": {mark.TrimEnd()}" : $": {mark}{kind}";
    }

    private static void AddDomain(List<ReviewOutlineItem> items, string file, CompileResult analyzed) {
        var domain = analyzed.Domain!;
        var analysis = analyzed.Analysis;
        var commitPlan = analysis?.GetMetadata<CommitGroupPlanMetadata>(domain);
        var guardPlan = analysis?.GetSqlGuardPlan(domain);
        Add(file, "domain", domain.Name, $"domain {domain.Name}"
            + (domain.Extensions.Count == 0 ? "" : $" uses {string.Join(", ", domain.Extensions)}"), null);
        foreach (var type in domain.Types) {
            switch (type) {
                case Entity entity: {
                        Add(file, entity.Actor is null ? "entity" : "actor", entity.Name,
                            entity.Actor is null
                                ? $"{entity.Name}{VisibilityColon(entity.Visibility, "entity")}"
                                : $"{entity.Name}: actor", domain.Name);
                        foreach (var property in entity.Properties) {
                            var signature = PropertySignature(property);
                            if (entity.Actor is { } actor) {
                                if (string.Equals(actor.PrincipalKeyProperty, property.Name, StringComparison.Ordinal))
                                    signature += " key";
                                else if (actor.ClaimProperties.Contains(property.Name, StringComparer.Ordinal))
                                    signature += " claim";
                            }
                            Add(file, "property", property.Name, signature, entity.Name);
                        }
                        foreach (var navigation in entity.Navigations)
                            Add(file, "relationship", navigation.Name,
                                $"{navigation.Name}: {navigation.Target.TypeName} ({navigation.Cardinality})", entity.Name);
                        foreach (var policy in entity.Policies)
                            Add(file, "policy", policy.Name, $"policy {policy.Name}", entity.Name);
                        foreach (var action in entity.Actions)
                            AddAction(items, file, entity.Name, null, action, commitPlan, analysis);
                        foreach (var stage in entity.Stages) {
                            Add(file, "stage", stage.Name, $"stage {stage.Name}", entity.Name);
                            foreach (var action in stage.Actions)
                                AddAction(items, file, entity.Name, stage.Name, action, commitPlan, analysis);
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
                        Add(file, "enum", @enum.Name, $"{@enum.Name}{VisibilityColon(@enum.Visibility, "enum")} {{ {string.Join(", ", @enum.MemberNames)} }}", domain.Name);
                        foreach (var member in @enum.MemberNames)
                            Add(file, "enum-member", member, member, @enum.Name);
                        break;
                    }
                case Poly.DomainModeling.Ontology.ValueType value: {
                        Add(file, "value", value.Name,
                            $"{value.Name}{VisibilityColon(value.Visibility, "value")}", domain.Name);
                        foreach (var property in value.Properties)
                            Add(file, "property", property.Name, PropertySignature(property), value.Name);
                        break;
                    }
                case PrimitiveType:
                    // Built-in primitives are seeded by the loaded libraries; they are not authored outline entries.
                    break;
                case NamedConstrainedType named:
                    Add(file, "type", named.Name, $"{named.Name}{VisibilityColon(named.Visibility, "")}", domain.Name);
                    break;
                case DomainType other:
                    Add(file, "type", other.Name, $"{other.Name}", domain.Name);
                    break;
            }
        }
        foreach (var view in domain.Views)
            Add(file, "view", view.Name, $"{view.Name}{VisibilityColon(view.Visibility, "view")}", domain.Name);
        foreach (var hub in domain.Hubs)
            Add(file, "hub", hub.Name, $"{hub.Name}{VisibilityColon(hub.Visibility, "hub")}", domain.Name);
        foreach (var port in domain.Ports)
            Add(file, "port", port.Name, $"{port.Name}{VisibilityColon(port.Visibility, "port")}", domain.Name);
        foreach (var function in domain.Functions) {
            var parameters = string.Join(", ", function.Parameters.Select(property => $"{property.Name}: {property.Type.TypeName}"));
            Add(file, "function", function.Name,
                $"{function.Name}: function ({parameters}) -> {function.ReturnType.TypeName}", domain.Name);
        }
        if (guardPlan is not null && analysis is not null) {
            AddSqlGuards(items, file, guardPlan, analysis);
            AddSqlGuardRefusals(items, file, guardPlan);
        }
        if (analysis is not null) {
            AddActionReadPlans(items, file, domain, analysis);
            AddQueryLoadPlans(items, file, domain, analysis);
        }

        void Add(string file, string kind, string name, string signature, string? container) =>
            items.Add(new ReviewOutlineItem(file, null, null, null, null, kind, name, signature, container));
    }

    private static void AddSqlGuards(List<ReviewOutlineItem> items, string file, SqlGuardPlan plan, AnalysisResult analysis) {
        foreach (var guard in plan.Guards) {
            if (!guard.IsLowerable || guard.Predicate is null)
                continue;
            var entity = guard.Entity.Name;
            var scope = guard.ActionName is { Length: > 0 } action
                ? $"{entity}.{action}" + (guard.StageName is { Length: > 0 } stage ? $".{stage}" : "")
                : entity + (guard.StageName is { Length: > 0 } policyStage ? $".{policyStage}" : "");
            var target = guard.PolicyName is { Length: > 0 } policy
                ? guard.GuardName is { Length: > 0 } && !string.Equals(guard.GuardName, policy, StringComparison.Ordinal)
                    ? $"policy={policy} guard={guard.GuardName}"
                    : $"policy={policy}"
                : $"guard={guard.GuardName}";
            var predicate = RenderSqlNode(guard.Predicate, analysis);
            var signature = $"sql-guard {guard.SiteKind} entity={entity}" +
                (guard.ActionName is { Length: > 0 } actionName ? $" action={actionName}" : "") +
                (guard.StageName is { Length: > 0 } stageName ? $" stage={stageName}" : "") +
                $" {target} path={guard.ElementPath} predicate={predicate}";
            items.Add(new ReviewOutlineItem(
                file, null, null, null, null, "sql-guard", guard.GuardName, signature, scope,
                SiteKind: guard.SiteKind.ToString(),
                EntityName: entity,
                ActionName: guard.ActionName,
                StageName: guard.StageName,
                GuardName: guard.GuardName,
                ElementPath: guard.ElementPath,
                SqlPredicate: predicate));
        }
        foreach (var fact in plan.Facts) {
            if (!fact.IsLowerable || fact.Value is null)
                continue;
            var entity = fact.Entity.Name;
            var action = fact.Action.Name;
            var scope = $"{entity}.{action}" + (fact.StageName is { Length: > 0 } stage ? $".{stage}" : "");
            var factName = fact.Fact.ParameterName;
            var predicate = RenderSqlNode(fact.Value.Node, analysis);
            var signature = $"sql-guard AggregateFact entity={entity} action={action}" +
                (fact.StageName is { Length: > 0 } stageName ? $" stage={stageName}" : "") +
                $" fact={factName} relationship={fact.Fact.RelationshipName} path={fact.ElementPath} " +
                $"predicate={predicate}";
            items.Add(new ReviewOutlineItem(
                file, null, null, null, null, "sql-guard", factName, signature, scope,
                SiteKind: nameof(SqlGuardSiteKind.AggregateFact),
                EntityName: entity,
                ActionName: action,
                StageName: fact.StageName,
                FactName: factName,
                ElementPath: fact.ElementPath,
                SqlPredicate: predicate));
        }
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
        CommitGroupPlanMetadata? commitPlan,
        AnalysisResult? analysis) {
        var parameters = string.Join(", ", action.Parameters.Select(parameter => $"{parameter.Name}: {parameter.Type.TypeName}"));
        var result = action.Result.Members.Count == 0 ? "" : $" -> {action.Result.Members[0].Type.TypeName}";
        var entityScope = stageName is null ? entityName : $"{entityName}.{stageName}";
        var actionSignature = $"{action.Name}{VisibilityColon(action.Visibility, "action")}({parameters}){result}";
        var writeFact = commitPlan?.FindActionWrite(entityName, action.Name, stageName);
        var crossWrites = writeFact?.Writes
            .Where(static write => write.CrossesAggregateBoundary)
            .Select(static write =>
                $"{write.DomainName}.{write.EntityName} via {write.EffectKind} root={write.AggregateRoot}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        items.Add(new ReviewOutlineItem(
            file, null, null, null, null, "action", action.Name,
            actionSignature, entityScope,
            CrossesAggregateBoundary: writeFact?.CrossesAggregateBoundary,
            CrossAggregateWrites: crossWrites is { Count: > 0 } ? crossWrites : null));
        AddActionInner(action);
        if (analysis?.GetActionEntryPlan(action) is { } entryPlan)
            AddActionEntryPlan(items, file, entityName, stageName, action, entryPlan);

        void AddActionInner(Poly.DomainModeling.Ontology.Action action) {
            foreach (var policy in action.Policies.Where(p => !p.IsInlineGuard))
                items.Add(new ReviewOutlineItem(file, null, null, null, null, "policy", policy.Name, $"policy {policy.Name}", $"{entityScope}.{action.Name}"));
        }
    }

    private static void AddActionEntryPlan(
        List<ReviewOutlineItem> items,
        string file,
        string entityName,
        string? stageName,
        Poly.DomainModeling.Ontology.Action action,
        ActionEntryPlan plan) {
        var resolvedStage = plan.StageName ?? stageName;
        var entityScope = resolvedStage is null ? entityName : $"{entityName}.{resolvedStage}";
        var primaryContext = plan.StageContext(plan.StageName ?? stageName);
        var orderedGuards = plan.OrderedGuards(primaryContext.StageName, primaryContext.HasStageGate);
        var entryGuards = orderedGuards.Select(RenderEntryGuard).ToList();
        var hasStageGate = plan.StageGateGuard is not null || plan.StageContexts.Any(context => context.HasStageGate);
        var withGate = plan.Validation(hasStageGate: true);
        var withoutGate = plan.Validation(hasStageGate: false);
        var validationParameters = (hasStageGate ? withGate : withoutGate).ParameterNames.ToList();
        var validationShapes = new List<string> {
            $"noStageGate=[{string.Join(", ", withoutGate.ParameterNames)}]",
            $"stageGate=[{string.Join(", ", withGate.ParameterNames)}]",
        };
        var hoists = plan.HoistedPostconditions.Count > 0
            ? plan.HoistedPostconditions
            : plan.StageContexts.SelectMany(static context => context.HoistedPostconditions).ToList();
        var hoistedInvariants = hoists
            .Select(hoist => $"{hoist.Require.Name} => {RenderDomainExpression(hoist.Condition)}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var guardGroups = plan.StageContexts.Select(context => {
            var guards = plan.OrderedGuards(context.StageName, context.HasStageGate)
                .Select(RenderEntryGuard)
                .ToList();
            var label = context.StageName is null ? "stage=-" : $"stage={context.StageName}";
            return $"{label} gate={context.HasStageGate} guards=[{string.Join(" | ", guards)}] " +
                $"validation=[{string.Join(", ", context.Validation.ParameterNames)}]";
        }).ToList();
        var validationText = hasStageGate
            ? $"validation[stageGate]=[{string.Join(", ", withGate.ParameterNames)}] " +
                $"validation[noStageGate]=[{string.Join(", ", withoutGate.ParameterNames)}]"
            : $"validation=[{string.Join(", ", withoutGate.ParameterNames)}]";
        var signature = $"action-entry-plan entity={entityName} action={action.Name}" +
            (resolvedStage is { Length: > 0 } ? $" stage={resolvedStage}" : "") +
            $" guards=[{string.Join(" | ", entryGuards)}] {validationText}" +
            $" hoisted=[{string.Join(" | ", hoistedInvariants)}]" +
            (guardGroups.Count > 1 ? $" contexts=[{string.Join(" ; ", guardGroups)}]" : "");
        items.Add(new ReviewOutlineItem(
            file, null, null, null, null, "action-entry-plan", action.Name, signature,
            $"{entityScope}.{action.Name}",
            SiteKind: "ActionEntry",
            EntityName: entityName,
            ActionName: action.Name,
            StageName: resolvedStage,
            EntryGuards: entryGuards,
            HoistedInvariants: hoistedInvariants,
            ValidationParameters: validationParameters,
            ValidationShapes: validationShapes));
    }

    private static string RenderEntryGuard(ActionEntryGuard guard) {
        var name = guard.ParameterName
            ?? guard.GuardName
            ?? guard.Policy?.Name
            ?? guard.StageName
            ?? guard.Guard
            ?? "?";
        return $"{guard.Kind}:{name}";
    }

    private static void AddActionReadPlans(
        List<ReviewOutlineItem> items,
        string file,
        Domain domain,
        AnalysisResult analysis) {
        var metadata = analysis.GetActionReadPlan(domain);
        if (metadata is null)
            return;
        foreach (var plan in metadata.ActionPlans)
            Add(plan, "Action");
        foreach (var plan in metadata.PolicyPlans)
            Add(plan, "Policy");
        foreach (var plan in metadata.CreatePlans)
            Add(plan, "Create");
        foreach (var plan in metadata.SubscriptionPlans)
            Add(plan, "Subscription");
        foreach (var plan in metadata.SubscriptionEntryPlans)
            Add(plan, "SubscriptionEntry");

        void Add(ActionReadPlan plan, string siteKind) {
            var scope = plan.StageName is { Length: > 0 } stage
                ? $"{plan.Entity}.{stage}"
                : plan.Entity;
            var crossDomain = plan.CrossDomainReads
                .Select(RenderCrossDomainRead)
                .ToList();
            var bindings = plan.Bindings
                .Select(static binding => $"{binding.Name}:{binding.Entity}@{binding.Path}")
                .ToList();
            var roots = plan.Render();
            var signature = $"action-read-plan {siteKind} entity={plan.Entity}" +
                (plan.StageName is { Length: > 0 } stageName ? $" stage={stageName}" : "") +
                $" name={plan.Name}" +
                (plan.SubscriptionEntry is { } entry ? $" subscription={entry.SubscriptionId}" : "") +
                $" roots=[{roots}]" +
                (crossDomain.Count == 0 ? "" : $" crossDomain=[{string.Join(" | ", crossDomain)}]") +
                (bindings.Count == 0 ? "" : $" bindings=[{string.Join(" | ", bindings)}]");
            items.Add(new ReviewOutlineItem(
                file, null, null, null, null, "action-read-plan", plan.Name, signature,
                plan.StageName is { Length: > 0 } ? scope : plan.Entity,
                SiteKind: siteKind,
                EntityName: plan.Entity,
                ActionName: plan.Kind == ActionReadPlanKind.Action ? plan.Name : null,
                StageName: plan.StageName,
                ReadRoots: roots,
                CrossDomainReads: crossDomain,
                Bindings: bindings));
        }
    }

    private static string RenderCrossDomainRead(ActionReadCrossDomainAccess read) {
        var target = read.ActionName is { Length: > 0 } action
            ? $".{action}"
            : read.PolicyName is { Length: > 0 } policy ? $".{policy}" : "";
        return $"{read.Kind} {read.TargetEntity}{target}" +
            (read.Target.RelationshipName is { Length: > 0 } relationship ? $" via {relationship}" : "");
    }

    private static void AddQueryLoadPlans(
        List<ReviewOutlineItem> items,
        string file,
        Domain domain,
        AnalysisResult analysis) {
        var plan = analysis.GetQueryLoadPlan(domain);
        if (plan is null)
            return;
        foreach (var actionPlan in plan.Actions)
            AddAction(actionPlan);
        foreach (var policyPlan in plan.Policies)
            AddPolicy(policyPlan);
        foreach (var subscription in plan.Subscriptions)
            AddSubscription(subscription, "Subscription");
        foreach (var subscriptionEntry in plan.SubscriptionEntries)
            AddSubscription(subscriptionEntry, "SubscriptionEntry");
        foreach (var create in plan.Creates)
            AddCreate(create);

        void AddAction(QueryLoadActionPlan actionPlan) {
            var entity = actionPlan.Entity.Name;
            var action = actionPlan.Action.Name;
            var scope = actionPlan.StageName is { Length: > 0 } stage
                ? $"{entity}.{stage}"
                : entity;
            var includePaths = actionPlan.IncludePaths.Select(RenderIncludePath).ToList();
            var rootPlans = actionPlan.RootPlans.Select(RenderRootPlan).ToList();
            var collectionIncludes = actionPlan.CollectionIncludes
                .Select(include => RenderCollectionInclude(include, analysis))
                .ToList();
            var projected = actionPlan.ProjectedFactParameters.ToList();
            var facts = actionPlan.Facts
                .Select(RenderFactDecision)
                .ToList();
            var normalized = actionPlan.NormalizedDateTimes
                .Select(static entry =>
                    $"{entry.ParameterName} -> {entry.PreferredLocalName} sql={entry.CanonicalSqlName}")
                .ToList();
            var shapeText = RenderShape(
                actionPlan.Shape,
                actionPlan.SplitReason,
                actionPlan.SplitExplanation,
                actionPlan.Estimates);
            var signature = $"query-load-plan Action entity={entity} action={action}" +
                (actionPlan.StageName is { Length: > 0 } stageName ? $" stage={stageName}" : "") +
                $" reads=[{actionPlan.Reads.Render()}]" +
                RenderRootPlansText(rootPlans) +
                $" shape={shapeText}" +
                (includePaths.Count == 0 ? "" : $" includes=[{string.Join(" | ", includePaths)}]") +
                (collectionIncludes.Count == 0 ? "" : $" collectionIncludes=[{string.Join(" | ", collectionIncludes)}]") +
                $" projectsFacts={actionPlan.ProjectsAggregateFacts}" +
                (projected.Count == 0 ? "" : $" projected=[{string.Join(", ", projected)}]") +
                (facts.Count == 0 ? "" : $" facts=[{string.Join(" | ", facts)}]") +
                (actionPlan.HydrationNavigationPaths.Count == 0
                    ? ""
                    : $" hydration=[{string.Join(", ", actionPlan.HydrationNavigationPaths)}]") +
                (actionPlan.FactHydrationNavigationPaths.Count == 0
                    ? ""
                    : $" factHydration=[{string.Join(", ", actionPlan.FactHydrationNavigationPaths)}]") +
                (actionPlan.GuardHydrationNavigationPaths.Count == 0
                    ? ""
                    : $" guardHydration=[{string.Join(", ", actionPlan.GuardHydrationNavigationPaths)}]") +
                (actionPlan.FullHydrationNavigationPaths.Count == 0
                    ? ""
                    : $" fullHydration=[{string.Join(", ", actionPlan.FullHydrationNavigationPaths)}]") +
                (normalized.Count == 0 ? "" : $" dateTimes=[{string.Join(" | ", normalized)}]") +
                (actionPlan.LoadedRowsFallback is { } fallback
                    ? $" fallback=[{RenderActionFallback(fallback, analysis)}]"
                    : "");
            items.Add(new ReviewOutlineItem(
                file, null, null, null, null, "query-load-plan", action, signature, scope,
                SiteKind: "Action",
                EntityName: entity,
                ActionName: action,
                StageName: actionPlan.StageName,
                ReadRoots: actionPlan.Reads.Render(),
                IncludePaths: includePaths,
                RootPlans: rootPlans,
                Shape: actionPlan.Shape.ToString(),
                SplitReason: actionPlan.SplitReason.ToString(),
                SplitExplanation: actionPlan.SplitExplanation,
                CollectionIncludes: collectionIncludes,
                ProjectsAggregateFacts: actionPlan.ProjectsAggregateFacts,
                ProjectedFactParameters: projected,
                FactDecisions: facts,
                HydrationPaths: actionPlan.HydrationNavigationPaths.ToList(),
                FactHydrationPaths: actionPlan.FactHydrationNavigationPaths.ToList(),
                GuardHydrationPaths: actionPlan.GuardHydrationNavigationPaths.ToList(),
                FullHydrationPaths: actionPlan.FullHydrationNavigationPaths.ToList(),
                NormalizedDateTimes: normalized,
                CollectionBranchCount: actionPlan.Estimates.CollectionBranchCount,
                FanOut: actionPlan.Estimates.FanOut,
                EstimatedRows: actionPlan.Estimates.EstimatedRows,
                LoadedRowsFallback: actionPlan.LoadedRowsFallback is { } fallbackPlan
                    ? RenderActionFallback(fallbackPlan, analysis)
                    : null));
        }

        void AddPolicy(QueryLoadPolicyPlan policyPlan) {
            var entity = policyPlan.Entity.Name;
            var scope = policyPlan.StageName is { Length: > 0 } stage
                ? $"{entity}.{stage}"
                : entity;
            var includePaths = policyPlan.IncludePaths.Select(RenderIncludePath).ToList();
            var rootPlans = policyPlan.RootPlans.Select(RenderRootPlan).ToList();
            var predicate = RenderSqlNode(policyPlan.Predicate, analysis);
            var refusal = policyPlan.Refusal is { } refusalKind
                ? $" refusal={refusalKind.Kind} message={refusalKind.Message}"
                : "";
            var shapeText = RenderShape(
                policyPlan.Shape,
                policyPlan.SplitReason,
                policyPlan.SplitExplanation,
                policyPlan.Estimates);
            var signature = $"query-load-plan Policy entity={entity}" +
                (policyPlan.StageName is { Length: > 0 } stageName ? $" stage={stageName}" : "") +
                $" policy={policyPlan.PolicyName}" +
                $" reads=[{policyPlan.Reads.Render()}]" +
                RenderRootPlansText(rootPlans) +
                $" shape={shapeText}" +
                (includePaths.Count == 0 ? "" : $" includes=[{string.Join(" | ", includePaths)}]") +
                $" lowerable={policyPlan.IsSqlLowerable}" +
                (predicate.Length == 0 ? "" : $" predicate={predicate}") +
                refusal +
                (policyPlan.HydrationNavigationPaths.Count == 0
                    ? ""
                    : $" hydration=[{string.Join(", ", policyPlan.HydrationNavigationPaths)}]");
            items.Add(new ReviewOutlineItem(
                file, null, null, null, null, "query-load-plan", policyPlan.PolicyName, signature,
                policyPlan.StageName is { Length: > 0 } ? scope : entity,
                SiteKind: "Policy",
                EntityName: entity,
                StageName: policyPlan.StageName,
                GuardName: policyPlan.PolicyName,
                ElementPath: null,
                ReasonKind: policyPlan.Refusal?.Kind.ToString(),
                Message: policyPlan.Refusal?.Message,
                SqlPredicate: predicate.Length == 0 ? null : predicate,
                ReadRoots: policyPlan.Reads.Render(),
                IncludePaths: includePaths,
                RootPlans: rootPlans,
                Shape: policyPlan.Shape.ToString(),
                SplitReason: policyPlan.SplitReason.ToString(),
                SplitExplanation: policyPlan.SplitExplanation,
                HydrationPaths: policyPlan.HydrationNavigationPaths.ToList(),
                CollectionBranchCount: policyPlan.Estimates.CollectionBranchCount,
                FanOut: policyPlan.Estimates.FanOut,
                EstimatedRows: policyPlan.Estimates.EstimatedRows,
                Lowerable: policyPlan.IsSqlLowerable));
        }

        void AddSubscription(QueryLoadSubscriptionPlan subscription, string siteKind) {
            var scope = subscription.SubscriptionEntry is { ConsumerStageName: { Length: > 0 } consumerStage }
                ? $"{subscription.Entity}.{consumerStage}"
                : subscription.Entity;
            var includePaths = subscription.IncludePaths.Select(RenderIncludePath).ToList();
            var rootPlans = subscription.RootPlans.Select(RenderRootPlan).ToList();
            var shapeText = RenderShape(
                subscription.Shape,
                subscription.SplitReason,
                subscription.SplitExplanation,
                subscription.Estimates);
            var entryText = subscription.SubscriptionEntry is { } entry
                ? $" subscription={entry.SubscriptionId} stage={entry.ConsumerStageName ?? "-"}"
                : "";
            var signature = $"query-load-plan {siteKind} entity={subscription.Entity}" +
                $" name={subscription.Name}{entryText}" +
                $" includeRelationship={subscription.IncludeRelationship}" +
                $" reads=[{subscription.Reads.Render()}]" +
                RenderRootPlansText(rootPlans) +
                $" shape={shapeText}" +
                (includePaths.Count == 0 ? "" : $" includes=[{string.Join(" | ", includePaths)}]");
            items.Add(new ReviewOutlineItem(
                file, null, null, null, null, "query-load-plan", subscription.Name, signature, scope,
                SiteKind: siteKind,
                EntityName: subscription.Entity,
                StageName: subscription.SubscriptionEntry?.ConsumerStageName,
                ReadRoots: subscription.Reads.Render(),
                IncludePaths: includePaths,
                RootPlans: rootPlans,
                Shape: subscription.Shape.ToString(),
                SplitReason: subscription.SplitReason.ToString(),
                SplitExplanation: subscription.SplitExplanation,
                CollectionBranchCount: subscription.Estimates.CollectionBranchCount,
                FanOut: subscription.Estimates.FanOut,
                EstimatedRows: subscription.Estimates.EstimatedRows,
                IncludeRelationship: subscription.IncludeRelationship));
        }

        void AddCreate(QueryLoadReadPlan create) {
            var entity = create.Reads.Entity;
            var includePaths = create.IncludePaths.Select(RenderIncludePath).ToList();
            var rootPlans = create.RootPlans.Select(RenderRootPlan).ToList();
            var shapeText = RenderShape(
                create.Shape,
                create.SplitReason,
                create.SplitExplanation,
                create.Estimates);
            var signature = $"query-load-plan Create entity={entity} name={create.Reads.Name}" +
                $" reads=[{create.Reads.Render()}]" +
                RenderRootPlansText(rootPlans) +
                $" shape={shapeText}" +
                (includePaths.Count == 0 ? "" : $" includes=[{string.Join(" | ", includePaths)}]");
            items.Add(new ReviewOutlineItem(
                file, null, null, null, null, "query-load-plan", create.Reads.Name, signature, entity,
                SiteKind: "Create",
                EntityName: entity,
                ReadRoots: create.Reads.Render(),
                IncludePaths: includePaths,
                RootPlans: rootPlans,
                Shape: create.Shape.ToString(),
                SplitReason: create.SplitReason.ToString(),
                SplitExplanation: create.SplitExplanation,
                CollectionBranchCount: create.Estimates.CollectionBranchCount,
                FanOut: create.Estimates.FanOut,
                EstimatedRows: create.Estimates.EstimatedRows));
        }
    }

    private static string RenderActionFallback(QueryLoadActionPlan fallback, AnalysisResult analysis) {
        var includes = fallback.CollectionIncludes
            .Select(include => RenderCollectionInclude(include, analysis))
            .ToList();
        var facts = fallback.Facts.Select(RenderFactDecision).ToList();
        var text = $"shape={fallback.Shape}/{fallback.SplitReason} " +
            $"projectsFacts={fallback.ProjectsAggregateFacts}";
        if (includes.Count > 0)
            text += $" collectionIncludes=[{string.Join(" | ", includes)}]";
        if (facts.Count > 0)
            text += $" facts=[{string.Join(" | ", facts)}]";
        if (fallback.HydrationNavigationPaths.Count > 0)
            text += $" hydration=[{string.Join(", ", fallback.HydrationNavigationPaths)}]";
        return text;
    }

    private static string RenderRootPlansText(IReadOnlyList<string> rootPlans) {
        if (rootPlans.Count == 0)
            return "";
        if (rootPlans.Count == 1 && rootPlans[0].StartsWith("this:", StringComparison.Ordinal))
            return "";
        return $" rootPlans=[{string.Join(" | ", rootPlans)}]";
    }

    private static string RenderShape(
        QueryLoadShape shape,
        QueryLoadSplitReason splitReason,
        string? explanation,
        QueryLoadEstimates estimates) {
        var text = $"{shape} reason={splitReason} branches={estimates.CollectionBranchCount} " +
            $"fanOut={estimates.FanOut} rows={estimates.EstimatedRows} columnWidth={estimates.ColumnWidth}";
        if (!string.IsNullOrWhiteSpace(explanation))
            text += $" explanation={CollapseWhitespace(explanation)}";
        return text;
    }

    private static string RenderIncludePath(QueryLoadIncludePath path) =>
        string.Join(".", path.Steps.Select(static step =>
            step.Navigation + (step.IsCollection ? "[]" : "")));

    private static string RenderRootPlan(QueryLoadRootPlan root) {
        var includes = root.IncludePaths.Count == 0
            ? "[]"
            : $"[{string.Join(" | ", root.IncludePaths.Select(RenderIncludePath))}]";
        var reason = root.SplitReason == QueryLoadSplitReason.None ? "" : $" splitReason={root.SplitReason}";
        var explanation = string.IsNullOrWhiteSpace(root.SplitExplanation)
            ? ""
            : $" explanation={CollapseWhitespace(root.SplitExplanation)}";
        return $"{root.Name}:{root.Entity} shape={root.Shape}{reason}{explanation} includes={includes} " +
            $"branches={root.Estimates.CollectionBranchCount} fanOut={root.Estimates.FanOut} " +
            $"rows={root.Estimates.EstimatedRows} hasInversePair={root.HasInversePair}";
    }

    private static string RenderCollectionInclude(QueryLoadCollectionInclude include, AnalysisResult analysis) {
        var text = $"{include.Navigation} filtered={include.IsFiltered} " +
            $"source={(include.FromEffectCondition ? "effect" : "guard")}";
        if (include.TakeBound is not null)
            text += $" take={RenderSqlNode(include.TakeBound, analysis)}";
        if (include.Predicate is not null)
            text += $" predicate={RenderSqlNode(include.Predicate, analysis)}";
        if (include.SourceNavigationPaths.Count > 0)
            text += $" paths=[{string.Join(", ", include.SourceNavigationPaths)}]";
        return text;
    }

    private static string RenderFactDecision(QueryLoadFactDecision decision) {
        var refusal = decision.Refusal is { } refusalKind ? $" refusal={refusalKind.Kind}" : "";
        var paths = decision.NavigationPaths.Count == 0
            ? ""
            : $" paths=[{string.Join(", ", decision.NavigationPaths)}]";
        return $"{decision.ParameterName} projectable={decision.Projectable} " +
            $"lowerable={decision.IsSqlLowerable} rowHydrationForced={decision.RowHydrationForced}" +
            refusal + paths;
    }

    private static string RenderSqlNode(Node? node, AnalysisResult analysis) =>
        node is null ? "" : CollapseWhitespace(new CSharpGenerator(analysis).GenerateExpression(node));

    private static string RenderDomainExpression(DomainExpression expression) =>
        CollapseWhitespace(StructuralExpressionPrinter.PrintExpression(expression));

    private static string CollapseWhitespace(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string PropertySignature(Property property) {
        var constraints = DomainPresentation.Constraints(property);
        return $"{property.Name}: {property.Type.TypeName}" + (constraints is null ? "" : $" {constraints}");
    }
}
