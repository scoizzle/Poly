using System.Collections.Immutable;

using Poly.Extensions.Ingestion;
using Poly.Grammar;

using static Poly.Extensions.PlSql.Syntax.PlSqlTokenKind;

using Match = Poly.Grammar.MatchResult<Poly.Extensions.PlSql.Syntax.PlSqlToken, Poly.Extensions.PlSql.Syntax.PlSqlTokenKind>;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// Reads one PL/SQL document. The grammar table recognizes one item at a time; this class nests them and, where nothing
/// matches, skips to the next anchor and leaves one ledger entry. It never throws for an input: every token ends in a form,
/// in the structure around one, or in an entry.
/// </summary>
internal sealed partial class PlSqlReader {
    /// <summary>Expressions and blocks may nest this deep; the parse stack holds both at the limit.</summary>
    internal const int NestingLimit = 256;

    private readonly string _path;
    private readonly SourceText _source;
    private readonly ImmutableArray<PlSqlToken> _tokens;
    private readonly PlSqlTokenUse[] _uses;
    private readonly PlSqlTokenWindow _window;
    private readonly Matcher<PlSqlToken, PlSqlTokenKind> _matcher;
    private readonly ImmutableArray<CoverageLedgerEntry>.Builder _entries = ImmutableArray.CreateBuilder<CoverageLedgerEntry>();
    // The package and the subprograms around the position.
    private readonly List<string> _memberNames = [];
    private int _missingAt = -1;
    private int _pos;

    private PlSqlReader(string path, string text) {
        _path = path;
        _source = new SourceText(text);
        _tokens = PlSqlTokenizer.Tokenize(_source);
        _uses = new PlSqlTokenUse[_tokens.Length - 1];
        _window = new PlSqlTokenWindow(_tokens);
        _matcher = new(PlSqlGrammar.Rules, _window);
        IndexTokens();
    }

    /// <summary>Reads a document. Call it on the parse stack: the matcher recurses.</summary>
    public static PlSqlDocument Read(string path, string text) {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(text);
        return new PlSqlReader(path, text).ReadDocument();
    }

    private PlSqlToken Current => _tokens[_pos];

    private Match? TryMatch(string rule, int limit) => TryMatch(rule, _pos, limit);

    private Match? TryMatch(string rule, int start, int limit) {
        // The matcher sees nothing past the nesting limit, so it cannot recurse past it.
        limit = Math.Min(limit, FirstTooDeep(start));
        if (start >= limit)
            return null;
        _window.Set(start, limit);
        return _matcher.TryMatch(rule);
    }

    /// <summary>One past the next semicolon: no single item reaches further.</summary>
    private int ItemLimit => Math.Min(_nextSemicolon[_pos] + 1, _tokens.Length - 1);

    private Match Form(Match match) {
        Use(_pos + match.Consumed, PlSqlTokenUse.Form);
        return match;
    }

    private PlSqlDocument ReadDocument() {
        var units = ImmutableArray.CreateBuilder<PlSqlUnit>();
        var subprograms = ImmutableArray.CreateBuilder<PlSqlSubprogramSite>();
        while (Current.Kind != EndOfInput) {
            if (Current.Kind == UnitEnd) {
                Structure();
                continue;
            }
            var unit = ReadUnit();
            units.Add(unit);
            AddSubprograms(unit, subprograms);
        }
        if (units.Count == 0)
            _entries.Add(new CoverageLedgerEntry(PlSqlReason.NothingToRead.Kind, PlSqlReason.NothingToRead.Construct, PlSqlReason.NothingToRead.Code, _path));
        if (_open.Count > 0 || _memberNames.Count > 0)
            throw new UnreachableException("The reader finished with a construct open.");
        var document = new PlSqlDocument(_path, _source, _tokens, units.ToImmutable(), subprograms.ToImmutable(), _entries.ToImmutable(), [.. _uses]);
        if (PlSqlTokenAccount.ErrorsOf(document).FirstOrDefault() is { } error)
            throw new UnreachableException($"The reader lost track of a token: {error}.");
        return document;
    }

