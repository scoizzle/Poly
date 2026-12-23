namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// The names that text without a form of its own may declare. PL/SQL declares a name only where one of these positions is, so a name
/// that stands anywhere else in the text is used there:
/// <list type="bullet">
/// <item>the first word of an item, which follows a semicolon, BEGIN, DECLARE, or the IS or AS of a subprogram's header (the
/// first word of a statement counts too, because the text does not say which part of a body it is from);</item>
/// <item>the word after TYPE, SUBTYPE, CURSOR, PROCEDURE or FUNCTION, and each parameter of the last three;</item>
/// <item>the word after FOR, FORALL and <c>&lt;&lt;</c>, for code that goes on after the text inside the loop or block it starts.</item>
/// </list>
/// Conditional compilation leaves one text of each <c>$IF … $THEN … $ELSIF … $THEN … $ELSE … $END</c>, or none without an $ELSE, so a word
/// is at a position when it is there for some choice. The conditions and an <c>$ERROR … $END</c> are never compiled, and <c>$$name</c>
/// is a literal.
/// </summary>
internal sealed class PlSqlDeclaredNames {
    /// <summary>Where the next word may stand. Several are possible after a choice of text.</summary>
    [Flags]
    private enum Position {
        ItemStart = 1,
        TypeName = 2,
        RoutineName = 4,
        AfterRoutineName = 8,
        Parameter = 16,
        /// <summary>In a header, where nothing is declared before the next comma or the IS.</summary>
        Header = 32,
        /// <summary>In an item, where nothing is declared before its end.</summary>
        Inside = 64,
        LoopOrLabel = 128,
    }

    private const Position Named = Position.ItemStart | Position.TypeName | Position.RoutineName | Position.AfterRoutineName | Position.Parameter | Position.LoopOrLabel;
    private const Position InHeader = Position.RoutineName | Position.AfterRoutineName | Position.Parameter | Position.Header;

    /// <summary>A directive that is open, with the state before it and after each of its texts that ended.</summary>
    private sealed class Choice(bool isError, Position before, int depth) {
        public bool IsError { get; } = isError;
        public Position Before { get; } = before;
        public int Depth { get; } = depth;
        public Position After { get; set; }
        public int DepthAfter { get; set; }
        public bool HasElse { get; set; }
        /// <summary>In a condition or a message.</summary>
        public bool IsSkipped { get; set; } = true;
    }

    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly Stack<Choice> _choices = [];
    private Position _position;
    // Parentheses around the token.
    private int _depth;
    private bool _isOpaque;

    private PlSqlDeclaredNames(Position position, int depth) => (_position, _depth) = (position, depth);

    /// <summary>The names in text that starts with an item of a declaration section, a subprogram's header included.</summary>
    public static PlSqlDeclaredNames OfItems(ReadOnlySpan<PlSqlToken> text) => new PlSqlDeclaredNames(Position.ItemStart, depth: 0).Read(text);

    /// <summary>The names in what follows FOR: the first word, and one after each comma, because later versions take a list of indexes.</summary>
    public static PlSqlDeclaredNames OfLoopHead(ReadOnlySpan<PlSqlToken> text) => new PlSqlDeclaredNames(Position.Parameter, depth: 1).Read(text);

    /// <summary>Whether the text may declare the name. It may declare any when Oracle does not compile what stands here.</summary>
    public bool MayDeclare(string name) => _isOpaque || _names.Contains(name);

    /// <summary>Whether an item is complete after a directive, whichever of its texts is compiled.</summary>
    /// <param name="directive">From its $IF to its $END.</param>
    /// <param name="isFirst">Whether it stands before the item and not in it.</param>
    public static bool EndsItem(ReadOnlySpan<PlSqlToken> directive, bool isFirst) =>
        new PlSqlDeclaredNames(isFirst ? Position.ItemStart : Position.Inside, depth: 0).Read(directive)._position == Position.ItemStart;

    private PlSqlDeclaredNames Read(ReadOnlySpan<PlSqlToken> text) {
        foreach (var token in text)
            Read(token);
        return this;
    }

