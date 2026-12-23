using System.Collections.Immutable;

using Poly.Extensions.Ingestion;

using static Poly.Extensions.PlSql.Syntax.PlSqlTokenKind;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// Token positions and their uses, the open constructs, and where reading resumes after something was not understood.
/// Everything here moves forward only: a skip consumes what it scanned, and pairs and semicolons are indexed once.
/// </summary>
internal sealed partial class PlSqlReader {
    private enum ConstructKind { Package, Subprogram, Block, If, Case, Loop }

    /// <summary>The words that continue a construct instead of starting a statement.</summary>
    [Flags]
    private enum Continuation { None = 0, Else = 1, When = 2, Exception = 4 }

    private sealed class Construct(ConstructKind kind, string? name, Continuation accepts) {
        public ConstructKind Kind { get; } = kind;
        public string? Name { get; } = name;
        public Continuation Accepts { get; set; } = accepts;
        /// <summary>Whether something named REVERSE is declared here.</summary>
        public bool DeclaresReverse { get; set; }
        public bool IsMember => Kind is ConstructKind.Package or ConstructKind.Subprogram;
        public bool EndsWithoutWord => IsMember || Kind == ConstructKind.Block;
    }

    private readonly List<Construct> _open = [];
    // The index of each parenthesis's or directive's partner, or -1.
    private int[] _partner = [];
    private int[] _nextSemicolon = [];
    // Tokens nested deeper than the limit, in order.
    private readonly List<int> _tooDeep = [];

    private void IndexTokens() {
        _partner = new int[_tokens.Length];
        _nextSemicolon = new int[_tokens.Length];
        Array.Fill(_partner, -1);
        var parentheses = new Stack<int>();
        var directives = new Stack<int>();
        var cases = 0;
        var signs = 0;
        for (var i = 0; i < _tokens.Length; i++) {
            var kind = _tokens[i].Kind;
            // NOT NOT x and - - x nest without a parenthesis.
            signs = kind is Not or Plus or Minus ? signs + 1 : 0;
            switch (kind) {
                case LeftParen: parentheses.Push(i); break;
                case RightParen when parentheses.TryPop(out var open): (_partner[open], _partner[i]) = (i, open); break;
                case Case: cases++; break;
                case End: cases = Math.Max(0, cases - 1); break;
                // No semicolon stands inside parentheses, so an unclosed one ends here.
                case Semicolon: parentheses.Clear(); cases = 0; break;
                case DirectiveIf or DirectiveError: directives.Push(i); break;
                case DirectiveEnd when directives.TryPop(out var open): (_partner[open], _partner[i]) = (i, open); break;
            }
            if (parentheses.Count + cases + signs > NestingLimit)
                _tooDeep.Add(i);
        }
        var next = _tokens.Length - 1;
        for (var i = _tokens.Length - 1; i >= 0; i--)
            _nextSemicolon[i] = next = _tokens[i].Kind == Semicolon ? i : next;
        FindContextKeywords();
    }

    private int FirstTooDeep(int start) {
        var at = _tooDeep.BinarySearch(start);
        at = at < 0 ? ~at : at;
        return at < _tooDeep.Count ? _tooDeep[at] : int.MaxValue;
    }

    // Token uses.

    private void Use(int end, PlSqlTokenUse use) {
        for (; _pos < end; _pos++) {
            if (_uses[_pos] != 0)
                throw new UnreachableException($"Token {_pos} is used as {_uses[_pos]} and as {use}.");
            _uses[_pos] = use;
        }
    }

    private void Structure(int count = 1) => Use(_pos + count, PlSqlTokenUse.Structure);

    /// <summary>Puts the tokens up to <paramref name="end"/> in one ledger entry.</summary>
    private TokenRange Skip(int end, PlSqlReason reason) {
        if (end <= _pos)
            throw new UnreachableException("A recovery consumed no token.");
        var range = new TokenRange(_pos, end);
        AddEntry(reason, range);
        Use(end, PlSqlTokenUse.Ledger);
        return range;
    }

    private TokenRange Skip(int end, string construct) => Skip(end, ReasonFor(_pos, end, construct));

    private PlSqlReason ReasonFor(int start, int end, string construct) =>
        FirstTooDeep(start) < end ? PlSqlReason.NestingLimit : PlSqlReason.Of(_tokens.AsSpan()[start..end], construct);