    /// <summary>The unit's subprograms at any depth, each with the body that declares it when that is not the package's.</summary>
    private static void AddSubprograms(PlSqlUnit unit, ImmutableArray<PlSqlSubprogramSite>.Builder sites) {
        var package = unit as PlSqlPackage;
        var pending = new Stack<(PlSqlSyntax Form, string? Outer, PlSqlBody? Scope)>([(unit, null, null)]);
        while (pending.TryPop(out var next)) {
            var (form, outer, scope) = next;
            if (form is PlSqlSubprogram { Header.Name: { } name } subprogram) {
                outer = outer is null ? name.Folded : $"{outer}.{name.Folded}";
                sites.Add(new(package, outer, scope, subprogram));
            }
            else if (form is PlSqlBody body && !ReferenceEquals(body, package?.Body))
                scope = body;
            // Nothing else can hold a subprogram.
            if (form is PlSqlExpression or PlSqlSubprogramHeader || (form is PlSqlDeclaration and not PlSqlSubprogram))
                continue;
            var children = PlSqlTokenAccount.ChildrenOf(form);
            for (var i = children.Count - 1; i >= 0; i--)
                pending.Push((children[i], outer, scope));
        }
    }

    // Units.

    private PlSqlUnit ReadUnit() {
        var start = _pos;
        switch (Current.Kind) {
            case SqlPlusLine: return new PlSqlUnreadUnit(Skip(_pos + 1, PlSqlReason.SqlPlusCommand));
            case Create: return ReadCreate();
            case Begin or Declare or LabelOpen:
                var afterLabels = _pos;
                while (At(afterLabels).Kind == LabelOpen && At(afterLabels + 1).IsName && At(afterLabels + 2).Kind == LabelClose)
                    afterLabels += 3;
                if (At(afterLabels).Kind is not (Begin or Declare))
                    break;
                var labels = ImmutableArray.CreateBuilder<PlSqlLabel>();
                while (_pos < afterLabels) {
                    labels.Add(new(new(_pos, _pos + 3), PlSqlFold.Name(At(_pos + 1))));
                    Use(_pos + 3, PlSqlTokenUse.Form);
                }
                var block = ReadBlock(labels.Count == 0 ? null : labels[^1].Name.Folded);
                return new PlSqlAnonymousBlock(new(start, _pos), block, labels.ToImmutable());
        }
        var construct = Current.IsReserved || Current.Kind == Identifier ? Current.Folded()
            : Current.Kind == LabelOpen ? "label without a block" : "text outside a unit";
        var end = EndOfSql();
        return new PlSqlUnreadUnit(Skip(end, IsSqlStatement(Current) ? PlSqlReason.UnitOutsideScope(construct) : ReasonFor(_pos, end, construct)));
    }

    private static bool IsSqlStatement(PlSqlToken token) =>
        token.Kind is Alter or Drop or Grant or Revoke or Select or Insert or Update or With or PlSqlTokenKind.Lock
        || token.IsWord("DELETE") || token.IsWord("MERGE") || token.IsWord("COMMENT") || token.IsWord("TRUNCATE") || token.IsWord("RENAME")
        || token.IsWord("COMMIT") || token.IsWord("ROLLBACK") || token.IsWord("ANALYZE") || token.IsWord("AUDIT") || token.IsWord("CALL");

    /// <summary>One past a SQL statement outside a unit: its semicolon, or what ends any unit.</summary>
    private int EndOfSql() {
        var end = _pos;
        // GRANT CREATE VIEW, CREATE PROCEDURE TO u: a privilege, not the next unit.
        var listsPrivileges = Current.Kind is Grant or Revoke;
        while (++end < _tokens.Length - 1 && (!EndsUnit(At(end).Kind) || (listsPrivileges && At(end).Kind == Create && At(end - 1).Kind is Grant or Revoke or Comma))) {
            if (At(end).Kind == Semicolon)
                return end + 1;
        }
        return end;
    }

    /// <summary>One past a unit that a semicolon does not end.</summary>
    private int EndOfUnit() {
        var end = _pos + 1;
        while (At(end).Kind == ForeignText || !EndsUnit(At(end).Kind))
            end++;
        return end;
    }

