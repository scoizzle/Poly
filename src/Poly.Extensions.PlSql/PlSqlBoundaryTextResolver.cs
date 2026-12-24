using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Syntax;

namespace Poly.Extensions.PlSql;

/// <summary>
/// Reads literal SQL or PL/SQL command text with the existing PL/SQL reader and folds its qualified routine calls into
/// provider callables. The text is untrusted data: malformed input never throws and never guesses an endpoint.
/// </summary>
public sealed class PlSqlBoundaryTextResolver : IBoundaryTextResolver {
    private const int MaxTextLength = 32 * 1024;
    private const int MaxNestingDepth = 128;
    private const int MaxCacheEntries = 256;

    private readonly object _cacheLock = new();
    private readonly Dictionary<string, Extracted> _cache = new(StringComparer.Ordinal);

    public static PlSqlBoundaryTextResolver Instance { get; } = new();

    private sealed record Extracted(IReadOnlyList<BoundaryRoutineRef> Calls, bool Unparseable);

    public BoundaryTextResolution Resolve(string commandText, IReadOnlyList<CallableFact> providerCallables) {
        ArgumentNullException.ThrowIfNull(commandText);
        ArgumentNullException.ThrowIfNull(providerCallables);
        if (string.IsNullOrWhiteSpace(commandText))
            return new BoundaryTextResolution([]);
        var extracted = Extract(commandText);
        if (extracted.Unparseable)
            return BoundaryTextResolution.Unresolved(unparseable: true);
        if (extracted.Calls.Count == 0)
            return new BoundaryTextResolution([]);
        var resolved = new List<BoundaryResolvedCall>(extracted.Calls.Count);
        var uniqueCalls = extracted.Calls.Distinct().ToList();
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

    private Extracted Extract(string commandText) {
        if (commandText.Length <= MaxTextLength) {
            lock (_cacheLock) {
                if (_cache.TryGetValue(commandText, out var cached))
                    return cached;
            }
        }
        Extracted extracted;
        // Bound work before the recursive reader sees untrusted text: an oversized or deeply nested command cannot
        // stall analysis. Call-like qualification still makes the skip an honest unresolved ledger entry.
        if (commandText.Length > MaxTextLength || ExceedsNestingDepth(commandText, MaxNestingDepth))
            extracted = new Extracted([], HasCallLikeQualification(commandText));
        else {
            try {
                var calls = ExtractCalls(commandText);
                extracted = new Extracted(calls, calls.Count == 0 && HasCallLikeQualification(commandText));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) {
                extracted = new Extracted([], HasCallLikeQualification(commandText));
            }
        }
        if (commandText.Length <= MaxTextLength) {
            lock (_cacheLock) {
                if (_cache.Count >= MaxCacheEntries)
                    _cache.Clear();
                _cache[commandText] = extracted;
            }
        }
        return extracted;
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
        if (trimmed.StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase))
            // A cursor query keeps the select list, WHERE and every multi-argument call intact for the reader.
            yield return $"DECLARE CURSOR BOUNDARY_QUERY IS {trimmed}; BEGIN NULL; END;";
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

    /// <summary>Whether the unquoted text contains a dotted qualified name used as a call, not a table or column.</summary>
    private static bool HasCallLikeQualification(string text) {
        var index = 0;
        string? previousWord = null;
        while (index < text.Length) {
            var character = text[index];
            if (character == '\'') {
                index = SkipQuoted(text, index, '\'');
                continue;
            }
            if (character == '"') {
                index = SkipQuoted(text, index, '"');
                continue;
            }
            if (character == '-' && index + 1 < text.Length && text[index + 1] == '-') {
                while (index < text.Length && text[index] is not ('\n' or '\r'))
                    index++;
                continue;
            }
            if (character == '/' && index + 1 < text.Length && text[index + 1] == '*') {
                index += 2;
                while (index + 1 < text.Length && !(text[index] == '*' && text[index + 1] == '/'))
                    index++;
                index = Math.Min(text.Length, index + 2);
                continue;
            }
            if (!IsIdentifierStart(character)) {
                if (!char.IsWhiteSpace(character))
                    previousWord = null;
                index++;
                continue;
            }
            var blocked = IsTableContext(previousWord);
            var lastSegmentStart = index;
            var lastSegmentEnd = SkipIdentifier(text, index);
            index = lastSegmentEnd;
            var segments = 1;
            while (true) {
                var next = SkipWhitespace(text, index);
                if (next >= text.Length || text[next] != '.') {
                    if (!blocked && segments >= 2 && next < text.Length && text[next] == '(')
                        return true;
                    break;
                }
                var afterDot = SkipWhitespace(text, next + 1);
                if (afterDot >= text.Length || !IsIdentifierStart(text[afterDot])) {
                    index = next + 1;
                    break;
                }
                lastSegmentStart = afterDot;
                lastSegmentEnd = SkipIdentifier(text, afterDot);
                index = lastSegmentEnd;
                segments++;
                var afterName = SkipWhitespace(text, index);
                if (afterName >= text.Length)
                    break;
                if (!blocked && segments >= 2 && (text[afterName] == '(' || text[afterName] == ';'))
                    return true;
            }
            previousWord = text[lastSegmentStart..lastSegmentEnd];
        }
        return false;
    }

    private static bool IsTableContext(string? previousWord) =>
        previousWord is not null
        && (previousWord.Equals("FROM", StringComparison.OrdinalIgnoreCase)
            || previousWord.Equals("INTO", StringComparison.OrdinalIgnoreCase)
            || previousWord.Equals("JOIN", StringComparison.OrdinalIgnoreCase)
            || previousWord.Equals("UPDATE", StringComparison.OrdinalIgnoreCase)
            || previousWord.Equals("DELETE", StringComparison.OrdinalIgnoreCase)
            || previousWord.Equals("TABLE", StringComparison.OrdinalIgnoreCase)
            || previousWord.Equals("MERGE", StringComparison.OrdinalIgnoreCase)
            || previousWord.Equals("USING", StringComparison.OrdinalIgnoreCase)
            || previousWord.Equals("REFERENCES", StringComparison.OrdinalIgnoreCase));

    private static bool ExceedsNestingDepth(string text, int limit) {
        var depth = 0;
        var index = 0;
        while (index < text.Length) {
            var character = text[index];
            if (character == '\'') {
                index = SkipQuoted(text, index, '\'');
                continue;
            }
            if (character == '"') {
                index = SkipQuoted(text, index, '"');
                continue;
            }
            if (character == '-' && index + 1 < text.Length && text[index + 1] == '-') {
                while (index < text.Length && text[index] is not ('\n' or '\r'))
                    index++;
                continue;
            }
            if (character == '/' && index + 1 < text.Length && text[index + 1] == '*') {
                index += 2;
                while (index + 1 < text.Length && !(text[index] == '*' && text[index + 1] == '/'))
                    index++;
                index = Math.Min(text.Length, index + 2);
                continue;
            }
            if (character == '(' && ++depth > limit)
                return true;
            else if (character == ')' && depth > 0)
                depth--;
            index++;
        }
        return false;
    }

    private static int SkipQuoted(string text, int start, char quote) {
        var index = start + 1;
        while (index < text.Length) {
            if (text[index] == quote) {
                if (index + 1 < text.Length && text[index + 1] == quote) {
                    index += 2;
                    continue;
                }
                return index + 1;
            }
            index++;
        }
        return text.Length;
    }

    private static int SkipWhitespace(string text, int index) {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
            index++;
        return index;
    }

    private static bool IsIdentifierStart(char character) =>
        char.IsLetter(character) || character is '_' or '$';

    private static bool IsIdentifierPart(char character) =>
        char.IsLetterOrDigit(character) || character is '_' or '$' or '#';

    private static int SkipIdentifier(string text, int index) {
        while (index < text.Length && IsIdentifierPart(text[index]))
            index++;
        return index;
    }
}
