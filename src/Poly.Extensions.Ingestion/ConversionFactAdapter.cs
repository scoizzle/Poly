using System.Globalization;
using System.Text.RegularExpressions;

using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.Ingestion;

/// <summary>
/// The bridge from Poly's own conversion analysis to the persisted fact: a front end that lowers to the Poly AST converts
/// each <see cref="ConversionMetadata"/> here. A front end with its own binder builds <see cref="ConversionFact"/> directly.
/// </summary>
public static partial class ConversionFactAdapter {
    /// <param name="conversion">The recorded conversion, with the category its type system gave it.</param>
    /// <param name="system">The analysis' type system, which spells the types.</param>
    /// <param name="language">The language of the source.</param>
    /// <param name="span">The conversion's range, usually <see cref="SourceSpan.From"/> its <see cref="ConversionMetadata.Span"/>.
    /// The front end states it, because a location holds a document index and not a path.</param>
    /// <param name="site">What the conversion happens at.</param>
    /// <param name="member">The enclosing member, qualified.</param>
    public static ConversionFact From(
        ConversionMetadata conversion, ITypeSystem system, string language, SourceSpan span, string site,
        string? member = null) {
        ArgumentNullException.ThrowIfNull(conversion);
        ArgumentNullException.ThrowIfNull(system);
        return new ConversionFact(
            language, span, Spell(system, conversion.SourceType), Spell(system, conversion.TargetType),
            conversion.Kind, conversion.IsImplicit, site, conversion.InnerKind, conversion.Category, conversion.Traits,
            conversion.Method is { } method ? $"{NameOf(method.DeclaringTypeDefinition)}.{method.Name}" : null,
            member, ConstantText(conversion.Constant));
    }

    /// <summary>The system's word for the type, <c>T?</c> for its nullable form of <c>T</c>, else the full name.</summary>
    private static string Spell(ITypeSystem system, ITypeDefinition type) =>
        system.Spell(type)
        ?? (system.NullableOf(type) is { } underlying ? $"{Spell(system, underlying)}?" : NameOf(type));

    /// <summary>The full name without the assembly versions a closed CLR generic's carries: they would change every id
    /// when the runtime is updated.</summary>
    private static string NameOf(ITypeDefinition type) => AssemblyQualifier.Replace(type.FullName, "");

    [GeneratedRegex(@", [^\[\]]*Version=[^\[\]]*", RegexOptions.CultureInvariant)]
    private static partial Regex AssemblyQualifier { get; }

    private static string? ConstantText(object? constant) => constant switch {
        null => null,
        DateTime or DateTimeOffset or DateOnly or TimeOnly =>
            ((IFormattable)constant).ToString("O", CultureInfo.InvariantCulture),
        IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
        _ => constant.ToString(),
    };
}