    private PlSqlUnit ReadCreate() {
        var start = _pos;
        if (IsWrapped())
            return new PlSqlUnreadUnit(Skip(EndOfUnit(), PlSqlReason.WrappedSource));
        var kind = _pos + (TryMatch("create", ItemLimit)?.Consumed ?? 1);
        if (At(kind).IsWord("PACKAGE"))
            return ReadPackage(kind);
        if (At(kind).Kind is Procedure or Function) {
            Structure(kind - _pos);
            var subprogram = ReadSubprogram();
            var range = new TokenRange(start, _pos);
            return subprogram is PlSqlSubprogram read ? new PlSqlStandaloneSubprogram(range, read) : new PlSqlUnreadUnit(range);
        }
        while (At(kind).IsWord("RESOLVE") || At(kind).IsWord("COMPILE") || At(kind).IsWord("NOFORCE") || At(kind).Kind == And)
            kind++;
        var word = At(kind);
        var construct = word.IsReserved || word.Kind == Identifier ? $"CREATE {word.Folded()}" : "CREATE";
        // These hold PL/SQL or Java, so a semicolon does not end them.
        var end = word.Kind == PlSqlTokenKind.Type || word.IsWord("TRIGGER") || word.IsWord("JAVA") ? EndOfUnit() : EndOfSql();
        return new PlSqlUnreadUnit(Skip(end, PlSqlReason.UnitOutsideScope(construct)));
    }

    /// <summary><c>CREATE … name WRAPPED</c>, before anything else a header can hold.</summary>
    private bool IsWrapped() {
        for (var i = _pos + 2; i < _pos + 14 && At(i).Kind is not (Is or As or LeftParen or Semicolon or EndOfInput); i++) {
            if (At(i).IsWord("WRAPPED") && At(i + 1).Kind is not (Is or As or LeftParen or Dot or Semicolon)
                && At(i - 1) is var name && name.IsName && !name.IsWord("PACKAGE") && !name.IsWord("BODY")
                // FUNCTION f RETURN wrapped: a type of that name.
                && (!name.IsWord("RETURN") || At(i - 2).Kind is Function or Dot))
                return true;
        }
        return false;
    }

    private PlSqlPackage ReadPackage(int packageWord) {
        var start = _pos;
        PlSqlQualifiedName? name;
        bool isBody;
        var properties = ImmutableArray<PlSqlHeaderProperty>.Empty;
        if (TryMatch("package-header", ItemLimit) is { } match && At(_pos + match.Consumed).Kind is Is or As) {
            Form(match);
            name = PlSqlFold.QualifiedName(match.Children.First(static child => child.RuleName == "qualified-name"));
            isBody = match.PatternName == "body";
            properties = PlSqlFold.HeaderProperties(match);
        }
        else {
            isBody = At(packageWord + 1).IsWord("BODY") && At(packageWord + 2).IsName;
            var nameStart = packageWord + (isBody ? 2 : 1);
            name = TryMatch("qualified-name", nameStart, _tokens.Length - 1) is { } found ? PlSqlFold.QualifiedName(found) : null;
            var end = packageWord + 1;
            while (At(end).Kind is not (Is or As or Semicolon or Begin or End or Procedure or Function or PlSqlTokenKind.Type or Subtype or Cursor)
                && !EndsUnit(At(end).Kind))
                end = _partner[end] > end ? _partner[end] + 1 : end + 1;
            Enter(name?.Folded);
            Skip(end, ReasonFor(_pos, end, "package header"));
            Leave(name?.Folded);
        }
        if (Current.Kind is Is or As)
            Structure();

        Enter(name?.Folded);
        var package = Open(ConstructKind.Package, name?.Parts[^1].Folded);
        var bodyStart = _pos;
        var declarations = ImmutableArray.CreateBuilder<PlSqlDeclaration>();
        var statements = ImmutableArray<PlSqlStatement>.Empty;
        var handlers = ImmutableArray<PlSqlHandler>.Empty;
        while (true) {
            ReadDeclarations(declarations);
            if (Current.Kind != Begin)
                break;
            Structure();
            statements = statements.AddRange(ReadStatements(package, Continuation.Exception));
            handlers = handlers.AddRange(ReadHandlers(package));
            // A member after the initialization: an earlier one lost its own header or end.
            if (Current.Kind is not (Procedure or Function))
                break;
            Missing("unterminated package initialization");
        }
        Close("package");
        Leave(name?.Folded);
        return new(new(start, _pos), name, isBody, properties, new(new(bodyStart, _pos), declarations.ToImmutable(), statements, handlers));
    }

    private void Enter(string? name) {
        if (name is not null)
            _memberNames.Add(name);
    }

    private void Leave(string? name) {
        if (name is not null)
            _memberNames.RemoveAt(_memberNames.Count - 1);
    }

    // Declarations.

