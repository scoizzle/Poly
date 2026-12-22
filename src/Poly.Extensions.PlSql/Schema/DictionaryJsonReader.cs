using System.Text;
using System.Text.Json;

namespace Poly.Extensions.PlSql.Schema;

/// <summary>Reads a JSON export: an array of rows, or <c>{"results":[{"items":[rows]}]}</c>, as SQLcl and SQL Developer write it.
/// It reads tokens, because a document would not say on which line a row is.</summary>
internal ref struct DictionaryJsonReader {
    private readonly string _path;
    private readonly ReadOnlySpan<byte> _bytes;
    private readonly CancellationToken _cancellationToken;
    private readonly List<DictionaryRow> _rows = [];
    private Utf8JsonReader _reader;
    private int _counted;
    private int _line = 1;

    private DictionaryJsonReader(string path, ReadOnlySpan<byte> bytes, CancellationToken cancellationToken) {
        _path = path;
        _bytes = bytes;
        _cancellationToken = cancellationToken;
        _reader = new(bytes);
    }

    public static List<DictionaryRow> Read(string path, string text, CancellationToken cancellationToken) {
        var reader = new DictionaryJsonReader(path, Encoding.UTF8.GetBytes(text.TrimStart('\uFEFF')), cancellationToken);
        try {
            reader.ReadDocument();
        }
        catch (JsonException exception) {
            throw new SchemaFileException(path, (int)(exception.LineNumber ?? 0) + 1, "the file is not JSON", exception);
        }
        return reader._rows;
    }

    private int Line {
        get {
            var start = (int)_reader.TokenStartIndex;
            _line += _bytes[_counted..start].Count((byte)'\n');
            _counted = start;
            return _line;
        }
    }

    private SchemaFileException Malformed(string reason) => new(_path, Line, reason);

    private void ReadDocument() {
        _reader.Read();
        if (_reader.TokenType == JsonTokenType.StartArray)
            ReadRows();
        else if (_reader.TokenType != JsonTokenType.StartObject || !ReadExport())
            throw Malformed("the file is neither an array of rows nor an export with results");
        // Throws for anything that follows.
        _reader.Read();
    }

    private bool ReadExport() {
        var isExport = false;
        while (NextProperty() is { } name) {
            if (name != "results") {
                _reader.Skip();
                continue;
            }
            isExport = true;
            Require(JsonTokenType.StartArray, "results is not an array");
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray) {
                Require(JsonTokenType.StartObject, "a result is not an object");
                var hasItems = false;
                while (NextProperty() is { } inner) {
                    if (inner == "items") {
                        hasItems = true;
                        Require(JsonTokenType.StartArray, "items is not an array");
                        ReadRows();
                    }
                    else
                        _reader.Skip();
                }
                if (!hasItems)
                    throw Malformed("a result has no items");
            }
        }
        return isExport;
    }

    /// <summary>Moves to the value of the next property and returns its name; null at the end of the object.</summary>
    private string? NextProperty() {
        _reader.Read();
        if (_reader.TokenType == JsonTokenType.EndObject)
            return null;
        var name = Text();
        _reader.Read();
        return name;
    }

    private void Require(JsonTokenType type, string otherwise) {
        if (_reader.TokenType != type)
            throw Malformed(otherwise);
    }

    private void ReadRows() {
        while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray) {
            _cancellationToken.ThrowIfCancellationRequested();
            Require(JsonTokenType.StartObject, "a row is not an object");
            var line = Line;
            var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            while (NextProperty() is { } name) {
                if (!DictionarySchemaReader.IsRead(name))
                    _reader.Skip();
                else if (!values.TryAdd(name, Value(name)))
                    throw Malformed($"the row has two values for {name}");
            }
            _rows.Add(new(line, values));
        }
    }

    private string? Value(string name) => _reader.TokenType switch {
        JsonTokenType.String => Text() is { Length: > 0 } text ? text : null,
        JsonTokenType.Number => Encoding.UTF8.GetString(_reader.ValueSpan),
        JsonTokenType.Null => null,
        _ => throw Malformed($"{name} is neither a text nor a number"),
    };

    private string Text() {
        try {
            return _reader.GetString()!;
        }
        catch (InvalidOperationException exception) {
            throw new SchemaFileException(_path, Line, "a text has half of a surrogate pair", exception);
        }
    }
}
