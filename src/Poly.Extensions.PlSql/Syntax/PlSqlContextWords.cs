using static Poly.Extensions.PlSql.Syntax.PlSqlTokenKind;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// Decides, here and nowhere else, where LOOP, ELSIF and REVERSE are keywords. Oracle does not reserve them, so each is a
/// name wherever an operand must stand: <c>WHILE loop &gt; 0 LOOP</c>.
/// </summary>
internal sealed partial class PlSqlReader {
    /// <summary>What the text before a token calls for.</summary>
    private enum Expected {
        Statement,
        Operand,
        /// <summary>An operator, or a word that goes on or ends what the operand is in.</summary>
        Continuation,
        /// <summary>The word or name of an END that closes a statement or a block.</summary>
        EndTail,
    }

    private bool[] _isContextKeyword = [];

    private bool StartsLoop(int index) => At(index).IsWord("LOOP") && _isContextKeyword[index];

    private bool StartsElsif(int index) => At(index).IsWord("ELSIF") && _isContextKeyword[index];

    /// <summary>One pass over the document. Each semicolon starts afresh, so damage reaches no further than its statement.</summary>
    private void FindContextKeywords() {
        _isContextKeyword = new bool[_tokens.Length];
        var expected = Expected.Statement;
        // CASE expressions around the token: their THEN and ELSE call for a value, and their END is one.
        var cases = 0;
        // In SQL a word after an operand is an alias.
        var isSql = false;
        // A FOR or WHILE without its LOOP yet.
        var awaitsLoop = false;
        for (var i = 0; i < _tokens.Length; i++) {
            var token = _tokens[i];
            switch (token.Kind) {
                case Semicolon or Begin or Declare or Create or UnitEnd:
                    (expected, cases, isSql, awaitsLoop) = (Expected.Statement, 0, false, false);
                    break;
                case PlSqlTokenKind.Exception or LabelClose: expected = Expected.Statement; break;
                case Then or Else: expected = cases > 0 || isSql ? Expected.Operand : Expected.Statement; break;
                case If when expected == Expected.EndTail: expected = Expected.Statement; break;
                case Case when expected == Expected.EndTail: expected = Expected.Statement; break;
                case Case:
                    cases += expected == Expected.Operand || isSql ? 1 : 0;
                    expected = Expected.Operand;
                    break;
                case End:
                    expected = cases > 0 ? Expected.Continuation : Expected.EndTail;
                    cases = Math.Max(0, cases - 1);
                    break;
                case For:
                    expected = Expected.Operand;
                    awaitsLoop = !isSql;
                    break;
                case Select or Insert or Update or Fetch or With:
                    isSql |= expected == Expected.Statement;
                    expected = Expected.Operand;
                    break;
                case LeftParen when At(i + 1).Kind is Select or With && _partner[i] > i:
                    i = _partner[i];
                    expected = Expected.Continuation;
                    break;
                case DirectiveIf or DirectiveError when _partner[i] > i:
                    i = _partner[i];
                    expected = expected == Expected.Statement ? Expected.Statement : Expected.Continuation;
                    break;
                case RightParen or Number or PlSqlTokenKind.String or Bind or Null or Sql or Substitution or Unknown or DirectiveEnd or Directive:
                    expected = Expected.Continuation;
                    break;
                case QuotedIdentifier: expected = expected == Expected.EndTail ? Expected.Statement : Expected.Continuation; break;
                case PlSqlTokenKind.Type or Subtype when expected == Expected.Operand: expected = Expected.Continuation; break;
                case Identifier when expected == Expected.EndTail: expected = Expected.Statement; break;
                case Identifier when token.IsWord("LOOP") && IsLoopKeyword(i, expected, isSql, awaitsLoop):
                    _isContextKeyword[i] = true;
                    expected = Expected.Statement;
                    awaitsLoop = false;
                    break;
                case Identifier when token.IsWord("ELSIF") && IsElsifKeyword(i, expected, isSql):
                    _isContextKeyword[i] = true;
                    expected = Expected.Operand;
                    awaitsLoop = false;
                    break;
                case Identifier when expected == Expected.Statement && !IsNameAtStart(At(i + 1).Kind):
                    isSql = token.IsWord("DELETE") || token.IsWord("MERGE") || token.IsWord("OPEN") || token.IsWord("CLOSE")
                        || token.IsWord("FORALL") || token.IsWord("EXECUTE");
                    awaitsLoop = token.IsWord("WHILE");
                    expected = isSql || awaitsLoop || token.IsWord("RETURN") || token.IsWord("RAISE") || token.IsWord("EXIT")
                        || token.IsWord("CONTINUE") || token.IsWord("SAVEPOINT") ? Expected.Operand : Expected.Continuation;
                    break;
                case Identifier:
                    var isPrefix = expected == Expected.Continuation ? token.IsWord("ESCAPE") || token.IsWord("MOD")
                        // FOR i IN REVERSE loop..3, but FOR r IN reverse LOOP.
                        : i > 0 && token.IsWord("REVERSE") && At(i - 1).Kind == In && At(i + 1).IsWord("LOOP") && ContinuesOperand(At(i + 2).Kind);
                    expected = isPrefix ? Expected.Operand : Expected.Continuation;
                    break;
                default: expected = Expected.Operand; break;
            }
        }
    }

