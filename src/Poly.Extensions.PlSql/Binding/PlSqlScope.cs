using Poly.Extensions.PlSql.Syntax;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>
/// The declarations of one package part, subprogram, block or loop, and the scope around it. A subprogram is a symbol of the
/// scope that declares it and of no other, so one local to a block is found only there.
/// </summary>
internal sealed class PlSqlScope(PlSqlDocument document, TokenRange range, string? name, string? member, PlSqlScope? parent) {
    private readonly Dictionary<string, List<PlSqlSymbol>> _symbols = new(StringComparer.Ordinal);
    private int _unreadFrom = int.MaxValue;

    public PlSqlDocument Document { get; } = document;
    /// <summary>What can qualify a name declared here: a package, subprogram or label.</summary>
    public string? Name { get; } = name;
    /// <summary>The member a fact or entry found here belongs to.</summary>
    public string? Member { get; } = member;
    public PlSqlScope? Parent { get; } = parent;
    /// <summary>A package body: its parent is the specification, and one name qualifies both.</summary>
    public bool ExtendsParent { get; init; }

    public void Add(PlSqlSymbol symbol) {
        if (!_symbols.TryGetValue(symbol.Name, out var symbols))
            _symbols.Add(symbol.Name, symbols = []);
        symbols.Add(symbol);
    }

    /// <summary>Says that something declared here is in the ledger, so a name after it may mean that.</summary>
    public void AddUnread(int start) => _unreadFrom = Math.Min(_unreadFrom, start);

    /// <summary>Whether a use at <paramref name="position"/> stands before <paramref name="start"/> of this scope. A use in
    /// another scope or document sees all of this one.</summary>
    private bool IsBefore(PlSqlScope from, int position, int start) =>
        ReferenceEquals(from.Document, Document) && position >= range.Start && position < range.End && position < start;

    /// <summary>
    /// Whether a declaration in the ledger may be what a name means that this scope does not declare. It is the one place
    /// that decides it, and it does not look at what the unread text holds.
    /// </summary>
    public bool HidesOuterNames(PlSqlScope from, int position) => _unreadFrom != int.MaxValue && !IsBefore(from, position, _unreadFrom);

    /// <summary>What a name means in this scope: every overload of a routine, or the other symbols.</summary>
    public IReadOnlyList<PlSqlSymbol> Find(string name, PlSqlScope from, int position) {
        var found = _symbols.TryGetValue(name, out var symbols)
            ? symbols.Where(symbol => !IsBefore(from, position, symbol.VisibleFrom)).ToList() : [];
        // A body adds overloads to its specification's.
        if (found.Count > 0 && ExtendsParent && found.TrueForAll(static symbol => symbol is PlSqlRoutineSymbol)
            && Parent!.Find(name, from, position) is { Count: > 0 } inherited && inherited.All(static symbol => symbol is PlSqlRoutineSymbol))
            return [.. inherited, .. found];
        return found;
    }
}

/// <summary>What a dotted name means, and how many of its parts say so; the rest are fields. No symbol means that nothing
/// read here declares it; <paramref name="IsHidden"/> that an unread declaration might.</summary>
internal readonly record struct PlSqlReference(IReadOnlyList<PlSqlSymbol> Symbols, int Parts, bool IsHidden = false);

/// <summary>A package of the source set. <paramref name="Schema"/> is null when the source does not state it.</summary>
internal sealed record PlSqlPackageScopes(string? Schema, string Name, PlSqlScope? Specification, PlSqlScope? Body);
