using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Syntax;

namespace Poly.Extensions.PlSql;

/// <summary>
/// Reads literal SQL or PL/SQL command text with the existing PL/SQL reader and folds its qualified routine calls into
/// provider callables. The text is untrusted data: malformed input never throws and never guesses an endpoint.
/// </summary>
public sealed class PlSqlBoundaryTextResolver : IBoundaryTextResolver {
    public static PlSqlBoundaryTextResolver Instance { get; } = new();

    public BoundaryTextResolution Resolve(string commandText, IReadOnlyList<CallableFact> providerCallables) {
        ArgumentNullException.ThrowIfNull(commandText);
        ArgumentNullException.ThrowIfNull(providerCallables);
        if (string.IsNullOrWhiteSpace(commandText))
            return new BoundaryTextResolution([]);
        IReadOnlyList<BoundaryRoutineRef> calls;
        try {
            calls = ExecutionStack.RunOnParseStack(() => ExtractCalls(commandText));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) {
            return BoundaryTextResolution.Unresolved(unparseable: true);
        }
        var resolved = new List<BoundaryResolvedCall>(calls.Count);
        var uniqueCalls = calls.Distinct().ToList();
        foreach (var call in uniqueCalls) {
            var matches = providerCallables
                .Where(callable => string.Equals(callable.Member, call.Routine, StringComparison.Ordinal)
                    && callable.ParameterTypes.Count == call.ArgumentCount)
                .DistinctBy(static callable => callable.Id)
                .OrderBy(static callable => callable.Id, StringComparer.Ordinal)
                .ToList();
            // A bare name is a local or standard call unless a provider package actually defines it.
            if (!call.Routine.Contains('.', StringComparison.Ordinal) && matches.Count == 0)
                continue;
            if (matches.Count == 0) {
                resolved.Add(new BoundaryResolvedCall(call, BoundaryCallResolution.Unmapped, []));
            }
            else if (matches.Count > 1) {
                resolved.Add(new BoundaryResolvedCall(call, BoundaryCallResolution.Ambiguous,
                    [.. matches.Select(static item => new BoundaryEndpoint(item.Id, item.Member))]));
            }
            else {
                resolved.Add(new BoundaryResolvedCall(call, BoundaryCallResolution.Resolved,
                    [new BoundaryEndpoint(matches[0].Id, matches[0].Member)]));
            }
        }
        return new BoundaryTextResolution(resolved);
    }

    private static IReadOnlyList<BoundaryRoutineRef> ExtractCalls(string commandText) {
        foreach (var candidate in Candidates(commandText)) {
            var calls = Parse(candidate);
            if (calls.Count > 0)
                return calls;
        }
        return [];
    }

    private static IEnumerable<string> Candidates(string text) {
        yield return text;
        var trimmed = text.Trim().TrimEnd(';').TrimEnd();
        if (trimmed.StartsWith("CALL ", StringComparison.OrdinalIgnoreCase)) {
            var call = trimmed[5..].Trim().TrimEnd(';').TrimEnd();
            yield return $"BEGIN {call}; END;";
        }
        if (trimmed.StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase)) {
            var from = trimmed.LastIndexOf(" FROM ", StringComparison.OrdinalIgnoreCase);
            if (from > 7) {
                var list = trimmed[7..from];
                var statements = string.Join("; ", list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(static expression => $"x := {expression}"));
                yield return $"DECLARE x NUMBER; BEGIN {statements}; END;";
            }
        }
        if (!trimmed.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) {
            yield return $"BEGIN {trimmed}; END;";
        }
    }

    private static IReadOnlyList<BoundaryRoutineRef> Parse(string text) {
        var document = PlSqlReader.Read("boundary-command.sql", text);
        var calls = new List<(int Start, BoundaryRoutineRef Call)>();
        var pending = new Stack<PlSqlSyntax>();
        foreach (var unit in document.Units)
            pending.Push(unit);
        while (pending.TryPop(out var form)) {
            switch (form) {
                case PlSqlCallOrIndex callOrIndex: {
                        var name = QualifiedName(callOrIndex.Target);
                        if (name is not null)
                            calls.Add((callOrIndex.Range.Start, new BoundaryRoutineRef(name, callOrIndex.Arguments.Length)));
                        break;
                    }
                case PlSqlCall call when call.Callee is not PlSqlCallOrIndex: {
                        var name = QualifiedName(call.Callee);
                        if (name is not null)
                            calls.Add((call.Range.Start, new BoundaryRoutineRef(name, 0)));
                        break;
                    }
            }
            var children = PlSqlTokenAccount.ChildrenOf(form);
            for (var i = children.Count - 1; i >= 0; i--)
                pending.Push(children[i]);
        }
        return [.. calls.OrderBy(static item => item.Start).Select(static item => item.Call)];
    }

    private static string? QualifiedName(PlSqlExpression expression) => expression switch {
        PlSqlNameExpression name => name.Name.Folded,
        PlSqlMemberAccess access when QualifiedName(access.Target) is { } prefix => $"{prefix}.{access.Name.Folded}",
        _ => null,
    };
}