    /// <summary>Records that something is absent here. Several constructs can lack their end at one place; one entry says so.</summary>
    private void Missing(string construct) {
        // An entry that ran into the end of the input for want of a semicolon already says the source is cut off.
        var isCutOff = _tokens[_pos].Kind == EndOfInput && _pos > 0 && _uses[_pos - 1] == PlSqlTokenUse.Ledger
            && _tokens[_pos - 1].Kind != Semicolon && _entries[^1].Code == PlSqlReason.NotUnderstood(construct).Code;
        if (_missingAt == _pos || isCutOff)
            return;
        _missingAt = _pos;
        AddEntry(PlSqlReason.NotUnderstood(construct), new TokenRange(_pos, _pos));
    }

    private void AddEntry(PlSqlReason reason, TokenRange range) =>
        _entries.Add(new CoverageLedgerEntry(reason.Kind, reason.Construct, reason.Code, _path,
            PlSqlDocument.SpanOf(_path, _source, _tokens, range), _memberNames.Count == 0 ? null : string.Join('.', _memberNames)));

    // Anchors.

    private PlSqlToken At(int index) => index < _tokens.Length ? _tokens[index] : _tokens[^1];

    private static bool EndsUnit(PlSqlTokenKind kind) => kind is EndOfInput or UnitEnd or Create or SqlPlusLine or ForeignText;

    /// <summary>True at <c>END name;</c> where the name is an open member's, which closes it whatever is still open inside.</summary>
    private bool EndsOpenMember(int index, int skippedLoops = 0) {
        if (At(index).Kind != End || !At(index + 1).IsName || At(index + 2).Kind != Semicolon || EndsLoop(index, skippedLoops))
            return false;
        var name = At(index + 1).Folded();
        return _open.Exists(construct => construct.IsMember && construct.Name == name);
    }

    /// <summary>
    /// One past the last token of the statement or declaration at the position: after its semicolon outside any block, or
    /// before a token that cannot be inside it. At least one token.
    /// </summary>
    /// <param name="isSql">It holds no PL/SQL, so the first semicolon ends it even when a CASE in it has no END.</param>
    private int EndOfItem(bool isDeclaration = false, bool isSql = false) {
        var depth = 0;
        var loops = 0;
        var hasDeclare = false;
        for (var i = _pos; ; i++) {
            var token = At(i);
            if (EndsUnit(token.Kind) || EndsOpenMember(i, loops))
                return Math.Max(i, _pos + 1);
            var isFirst = i == _pos;
            switch (token.Kind) {
                case DirectiveIf or DirectiveError when _partner[i] > i:
                    var directive = i;
                    i = _partner[i];
                    // $IF … $THEN a $ELSE b $END NUMBER; goes on after its directive.
                    if (isDeclaration ? depth == 0 && PlSqlDeclaredNames.EndsItem(_tokens.AsSpan()[directive..(i + 1)], isFirst) : isFirst)
                        return i + 1;
                    break;
                case Semicolon when depth == 0 || isSql: return i + 1;
                case End when depth == 0: return Math.Max(i, _pos + 1);
                case End:
                    depth--;
                    if (At(i + 1).IsWord("LOOP"))
                        loops = Math.Max(0, loops - 1);
                    else if (At(i + 1).Kind is If or Case)
                        i++;
                    break;
                // Both words are reserved, so outside a declare section they start the next member.
                case Procedure or Function when !isFirst && !hasDeclare: return i;
                case Begin or Declare when !isFirst && depth == 0: return i;
                case Else or PlSqlTokenKind.Exception when !isFirst && depth == 0 && !isDeclaration: return i;
                case Identifier when !isFirst && depth == 0 && !isDeclaration && StartsElsif(i): return i;
                case Declare: hasDeclare = true; break;
                case Begin or If or Case: depth++; break;
                case Identifier when !isDeclaration && StartsLoop(i):
                    depth++;
                    loops++;
                    break;
            }
        }
    }

    /// <summary>The index of the THEN, LOOP or WHEN that ends a head, or -1 when the statement ends first.</summary>
    private int EndOfHead(int start, Func<int, bool> isEnd) {
        var cases = 0;
        for (var i = start; ; i++) {
            var token = At(i);
            if (cases == 0 && isEnd(i))
                return i;
            switch (token.Kind) {
                case Semicolon or Begin or Declare or Procedure or Function: return -1;
                case Else or PlSqlTokenKind.Exception when cases == 0: return -1;
                case Identifier when cases == 0 && StartsElsif(i): return -1;
                case DirectiveIf or DirectiveError when _partner[i] > i: i = _partner[i]; break;
                // A query ends at its parenthesis, whatever CASE in it has no END.
                case LeftParen when _partner[i] > i && QueryKeywordAt(i) is not null: i = _partner[i]; break;
                case Case: cases++; break;
                case End when cases == 0: return -1;
                case End: cases--; break;
                default:
                    if (EndsUnit(token.Kind))
                        return -1;
                    break;
            }
        }
    }

