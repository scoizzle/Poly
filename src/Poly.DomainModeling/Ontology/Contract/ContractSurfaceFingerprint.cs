using System.Globalization;
using System.Security.Cryptography;
using Poly.Interpretation.Contracts;

namespace Poly.DomainModeling.Ontology.Contract;

/// <summary>
/// Canonical surface digest for an <see cref="ImportedContract"/> (spike #413 §3). Only the
/// public signature is hashed: endpoint source names, directions, kinds, payload types,
/// public entity names, enum members, constraints on public value-type properties, public
/// action preconditions, and the reserved <c>accepts</c> component.
/// <para>
/// Not hashed: implementation AST, effects, retries, auth, an internal constraint, an
/// internal value type, the exported endpoint <c>Name</c> suffix, the contract name, version,
/// or source identifier. The digest is the surface's identity; the version is the human pin.
/// </para>
/// </summary>
internal static class ContractSurfaceFingerprint {
    public static string Compute(ImportedContract contract) {
        ArgumentNullException.ThrowIfNull(contract);
        var lines = new List<string> { "surface|1" };

        foreach (var entity in contract.Entities.OrderBy(e => e, StringComparer.Ordinal))
            lines.Add($"entity|{entity}");

        foreach (var entityKey in contract.EntityKeys.OrderBy(e => e.Entity, StringComparer.Ordinal)) {
            var fields = string.Join(",", entityKey.KeyFields
                .Select(field => field.MinLength is null && field.MaxLength is null
                    ? $"{field.Name}:{field.TypeName}"
                    : $"{field.Name}:{field.TypeName}:len:{field.MinLength?.ToString() ?? ""}:{field.MaxLength?.ToString() ?? ""}"));
            lines.Add($"entitykey|{entityKey.Entity}|{fields}");
        }

        foreach (var surface in contract.EntitySurfaces.OrderBy(s => s.Entity, StringComparer.Ordinal)) {
            lines.Add($"entitysurface|{surface.Entity}");
            foreach (var action in surface.Actions
                         .Select(action => {
                             var parameters = string.Join(",", action.Parameters.Select(p => $"{p.Name}:{p.TypeName}"));
                             return $"{action.Name}|{parameters}|result:{action.ResultType ?? ""}|readonly:{action.IsReadOnly}";
                         })
                         .OrderBy(s => s, StringComparer.Ordinal)) {
                lines.Add($"entityaction|{surface.Entity}|{action}");
            }
            var orderedActions = surface.Actions
                .OrderBy(a => $"{a.Name}|{string.Join(",", a.Parameters.Select(p => $"{p.Name}:{p.TypeName}"))}", StringComparer.Ordinal)
                .ToList();
            foreach (var action in orderedActions) {
                var signature = string.Join(",", action.Parameters.Select(p => $"{p.Name}:{p.TypeName}"));
                foreach (var precondition in action.Preconditions
                             .Select(p => $"{p.Name}|{StructuralExpressionPrinter.PrintExpression(p.Expression)}")
                             .OrderBy(p => p, StringComparer.Ordinal)) {
                    lines.Add($"entityprecondition|{surface.Entity}|{action.Name}|{signature}|{precondition}");
                }
            }
            foreach (var action in orderedActions) {
                foreach (var target in action.TransitionTargets.OrderBy(t => t, StringComparer.Ordinal))
                    lines.Add($"entitytransition|{surface.Entity}|{action.Name}|{target}");
            }
            foreach (var field in surface.Fields.OrderBy(f => f.Name, StringComparer.Ordinal))
                lines.Add($"entityfield|{surface.Entity}|{field.Name}|{field.TypeName}{(field.IsOptional ? "|optional" : "")}{FieldFacts(field.Field)}");
            foreach (var policy in surface.Policies.OrderBy(p => p, StringComparer.Ordinal))
                lines.Add($"entitypolicy|{surface.Entity}|{policy}");
            if (surface.Stages.Count > 0) {
                foreach (var stage in surface.Stages)
                    lines.Add($"entitystage|{surface.Entity}|{stage}");
                if (surface.InitialStage is not null)
                    lines.Add($"entityinitialstage|{surface.Entity}|{surface.InitialStage}");
            }
            foreach (var stagePolicy in surface.StagePolicies
                         .OrderBy(pair => pair.Key, StringComparer.Ordinal)) {
                foreach (var policy in stagePolicy.Value
                             .Select(p => $"{p.Name}|{StructuralExpressionPrinter.PrintExpression(p.Expression)}")
                             .OrderBy(p => p, StringComparer.Ordinal))
                    lines.Add($"entitystagepolicy|{surface.Entity}|{stagePolicy.Key}|{policy}");
            }
        }

        foreach (var valueType in contract.Types.OrderBy(t => t.Name, StringComparer.Ordinal)) {
            lines.Add($"value|{valueType.Name}");
            foreach (var constraint in Constraints(valueType.Constraints))
                lines.Add($"valueconstraint|{valueType.Name}|{constraint}");
            foreach (var property in valueType.Properties.OrderBy(p => p.Name, StringComparer.Ordinal)) {
                lines.Add(
                    $"prop|{valueType.Name}|{property.Name}|{property.Type.TypeName}" +
                    $"|{string.Join(",", Constraints(property.Constraints))}");
            }
        }

        foreach (var namedType in contract.NamedTypes.OrderBy(t => t.Name, StringComparer.Ordinal)) {
            lines.Add($"namedtype|{namedType.Name}|{namedType.BaseTypeName}{FieldFacts(namedType.Field)}");
        }

        foreach (var enumType in contract.Enums.OrderBy(e => e.Name, StringComparer.Ordinal)) {
            foreach (var constraint in Constraints(enumType.Constraints))
                lines.Add($"enumconstraint|{enumType.Name}|{constraint}");
            lines.Add(
                $"enum|{enumType.Name}" +
                $"|{string.Join(",", enumType.MemberNames.OrderBy(m => m, StringComparer.Ordinal))}");
        }

        foreach (var endpoint in contract.Endpoints
                     .OrderBy(e => e.SourceName ?? e.Name, StringComparer.Ordinal)
                     .ThenBy(e => e.PayloadType.TypeName, StringComparer.Ordinal)
                     .ThenBy(e => e.Name, StringComparer.Ordinal)) {
            var sourceName = endpoint.SourceName ?? endpoint.Name;
            lines.Add(
                $"endpoint|{sourceName}|{endpoint.Direction}|{endpoint.Kind}|{endpoint.PayloadType.TypeName}" +
                $"|result:{endpoint.ResultType?.TypeName ?? ""}|param:{endpoint.ParameterName ?? ""}");
            foreach (var precondition in endpoint.Preconditions
                         .Select(p => $"{p.Name}|{StructuralExpressionPrinter.PrintExpression(p.Expression)}")
                         .OrderBy(p => p, StringComparer.Ordinal)) {
                lines.Add($"precondition|{sourceName}|{precondition}");
            }
        }

        // Decision 20: the surface may later declare the sensitivity classes it accepts.
        // The component is reserved now and empty; authoring an `accepts` must move the digest.
        lines.Add("accepts|");

        var canonical = string.Join("\n", lines);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static IEnumerable<string> Constraints(
        IEnumerable<Constraint> constraints) =>
        constraints
            .Select(StructuralExpressionPrinter.PrintConstraint)
            .OrderBy(c => c, StringComparer.Ordinal);

    private static string FieldFacts(ContractField? field) {
        if (field is null)
            return "";
        var parts = new List<string>();
        if (field.MinLength is not null || field.Bounds.Length is not null)
            parts.Add($"len:{field.MinLength?.ToString(CultureInfo.InvariantCulture) ?? ""}:{field.Bounds.Length?.ToString(CultureInfo.InvariantCulture) ?? ""}");
        if (field.RangeMinimum is not null || field.RangeMaximum is not null)
            parts.Add($"range:{FormatValue(field.RangeMinimum)}:{FormatValue(field.RangeMaximum)}");
        foreach (var pattern in field.Patterns.OrderBy(p => p, StringComparer.Ordinal))
            parts.Add($"pattern:{pattern}");
        foreach (var value in field.EqualsValues
                     .Select(v => FormatValue(v))
                     .OrderBy(v => v, StringComparer.Ordinal))
            parts.Add($"equals:{value}");
        return parts.Count == 0 ? "" : "|" + string.Join("|", parts);
    }

    private static string FormatValue(object? value) => value switch {
        null => "",
        string s => s,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };
}