using System.CommandLine;
using System.CommandLine.Help;

using Poly.Compilation;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Queries;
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

        var path = new Argument<string>("path") {
            Description = "A C# file, .csproj or directory, or a .poly file or a directory of .poly files.",
        };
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
            Add(result, path);
            return items;
        }

        var documents = Directory.EnumerateFiles(path, "*.poly", SearchOption.TopDirectoryOnly)
            .OrderBy(static file => file, StringComparer.Ordinal)
            .Select(static file => new WorkspaceDocument(file, File.ReadAllText(file)))
            .ToList();
        if (documents.Count == 0)
            throw new PackageInputException($"no .poly files found: {path}");
        var workspace = Options.CreateWorkspaceCompiler(seed: null);
        foreach (var result in workspace.Analyze(documents, cancel: cancellationToken).Documents) {
            cancellationToken.ThrowIfCancellationRequested();
            Add(result, result.File);
        }
        return items;

        void Add(CompileResult result, string file) {
            if (result.Domain is not { } domain || result.Diagnostics.Any(static diagnostic => diagnostic.IsError)) {
                var errors = string.Join("; ", result.Diagnostics.Where(static diagnostic => diagnostic.IsError)
                    .Select(static diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));
                throw new PackageInputException($"{file}: cannot outline: {errors}");
            }
            AddDomain(items, file, domain);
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

    private static void AddDomain(List<ReviewOutlineItem> items, string file, Domain domain) {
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
                            AddAction(items, file, entity.Name, action);
                        foreach (var stage in entity.Stages) {
                            Add(file, "stage", stage.Name, $"stage {stage.Name}", entity.Name);
                            foreach (var action in stage.Actions)
                                AddAction(items, file, $"{entity.Name}.{stage.Name}", action);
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

        void Add(string file, string kind, string name, string signature, string? container) =>
            items.Add(new ReviewOutlineItem(file, null, null, null, null, kind, name, signature, container));
    }

    private static void AddAction(List<ReviewOutlineItem> items, string file, string entityScope, Poly.DomainModeling.Ontology.Action action) {
        var parameters = string.Join(", ", action.Parameters.Select(parameter => $"{parameter.Name}: {parameter.Type.TypeName}"));
        var result = action.Result.Members.Count == 0 ? "" : $" -> {action.Result.Members[0].Type.TypeName}";
        items.Add(new ReviewOutlineItem(
            file, null, null, null, null, "action", action.Name,
            $"action {action.Name}({parameters}){result}", entityScope));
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