    private bool IsLoopKeyword(int index, Expected expected, bool isSql, bool awaitsLoop) {
        if (isSql)
            return false;
        var next = At(index + 1);
        if (expected == Expected.Continuation && awaitsLoop)
            return true;
        if (expected != Expected.Operand)
            return !IsNameAtStart(next.Kind) && next.Kind != Comma && !ContinuesOperand(next.Kind)
                && next.Kind is not RightParen && (next.Kind != End || At(index + 2).IsWord("LOOP"));
        // The head lacks an operand here when a statement follows, which nothing named LOOP could precede.
        return awaitsLoop && At(index - 1).Kind is not (Dot or Percent or PlSqlTokenKind.At)
            && (next.Kind is Null or If or For or Begin or Declare or Goto or LabelOpen or Select or Insert or Update or Fetch
                || (next.IsName && !next.IsWord("LOOP") && !next.IsWord("ESCAPE")));
    }

    private bool IsElsifKeyword(int index, Expected expected, bool isSql) {
        if (isSql || expected == Expected.Operand || IsNameAtStart(At(index + 1).Kind))
            return false;
        // elsif(1); calls something of that name.
        return At(index + 1).Kind != LeftParen || _partner[index + 1] < 0 || !IsNameAtStart(At(_partner[index + 1] + 1).Kind);
    }

    /// <summary>Whether a statement's first word is a name, because this follows it.</summary>
    private static bool IsNameAtStart(PlSqlTokenKind next) => next is Assign or Dot or Percent or Semicolon;

    private static bool ContinuesOperand(PlSqlTokenKind kind) =>
        kind is DotDot or Dot or Percent or Plus or Minus or Star or Slash or Power or Concat or LeftParen;

    /// <summary>
    /// Whether the END at <paramref name="index"/>, with LOOP after it, closes a loop. It closes a member or block named
    /// LOOP instead when that is open and no loop is open inside it.
    /// </summary>
    /// <param name="index">The END.</param>
    /// <param name="skippedLoops">Loops begun since the position, which are not in the open constructs.</param>
    private bool EndsLoop(int index, int skippedLoops = 0) {
        if (!At(index + 1).IsWord("LOOP"))
            return false;
        for (var i = _open.Count - 1; skippedLoops == 0 && i >= 0; i--) {
            if (_open[i].Kind == ConstructKind.Loop)
                return true;
            if (_open[i].EndsWithoutWord && _open[i].Name == "LOOP")
                return false;
        }
        return true;
    }

    /// <summary>
    /// Whether the bounds at the position start with the keyword REVERSE and not a variable of that name. Before a sign or a
    /// parenthesis both are possible, and then a declaration of the name around the loop decides. One in another unit
    /// cannot be seen here.
    /// </summary>
    private bool StartsReverse() => Current.IsWord("REVERSE") && At(_pos + 1).Kind switch {
        Plus or Minus or LeftParen => !_open.Exists(static construct => construct.DeclaresReverse),
        var next => !ContinuesOperand(next),
    };
}
