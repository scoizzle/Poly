using Poly.Extensions.PlSql.Syntax;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>Which declaration a dotted name means.</summary>
internal sealed partial class PlSqlLowering {
    /// <summary>
    /// From the innermost scope outwards. A scope's own name can qualify what it declares. A scope whose
    /// unread text may declare the name ends the search.
    /// </summary>
    private static PlSqlReference FindInScopes(IReadOnlyList<PlSqlName> parts, PlSqlScope scope) {
        var position = parts[0].Range.Start;
        for (var at = scope; at is not null; at = at.Parent) {
            if (at.Find(parts[0].Folded, scope, position) is { Count: > 0 } found)
                return new(found, 1);
            if (parts.Count > 1 && at.IsNamed(parts[0].Folded) && at.Find(parts[1].Folded, scope, position) is { Count: > 0 } qualified)
                return new(qualified, 2);
            if (at.MayDeclareUnread(parts[0].Folded, scope, position)
                || parts.Count > 1 && at.IsNamed(parts[0].Folded) && at.MayDeclareUnread(parts[1].Folded, scope, position))
                return new([], 1, IsHidden: true);
        }
        return new([], 0);
    }

    /// <summary>Whether the name means something else if the specification that was not read does not declare it.</summary>
    private bool IsAssumedAgainstAnother(PlSqlReference reference, IReadOnlyList<PlSqlName> parts, PlSqlScope scope) =>
        reference is { Parts: 1, Symbols.Count: > 0 } && reference.Symbols.All(symbol => symbol.Scope.IsAssumed(symbol, scope, parts[0].Range.Start))
        && (OracleRoutineRules.ContextOf(parts[0].Folded) is not (null or OracleRoutineContext.Sql) || FindOutside(parts, scope).Symbols.Count > 0);

    /// <summary>What other packages and standalone subprograms declare, with or without the schema.</summary>
    private PlSqlReference FindOutside(IReadOnlyList<PlSqlName> parts, PlSqlScope scope) {
        if (parts.Count > 1 && FindInPackage(schema: null, parts[0], parts[1], scope) is { Count: > 0 } member)
            return new(member, 2);
        if (parts.Count > 2 && FindInPackage(parts[0].Folded, parts[1], parts[2], scope) is { Count: > 0 } qualified)
            return new(qualified, 3);
        if (FindStandalone(null, parts[0]) is { Count: > 0 } standalone)
            return new(standalone, 1);
        if (parts.Count > 1 && FindStandalone(parts[0].Folded, parts[1]) is { Count: > 0 } owned)
            return new(owned, 2);
        return new([], 0);
    }

    private IReadOnlyList<PlSqlSymbol> FindInPackage(string? schema, PlSqlName package, PlSqlName member, PlSqlScope scope) {
        var candidates = _packages.Where(candidate => candidate.Name == package.Folded && (schema is null || candidate.Schema is null || candidate.Schema == schema)).ToList();
        if (candidates.Count > 1 && (schema ?? SchemaOf(scope)) is { } own)
            candidates.RemoveAll(candidate => candidate.Schema != own);
        // Two packages of one name in schemas the call does not state: neither is known to be the one.
        if (candidates is not [var only])
            return [];
        if (only.Specification is { } specification)
            return specification.Find(member.Folded, scope, package.Range.Start);
        // The specification was not read. A subprogram called from outside is one it declares; anything else may be private.
        return [.. only.Body!.Find(member.Folded, scope, package.Range.Start).Where(static symbol => symbol is PlSqlRoutineSymbol)];
    }

    private List<PlSqlRoutineSymbol> FindStandalone(string? schema, PlSqlName name) {
        var found = _standalone.Where(routine => routine.Name == name.Folded && (schema is null || SchemaOf(routine) is not { } stated || stated == schema)).ToList();
        // They cannot be overloads of each other.
        return found.Count > 1 ? [] : found;
    }

    private static string? SchemaOf(PlSqlRoutineSymbol routine) =>
        routine.Subprogram.Header.Name is { Parts: { Length: > 1 } parts } ? parts[0].Folded : null;

    private string? SchemaOf(PlSqlScope scope) {
        var outermost = scope;
        while (outermost.Parent is { } parent)
            outermost = parent;
        return _packages.Find(package => ReferenceEquals(package.Specification ?? package.Body, outermost))?.Schema;
    }

    private static TokenRange RangeOf(IReadOnlyList<PlSqlName> parts, int count) => new(parts[0].Range.Start, parts[count - 1].Range.End);

    /// <summary>The parts without the words that only say a name is predefined.</summary>
    private static IReadOnlyList<PlSqlName> WithoutStandard(IReadOnlyList<PlSqlName> parts) {
        var skipped = parts.Count > 1 && parts[0].Folded == "SYS" ? 1 : 0;
        if (parts.Count > skipped + 1 && parts[skipped].Folded is "STANDARD" or "DBMS_STANDARD")
            skipped++;
        return skipped == 0 ? parts : [.. parts.Skip(skipped)];
    }
}