    private void ReadDeclarations(ImmutableArray<PlSqlDeclaration>.Builder declarations) {
        while (true) {
            // After BEGIN or END the next name is used, not declared.
            if (Current.Kind is not (Begin or End) && At(Current.IsName ? _pos : _pos + 1) is { IsName: true } declared && declared.Folded() == "REVERSE")
                _open[^1].DeclaresReverse = true;
            switch (Current.Kind) {
                case Begin: return;
                case End:
                    if (TrySkipStrayEnd())
                        continue;
                    return;
                case Procedure or Function: declarations.Add(ReadSubprogram()); continue;
                case Cursor: declarations.Add(ReadCursor()); continue;
            }
            if (EndsUnit(Current.Kind))
                return;
            if (TryMatch("declaration", ItemLimit) is { } match)
                declarations.Add(PlSqlFold.Declaration(Form(match)));
            else
                declarations.Add(SkipDeclaration());
        }
    }

    private PlSqlUnreadDeclaration SkipDeclaration() {
        var name = Current.IsName ? _pos : Current.Kind is PlSqlTokenKind.Type or Subtype or Cursor && At(_pos + 1).IsName ? _pos + 1 : -1;
        return new(Skip(EndOfItem(isDeclaration: true), "declaration"), name < 0 ? null : PlSqlFold.Name(_tokens[name]));
    }

    private PlSqlDeclaration ReadCursor() {
        var start = _pos;
        if (TryMatch("cursor-head", ItemLimit) is not { } match)
            return SkipDeclaration();
        var next = _pos + match.Consumed;
        if (At(next).Kind == Semicolon) {
            Form(match);
            Structure();
            return PlSqlFold.Cursor(new(start, _pos), match, query: null);
        }
        var end = EndOfItem(isDeclaration: true, isSql: true) - 1;
        if (At(next).Kind != Is || At(next + 1).Kind is not (Select or With or LeftParen) || At(end).Kind != Semicolon)
            return SkipDeclaration();
        Form(match);
        Structure();
        var query = ReadQuery(end);
        Structure();
        return PlSqlFold.Cursor(new(start, _pos), match, query);
    }

    private PlSqlDeclaration ReadSubprogram() {
        var start = _pos;
        if (_open.Count >= NestingLimit)
            return new PlSqlUnreadDeclaration(Skip(EndOfItem(isDeclaration: true), PlSqlReason.NestingLimit), Name: null);
        var isFunction = Current.Kind == Function;
        var match = TryMatch("subprogram-header", ItemLimit);
        var next = _pos + (match?.Consumed ?? 0);
        if (match is not null && At(next).Kind is not (Semicolon or Is or As))
            match = null;
        var name = TryMatch("qualified-name", _pos + 1, _tokens.Length - 1) is { } found ? PlSqlFold.QualifiedName(found) : null;
        var folded = name?.Folded;

        Enter(folded);
        if (match is not null && At(next).Kind != Semicolon && StartsCallSpecification(next + 1)) {
            var skipped = Skip(EndOfItem(isDeclaration: true), PlSqlReason.ExternalSubprogram);
            Leave(folded);
            return new PlSqlUnreadDeclaration(skipped, name?.Parts[^1]);
        }
        PlSqlSubprogramHeader header;
        var hasBody = true;
        if (match is not null)
            header = PlSqlFold.SubprogramHeader(Form(match));
        else {
            var end = _pos + 1;
            while (At(end).Kind is not (Is or As or Semicolon or Begin or End or Procedure or Function) && !EndsUnit(At(end).Kind))
                end = _partner[end] > end ? _partner[end] + 1 : end + 1;
            var reason = ReasonFor(_pos, end, "subprogram header");
            header = new(Skip(end, reason.Code == "PLSQL0101" ? PlSqlReason.HeaderNotUnderstood : reason), isFunction, name, [], ReturnType: null, [], IsRead: false);
            hasBody = Current.Kind is Is or As or Begin || HasOwnEnd(name?.Parts[^1].Folded);
        }
        PlSqlBody? body = null;
        if (hasBody && Current.Kind is Is or As)
            Structure();
        else if (Current.Kind == Semicolon) {
            Structure();
            hasBody &= match is null;
        }
        if (hasBody) {
            var construct = Open(ConstructKind.Subprogram, name?.Parts[^1].Folded);
            construct.DeclaresReverse = construct.Name == "REVERSE" || header.Parameters.Any(static parameter => parameter.Name.Folded == "REVERSE");
            body = ReadBody(construct, isFunction ? "function" : "procedure");
        }
        Leave(folded);
        return new PlSqlSubprogram(new(start, _pos), header, body);
    }

