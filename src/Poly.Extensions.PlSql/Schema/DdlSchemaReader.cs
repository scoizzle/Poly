using System.Collections.Frozen;
using System.Collections.Immutable;

using Poly.Extensions.PlSql.Syntax;
using Poly.Grammar;

namespace Poly.Extensions.PlSql.Schema;

/// <summary>
/// Reads DDL files in order, as one script, and keeps what each table is after it. It models CREATE and DROP TABLE, ADD, and
/// a MODIFY that states no type. A table it cannot read in full, and one that anything else may change, becomes undecided:
/// null in <see cref="Objects"/>, until the script drops it. Statements that change no column are skipped.
/// </summary>
internal sealed class DdlSchemaReader(OracleLengthSemantics session) {
    private static readonly FrozenSet<string> CreateModifiers = new[] {
        "OR", "REPLACE", "FORCE", "NO", "NOFORCE", "EDITIONABLE", "NONEDITIONABLE", "EDITIONING", "GLOBAL", "PRIVATE", "TEMPORARY", "SHARDED",
        "DUPLICATED", "IMMUTABLE", "BLOCKCHAIN", "MATERIALIZED", "AND", "RESOLVE", "COMPILE",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>What ALTER TABLE does without a change to its columns.</summary>
    private static readonly FrozenSet<string> HarmlessActions = new[] {
        "ENABLE", "DISABLE", "MOVE", "TRUNCATE", "SPLIT", "MERGE", "EXCHANGE", "COALESCE", "SHRINK", "LOGGING", "NOLOGGING", "CACHE", "NOCACHE",
        "PARALLEL", "NOPARALLEL", "COMPRESS", "NOCOMPRESS", "PCTFREE", "PCTUSED", "INITRANS", "STORAGE", "ALLOCATE", "DEALLOCATE", "INMEMORY",
        "NO", "FLASHBACK", "RESULT_CACHE", "ROW", "READ", "SET",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The parts of a table that are not columns, as the word after an action.</summary>
    private static readonly FrozenSet<string> OtherParts = new[] {
        "CONSTRAINT", "PRIMARY", "UNIQUE", "PARTITION", "SUBPARTITION", "SUPPLEMENTAL", "INDEX", "STORAGE",
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly Dictionary<(string? Owner, string Name), SchemaTable?> _objects = [];
    /// <summary>Each table as its CREATE says it, so that the same CREATE again is no contradiction after an ALTER.</summary>
    private readonly Dictionary<(string? Owner, string Name), SchemaTable> _created = [];
    /// <summary>Each name whose table a statement dropped or left undecided. It stays one, because an export can be older.</summary>
    private readonly HashSet<(string? Owner, string Name)> _changed = [];
    /// <summary>What the blocks say that change a table by a text.</summary>
    private readonly List<BlockText> _blocks = [];
    private OracleLengthSemantics _unstated = OracleLengthSemantics.Session;
    private string _path = "";
    private SourceText _source = new("");
    private ImmutableArray<PlSqlToken> _tokens = [];
    /// <summary>The statement at hand.</summary>
    private int _start;
    private int _end;

    /// <summary>Every table and view the script names, with null for one that is not decided.</summary>
    public IReadOnlyDictionary<(string? Owner, string Name), SchemaTable?> Objects => _objects;

    /// <summary>Whether a statement changed what may be this table, in a way that only another definition of it can say.</summary>
    public bool MayHaveChanged((string? Owner, string Name) key) =>
        _changed.Contains(key) || _changed.Contains((null, key.Name)) || _blocks.Exists(block => block.Names(key.Name));

    public void Read(string path, string text, CancellationToken cancellationToken) {
        (_path, _source) = (path, new(text));
        _tokens = PlSqlTokenizer.Tokenize(_source);
        // Everything after it is lost, and with it changes to any table.
        if (_tokens.FirstOrDefault(static token => token.Kind == PlSqlTokenKind.Unterminated) is { Source: not null } open)
            throw Malformed(open.Index, "a literal, a quoted name or a comment has no end");
        for (_start = 0; At(_start).Kind != PlSqlTokenKind.EndOfInput; _start = _end) {
            cancellationToken.ThrowIfCancellationRequested();
            _end = EndOfStatement();
            ReadStatement();
        }
    }

    private SchemaFileException Malformed(int token, string reason) => new(_path, _source.GetLineColumn(At(token).Start).Line, reason);

    private PlSqlToken At(int index) => _tokens[Math.Min(index, _tokens.Length - 1)];

    /// <summary>A word in any case, reserved in PL/SQL or not: SQL reserves others.</summary>
    private bool IsWord(int index, string word) =>
        At(index) is var token && (token.IsReserved || token.Kind == PlSqlTokenKind.Identifier) && token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    private bool IsAnyWord(int index, FrozenSet<string> words) =>
        At(index) is var token && (token.IsReserved || token.Kind == PlSqlTokenKind.Identifier) && words.Contains(token.Folded());

    private bool IsPrimaryKey(int index) => IsWord(index, "PRIMARY") && IsWord(index + 1, "KEY");

    // Statements.

    /// <summary>Where a CREATE says what it creates.</summary>
    private int ObjectOfCreate(int create) {
        var at = create + 1;
        while (IsAnyWord(at, CreateModifiers))
            at++;
        return at;
    }

    /// <summary>Whether the statement holds PL/SQL or Java, so that a semicolon does not end it.</summary>
    private bool IsProgram() => At(_start).Kind is PlSqlTokenKind.Begin or PlSqlTokenKind.Declare or PlSqlTokenKind.LabelOpen
        || (At(_start).Kind == PlSqlTokenKind.Create && ObjectOfCreate(_start) is var at
            && (At(at).Kind is PlSqlTokenKind.Procedure or PlSqlTokenKind.Function or PlSqlTokenKind.Type
                || IsWord(at, "PACKAGE") || IsWord(at, "TRIGGER") || IsWord(at, "LIBRARY") || IsWord(at, "JAVA")));

    /// <summary>One past the statement. A script can lack the mark that ends one, so a statement also ends where the next DDL
    /// statement can only start.</summary>
    private int EndOfStatement() {
        if (At(_start).Kind is PlSqlTokenKind.Semicolon or PlSqlTokenKind.UnitEnd or PlSqlTokenKind.SqlPlusLine or PlSqlTokenKind.ForeignText)
            return _start + 1;
        var isProgram = IsProgram();
        var isDdl = At(_start).Kind is PlSqlTokenKind.Create or PlSqlTokenKind.Alter or PlSqlTokenKind.Drop;
        var depth = 0;
        for (var i = _start + 1; ; i++) {
            switch (At(i).Kind) {
                case PlSqlTokenKind.EndOfInput or PlSqlTokenKind.UnitEnd or PlSqlTokenKind.SqlPlusLine:
                    return i;
                case PlSqlTokenKind.Semicolon when !isProgram
                    || At(i + 1).Kind is PlSqlTokenKind.Create or PlSqlTokenKind.Alter or PlSqlTokenKind.Drop or PlSqlTokenKind.Grant or PlSqlTokenKind.Revoke
                    || IsRenameOrFlashback(i + 1):
                    return i + 1;
                case PlSqlTokenKind.LeftParen: depth++; break;
                case PlSqlTokenKind.RightParen: depth--; break;
                case PlSqlTokenKind.Create or PlSqlTokenKind.Alter or PlSqlTokenKind.Drop when isDdl && !isProgram
                    && (At(i + 1).Kind is PlSqlTokenKind.Table or PlSqlTokenKind.View || (IsWord(i + 1, "MATERIALIZED") && At(i + 2).Kind == PlSqlTokenKind.View) || (depth <= 0 && At(i).Kind != PlSqlTokenKind.Drop)):
                    return i;
                case PlSqlTokenKind.Identifier when isDdl && !isProgram && depth <= 0 && IsRenameOrFlashback(i):
                    return i;
            }
        }
    }

    /// <summary>Whether <c>RENAME name TO</c> or <c>FLASHBACK TABLE</c> starts at a token. Both words are also names in PL/SQL, and
    /// nothing that starts with a name goes on like this.</summary>
    private bool IsRenameOrFlashback(int at) =>
        (IsWord(at, "RENAME") && EndOfName(at + 1) is var to && to > at + 1 && At(to).Kind == PlSqlTokenKind.To)
        || (IsWord(at, "FLASHBACK") && At(at + 1).Kind == PlSqlTokenKind.Table);

    private void ReadStatement() {
        switch (At(_start).Kind) {
            case PlSqlTokenKind.Create: ReadCreate(); break;
            case PlSqlTokenKind.Alter when At(_start + 1).Kind == PlSqlTokenKind.Table: ReadAlter(); break;
            case PlSqlTokenKind.Alter when IsWord(_start + 1, "SESSION"): ReadSession(); break;
            case PlSqlTokenKind.Drop: ReadDrop(); break;
            case PlSqlTokenKind.Alter when At(_start + 1).Kind == PlSqlTokenKind.Substitution: throw Hidden();
            case PlSqlTokenKind.Begin or PlSqlTokenKind.Declare or PlSqlTokenKind.LabelOpen: ForgetMentioned(); break;
            // EXEC runs one statement as a block does, and CALL one procedure.
            case PlSqlTokenKind.SqlPlusLine when At(_start).Text.StartsWith("EXEC", StringComparison.OrdinalIgnoreCase): ForgetMentioned(); break;
            case PlSqlTokenKind.Identifier when IsWord(_start, "CALL"): ForgetMentioned(); break;
            case PlSqlTokenKind.Substitution: throw Hidden();
            case PlSqlTokenKind.Identifier when IsRenameOrFlashback(_start): ReadRenameOrFlashback(); break;
        }
    }

    /// <summary>What it can change is any table.</summary>
    private SchemaFileException Hidden() => Malformed(_start, "a substitution variable hides which table is meant");

    /// <summary>What <c>[owner.]name</c> names. <paramref name="HidesOwner"/> when a substitution variable stands for the owner.</summary>
    private readonly record struct ObjectName(string? Owner, string Name, bool HidesOwner) {
        public (string? Owner, string Name) Key => (Owner, Name);
    }

    /// <summary>The name at a token, or null when none is there or a substitution variable is part of it.</summary>
    private ObjectName? NameAt(int at, out int next) {
        var hidesOwner = At(at).Kind == PlSqlTokenKind.Substitution && At(at + 1).Kind == PlSqlTokenKind.Dot;
        next = at + (hidesOwner ? 2 : 0);
        if (!CanBeName(next))
            return null;
        string? owner = null;
        var name = At(next++).Folded();
        if (!hidesOwner && At(next).Kind == PlSqlTokenKind.Dot) {
            if (!CanBeName(next + 1))
                return null;
            (owner, name) = (name, At(next + 1).Folded());
            next += 2;
        }
        // name&suffix
        return At(next) is { Kind: PlSqlTokenKind.Substitution } suffix && suffix.Start == At(next - 1).Start + At(next - 1).Length ? null
            : new(owner, name, hidesOwner);
    }

    /// <summary>The name at a token, or null when none is there.</summary>
    /// <exception cref="SchemaFileException">A substitution variable is the object's name or part of it.</exception>
    private ObjectName? TableAt(int at, out int next) {
        if (NameAt(at, out next) is { } name)
            return name;
        for (var (i, end) = (at, EndOfName(at)); i < end; i++) {
            if (At(i).Kind == PlSqlTokenKind.Substitution)
                throw Hidden();
        }
        return null;
    }

    /// <summary>One past the name that starts at a token, whatever substitution variables stand in it.</summary>
    private int EndOfName(int at) {
        if (!IsPart(at))
            return at;
        for (at++; At(at).Kind == PlSqlTokenKind.Dot || (IsPart(at) && (At(at - 1).Kind == PlSqlTokenKind.Dot || IsJoined(at))); at++) { }
        return at;

        bool IsPart(int part) => CanBeName(part) || At(part).Kind is PlSqlTokenKind.Substitution or PlSqlTokenKind.Number or PlSqlTokenKind.Unknown;
        // name&suffix and &prefix.name
        bool IsJoined(int part) => At(part).Start == At(part - 1).Start + At(part - 1).Length
            && (At(part).Kind == PlSqlTokenKind.Substitution || At(part - 1).Kind == PlSqlTokenKind.Substitution);
    }

    /// <summary>A word that only PL/SQL reserves, such as TYPE or END, is a name in SQL.</summary>
    private bool CanBeName(int at) => At(at).IsName || (At(at).IsReserved && At(at).Kind is not (PlSqlTokenKind.Check or PlSqlTokenKind.Unique));

    private int SkipIfExists(int at) => At(at).Kind == PlSqlTokenKind.If && At(at + 1).Kind == PlSqlTokenKind.Not && IsWord(at + 2, "EXISTS") ? at + 3
        : At(at).Kind == PlSqlTokenKind.If && IsWord(at + 1, "EXISTS") ? at + 2 : at;

    // What a statement does to a table.

    /// <summary>The tables the name can mean when none has exactly it: one side does not state the owner.</summary>
    private List<(string? Owner, string Name)> Candidates(ObjectName name) =>
        [.. _objects.Keys.Where(key => key.Name == name.Name && (name.HidesOwner || name.Owner is null || key.Owner is null))];

    private void Forget(ObjectName name) {
        if (name.HidesOwner || !_objects.ContainsKey(name.Key)) {
            foreach (var key in Candidates(name))
                _objects[key] = null;
        }
        _objects[name.Key] = null;
        _changed.Add(name.Key);
    }

    private void Remove((string? Owner, string Name) key) {
        _objects.Remove(key);
        _created.Remove(key);
    }

    private void ReadCreate() {
        var at = ObjectOfCreate(_start);
        if (IsProgram())
            return;
        if (At(at).Kind == PlSqlTokenKind.Substitution)
            throw Hidden();
        if (At(at).Kind == PlSqlTokenKind.View && !IsLog(at + 1)) {
            if (TableAt(SkipIfExists(at + 1), out _) is { } view)
                Forget(view);
            return;
        }
        if (At(at).Kind != PlSqlTokenKind.Table || TableAt(SkipIfExists(at + 1), out var next) is not { } name)
            return;
        var table = !name.HidesOwner && ReadColumns(next) is { } columns ? new SchemaTable(name.Owner, name.Name, [.. columns]) : null;
        if (table is null)
            _changed.Add(name.Key);
        if (!_objects.TryGetValue(name.Key, out var current)) {
            _objects.Add(name.Key, table);
            if (table is not null)
                _created.Add(name.Key, table);
        }
        else if (table is null)
            _objects[name.Key] = null;
        else if (current is not null && current.MergedWith(table) is null && _created[name.Key].MergedWith(table) is null)
            throw Malformed(_start, $"another definition of table {name.Name} differs from this one");
    }

    /// <summary>The log of a materialized view, which is not a view.</summary>
    private bool IsLog(int at) => IsWord(at, "LOG") && At(at + 1).Kind == PlSqlTokenKind.On;

    private void ReadDrop() {
        var at = _start + (IsWord(_start + 1, "MATERIALIZED") ? 2 : 1);
        if (At(at).Kind == PlSqlTokenKind.Substitution)
            throw Hidden();
        if (At(at).Kind is not (PlSqlTokenKind.Table or PlSqlTokenKind.View) || IsLog(at + 1) || TableAt(SkipIfExists(at + 1), out _) is not { } name)
            return;
        _changed.Add(name.Key);
        if (!name.HidesOwner && _objects.ContainsKey(name.Key))
            Remove(name.Key);
        else
            Candidates(name).ForEach(Remove);
    }

    private void ReadRenameOrFlashback() {
        var isRename = IsWord(_start, "RENAME");
        var next = isRename ? _start : _start + 1;
        do {
            if (TableAt(next + 1, out next) is { } changed)
                Forget(changed);
        } while (At(next).Kind == PlSqlTokenKind.Comma);
        // RENAME a TO b, or what FLASHBACK restores: TO BEFORE DROP RENAME TO b.
        for (var i = next; i < _end; i++) {
            if (At(i).Kind == PlSqlTokenKind.To && (isRename || IsWord(i - 1, "RENAME")) && TableAt(i + 1, out _) is { } created)
                Forget(created);
        }
    }

    private void ReadAlter() {
        if (TableAt(_start + 2, out var next) is not { } name)
            return;
        if (IsWord(next, "RENAME") && At(next + 1).Kind == PlSqlTokenKind.To && TableAt(next + 2, out _) is { } renamed)
            Forget(renamed with { Owner = name.Owner, HidesOwner = name.HidesOwner });
        if (name.HidesOwner || !_objects.TryGetValue(name.Key, out var table)) {
            if (!Alter(null, next))
                Forget(name);
        }
        else {
            var columns = table?.Columns.ToList();
            var isKnown = Alter(columns, next);
            _objects[name.Key] = isKnown && table is not null ? table with { Columns = [.. columns!] } : null;
            if (!isKnown)
                _changed.Add(name.Key);
        }
    }

    /// <summary>A session's length semantics decide what the lengths after it count.</summary>
    private void ReadSession() {
        for (var i = _start; i < _end; i++) {
            if (!IsWord(i, "NLS_LENGTH_SEMANTICS"))
                continue;
            var value = At(i + 2);
            _unstated = (value.Kind == PlSqlTokenKind.String ? PlSqlTokenizer.Decode(value) : value.Text.ToString()).Trim().ToUpperInvariant() switch {
                "BYTE" => OracleLengthSemantics.Byte,
                "CHAR" => OracleLengthSemantics.Char,
                _ => throw Malformed(i, "NLS_LENGTH_SEMANTICS is neither BYTE nor CHAR"),
            };
        }
    }

    /// <summary>A block runs DDL only as text. A table that a block with such text names is not known after it.</summary>
    private void ForgetMentioned() {
        var start = At(_start).Start;
        var text = _source.Text[start..At(_end).Start].ToString();
        var words = text.Split([.. text.Where(static ch => !char.IsLetterOrDigit(ch) && ch is not ('_' or '$' or '#')).Distinct()])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var isChanged = words.Contains("ALTER") || words.Contains("RENAME");
        if (!isChanged && !words.Contains("DROP"))
            return;
        var block = new BlockText(text, words);
        _blocks.Add(block);
        foreach (var key in _objects.Keys.Where(key => block.Names(key.Name)).ToList()) {
            if (isChanged)
                _objects[key] = null;
            else
                Remove(key);
        }
    }

    private sealed record BlockText(string Text, HashSet<string> Words) {
        public bool Names(string name) => Words.Contains(name) || Text.Contains($"\"{name}\"", StringComparison.Ordinal);
    }

    // ALTER TABLE.

    /// <summary>Applies the actions from a token on, or answers false for one that is not modelled. Without columns, an action that
    /// would change them is not.</summary>
    private bool Alter(List<SchemaColumn>? columns, int at) {
        for (int next; at < _end && At(at).Kind != PlSqlTokenKind.Semicolon; at = next) {
            next = NextAction(at + 1);
            if (!AlterOnce(columns, at, next))
                return false;
        }
        return true;
    }

    private int NextAction(int at) {
        var depth = 0;
        for (; at < _end && At(at).Kind != PlSqlTokenKind.Semicolon; at++) {
            depth += At(at).Kind switch { PlSqlTokenKind.LeftParen => 1, PlSqlTokenKind.RightParen => -1, _ => 0 };
            if (depth == 0 && (IsWord(at, "ADD") || IsWord(at, "MODIFY") || IsWord(at, "DROP") || IsWord(at, "RENAME")
                || (IsWord(at, "SET") && IsWord(at + 1, "UNUSED"))))
                return at;
        }
        return at;
    }

    private bool AlterOnce(List<SchemaColumn>? columns, int at, int end) {
        if (IsWord(at, "ADD") || IsWord(at, "MODIFY")) {
            var isNewPart = IsWord(at + 1, "PARTITION") || IsWord(at + 1, "SUBPARTITION");
            if (isNewPart && IsWord(at, "ADD"))
                return true;
            if (IsWord(at, "MODIFY") && (isNewPart || IsWord(at + 1, "CONSTRAINT") || IsPrimaryKey(at + 1)))
                return ForgetNullability(columns);
            var close = At(at + 1).Kind == PlSqlTokenKind.LeftParen ? CloseOf(at + 1) : -1;
            if (At(at + 1).Kind == PlSqlTokenKind.LeftParen && close < 0)
                return false;
            List<TokenRange> items = close < 0 ? [new(at + 1, end)] : ItemsBetween(at + 2, close);
            return IsWord(at, "MODIFY") ? items.TrueForAll(item => Modify(columns, item))
                : columns is null ? items.TrueForAll(IsConstraint) : AddItems(columns, items);
        }
        if (IsWord(at, "DROP") || IsWord(at, "RENAME"))
            return IsAnyWord(at + 1, OtherParts) && ForgetNullability(columns);
        return IsAnyWord(at, HarmlessActions) && !IsWord(at + 1, "UNUSED")
            && (!(IsWord(at, "ENABLE") || IsWord(at, "DISABLE")) || ForgetNullability(columns));
    }

    /// <summary>After a change to a constraint that can be a column's NOT NULL.</summary>
    private static bool ForgetNullability(List<SchemaColumn>? columns) {
        for (var i = 0; i < columns?.Count; i++)
            columns[i] = columns[i] with { Nullable = null };
        return true;
    }

    /// <summary>A default or a constraint of a column. A new type is not modelled: what it keeps of the old one is not certain.</summary>
    private bool Modify(List<SchemaColumn>? columns, TokenRange item) {
        if (item.Length < 2 || !CanBeName(item.Start) || HasUnknownText(item)
            || !(At(item.Start + 1).Kind is PlSqlTokenKind.Not or PlSqlTokenKind.Null or PlSqlTokenKind.Default or PlSqlTokenKind.Check or PlSqlTokenKind.Unique
                || IsWord(item.Start + 1, "CONSTRAINT") || IsPrimaryKey(item.Start + 1)))
            return false;
        if (columns is null)
            return ReadClauses(item with { Start = item.Start + 1 }, null).IsVisible is null;
        var at = columns.FindIndex(column => column.Name == At(item.Start).Folded());
        if (at < 0)
            return false;
        var (nullable, isVisible) = ReadClauses(item with { Start = item.Start + 1 }, columns[at].Nullable);
        columns[at] = columns[at] with { Nullable = nullable };
        return isVisible is null;
    }

    // Columns.

    /// <summary>The columns of a CREATE TABLE whose list starts at a token, or null when one of them cannot be read or a query adds to them.</summary>
    private List<SchemaColumn>? ReadColumns(int at) {
        if (At(at).Kind != PlSqlTokenKind.LeftParen || CloseOf(at) is not (>= 0 and var close))
            return null;
        for (var i = close + 1; i < _end; i++) {
            if (At(i).Kind == PlSqlTokenKind.As && (At(i + 1).Kind is PlSqlTokenKind.Select or PlSqlTokenKind.With
                || (At(i + 1).Kind == PlSqlTokenKind.LeftParen && At(i + 2).Kind is PlSqlTokenKind.Select or PlSqlTokenKind.With or PlSqlTokenKind.LeftParen)))
                return null;
        }
        var columns = new List<SchemaColumn>();
        return AddItems(columns, ItemsBetween(at + 1, close)) && columns.Count > 0 ? columns : null;
    }

    /// <summary>The parenthesis that closes one, or -1 when the statement ends before it.</summary>
    private int CloseOf(int open) {
        var depth = 0;
        for (var i = open; i < _end; i++) {
            depth += At(i).Kind switch { PlSqlTokenKind.LeftParen => 1, PlSqlTokenKind.RightParen => -1, _ => 0 };
            if (depth == 0)
                return i;
        }
        return -1;
    }

    private List<TokenRange> ItemsBetween(int start, int end) {
        var items = new List<TokenRange>();
        var depth = 0;
        for (var i = start; i < end; i++) {
            depth += At(i).Kind switch { PlSqlTokenKind.LeftParen => 1, PlSqlTokenKind.RightParen => -1, _ => 0 };
            if (depth == 0 && At(i).Kind == PlSqlTokenKind.Comma) {
                items.Add(new(start, i));
                start = i + 1;
            }
        }
        items.Add(new(start, end));
        return items;
    }

    private bool AddItems(List<SchemaColumn> columns, List<TokenRange> items) {
        var names = columns.ToDictionary(static column => column.Name, StringComparer.Ordinal);
        var position = columns.Count(static column => column.Position is not null);
        foreach (var item in items.Where(item => !IsConstraint(item))) {
            if (ColumnOf(item) is not { } column)
                return false;
            // The same column again changes nothing.
            if (names.TryGetValue(column.Name, out var known)) {
                if (known.Type is null || known.Type != column.Type)
                    return false;
                continue;
            }
            column = column.Position is null ? column : column with { Position = ++position };
            names.Add(column.Name, column);
            columns.Add(column);
        }
        foreach (var item in items.Where(IsConstraint))
            ApplyPrimaryKey(columns, item);
        return true;
    }

    /// <summary>A constraint of the table, or another part of the list that is not a column.</summary>
    private bool IsConstraint(TokenRange item) {
        var at = item.Start;
        return At(at).Kind is PlSqlTokenKind.Check or PlSqlTokenKind.Unique
            || (IsWord(at, "CONSTRAINT") && (At(at + 2).Kind is PlSqlTokenKind.Check or PlSqlTokenKind.Unique || IsPrimaryKey(at + 2) || IsWord(at + 2, "FOREIGN")))
            || IsPrimaryKey(at)
            || (IsWord(at, "FOREIGN") && IsWord(at + 1, "KEY"))
            || (IsWord(at, "SUPPLEMENTAL") && IsWord(at + 1, "LOG"))
            || (IsWord(at, "SCOPE") && At(at + 1).Kind == PlSqlTokenKind.For)
            || (IsWord(at, "REF") && At(at + 1).Kind == PlSqlTokenKind.LeftParen)
            || (IsWord(at, "PERIOD") && At(at + 1).Kind == PlSqlTokenKind.For);
    }

    /// <summary>The columns of a primary key are NOT NULL.</summary>
    private void ApplyPrimaryKey(List<SchemaColumn> columns, TokenRange item) {
        var at = item.Start + (IsWord(item.Start, "CONSTRAINT") ? 2 : 0);
        if (!IsPrimaryKey(at) || At(at + 2).Kind != PlSqlTokenKind.LeftParen)
            return;
        var isCertain = !HasState(item);
        for (at += 3; at < item.End && At(at).Kind != PlSqlTokenKind.RightParen; at++) {
            if (CanBeName(at) && columns.FindIndex(column => column.Name == At(at).Folded()) is >= 0 and var found)
                columns[found] = columns[found] with { Nullable = isCertain ? false : null };
        }
    }

    /// <summary>A constraint that is not enforced or not validated does not make the dictionary say NOT NULL.</summary>
    private bool HasState(TokenRange item) {
        for (var i = item.Start; i < item.End; i++) {
            if (IsWord(i, "DISABLE") || IsWord(i, "NOVALIDATE") || IsWord(i, "DEFERRABLE"))
                return true;
        }
        return false;
    }

    /// <summary>Text that is not what Oracle compiles, so it can hold anything, or that no statement holds.</summary>
    private bool HasUnknownText(TokenRange item) {
        for (var i = item.Start; i < item.End; i++) {
            if (At(i).Kind is PlSqlTokenKind.Substitution or PlSqlTokenKind.Unknown or PlSqlTokenKind.Directive or PlSqlTokenKind.DirectiveIf
                or PlSqlTokenKind.DirectiveError or PlSqlTokenKind.DirectiveEnd)
                return true;
        }
        return false;
    }

    /// <summary>A column, its position only a mark that it is visible; null when the item cannot be read.</summary>
    private SchemaColumn? ColumnOf(TokenRange item) {
        if (item.Length < 2 || !CanBeName(item.Start) || HasUnknownText(item))
            return null;
        var at = item.Start + 1;
        OracleType? type = null;
        // A virtual column can leave its type to its expression, and a foreign key to the column it refers to.
        if (At(at).Kind != PlSqlTokenKind.As && !IsWord(at, "GENERATED") && !IsWord(at, "REFERENCES") && !IsWord(at, "CONSTRAINT")) {
            if (SchemaColumnTypes.Read(_tokens, at, item.End) is not { } reference)
                return null;
            type = SchemaColumnTypes.Resolve(reference, session, _unstated);
            at = reference.Range.End;
            if (at < item.End && !StartsClause(at))
                return null;
        }
        var (nullable, isVisible) = ReadClauses(new(at, item.End), nullable: true);
        return new(At(item.Start).Folded(), type, nullable, isVisible == false ? null : 1);
    }

    private bool StartsClause(int at) =>
        At(at).Kind is PlSqlTokenKind.Default or PlSqlTokenKind.Not or PlSqlTokenKind.Null or PlSqlTokenKind.Unique or PlSqlTokenKind.Check
            or PlSqlTokenKind.As or PlSqlTokenKind.With
        || IsPrimaryKey(at) || IsWord(at, "CONSTRAINT") || IsWord(at, "REFERENCES") || IsWord(at, "COLLATE") || IsWord(at, "SORT") || IsWord(at, "VISIBLE")
        || IsWord(at, "INVISIBLE") || IsWord(at, "GENERATED") || IsWord(at, "VIRTUAL") || IsWord(at, "ENCRYPT") || IsWord(at, "SCOPE");

    /// <summary>What follows a column's type. Expressions are passed over: only the words outside parentheses and CASE count.</summary>
    private (bool? Nullable, bool? IsVisible) ReadClauses(TokenRange clauses, bool? nullable) {
        var (depth, isCertain) = (0, !HasState(clauses));
        bool? isVisible = null;
        for (var i = clauses.Start; i < clauses.End; i++) {
            depth += At(i).Kind switch {
                PlSqlTokenKind.LeftParen or PlSqlTokenKind.Case => 1,
                PlSqlTokenKind.RightParen or PlSqlTokenKind.End => -1,
                _ => 0,
            };
            if (depth != 0)
                continue;
            var isAfter = i > clauses.Start;
            if (At(i).Kind == PlSqlTokenKind.Null && !isAfter)
                nullable = true;
            else if ((At(i).Kind == PlSqlTokenKind.Not && At(i + 1).Kind == PlSqlTokenKind.Null && !(isAfter && At(i - 1).Kind == PlSqlTokenKind.Is))
                || IsPrimaryKey(i)
                || (At(i).Kind == PlSqlTokenKind.Default && At(i + 1).Kind == PlSqlTokenKind.On && At(i + 2).Kind == PlSqlTokenKind.Null)
                || (At(i).Kind == PlSqlTokenKind.As && IsWord(i + 1, "IDENTITY")))
                nullable = false;
            else if (IsWord(i, "INVISIBLE") || IsWord(i, "VISIBLE"))
                isVisible = IsWord(i, "VISIBLE");
        }
        return (isCertain ? nullable : null, isVisible);
    }
}
