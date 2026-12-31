using System.Text;
using System.Text.Json;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.CSharp;
using Poly.Extensions.Http;
using Poly.Extensions.Storage;

namespace Poly.Extensions.Product;

/// <summary>
/// Emits the C# view DTO records and, for a view-only HTTP composition domain, its HTTP contract
/// model. The analyzer owns view validation; this contributor resolves the imported producer
/// field types into the generated DTO shapes and records the GET contract the workspace host
/// maps directly from producer projections.
/// </summary>
public sealed class ViewArtifactContributor : IArtifactContributor {
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal) {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class",
        "const", "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event",
        "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "goto", "if",
        "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new",
        "null", "object", "operator", "out", "override", "params", "private", "protected", "public",
        "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static",
        "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong",
        "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
    };

    private static readonly HashSet<string> SystemTypeNames = new(StringComparer.Ordinal) {
        "DateTime", "DateTimeOffset", "DateOnly", "TimeOnly", "TimeSpan", "Guid",
    };

    public ArtifactContribution Contribute(Domain domain, AnalysisResult analysis, ArtifactCatalog catalog) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(catalog);

        if (domain.Views.Count == 0)
            return ArtifactContribution.From([]);

        var resolvedViews = domain.Views.Select(view => ResolveView(domain, view)).ToList();
        var artifacts = new List<Artifact> {
            ContributedFile.Create(
                domain,
                $"{domain.Name}Views.cs",
                WriteViewsSource(domain, resolvedViews),
                nameof(ViewArtifactContributor)),
        };

        var http = analysis.GetMetadata<HttpSurfaceMetadata>(domain) is not null;
        var storage = analysis.GetMetadata<StorageMappingMetadata>(domain) is not null;
        if (http && !storage) {
            catalog.DeclareType(HttpContractModel.ArtifactType, mayPointAt: []);
            artifacts.Add(new Artifact(
                new ArtifactDescriptor(
                    ArtifactId.Create([domain.Name, "http-contract"], HttpContractModel.ArtifactType),
                    HttpContractModel.Producer,
                    []),
                BuildHttpContract(domain, resolvedViews)));
        }
        return ArtifactContribution.From(artifacts);
    }

    private sealed record ResolvedField(
        ViewField Field,
        string TypeName,
        bool IsOptional,
        ImportedContract? Contract,
        bool IsImportedEnum);

    private sealed record ResolvedView(DomainView View, IReadOnlyList<ResolvedField> Fields);

    private static ResolvedView ResolveView(Domain domain, DomainView view) {
        var sources = view.Sources.ToDictionary(source => source.Name, StringComparer.Ordinal);
        var fields = new List<ResolvedField>(view.Fields.Count);
        foreach (var field in view.Fields) {
            if (!sources.TryGetValue(field.SourceName, out var source))
                throw new InvalidOperationException(
                    $"View '{domain.Name}.{view.Name}' field '{field.Name}' references undeclared source '{field.SourceName}'.");
            if (!TryResolveContractField(domain, source, field.FieldName, out var contract, out var typeName, out var optional, out var isEnum))
                throw new InvalidOperationException(
                    $"View '{domain.Name}.{view.Name}' field '{field.Name}' cannot resolve '{source.Entity}.{field.FieldName}' on any imported contract.");
            if (!ContractValueShape.IsBuiltInClrType(typeName)
                && !isEnum
                && !contract.Types.Any(item => string.Equals(item.Name, typeName, StringComparison.Ordinal))) {
                throw new InvalidOperationException(
                    $"View '{domain.Name}.{view.Name}' field '{field.Name}' has type '{typeName}', which is not a built-in scalar, imported enum or imported value type of contract '{contract.Name}'.");
            }
            fields.Add(new ResolvedField(field, typeName, optional, contract, isEnum));
        }
        return new ResolvedView(view, fields);
    }

    private static bool TryResolveContractField(
        Domain domain,
        ViewSource source,
        string fieldName,
        out ImportedContract contract,
        out string typeName,
        out bool isOptional,
        out bool isEnum) {
        foreach (var candidate in domain.ImportedContracts) {
            var surface = candidate.EntitySurfaces.FirstOrDefault(item =>
                string.Equals(item.Entity, source.Entity, StringComparison.Ordinal));
            var exportedField = surface?.Fields.FirstOrDefault(item =>
                string.Equals(item.Name, fieldName, StringComparison.Ordinal));
            if (exportedField is not null) {
                var resolvedName = exportedField.TypeName;
                contract = candidate;
                typeName = resolvedName;
                isOptional = exportedField.IsOptional;
                isEnum = candidate.Enums.Any(item => string.Equals(item.Name, resolvedName, StringComparison.Ordinal));
                return true;
            }
            var key = candidate.EntityKeys.FirstOrDefault(item =>
                string.Equals(item.Entity, source.Entity, StringComparison.Ordinal));
            var keyField = key?.KeyFields.FirstOrDefault(item =>
                string.Equals(item.Name, fieldName, StringComparison.Ordinal));
            if (keyField is not null) {
                var resolvedName = keyField.TypeName;
                contract = candidate;
                typeName = resolvedName;
                isOptional = false;
                isEnum = candidate.Enums.Any(item => string.Equals(item.Name, resolvedName, StringComparison.Ordinal));
                return true;
            }
        }
        contract = null!;
        typeName = "";
        isOptional = false;
        isEnum = false;
        return false;
    }

    private static string WriteViewsSource(Domain domain, IReadOnlyList<ResolvedView> views) {
        var records = new List<string>();
        var usesSystem = views.SelectMany(view => view.Fields)
            .Any(field => ContractValueShape.IsBuiltInClrType(field.TypeName)
                && SystemTypeNames.Contains(ContractValueShape.ClrTypeName(field.TypeName)));
        foreach (var resolved in views) {
            var parameters = new List<string>();
            foreach (var field in resolved.Fields) {
                var type = DtoType(field);
                if (field.IsOptional)
                    type += "?";
                parameters.Add($"{type} {EscapeIdentifier(DomainTypeMapping.ToPascalCase(field.Field.Name))}");
            }
            records.Add($"public sealed record {EscapeIdentifier(resolved.View.Name)}({string.Join(", ", parameters)});");
        }

        var builder = new StringBuilder();
        builder.Append("// <auto-generated/>\n");
        builder.Append("#nullable enable\n\n");
        if (usesSystem)
            builder.Append("using System;\n\n");
        builder.Append("namespace ").Append(CSharpEmit.CSharpNamespace(domain)).Append(";\n\n");
        for (var index = 0; index < records.Count; index++) {
            builder.Append(records[index]).Append('\n');
            if (index < records.Count - 1)
                builder.Append('\n');
        }
        return builder.ToString();
    }

    private static string DtoType(ResolvedField field) {
        if (ContractValueShape.IsBuiltInClrType(field.TypeName))
            return ContractValueShape.ClrTypeName(field.TypeName);
        var contract = field.Contract
            ?? throw new InvalidOperationException(
                $"View field type '{field.TypeName}' is neither a built-in scalar nor an imported contract type.");
        var owner = Escape(DomainTypeMapping.ToPascalCase(contract.SourceIdentifier));
        return $"global::Poly.Generated.{owner}.{EscapeIdentifier(ContractValueShape.ClrTypeName(field.TypeName))}";
    }

    private static HttpContractModel BuildHttpContract(Domain domain, IReadOnlyList<ResolvedView> views) {
        var types = new List<HttpContractType>();
        var typeKeys = new HashSet<(string Domain, string Name)>();
        void AddType(HttpContractType type) {
            if (typeKeys.Add((type.Domain, type.Name)))
                types.Add(type);
        }

        foreach (var resolved in views) {
            var properties = resolved.Fields
                .Select(field => new HttpContractProperty(
                    JsonNamingPolicy.CamelCase.ConvertName(DomainTypeMapping.ToPascalCase(field.Field.Name)),
                    HttpFieldType(field)))
                .ToList();
            AddType(new HttpContractType(
                domain.Name,
                resolved.View.Name,
                HttpContractTypeKind.Record,
                properties,
                []));
        }

        AddType(ProblemContractType());

        var pending = new Queue<ResolvedField>();
        var queued = new HashSet<(string Contract, string TypeName)>();
        void Enqueue(ResolvedField field) {
            if (field.Contract is null || ContractValueShape.IsBuiltInClrType(field.TypeName))
                return;
            if (queued.Add((field.Contract.SourceIdentifier, field.TypeName)))
                pending.Enqueue(field);
        }
        foreach (var resolved in views) {
            foreach (var field in resolved.Fields)
                Enqueue(field);
        }
        while (pending.Count > 0) {
            var field = pending.Dequeue();
            var contract = field.Contract!;
            if (contract.Enums.FirstOrDefault(item =>
                    string.Equals(item.Name, field.TypeName, StringComparison.Ordinal)) is { } enumType) {
                AddType(new HttpContractType(
                    contract.SourceIdentifier,
                    enumType.Name,
                    HttpContractTypeKind.Enum,
                    [],
                    [.. enumType.MemberNames]));
                continue;
            }
            var valueType = contract.Types.FirstOrDefault(item =>
                string.Equals(item.Name, field.TypeName, StringComparison.Ordinal));
            if (valueType is null)
                continue;
            var properties = ContractValueShape.Members(contract, valueType)
                .Select(member => {
                    var memberField = new ResolvedField(
                        new ViewField(member.Name, "", member.DomainName),
                        member.TypeName,
                        false,
                        contract,
                        member.IsEnum);
                    Enqueue(memberField);
                    return new HttpContractProperty(
                        JsonNamingPolicy.CamelCase.ConvertName(member.Name),
                        ContractValueShape.IsBuiltInClrType(member.TypeName)
                            ? ContractValueShape.ClrTypeName(member.TypeName)
                            : ContractValueShape.ClrTypeName(member.TypeName));
                })
                .ToList();
            AddType(new HttpContractType(
                contract.SourceIdentifier,
                valueType.Name,
                HttpContractTypeKind.Record,
                properties,
                []));
        }

        var operations = views.Select(resolved => new HttpContractOperation(
            $"{DomainStem(domain.Name)}Get{resolved.View.Name}Async",
            "GET",
            resolved.View.RoutePath,
            resolved.View.Parameters
                .Select(parameter => new HttpContractParameter(
                    parameter.Name,
                    ContractValueShape.ClrTypeName(parameter.Type.TypeName)))
                .ToList(),
            null,
            resolved.View.NotFoundNullCode is null ? resolved.View.Name : resolved.View.Name + "?",
            200,
            resolved.View.NotFoundNullCode,
            [])).ToList();

        return new HttpContractModel(
            domain.Name,
            CSharpEmit.CSharpNamespace(domain),
            types,
            operations);
    }

    private static string HttpFieldType(ResolvedField field) {
        var type = ContractValueShape.ClrTypeName(field.TypeName);
        return field.IsOptional ? type + "?" : type;
    }

    private static HttpContractType ProblemContractType() {
        IReadOnlyList<HttpContractProperty> properties = [
            new("type", "string?", null),
            new("title", "string?", null),
            new("status", "int", null),
            new("detail", "string?", null),
            new("instance", "string?", null),
            new("code", "string?", null),
            new("elementPath", "string?", null),
            new("guard", "string?", null),
        ];
        return new HttpContractType("", "Problem", HttpContractTypeKind.Record, properties, []);
    }

    private static string DomainStem(string name) {
        var parts = name.Split(['.', '-', '_', ' '], StringSplitOptions.RemoveEmptyEntries);
        var stem = string.Concat(parts.Select(DomainTypeMapping.ToPascalCase));
        var builder = new StringBuilder(stem.Length);
        foreach (var character in stem) {
            if (char.IsLetterOrDigit(character) || character == '_')
                builder.Append(character);
        }
        if (builder.Length == 0)
            return "Domain";
        return char.IsDigit(builder[0]) ? "D" + builder : builder.ToString();
    }

    private static string EscapeIdentifier(string identifier) =>
        Keywords.Contains(identifier) ? "@" + identifier : identifier;

    private static string Escape(string identifier) {
        if (identifier.Length == 0)
            return "_";
        var builder = new StringBuilder(identifier.Length);
        foreach (var character in identifier)
            builder.Append(char.IsLetterOrDigit(character) || character == '_' ? character : '_');
        var value = builder.ToString();
        if (char.IsDigit(value[0]))
            value = "_" + value;
        return Keywords.Contains(value) ? "@" + value : value;
    }
}
