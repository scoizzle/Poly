using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;

using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Syntax;

namespace Poly.Tests.PlSql.Syntax;

/// <summary>Reads the syntax forms by reflection, so a form added without a test-side case is still walked.</summary>
internal static class PlSqlSyntaxInspection {
    // Fixed words of the forms that are identifiers to the tokenizer; a form need not repeat them.
    private static readonly HashSet<string> FormWords = new(StringComparer.Ordinal) {
        "ACCESSIBLE", "ARRAY", "BODY", "BULK", "BYTE", "CAST", "CHAR", "COLLECT", "COMMIT", "CONSTANT", "CONTINUE", "DATE",
        "DETERMINISTIC", "EDITIONABLE", "ESCAPE", "EXECUTE", "EXIT", "FALSE", "IMMEDIATE", "INTERVAL", "LOCAL", "NOCOPY",
        "NONEDITIONABLE", "OPEN", "OUT", "PACKAGE", "PRAGMA", "RAISE", "RANGE", "RECORD", "REF", "REPLACE", "RETURN", "RETURNING",
        "REVERSE", "ROLLBACK", "ROWTYPE", "SAVEPOINT", "TIME", "TIMESTAMP", "TRUE", "USING", "VARRAY", "VARYING", "WORK", "ZONE",
    };

    private static readonly HashSet<string> StructureWords = new(StringComparer.Ordinal) {
        "EDITIONABLE", "ELSIF", "LOOP", "NONEDITIONABLE", "REPLACE", "WHILE",
    };

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Properties = new();