    /// <summary>
    /// Whether <c>END name;</c> comes before the next member. A header that lost its IS or gained a semicolon looks like a
    /// forward declaration, and its body would then be read as the package's.
    /// </summary>
    private bool HasOwnEnd(string? name) {
        if (name is null)
            return false;
        var loops = 0;
        for (var i = _pos; At(i).Kind is not (Procedure or Function) && !EndsUnit(At(i).Kind); i++) {
            if (StartsLoop(i))
                loops++;
            else if (At(i).Kind == End && At(i + 1).IsWord("LOOP") && loops > 0)
                loops--;
            else if (At(i).Kind == End && At(i + 1).IsName && At(i + 2).Kind == Semicolon && At(i + 1).Folded() == name)
                return true;
        }
        return false;
    }

    private bool StartsCallSpecification(int index) {
        var next = At(index + 1);
        // language java; and external library := …; declare variables of those names.
        if (next.IsName && At(index + 2).Kind is Semicolon or Assign or Dot or Percent or LeftParen or Not or Default)
            return false;
        return (At(index).IsWord("LANGUAGE") && (next.IsWord("JAVA") || next.IsWord("C") || next.IsWord("JAVASCRIPT")))
            || (At(index).IsWord("EXTERNAL") && (next.Kind == Semicolon || next.IsWord("LIBRARY") || next.IsWord("LANGUAGE")
                || next.IsWord("NAME") || next.IsWord("PARAMETERS")));
    }

    /// <summary>Declarations, BEGIN, statements, handlers and END of an open subprogram or block, which it closes.</summary>
    private PlSqlBody ReadBody(Construct construct, string description) {
        var start = _pos;
        var declarations = ImmutableArray.CreateBuilder<PlSqlDeclaration>();
        ReadDeclarations(declarations);
        var statements = ImmutableArray<PlSqlStatement>.Empty;
        var handlers = ImmutableArray<PlSqlHandler>.Empty;
        var hasBegin = Current.Kind == Begin;
        if (hasBegin) {
            Structure();
            statements = ReadStatements(construct, Continuation.Exception);
            handlers = ReadHandlers(construct);
        }
        Close(description, hasBegin);
        return new(new(start, _pos), declarations.ToImmutable(), statements, handlers);
    }

    private ImmutableArray<PlSqlHandler> ReadHandlers(Construct construct) {
        if (Current.Kind != PlSqlTokenKind.Exception || (construct.Accepts & Continuation.Exception) == 0)
            return [];
        Structure();
        var handlers = ImmutableArray.CreateBuilder<PlSqlHandler>();
        var start = _pos;
        var early = ReadStatements(construct, Continuation.When);
        if (!early.IsEmpty) {
            if (!early.All(static statement => statement is PlSqlUnreadStatement))
                Missing("statements outside an exception handler");
            handlers.Add(new(new(start, _pos), [], early));
        }
        while (Current.Kind == When) {
            start = _pos;
            var then = EndOfHead(_pos + 1, Then);
            var names = ImmutableArray<PlSqlQualifiedName>.Empty;
            if (then < 0)
                Skip(EndOfItem(), "exception handler");
            else {
                Structure();
                if (TryMatch("exception-names", then) is { } match && match.Consumed == then - _pos)
                    names = PlSqlFold.ExceptionNames(Form(match));
                else if (then > _pos)
                    Skip(then, "exception name");
                else
                    Missing("exception name");
                Structure();
            }
            var statements = ReadStatements(construct, Continuation.When);
            handlers.Add(new(new(start, _pos), names, statements));
        }
        construct.Accepts = Continuation.None;
        return handlers.ToImmutable();
    }

    // Statements.

