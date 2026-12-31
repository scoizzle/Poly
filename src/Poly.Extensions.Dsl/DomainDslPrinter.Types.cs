using Poly.DomainModeling.Ontology;

using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Extensions.Dsl;

// DomainDslPrinter partial: enum, value-type and facet printing (G-00b mechanical split).
public sealed partial class DomainDslPrinter {
    private void PrintEnumType(EnumType enumType) {
        _sb.Append(enumType.Visibility == Visibility.Public
            ? $"{enumType.Name}: public enum"
            : $"{enumType.Name}: enum");
        foreach (var facet in enumType.Facets) {
            _sb.Append(' ');
            _sb.Append(PrintFacet(facet));
        }
        _sb.AppendLine(" {");
        foreach (var member in enumType.MemberNames) {
            _sb.Append($"  {member}");
            if (enumType.MemberFacets.TryGetValue(member, out var facets)) {
                foreach (var facet in facets) {
                    _sb.Append(' ');
                    _sb.Append(PrintFacet(facet));
                }
            }
            _sb.AppendLine(",");
        }
        _sb.AppendLine("}");
        _sb.AppendLine();
    }

    private void PrintNamedConstrainedType(NamedConstrainedType namedType) {
        _sb.Append(namedType.Name);
        _sb.Append(namedType.Visibility == Visibility.Public ? ": public " : ": ");
        _sb.Append(PrintTypeName(namedType.BaseType));
        AppendPrintedConstraints(namedType.Constraints);
        _sb.AppendLine();
    }

    private void PrintValueType(ValueType valueType) {
        _sb.Append(valueType.Name)
            .Append(valueType.Visibility == Visibility.Public ? ": public value" : ": value");
        _sb.AppendLine(" {");
        foreach (var prop in valueType.Properties) {
            _sb.Append("  ");
            _sb.Append(prop.Name);
            _sb.Append(": ");
            _sb.Append(PrintTypeName(prop.Type));
            AppendPrintedConstraints(prop.DeclaredConstraints ?? prop.Constraints);
            _sb.AppendLine();
        }
        _sb.AppendLine("}");
    }

    private string PrintFacet(Facet facet, string? propertyName = null) {
        var text = _annotations?.TryPrint(facet);
        if (text is not null)
            return text;

        var location = propertyName is null ? "" : $" on property '{propertyName}'";
        if (facet is Annotation ann) {
            throw new FormatException(
                $"Cannot print annotation '{ann.Name}'{location} — no pack registered for this keyword.");
        }

        throw new FormatException(
            $"Cannot print facet of type '{facet.GetType().Name}'{location} — no pack registered for it.");
    }
}