    private void Read(PlSqlToken token) {
        switch (token.Kind) {
            case PlSqlTokenKind.Substitution or PlSqlTokenKind.SqlPlusLine or PlSqlTokenKind.ForeignText or PlSqlTokenKind.Unterminated:
                _isOpaque = true;
                return;
            case PlSqlTokenKind.DirectiveIf or PlSqlTokenKind.DirectiveError:
                _choices.Push(new(token.Kind == PlSqlTokenKind.DirectiveError, _position, _depth));
                return;
            case PlSqlTokenKind.DirectiveEnd or PlSqlTokenKind.Directive when !token.Text.StartsWith("$$", StringComparison.Ordinal):
                ReadDirective(token);
                return;
        }
        if (_choices.TryPeek(out var choice) && choice.IsSkipped)
            return;
        if (token.IsName || token.IsReserved)
            ReadWord(token);
        else
            ReadMark(token.Kind);
    }

    private void ReadDirective(PlSqlToken token) {
        // One whose beginning is not in the text: what comes before it is unknown.
        if (!_choices.TryPeek(out var choice)) {
            _isOpaque = true;
            return;
        }
        if (token.Kind == PlSqlTokenKind.DirectiveEnd) {
            _choices.Pop();
            if (choice.IsError)
                (_position, _depth) = (choice.Before, choice.Depth);
            else {
                EndText(choice);
                _position = choice.After | (choice.HasElse ? 0 : choice.Before);
                _isOpaque |= !choice.HasElse && _depth != choice.Depth;
            }
        }
        else if (Is("$THEN") && choice is { IsSkipped: true, IsError: false })
            (_position, _depth, choice.IsSkipped) = (choice.Before, choice.Depth, false);
        else if (Is("$ELSIF") && !choice.IsSkipped) {
            EndText(choice);
            choice.IsSkipped = true;
        }
        else if (Is("$ELSE") && !choice.IsSkipped) {
            EndText(choice);
            (_position, _depth, choice.HasElse) = (choice.Before, choice.Depth, true);
        }
        else
            _isOpaque = true;

        bool Is(string word) => token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);
    }

    private void EndText(Choice choice) {
        // Nothing says which parenthesis a later one closes when the texts leave different ones open.
        _isOpaque |= choice.After != 0 && choice.DepthAfter != _depth;
        choice.After |= _position;
        choice.DepthAfter = _depth;
    }

    private void ReadMark(PlSqlTokenKind kind) {
        switch (kind) {
            case PlSqlTokenKind.Semicolon:
                (_position, _depth) = (Position.ItemStart, 0);
                break;
            case PlSqlTokenKind.LabelOpen: _position |= Position.LoopOrLabel; break;
            case PlSqlTokenKind.Dot: Move(Position.AfterRoutineName, Position.RoutineName); break;
            case PlSqlTokenKind.LeftParen:
                _depth++;
                Move(Position.AfterRoutineName, Position.Parameter);
                break;
            case PlSqlTokenKind.RightParen: _depth = Math.Max(0, _depth - 1); break;
            case PlSqlTokenKind.Comma when _depth == 1: Move(Position.Header, Position.Parameter); break;
        }
    }

    private void ReadWord(PlSqlToken token) {
        switch (token.Kind) {
            // No name is one of these.
            case PlSqlTokenKind.Begin or PlSqlTokenKind.Declare:
                (_position, _depth) = (Position.ItemStart, 0);
                return;
            case PlSqlTokenKind.Procedure or PlSqlTokenKind.Function:
                (_position, _depth) = (Position.RoutineName, 0);
                return;
            // In parentheses it is of a CAST or a condition.
            case PlSqlTokenKind.Is or PlSqlTokenKind.As when _depth == 0 && (_position & InHeader) != 0:
                _position = (_position & ~InHeader) | Position.ItemStart;
                return;
        }
        if ((_position & Named) != 0)
            _names.Add(token.Folded());
        var startsItem = (_position & Position.ItemStart) != 0;
        _position &= ~Position.LoopOrLabel;
        Move(Position.AfterRoutineName | Position.Parameter, Position.Header);
        Move(Position.RoutineName, Position.AfterRoutineName);
        Move(Position.ItemStart | Position.TypeName, Position.Inside);
        _position |= token.Kind switch {
            PlSqlTokenKind.Type or PlSqlTokenKind.Subtype when startsItem => Position.TypeName,
            PlSqlTokenKind.Cursor when startsItem => Position.RoutineName,
            PlSqlTokenKind.For => Position.LoopOrLabel,
            _ => token.IsWord("FORALL") ? Position.LoopOrLabel : 0,
        };
    }

    private void Move(Position from, Position to) {
        if ((_position & from) != 0)
            _position = (_position & ~from) | to;
    }
}
