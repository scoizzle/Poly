using Poly.DomainModeling.Ontology;

using TokenKind = Poly.Extensions.Dsl.DslTokenKind;

namespace Poly.Extensions.Dsl;

// DomainResolver (Types) — type-reference resolution (primitive vs named types and property references).

public sealed partial class DomainResolver {
    private string ParseTypeName() {
        if (IsPrimitiveType(Current.Kind)) {
            var typeName = Current.Kind switch {
                TokenKind.Text => "Text",
                TokenKind.NumberType => "Number",
                TokenKind.BooleanType => "Boolean",
                _ => throw Error($"Unknown type '{Current.Kind}'"),
            };
            Advance();
            return typeName;
        }
        if (Current.Kind == TokenKind.Identifier) {
            return ExpectIdentifier(TokenKind.Identifier, "type name");
        }
        throw Error($"Expected a type name, got '{Shown(Current)}'");
    }

    /// <summary>
    /// Parses a type reference: a primitive keyword, a named type/declared type, or the
    /// property reference form <c>Owner.Property</c>.
    /// </summary>
    private DomainTypeReference ParseTypeReference() {
        var typeName = ParseTypeName();
        return Current.Kind == TokenKind.Dot
            ? ParsePropertyReferenceTail(typeName)
            : new DomainTypeReference(typeName);
    }

    private DomainTypeReference ParsePropertyReferenceTail(string owner) {
        Advance(); // '.'
        var member = ParseTypeName();
        return new DomainTypeReference($"{owner}.{member}") {
            ReferenceOwner = owner,
            ReferenceMember = member,
        };
    }

    /// <summary>The base type hint used while parsing range bounds on a declared type name.</summary>
    private string? TypeHint(DomainTypeReference reference) {
        string name;
        if (reference.ReferenceOwner is not null) {
            if (reference.ReferenceMember is null
                || !_entityPropertyTypeHints.TryGetValue(
                    (reference.ReferenceOwner, reference.ReferenceMember), out var propertyHint))
                return null;
            name = propertyHint;
        }
        else {
            name = reference.TypeName;
        }
        if (_namedTypeBaseNames.Count == 0 && !name.Contains('.', StringComparison.Ordinal))
            return name;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (seen.Add(name)) {
            var dot = name.IndexOf('.', StringComparison.Ordinal);
            if (dot > 0 && dot < name.Length - 1) {
                if (!_entityPropertyTypeHints.TryGetValue((name[..dot], name[(dot + 1)..]), out var next)
                    || next is null)
                    break;
                name = next;
                continue;
            }
            if (!_namedTypeBaseNames.TryGetValue(name, out var baseName) || baseName is null)
                break;
            name = baseName;
        }
        return name;
    }

    private static bool IsPrimitiveType(TokenKind kind) => kind switch {
        TokenKind.Text or TokenKind.NumberType or TokenKind.BooleanType => true,
        _ => false,
    };

    private bool IsKnownPrimitiveName(string name) =>
        _primitiveTypeNames.Contains(name);
}