    /// <summary>
    /// Statements of the innermost construct, up to something that ends or continues it or one around it. On return the
    /// position is at an END, a word <paramref name="accepts"/> or an outer construct accepts, a member or a unit's end.
    /// </summary>
    private ImmutableArray<PlSqlStatement> ReadStatements(Construct construct, Continuation accepts) {
        construct.Accepts = accepts;
        var statements = ImmutableArray.CreateBuilder<PlSqlStatement>();
        while (true) {
            var token = Current;
            if (EndsUnit(token.Kind) || token.Kind is Procedure or Function)
                break;
            if (token.Kind == End) {
                if (TrySkipStrayEnd())
                    continue;
                break;
            }
            var continuation = token.Kind switch {
                Else => Continuation.Else,
                When => Continuation.When,
                PlSqlTokenKind.Exception => Continuation.Exception,
                _ => StartsElsif(_pos) ? Continuation.Else : Continuation.None,
            };
            if (continuation == Continuation.None) {
                var label = statements.Count > 0 && statements[^1] is PlSqlLabel { Name.Folded: var name } ? name : null;
                statements.Add(ReadStatement(label));
                continue;
            }
            if (AnyAccepts(continuation))
                break;
            // Nothing open takes the word, so it goes to the ledger with its condition and the statements after it are read.
            var then = continuation == Continuation.Exception || token.Kind == Else ? -1 : EndOfHead(_pos + 1, Then);
            var end = then >= 0 ? then + 1 : token.Kind is Else or PlSqlTokenKind.Exception ? _pos + 1 : EndOfItem();
            statements.Add(new PlSqlUnreadStatement(Skip(end, $"{token.Folded()} outside its statement")));
        }
        return statements.ToImmutable();
    }

    private PlSqlUnreadStatement SkipStatement() => new(Skip(EndOfItem(), "statement"));

    private PlSqlStatement ReadStatement(string? label) {
        var token = Current;
        var next = At(_pos + 1);
        var isStatementWord = next.Kind is not (Assign or Dot or Percent or Semicolon);
        var opens = token.Kind is If or Case or For or Begin or Declare
            || (isStatementWord && (token.IsWord("WHILE") || StartsLoop(_pos)));
        if (opens && _open.Count >= NestingLimit)
            return new PlSqlUnreadStatement(Skip(EndOfItem(), PlSqlReason.NestingLimit));
        switch (token.Kind) {
            case If: return ReadIf();
            case Case: return ReadCase();
            case For: return ReadFor();
            case Begin or Declare: return ReadBlock(label);
            case Identifier when opens: return token.IsWord("WHILE") ? ReadWhile() : ReadLoop();
            case Identifier when token.IsWord("EXECUTE") && next.IsWord("IMMEDIATE"): return ReadDynamic("execute-immediate", PlSqlFold.ExecuteImmediate);
            case Identifier when token.IsWord("OPEN") && isStatementWord && next.Kind != LeftParen: return ReadOpen();
            case Identifier when token.IsWord("FORALL") && next.IsName && At(_pos + 2).Kind == In: return ReadForAll();
        }
        if (SqlKeywordOf(token, next) is { } keyword)
            return ReadSql(keyword);
        return ReadSimpleStatement();
    }

    private PlSqlStatement ReadSimpleStatement() =>
        TryMatch("statement", ItemLimit) is { } match ? PlSqlFold.Statement(Form(match)) : SkipStatement();

    private PlSqlBlock ReadBlock(string? label) {
        var start = _pos;
        if (Current.Kind == Declare)
            Structure();
        var body = ReadBody(Open(ConstructKind.Block, label), "block");
        return new(new(start, _pos), body);
    }

    /// <summary>A whole condition or value up to <paramref name="end"/>; what does not match becomes one entry.</summary>
    private PlSqlExpression ReadExpression(int end, string construct) {
        if (end == _pos) {
            Missing(construct);
            return new PlSqlUnreadExpression(new(_pos, _pos));
        }
        return TryMatch("expression", end) is { } match && match.Consumed == end - _pos
            ? PlSqlFold.Expression(Form(match))
            : new PlSqlUnreadExpression(Skip(end, construct));
    }

    /// <summary>The condition and THEN after a one-word head. Without a THEN the entry runs to the statement's end.</summary>
    private PlSqlExpression ReadGuard(string construct) {
        var then = EndOfHead(_pos + 1, Then);
        if (then < 0)
            return new PlSqlUnreadExpression(Skip(EndOfItem(), construct));
        Structure();
        var condition = ReadExpression(then, construct);
        Structure();
        return condition;
    }

    private PlSqlStatement ReadIf() {
        var start = _pos;
        if (EndOfHead(_pos + 1, Then) < 0)
            return SkipStatement();
        var construct = Open(ConstructKind.If);
        var branches = ImmutableArray.CreateBuilder<PlSqlBranch>();
        do {
            var branch = _pos;
            var condition = ReadGuard("condition");
            var statements = ReadStatements(construct, Continuation.Else);
            branches.Add(new(new(branch, _pos), condition, statements));
        } while (StartsElsif(_pos));
        var otherwise = ReadElse(construct);
        Close("IF");
        return new PlSqlIf(new(start, _pos), branches.ToImmutable(), otherwise);
    }

