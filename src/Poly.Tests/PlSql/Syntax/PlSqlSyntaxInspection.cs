using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;

using Poly.Extensions.PlSql.Syntax;

namespace Poly.Tests.PlSql.Syntax;

/// <summary>Reads the syntax forms by reflection, so a form added without a test-side case is still walked.</summary>
internal static class PlSqlSyntaxInspection {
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

    /// <summary>The reader's own check of the account, which it also makes for every document it reads.</summary>
    public static string AccountErrors(PlSqlDocument document) => string.Join("\n", PlSqlTokenAccount.ErrorsOf(document));
}
