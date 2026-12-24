using System.Collections.Immutable;

namespace Poly.Extensions.PlSql.Schema;

/// <summary>A column of a table, its name folded.</summary>
/// <param name="Type">Null when the column has a type Poly does not model, or the file does not say it.</param>
/// <param name="Nullable">Null when the file does not decide it.</param>
/// <param name="Position">From 1; null for an invisible column, which a %ROWTYPE leaves out.</param>
internal sealed record SchemaColumn(string Name, OracleType? Type, bool? Nullable, int? Position);

/// <summary>A table or view with all its columns. <paramref name="Owner"/> is null when the file does not state one.</summary>
internal sealed record SchemaTable(string? Owner, string Name, ImmutableArray<SchemaColumn> Columns) {
    /// <summary>The columns of its %ROWTYPE, in order.</summary>
    public IEnumerable<SchemaColumn> Row => Columns.Where(static column => column.Position is not null).OrderBy(static column => column.Position);

    public SchemaColumn? Find(string name) => Columns.FirstOrDefault(column => column.Name == name);

    /// <summary>
    /// What two definitions of this table say together, or null when they contradict each other. A type that one of them does
    /// not know stays unknown.
    /// </summary>
    public SchemaTable? MergedWith(SchemaTable other) {
        if (Columns.Length != other.Columns.Length)
            return null;
        var others = other.Columns.ToDictionary(static column => column.Name, StringComparer.Ordinal);
        var merged = ImmutableArray.CreateBuilder<SchemaColumn>(Columns.Length);
        foreach (var column in Columns) {
            if (!others.TryGetValue(column.Name, out var same) || column.Position != same.Position
                || (column.Type is not null && same.Type is not null && column.Type != same.Type)
                || (column.Nullable is not null && same.Nullable is not null && column.Nullable != same.Nullable))
                return null;
            merged.Add(column with { Type = same.Type is null ? null : column.Type, Nullable = column.Nullable ?? same.Nullable });
        }
        return this with { Columns = merged.MoveToImmutable() };
    }
}

/// <summary>A schema file that is malformed, or that contradicts another one. Its message names the file and the line.</summary>
internal sealed class SchemaFileException(string path, int line, string reason, Exception? inner = null) : Exception($"{path}({line}): {reason}.", inner);

/// <summary>
/// The tables that schema files define. An object that a file names and does not define in full is known as such, so that
/// neither a stale definition nor another owner's table stands for it.
/// </summary>
internal sealed class SchemaCatalog {
    private readonly IReadOnlyDictionary<(string? Owner, string Name), SchemaTable?> _objects;
    private readonly ILookup<string, string?> _owners;

    private SchemaCatalog(IReadOnlyDictionary<(string? Owner, string Name), SchemaTable?> objects) {
        _objects = objects;
        _owners = objects.Keys.ToLookup(static key => key.Name, static key => key.Owner, StringComparer.Ordinal);
    }

    /// <summary>
    /// The table that folded names mean, or null when none is known to be the one. A name without an owner means the table
    /// without an owner, or else the only table of the name; the name of several owners' tables is not decided.
    /// </summary>
    public SchemaTable? Find(string? owner, string name) {
        if (owner is null && !_objects.ContainsKey((null, name))) {
            if (_owners[name].Take(2).ToList() is not [var only])
                return null;
            owner = only;
        }
        return _objects.GetValueOrDefault((owner, name));
    }

    /// <summary>The tables and views whose columns the files decide, in catalog order.</summary>
    public IEnumerable<SchemaTable> Tables => _objects.Values.OfType<SchemaTable>();

    /// <summary>Whether a file names an object with exactly this owner, or without one, even when it leaves open what it is.</summary>
    public bool Names(string? owner, string name) => _objects.ContainsKey((owner, name));

    public static bool IsSchemaFile(string path) => FormatOf(path) is ".SQL" or ".CSV" or ".JSON";

    private static string FormatOf(string path) => Path.GetExtension(path).ToUpperInvariant();

    /// <exception cref="SchemaFileException">A file is malformed, or two define one table differently.</exception>
    public static SchemaCatalog Read(IEnumerable<(string Path, string Text)> files, OracleLengthSemantics session, CancellationToken cancellationToken) {
        var script = new DdlSchemaReader(session);
        var exported = new Dictionary<(string? Owner, string Name), (SchemaTable Table, string Path, int Line)>();
        foreach (var (path, text) in files) {
            cancellationToken.ThrowIfCancellationRequested();
            if (FormatOf(path) == ".SQL") {
                script.Read(path, text, cancellationToken);
                continue;
            }
            var rows = FormatOf(path) == ".CSV" ? DictionaryCsvReader.Read(path, text, cancellationToken) : DictionaryJsonReader.Read(path, text, cancellationToken);
            foreach (var (table, line) in new DictionarySchemaReader(path, session).Tables(rows, cancellationToken)) {
                var key = (table.Owner, table.Name);
                exported[key] = exported.TryGetValue(key, out var known) ? (Merge(known.Table, table, path, line), known.Path, known.Line) : (table, path, line);
            }
        }
        var objects = new Dictionary<(string? Owner, string Name), SchemaTable?>(script.Objects);
        foreach (var (key, (table, path, line)) in exported) {
            // DDL that leaves a table undecided can be newer than the export.
            objects[key] = objects.TryGetValue(key, out var stated) ? stated is null ? null : Merge(stated, table, path, line)
                : !script.MayHaveChanged(key) ? table
                // A table without an owner that the script creates after it can be this one, and then says the same.
                : script.Objects.GetValueOrDefault((null, key.Name)) is { } created ? table.MergedWith(created) : null;
        }
        return new(objects);
    }

    private static SchemaTable Merge(SchemaTable known, SchemaTable table, string path, int line) =>
        known.MergedWith(table) ?? throw new SchemaFileException(path, line, $"another definition of table {table.Name} differs from this one");
}