    private ImmutableArray<PlSqlStatement> ReadElse(Construct construct) {
        if (Current.Kind != Else)
            return [];
        Structure();
        return ReadStatements(construct, Continuation.None);
    }

    private PlSqlStatement ReadCase() {
        var start = _pos;
        var when = EndOfHead(_pos + 1, When);
        if (when < 0)
            return SkipStatement();
        var construct = Open(ConstructKind.Case);
        Structure();
        var selector = when == _pos ? null : ReadExpression(when, "CASE selector");
        var branches = ImmutableArray.CreateBuilder<PlSqlBranch>();
        while (Current.Kind == When) {
            var branch = _pos;
            var condition = ReadGuard("WHEN condition");
            var statements = ReadStatements(construct, Continuation.When | Continuation.Else);
            branches.Add(new(new(branch, _pos), condition, statements));
        }
        var otherwise = ReadElse(construct);
        Close("CASE");
        return new PlSqlCaseStatement(new(start, _pos), selector, branches.ToImmutable(), otherwise);
    }

    private ImmutableArray<PlSqlStatement> ReadLoopBody(PlSqlName? index = null) {
        Structure();
        var construct = Open(ConstructKind.Loop);
        construct.DeclaresReverse = index?.Folded == "REVERSE";
        var statements = ReadStatements(construct, Continuation.None);
        Close("LOOP");
        return statements;
    }

    private PlSqlLoop ReadLoop() {
        var start = _pos;
        var statements = ReadLoopBody();
        return new(new(start, _pos), statements);
    }

    private PlSqlStatement ReadWhile() {
        var start = _pos;
        var loop = EndOfHead(_pos + 1, StartsLoop);
        // Without a LOOP it may be a call of something named WHILE.
        if (loop < 0)
            return ReadSimpleStatement();
        Structure();
        var condition = ReadExpression(loop, "condition");
        var statements = ReadLoopBody();
        return new PlSqlWhile(new(start, _pos), condition, statements);
    }

    private PlSqlStatement ReadFor() {
        var start = _pos;
        var loop = EndOfHead(_pos + 1, StartsLoop);
        if (loop < 0)
            return SkipStatement();
        Structure();
        if (!Current.IsName || At(_pos + 1).Kind != In || loop == _pos + 2) {
            var head = new TokenRange(_pos, _pos);
            if (loop > _pos)
                head = Skip(loop, "FOR head");
            else
                Missing("FOR head");
            var unread = ReadLoopBody();
            return new PlSqlNumericFor(new(start, _pos), Index: null, IsReverse: false, new PlSqlUnreadExpression(head), High: null, unread);
        }
        var name = PlSqlFold.Name(Current);
        Use(_pos + 1, PlSqlTokenUse.Form);
        Structure();

        if (HasTopLevelRange(_pos, loop)) {
            PlSqlExpression low;
            PlSqlExpression? high = null;
            var isReverse = StartsReverse();
            var first = isReverse ? _pos + 1 : _pos;
            if (TryMatch("bounds", first, loop) is { } match && match.Consumed == loop - first) {
                Structure(first - _pos);
                (low, high) = PlSqlFold.Bounds(Form(match));
            }
            else
                low = new PlSqlUnreadExpression(Skip(loop, "FOR bounds"));
            var body = ReadLoopBody(name);
            return new PlSqlNumericFor(new(start, _pos), name, isReverse, low, high, body);
        }
        PlSqlRowSource source;
        if (Current.Kind == LeftParen && _partner[_pos] == loop - 1 && loop - _pos > 2) {
            Structure();
            source = QueryKeywordAt(_pos) is null ? SkipSql(loop - 1, PlSqlSqlKeyword.CursorName) : ReadQuery(loop - 1);
            Structure();
        }
        else if (TryMatch("designator", loop) is { } cursor && cursor.Consumed == loop - _pos)
            source = new PlSqlCursorReference(new(_pos, loop), PlSqlFold.Expression(Form(cursor)));
        else
            source = SkipSql(loop, PlSqlSqlKeyword.CursorName);
        var statements = ReadLoopBody(name);
        return new PlSqlCursorFor(new(start, _pos), name, source, statements);
    }

    private bool HasTopLevelRange(int start, int end) {
        for (var i = start; i < end; i++) {
            if (_tokens[i].Kind == DotDot)
                return true;
            i = Math.Max(i, _partner[i]);
        }
        return false;
    }

