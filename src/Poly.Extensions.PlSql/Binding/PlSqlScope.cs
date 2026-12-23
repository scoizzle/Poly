using Poly.Extensions.PlSql.Syntax;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>
/// The declarations of one package part, subprogram, block or loop, and the scope around it. A subprogram is a symbol of the
/// scope that declares it and of no other, so one local to a block is found only there.
/// </summary>
internal sealed class PlSqlScope(PlSqlDocument document, TokenRange range, string? name, string? member, PlSqlScope? parent) {
    private readonly Dictionary<string, List<PlSqlSymbol>> _symbols = new(StringComparer.Ordinal);
    private readonly List<TokenRange> _unread = [];

    public PlSqlDocument Document { get; } = document;
    /// <summary>A block's or loop's labels. Each can qualify a name declared here, as a package's or subprogram's name can.</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];
    /// <summary>The member a fact or entry found here belongs to.</summary>
    public string? Member { get; } = member;
    public PlSqlScope? Parent { get; } = parent;
    /// <summary>A package body: its parent is the specification, and one name qualifies both.</summary>
    public bool ExtendsParent { get; init; }
    /// <summary>A package body whose specification was not read, so that a routine of it may be declared before its body.</summary>
    public bool LacksSpecification { get; init; }

    public bool IsNamed(string qualifier) => qualifier == name || Labels.Contains(qualifier);

    /// <summary>Adds a declaration. A cursor's definition is the cursor that this scope or its specification declared before.</summary>
    public void Add(PlSqlSymbol symbol) {
        if (symbol is PlSqlCursorSymbol { IsDefined: true } definition && ForwardOf(definition) is { } forward) {
            definition.Forward = forward;
            forward.Definition = definition;
            forward.IsDefined = true;
            return;
        }
        if (!_symbols.TryGetValue(symbol.Name, out var symbols))
            _symbols.Add(symbol.Name, symbols = []);
        symbols.Add(symbol);
    }

    private PlSqlCursorSymbol? ForwardOf(PlSqlCursorSymbol definition) =>
        _symbols.TryGetValue(definition.Name, out var symbols)
            ? symbols is [PlSqlCursorSymbol { IsDefined: false } forward] && forward.Formals.Count == definition.Formals.Count ? forward : null
            : ExtendsParent ? Parent!.ForwardOf(definition) : null;

    /// <summary>Says that something declared here is in the ledger, so a name in its text may be what it declares.</summary>
    public void AddUnread(TokenRange text) => _unread.Add(text);

    /// <summary>Whether a use at <paramref name="position"/> stands before <paramref name="start"/> of this scope. A use in
    /// another scope or document sees all of this one.</summary>
    private bool IsBefore(PlSqlScope from, int position, int start) =>
        ReferenceEquals(from.Document, Document) && position >= range.Start && position < range.End && position < start;

    /// <summary>
    /// Whether an unread declaration before the use may be what <paramref name="name"/> means. It is the one place that
    /// decides it. A declaration can only declare a name its text holds, unless that text is not what Oracle compiles.
    /// </summary>
    public bool MayDeclareUnread(string name, PlSqlScope from, int position) =>
        _unread.Exists(text => !IsBefore(from, position, text.Start) && Document.Tokens.AsSpan(text.Start..text.End).ContainsNameOrOpaque(name));

    /// <summary>Whether a use stands before the declaration of a routine that only the missing specification can make visible there.</summary>
    public bool IsAssumed(PlSqlSymbol symbol, PlSqlScope from, int position) =>
        LacksSpecification && symbol is PlSqlRoutineSymbol && IsBefore(from, position, symbol.VisibleFrom);

    /// <summary>What a name means in this scope: every overload of a routine, or the other symbols.</summary>
    public IReadOnlyList<PlSqlSymbol> Find(string name, PlSqlScope from, int position) {
        var found = _symbols.TryGetValue(name, out var symbols)
            ? symbols.Where(symbol => !IsBefore(from, position, symbol.VisibleFrom) || IsAssumed(symbol, from, position)).ToList() : [];
        // A body adds overloads to its specification's.
        if (found.Count > 0 && ExtendsParent && found.TrueForAll(static symbol => symbol is PlSqlRoutineSymbol)
            && Parent!.Find(name, from, position) is { Count: > 0 } inherited && inherited.All(static symbol => symbol is PlSqlRoutineSymbol))
            return [.. inherited, .. found];
        return found;
    }
}

file static class UnreadText {
    public static bool ContainsNameOrOpaque(this ReadOnlySpan<PlSqlToken> tokens, string name) {
        foreach (var token in tokens) {
            if (token.IsName && token.Folded() == name || IsOpaque(token.Kind))
                return true;
        }
        return false;
    }

    /// <summary>Text that Oracle sees differently, or that the tokenizer did not split into names. A stray mark (Unknown) is not one:
    /// no name holds it.</summary>
    private static bool IsOpaque(PlSqlTokenKind kind) => kind is PlSqlTokenKind.Substitution or PlSqlTokenKind.DirectiveIf
        or PlSqlTokenKind.DirectiveError or PlSqlTokenKind.DirectiveEnd or PlSqlTokenKind.Directive or PlSqlTokenKind.SqlPlusLine
        or PlSqlTokenKind.ForeignText or PlSqlTokenKind.Unterminated;
}

/// <summary>What a dotted name means, and how many of its parts say so; the rest are fields. No symbol means that nothing
/// read here declares it; <paramref name="IsHidden"/> that an unread declaration might.</summary>
internal readonly record struct PlSqlReference(IReadOnlyList<PlSqlSymbol> Symbols, int Parts, bool IsHidden = false);

/// <summary>A package of the source set. <paramref name="Schema"/> is null when the source does not state it.</summary>
internal sealed record PlSqlPackageScopes(string? Schema, string Name, PlSqlScope? Specification, PlSqlScope? Body);