    private static PropertyInfo[] PropertiesOf(PlSqlSyntax form) =>
        Properties.GetOrAdd(form.GetType(), static type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance));

    public static IReadOnlyList<PlSqlSyntax> ChildrenOf(PlSqlSyntax form) {
        var children = new List<PlSqlSyntax>();
        foreach (var property in PropertiesOf(form)) {
            switch (property.GetValue(form)) {
                case PlSqlSyntax child: children.Add(child); break;
                case string: break;
                case IEnumerable items: children.AddRange(items.Cast<PlSqlSyntax>()); break;
            }
        }
        return [.. children.OrderBy(static child => child.Range.Start).ThenBy(static child => child.Range.End)];
    }

    public static IEnumerable<PlSqlSyntax> Descendants(PlSqlSyntax form) {
        var pending = new Stack<PlSqlSyntax>([form]);
        while (pending.TryPop(out var next)) {
            yield return next;
            foreach (var child in ChildrenOf(next).Reverse())
                pending.Push(child);
        }
    }

    public static IEnumerable<PlSqlSyntax> Forms(PlSqlDocument document) => document.Units.SelectMany(Descendants);

    public static string TextOf(PlSqlDocument document, TokenRange range) => range.Length == 0 ? "" :
        document.Source.Text[document.Tokens[range.Start].Start..(document.Tokens[range.End - 1].Start + document.Tokens[range.End - 1].Length)].ToString();

    /// <summary>The tree with its token ranges, spans and values, without the letters' case.</summary>
    public static string Dump(PlSqlDocument document) {
        var text = new StringBuilder();
        foreach (var form in Forms(document)) {
            text.Append(form.GetType().Name).Append(' ').Append(form.Range).Append(' ').Append(document.SpanOf(form.Range));
            foreach (var property in PropertiesOf(form).Where(static property => property.Name != nameof(PlSqlName.Written)
                && (property.PropertyType == typeof(string) || property.PropertyType.IsEnum || property.PropertyType == typeof(bool))))
                text.Append(' ').Append(property.Name).Append('=').Append(property.GetValue(form)?.ToString()?.ToUpperInvariant());
            text.AppendLine();
        }
        return text.ToString();
    }

    /// <summary>
    /// What is wrong with the account of the document's tokens, or empty. Each token is in a matched form, in the structure
    /// around one, or in one ledger entry; and what a form matched is in the form, not lost in the fold.
    /// </summary>
    public static string AccountErrors(PlSqlDocument document) {
        var errors = new StringBuilder();
        var count = document.Tokens.Length - 1;
        var entries = new int[count];
        var spans = Enumerable.Range(0, count).Select(i => document.SpanOf(new(i, i + 1))).ToArray();
        foreach (var entry in document.Entries.Where(static entry => entry.Span is not null)) {
            for (var i = 0; i < count; i++) {
                if (IsInside(spans[i], entry.Span!))
                    entries[i]++;
            }
        }
        for (var i = 0; i < count; i++) {
            if (entries[i] != (document.Uses[i] == PlSqlTokenUse.Ledger ? 1 : 0))
                errors.AppendLine($"token {i} '{document.Tokens[i].Text}' is {document.Uses[i]} and in {entries[i]} entries");
        }

        var owners = new PlSqlSyntax?[count];
        foreach (var form in Forms(document)) {
            var previous = form.Range.Start;
            foreach (var child in ChildrenOf(form)) {
                if (child.Range.Start < previous || child.Range.End > form.Range.End)
                    errors.AppendLine($"{child.GetType().Name} {child.Range} overlaps a sibling or leaves {form.GetType().Name} {form.Range}");
                previous = child.Range.End;
            }
            for (var i = form.Range.Start; i < form.Range.End; i++)
                owners[i] = form;
        }
        for (var i = 0; i < count; i++) {
            var token = document.Tokens[i];
            var isNamed = document.Uses[i] switch {
                PlSqlTokenUse.Form => owners[i] is { } owner && IsHeld(token, owner),
                PlSqlTokenUse.Structure => token.Kind switch {
                    PlSqlTokenKind.UnitEnd => true,
                    // The name after END.
                    PlSqlTokenKind.Identifier or PlSqlTokenKind.QuotedIdentifier => StructureWords.Contains(token.Folded())
                        || Enumerable.Range(Math.Max(0, i - 2), Math.Min(2, i)).Any(at => document.Tokens[at].Kind == PlSqlTokenKind.End),
                    PlSqlTokenKind.Number or PlSqlTokenKind.String or PlSqlTokenKind.Bind => false,
                    _ => owners[i] is not null,
                },
                PlSqlTokenUse.Ledger => true,
                _ => false,
            };
            if (!isNamed)
                errors.AppendLine($"token {i} '{token.Text}' is {document.Uses[i]} but {owners[i]?.GetType().Name ?? "no form"} does not hold it");
        }
        return errors.ToString();
    }

    private static bool IsHeld(PlSqlToken token, PlSqlSyntax owner) {
        if (owner is PlSqlPragma or PlSqlHeaderProperty)
            return true;
        return token.Kind switch {
            PlSqlTokenKind.Identifier or PlSqlTokenKind.QuotedIdentifier => owner is PlSqlName name ? name.Folded == token.Folded() : FormWords.Contains(token.Folded()),
            PlSqlTokenKind.Number => owner is PlSqlNumberLiteral number && token.Text.SequenceEqual(number.Text),
            PlSqlTokenKind.String => owner is PlSqlStringLiteral or PlSqlDatetimeLiteral or PlSqlIntervalLiteral,
            PlSqlTokenKind.Bind => owner is PlSqlBindExpression bind && bind.Name == token.Folded(),
            PlSqlTokenKind.Unknown or PlSqlTokenKind.Unterminated or PlSqlTokenKind.Substitution => false,
            _ => owner is not (PlSqlNameExpression or PlSqlNumberLiteral or PlSqlUnreadExpression or PlSqlUnreadStatement or PlSqlUnreadDeclaration),
        };
    }

    private static bool IsInside(SourceSpan inner, SourceSpan outer) =>
        (inner.Line, inner.Column).CompareTo((outer.Line, outer.Column)) >= 0 && (inner.EndLine, inner.EndColumn).CompareTo((outer.EndLine, outer.EndColumn)) <= 0;
}
