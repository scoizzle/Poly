using System.Text;

namespace Poly.Extensions.PlSql.Schema;

/// <summary>Reads a CSV export with a header row: commas, RFC 4180 quotes, and lines that end in any way.</summary>
internal static class DictionaryCsvReader {
    public static List<DictionaryRow> Read(string path, string text, CancellationToken cancellationToken) {
        var (at, line) = (text.StartsWith('\uFEFF') ? 1 : 0, 1);
        List<string>? header = null;
        var rows = new List<DictionaryRow>();
        while (at < text.Length) {
            cancellationToken.ThrowIfCancellationRequested();
            var start = line;
            var fields = ReadRecord(path, text, ref at, ref line);
            // A blank line, which an export can end with.
            if (fields is [""])
                continue;
            if (header is null) {
                header = fields;
                DictionarySchemaReader.RequireColumns(path, start, ValuesOf(start, fields));
            }
            else if (fields.Count != header.Count)
                throw new SchemaFileException(path, start, $"the row has {fields.Count} values and the header {header.Count}");
            else
                rows.Add(new(start, ValuesOf(start, fields)));
        }
        return header is null ? throw new SchemaFileException(path, line, "the file has no header row") : rows;

        Dictionary<string, string?> ValuesOf(int start, List<string> fields) {
            var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in header.Zip(fields)) {
                if (DictionarySchemaReader.IsRead(name.Trim()) && !values.TryAdd(name.Trim(), value.Length == 0 ? null : value))
                    throw new SchemaFileException(path, start, $"the header names the column {name.Trim()} twice");
            }
            return values;
        }
    }

    private static List<string> ReadRecord(string path, string text, ref int at, ref int line) {
        var fields = new List<string>();
        while (true) {
            fields.Add(at < text.Length && text[at] == '"' ? ReadQuoted(path, text, ref at, ref line) : ReadPlain(path, text, ref at, line));
            if (at >= text.Length)
                return fields;
            var end = text[at++];
            if (end == ',')
                continue;
            if (end == '\r' && at < text.Length && text[at] == '\n')
                at++;
            line++;
            return fields;
        }
    }

    private static string ReadPlain(string path, string text, ref int at, int line) {
        var length = text.AsSpan(at).IndexOfAny(",\r\n\"");
        var end = length < 0 ? text.Length : at + length;
        if (end < text.Length && text[end] == '"')
            throw new SchemaFileException(path, line, "a quote stands inside a value that does not start with one");
        var field = text[at..end];
        at = end;
        return field;
    }

    private static string ReadQuoted(string path, string text, ref int at, ref int line) {
        var start = line;
        var field = new StringBuilder();
        for (at++; ; at++) {
            var length = text.AsSpan(at).IndexOf('"');
            if (length < 0)
                throw new SchemaFileException(path, start, "a quoted value has no end");
            var part = text.AsSpan(at, length);
            line += part.Count('\n');
            field.Append(part);
            at += length + 1;
            if (at >= text.Length || text[at] is ',' or '\r' or '\n')
                return field.ToString();
            if (text[at] != '"')
                throw new SchemaFileException(path, line, "text follows a quoted value");
            field.Append('"');
        }
    }
}
