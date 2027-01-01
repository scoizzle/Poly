namespace Poly.DomainModeling.Ontology;

/// <summary>
/// One parsed failure-message template (#1982): literal text with <c>{path}</c> or <c>{path:format}</c>
/// placeholders. <c>{{</c> and <c>}}</c> escape a brace. A placeholder is a dotted path, never an
/// expression; the format is a closed, target-free name (<see cref="FailureMessageFormats"/>).
/// </summary>
public sealed record MessageTemplate {
    private MessageTemplate(string text, IReadOnlyList<MessageTemplatePart> parts) {
        Text = text;
        Parts = parts;
    }

    /// <summary>The authored template source, escapes included.</summary>
    public string Text { get; }

    /// <summary>Literal and placeholder parts in source order.</summary>
    public IReadOnlyList<MessageTemplatePart> Parts { get; }

    /// <summary>Distinct placeholder paths in first-use order.</summary>
    public IEnumerable<string> PlaceholderPaths {
        get {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in Parts)
                if (part is MessagePlaceholder placeholder && seen.Add(placeholder.Path))
                    yield return placeholder.Path;
        }
    }

    /// <summary>Parses <paramref name="text"/>; a malformed template throws <see cref="MessageTemplateException"/>
    /// at the offending offset.</summary>
    public static MessageTemplate Parse(string text) {
        ArgumentNullException.ThrowIfNull(text);
        var parts = new List<MessageTemplatePart>();
        var literal = new StringBuilder();
        var i = 0;
        while (i < text.Length) {
            var c = text[i];
            if (c == '}') {
                if (i + 1 < text.Length && text[i + 1] == '}') {
                    literal.Append('}');
                    i += 2;
                    continue;
                }
                throw new MessageTemplateException("A '}' in a message must be escaped as '}}'.", i);
            }
            if (c != '{') {
                literal.Append(c);
                i++;
                continue;
            }
            if (i + 1 < text.Length && text[i + 1] == '{') {
                literal.Append('{');
                i += 2;
                continue;
            }
            var close = text.IndexOf('}', i + 1);
            if (close < 0)
                throw new MessageTemplateException("A message placeholder is missing its closing '}'.", i);
            var body = text.AsSpan(i + 1, close - i - 1).Trim();
            var colon = body.IndexOf(':');
            var path = (colon < 0 ? body : body[..colon]).Trim().ToString();
            var format = colon < 0 ? null : body[(colon + 1)..].Trim().ToString();
            if (!IsPath(path))
                throw new MessageTemplateException(
                    $"Message placeholder '{{{body}}}' must be a dotted name such as '{{amount}}' or '{{request.revision}}'.", i);
            if (format is { Length: 0 })
                throw new MessageTemplateException($"Message placeholder '{{{body}}}' has an empty format.", i);
            if (!FailureMessageFormats.IsKnown(format))
                throw new MessageTemplateException(
                    $"Message placeholder '{{{body}}}' has an unknown format; use number, number(0-9), date or datetime.", i);
            if (literal.Length > 0) {
                parts.Add(new MessageLiteral(literal.ToString()));
                literal.Clear();
            }
            parts.Add(new MessagePlaceholder(path, format, i));
            i = close + 1;
        }
        if (literal.Length > 0)
            parts.Add(new MessageLiteral(literal.ToString()));
        return new MessageTemplate(text, parts);
    }

    private static bool IsPath(string path) {
        if (path.Length == 0)
            return false;
        var segmentStart = true;
        foreach (var c in path) {
            if (c == '.') {
                if (segmentStart)
                    return false;
                segmentStart = true;
                continue;
            }
            if (segmentStart ? !(char.IsLetter(c) || c == '_') : !(char.IsLetterOrDigit(c) || c == '_'))
                return false;
            segmentStart = false;
        }
        return !segmentStart;
    }

    public bool Equals(MessageTemplate? other) =>
        other is not null && string.Equals(Text, other.Text, StringComparison.Ordinal);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Text);

    public override string ToString() => Text;
}

/// <summary>One part of a <see cref="MessageTemplate"/>.</summary>
public closed record MessageTemplatePart;

/// <summary>Literal text, escapes already removed.</summary>
public sealed record MessageLiteral(string Text) : MessageTemplatePart;

/// <summary>A <c>{path}</c> or <c>{path:format}</c> placeholder at <paramref name="Offset"/> in the template text.</summary>
public sealed record MessagePlaceholder(string Path, string? Format, int Offset) : MessageTemplatePart;

/// <summary>A malformed message template; <see cref="Offset"/> is the character offset in the template text.</summary>
public sealed class MessageTemplateException(string message, int offset) : FormatException(message) {
    public int Offset { get; } = offset;
}

/// <summary>
/// The closed, target-free placeholder format set (#1982): <c>number</c>, <c>number(n)</c> (n fraction
/// digits, 0-9), <c>date</c> and <c>datetime</c>. No placeholder format means "by type and culture".
/// </summary>
public static class FailureMessageFormats {
    /// <summary>True when <paramref name="format"/> is in the closed set.</summary>
    public static bool IsKnown(string? format) {
        if (format is null)
            return true;
        if (format is "number" or "date" or "datetime")
            return true;
        return format.Length == "number(0)".Length
            && format.StartsWith("number(", StringComparison.Ordinal)
            && char.IsAsciiDigit(format[7])
            && format[8] == ')';
    }
}