    private int EndOfHead(int start, PlSqlTokenKind end) => EndOfHead(start, index => At(index).Kind == end);

    // Open constructs.

    private Construct Open(ConstructKind kind, string? name = null, Continuation accepts = Continuation.None) {
        var construct = new Construct(kind, name, accepts);
        _open.Add(construct);
        return construct;
    }

    /// <summary>The open constructs from the innermost out to the member that holds them.</summary>
    private IEnumerable<Construct> OpenInMember() {
        for (var i = _open.Count - 1; i >= 0; i--) {
            yield return _open[i];
            if (_open[i].IsMember)
                yield break;
        }
    }

    private bool AnyAccepts(Continuation continuation) => OpenInMember().Any(construct => (construct.Accepts & continuation) != 0);

    /// <summary><c>END [IF|CASE|LOOP] [name] [;]</c>.</summary>
    private readonly record struct EndTail(ConstructKind? Word, string? Name, int End, bool HasSemicolon);

    private EndTail ReadEndTail() {
        var at = _pos + 1;
        ConstructKind? word = At(at).Kind switch {
            If => ConstructKind.If,
            Case => ConstructKind.Case,
            _ => EndsLoop(_pos) ? ConstructKind.Loop : (ConstructKind?)null,
        };
        if (word is not null)
            at++;
        string? name = null;
        // Without a semicolon the word may start the next statement, unless it names something open.
        if (At(at).IsName && (At(at + 1).Kind == Semicolon || _open.Exists(construct => construct.Name == At(at).Folded())))
            name = At(at++).Folded();
        var hasSemicolon = At(at).Kind == Semicolon;
        return new(word, name, hasSemicolon ? at + 1 : at, hasSemicolon);
    }

    private enum EndOwner { This, ThisMalformed, Outer, None }

    /// <summary>Whom the END at the position closes, seen from the innermost construct.</summary>
    private EndOwner OwnerOf(EndTail tail) {
        var inner = _open[^1];
        if (tail.Word is { } word) {
            if (inner.Kind == word)
                return tail.HasSemicolon ? EndOwner.This : EndOwner.ThisMalformed;
            return OpenInMember().Any(construct => construct.Kind == word) ? EndOwner.Outer : EndOwner.None;
        }
        // A package goes on when more members follow what looks like its end.
        var isStray = inner.Kind == ConstructKind.Package && !EndsUnit(At(tail.End).Kind) && At(tail.End).Kind != Declare;
        if (tail.Name is { } name) {
            if (inner.EndsWithoutWord && inner.Name == name)
                return tail.HasSemicolon ? EndOwner.This : EndOwner.ThisMalformed;
            if (_open.Exists(construct => construct.EndsWithoutWord && construct.Name == name))
                return EndOwner.Outer;
            return isStray ? EndOwner.None : EndOwner.ThisMalformed;
        }
        if (inner.EndsWithoutWord)
            return isStray ? EndOwner.None : tail.HasSemicolon ? EndOwner.This : EndOwner.ThisMalformed;
        // END; inside IF, CASE or LOOP is either that construct's end without its word or the block's end with that
        // construct's own end missing. What follows tells: a member's end leaves nothing of the member to read.
        var member = OpenInMember().Last();
        return At(tail.End).Kind is Procedure or Function or Begin || EndsUnit(At(tail.End).Kind)
            || (EndsOpenMember(tail.End) && At(tail.End + 1).Folded() != member.Name)
            ? EndOwner.Outer : EndOwner.ThisMalformed;
    }

    /// <summary>Closes the innermost construct at the position, with an entry unless its own END is there.</summary>
    /// <param name="hasBody">False for a subprogram or block without BEGIN, whose END is then an entry too.</param>
    private void Close(string construct, bool hasBody = true) {
        if (At(_pos).Kind == End) {
            var tail = ReadEndTail();
            switch (OwnerOf(tail)) {
                case EndOwner.This when hasBody: Structure(tail.End - _pos); break;
                case EndOwner.This: Skip(tail.End, $"{construct} without BEGIN"); break;
                case EndOwner.ThisMalformed: Skip(tail.End, $"end of {construct}"); break;
                case EndOwner.Outer or EndOwner.None: Missing($"unterminated {construct}"); break;
            }
        }
        else
            Missing($"unterminated {construct}");
        _open.RemoveAt(_open.Count - 1);
    }

    /// <summary>Skips an END that closes nothing. False when it closes something, which the caller then ends.</summary>
    private bool TrySkipStrayEnd() {
        var tail = ReadEndTail();
        if (OwnerOf(tail) != EndOwner.None)
            return false;
        Skip(tail.End, "END without a beginning");
        return true;
    }
}