    // SQL.

    private PlSqlSqlKeyword? QueryKeywordAt(int index) {
        while (At(index).Kind == LeftParen)
            index++;
        return At(index).Kind switch { Select => PlSqlSqlKeyword.Select, With => PlSqlSqlKeyword.With, _ => null };
    }

    private static PlSqlSqlKeyword? SqlKeywordOf(PlSqlToken token, PlSqlToken next) => token.Kind switch {
        Select => PlSqlSqlKeyword.Select,
        With => PlSqlSqlKeyword.With,
        Insert => PlSqlSqlKeyword.Insert,
        Update => PlSqlSqlKeyword.Update,
        Fetch => PlSqlSqlKeyword.Fetch,
        Identifier when token.IsWord("MERGE") && next.Kind == Into => PlSqlSqlKeyword.Merge,
        Identifier when next.Kind is Assign or Dot or Percent or Semicolon or LeftParen => null,
        Identifier when token.IsWord("DELETE") => PlSqlSqlKeyword.Delete,
        Identifier when token.IsWord("CLOSE") => PlSqlSqlKeyword.Close,
        _ => null,
    };

    /// <summary>The SQL up to <paramref name="end"/> as one opaque form and one entry.</summary>
    private PlSqlSqlForm SkipSql(int end, PlSqlSqlKeyword keyword) => new(Skip(end, ReasonForSql(_pos, end, keyword)), keyword);

    private PlSqlReason ReasonForSql(int start, int end, PlSqlSqlKeyword? keyword) =>
        FirstTooDeep(start) < end ? PlSqlReason.NestingLimit : PlSqlReason.OfSql(_tokens.AsSpan()[start..end], keyword);

    /// <summary>The query up to <paramref name="end"/>, or one entry.</summary>
    private PlSqlRowSource ReadQuery(int end) =>
        TakeSql("whole-query", end, keyword: null) is { } query ? PlSqlFold.WholeQuery(query)
            : SkipSql(end, QueryKeywordAt(_pos) ?? PlSqlSqlKeyword.Select);

    private PlSqlStatement ReadSql(PlSqlSqlKeyword keyword) {
        var end = EndOfItem(isSql: true);
        // Without its semicolon the statement's extent is a guess.
        if (At(end - 1).Kind != Semicolon)
            return SkipStatement();
        if (TryReadSql(keyword, end) is { } read)
            return read;
        var statement = Skip(end, ReasonForSql(_pos, end, keyword));
        return new PlSqlSqlStatement(statement, new(statement with { End = end - 1 }, keyword));
    }

    private PlSqlStatement ReadDynamic<T>(string rule, Func<Match, T> fold) where T : PlSqlStatement {
        var match = TryMatch(rule, ItemLimit);
        var range = Skip(match is null ? EndOfItem(isSql: true) : _pos + match.Consumed, PlSqlReason.DynamicSql);
        return match is null ? new PlSqlUnreadStatement(range) : fold(match);
    }

    private PlSqlStatement ReadOpen() {
        for (var i = _pos + 1; i < ItemLimit; i++) {
            if (_tokens[i].Kind == For)
                return QueryKeywordAt(i + 1) is null ? ReadDynamic("open-dynamic", PlSqlFold.OpenDynamic) : ReadSql(PlSqlSqlKeyword.Open);
            i = Math.Max(i, _partner[i]);
        }
        return ReadSql(PlSqlSqlKeyword.Open);
    }

    /// <summary>The head, and then the statement as one of its own, so that an entry on either leaves the other read.</summary>
    private PlSqlStatement ReadForAll() {
        var start = _pos;
        if (TryMatch("forall-head", ItemLimit) is not { } match || !StartsRepeated(_pos + match.Consumed))
            return ReadSql(PlSqlSqlKeyword.ForAll);
        var head = PlSqlFold.ForAllHead(Form(match));
        var statement = ReadStatement(label: null);
        return head with { Range = new(start, _pos), Statement = statement };
    }

    /// <summary>Whether a statement that FORALL can repeat starts here.</summary>
    private bool StartsRepeated(int index) =>
        SqlKeywordOf(At(index), At(index + 1)) is PlSqlSqlKeyword.Insert or PlSqlSqlKeyword.Update or PlSqlSqlKeyword.Delete or PlSqlSqlKeyword.Merge
        || (At(index).IsWord("EXECUTE") && At(index + 1).IsWord("IMMEDIATE"));
}
