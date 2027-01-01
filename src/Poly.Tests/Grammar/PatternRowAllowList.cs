namespace Poly.Tests.Grammar;

/// <summary>Why a row, or a slot of a row, is exempt from a rule of the change-protocol check.</summary>
internal enum PatternRowEntryKind {
    /// <summary>Unobserved: a reader dispatch head the hand printer spells outside the table. Needs an example.</summary>
    ReaderHead,
    /// <summary>Unobserved: read surface only. No print site names the row; the writer composes that text by hand. Needs an example.</summary>
    ReaderOnly,
    /// <summary>Unobserved: a recogniser no shipped reader or printer uses.</summary>
    NonLive,
    /// <summary>Asymmetry: the row's hole stands for a run the reader reads outside the table, so read-back fails.</summary>
    PrefixOnly,
    /// <summary>Asymmetry: the caller prints the row's trailing slot itself, after the row, so read-back fails.</summary>
    ContextOnly,
    /// <summary>Asymmetry: another row legitimately reads the printed text.</summary>
    RowOwnsText,
    /// <summary>An optional or repeated slot the caller never fills (keyed by its content-slot index).</summary>
    AlwaysNull,
    /// <summary>A real defect, keyed by a witness text and owned by the row that fixes it.</summary>
    Defect,
}

/// <summary>
/// One allow-list entry. Keyed by <c>(Surface, Rule, Pattern)</c>; an unobserved entry may instead be
/// keyed by <c>(Surface, Rule)</c> with the rule's row count pinned, so a new row in that rule cannot
/// pass unseen. <see cref="PatternRowEntryKind.AlwaysNull"/> adds the slot index;
/// <see cref="PatternRowEntryKind.Defect"/> adds a witness (an asymmetry may): only read-back failures on an
/// observation whose text contains it are exempt. Asymmetry and defect entries exempt read-back only.
/// Every entry carries a reason and an owner: the row that removes it (<c>G-nn</c>, <c>E-nn</c>,
/// <c>F-nn</c>, optionally with its issue, or <c>#nnn</c>), or <c>none: permanent — &lt;why no row can remove it&gt;</c>.
/// A placeholder owner is not an owner: every finding names the row that fixes it.
/// </summary>
internal sealed record PatternRowEntry(
    string Surface,
    PatternRowEntryKind Kind,
    string Rule,
    string? Pattern,
    string Reason,
    string Owner) {
    /// <summary>The rule's pinned row count, for a rule-level unobserved entry.</summary>
    public int? RowCount { get; init; }

    /// <summary>The content-slot index (0-based, printer order) for an always-null entry.</summary>
    public int? Slot { get; init; }

    /// <summary>The text a defect's observations contain.</summary>
    public string? Witness { get; init; }

    /// <summary>True for the kinds that say a row is never printed.</summary>
    public bool IsUnobserved => Kind is PatternRowEntryKind.ReaderHead or PatternRowEntryKind.ReaderOnly or PatternRowEntryKind.NonLive;

    /// <summary>True for the kinds that exempt a read-back failure.</summary>
    public bool IsAsymmetry => Kind is PatternRowEntryKind.PrefixOnly or PatternRowEntryKind.ContextOnly or PatternRowEntryKind.RowOwnsText;

    public override string ToString() =>
        $"{Kind} {Surface}:{Rule}/{Pattern ?? $"*({RowCount})"}{(Slot is { } slot ? $"#{slot}" : "")}";

    public static PatternRowEntry Row(string surface, PatternRowEntryKind kind, string rule, string pattern, string reason, string owner) =>
        new(surface, kind, rule, pattern, reason, owner);

    public static PatternRowEntry WholeRule(string surface, PatternRowEntryKind kind, string rule, int rowCount, string reason, string owner) =>
        new(surface, kind, rule, null, reason, owner) { RowCount = rowCount };

    public static PatternRowEntry AlwaysNull(string surface, string rule, string pattern, int slot, string reason, string owner) =>
        new(surface, PatternRowEntryKind.AlwaysNull, rule, pattern, reason, owner) { Slot = slot };

    public static PatternRowEntry Defect(string surface, string rule, string pattern, string witness, string reason, string owner) =>
        new(surface, PatternRowEntryKind.Defect, rule, pattern, reason, owner) { Witness = witness };
}

/// <summary>
/// The change-protocol allow-list (G-23). Each entry is checked both ways: an entry whose condition does
/// not fire fails the check, so a row that starts printing, a slot that starts filling, or a defect that is
/// fixed must delete its entry in the same change. There is deliberately no total count.
/// </summary>
internal static class PatternRowAllowList {
    public const string Dsl = "dsl";
    public const string CSharp = "csharp";

    private const string ComposedByHand =
        "none: permanent — the writer composes this sub-form inside a parent row's slot by design (TypeText, ParamText and the like); the parent's read-back matches this rule, so no print site needs to name it";

    /// <summary>A DSL head <c>DomainDslPrinter</c> spells by hand until the named table-driven family row (#856) moves it.</summary>
    private static string HandPrintedUntil(string familyRow) =>
        $"DomainDslPrinter spells this head by hand; the row is the reader's MatchRule dispatch head until {familyRow} (#856) prints it through the table.";

    private static readonly PatternRowEntry[] DslEntries = [
        PatternRowEntry.Row(Dsl, PatternRowEntryKind.ReaderHead, "top", "enum", HandPrintedUntil("G-29"), "G-29"),
        PatternRowEntry.Row(Dsl, PatternRowEntryKind.ReaderHead, "top", "entity", HandPrintedUntil("G-30"), "G-30"),
        PatternRowEntry.Row(Dsl, PatternRowEntryKind.ReaderHead, "visibility", "public", HandPrintedUntil("G-29"), "G-29"),
        PatternRowEntry.Row(Dsl, PatternRowEntryKind.ReaderHead, "visibility", "internal", HandPrintedUntil("G-29"), "G-29"),
        PatternRowEntry.Row(Dsl, PatternRowEntryKind.ReaderHead, "marked-top", "entity", HandPrintedUntil("G-30"), "G-30"),
        PatternRowEntry.Row(Dsl, PatternRowEntryKind.ReaderHead, "marked-top", "value", HandPrintedUntil("G-29"), "G-29"),
        PatternRowEntry.Row(Dsl, PatternRowEntryKind.ReaderHead, "marked-top", "enum", HandPrintedUntil("G-29"), "G-29"),
        .. Rows(Dsl, PatternRowEntryKind.ReaderHead, "entity-body",
            ["typed-line", "property", "nav-many", "nav-one", "nav-owned", "primitive-name"], HandPrintedUntil("G-30"), "G-30"),
        .. Rows(Dsl, PatternRowEntryKind.ReaderHead, "entity-body", ["entity-subscription", "stage"], HandPrintedUntil("G-31"), "G-31"),
        .. Rows(Dsl, PatternRowEntryKind.ReaderHead, "entity-body", ["marked-action", "action", "policy"], HandPrintedUntil("G-32"), "G-32"),
        PatternRowEntry.Row(Dsl, PatternRowEntryKind.ReaderOnly, "entity-body", "legacy-action",
            "The legacy `name(` action spelling: read, never printed.",
            "none: permanent — a read-only legacy spelling: the printer emits `name: action` by design, so no row can make this one printed"),
        .. Rows(Dsl, PatternRowEntryKind.ReaderHead, "stage-body", ["entry", "exit", "subscription"], HandPrintedUntil("G-31"), "G-31"),
        .. Rows(Dsl, PatternRowEntryKind.ReaderHead, "stage-body", ["marked-stage-action", "stage-action"], HandPrintedUntil("G-32"), "G-32"),
        PatternRowEntry.WholeRule(Dsl, PatternRowEntryKind.ReaderHead, "effect", 9, HandPrintedUntil("G-33"), "G-33"),
        PatternRowEntry.Row(Dsl, PatternRowEntryKind.ReaderHead, "annotation", "with-args", HandPrintedUntil("G-35"), "G-35"),
        PatternRowEntry.WholeRule(Dsl, PatternRowEntryKind.ReaderHead, "annotation-args", 5, HandPrintedUntil("G-35"), "G-35"),
        PatternRowEntry.WholeRule(Dsl, PatternRowEntryKind.ReaderHead, "path-hop", 1,
            "ExpressionPrinter prints paths by hand; the row is the reader's path hop until G-34 (#856) gives expression rows their print half.", "G-34"),
        .. Rows(Dsl, PatternRowEntryKind.ReaderHead, "expr-primary",
            ["actor", "actor-role", "group", "not", "minus", "duration", "match", "call", "quant-where", "count-bare", "sum-prop", "exists",
                "where-nav", "path-is-not", "path-cmp", "path"],
            "ExpressionPrinter dispatches this head by hand (the FallbackBinding list) until G-34 (#856) gives expression rows their print half.", "G-34"),
    ];

    private static readonly PatternRowEntry[] CSharpEntries = [
        .. ReaderOnlyRules(
            ("name", 2), ("type", 1), ("type-core", 17), ("type-suffix", 2), ("type-list", 1), ("type-tail", 1),
            ("modifiers", 1), ("modifier", 12), ("lineage", 1), ("lineage-tail", 1), ("generic-param-list", 1), ("generic-param", 1),
            ("generic-param-tail", 1),
            ("param-list", 1), ("param-tail", 1), ("param", 8), ("param-default", 1), ("arg-list", 1),
            ("arg-tail", 1), ("enum-members", 1), ("enum-member-tail", 1), ("type-keyword", 15), ("lambda-param", 2),
            ("lambda-param-list", 1), ("lambda-param-tail", 1), ("shift-tail", 2), ("expr-postfix", 1),
            ("attributes", 1), ("expr", 1), ("field-init", 1), ("property-init", 1), ("cond-tail", 1),
            ("assign-tail", 11), ("local-function", 1), ("for-cond", 1), ("for-incr", 1),
            ("collection-list", 1), ("collection-tail", 1),
            ("guard-expr", 1), ("guard-conditional", 2), ("guard-coalesce", 1), ("guard-or", 1),
            ("guard-and", 1), ("guard-bitor", 1), ("guard-bitxor", 1), ("guard-bitand", 1),
            ("guard-equality", 1), ("guard-relational", 3), ("guard-shift", 1), ("guard-additive", 1),
            ("guard-multiplicative", 1), ("guard-unary", 4), ("guard-postfix", 1), ("guard-primary", 20)),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "expr-primary",
            ["number", "parenthesized", "cast", "generic-name", "type-keyword",
                "out-var", "out-ident", "out-typed", "arg-ref-readonly", "arg-ref", "arg-in", "arg-scoped",
                "checked-invoke", "unchecked-invoke"],
            "No Render site names this row; the writer prints the form by hand.", ComposedByHand),
        PatternRowEntry.Row(CSharp, PatternRowEntryKind.ReaderOnly, "member", "method-explicit-qualified",
            "Read surface for an explicit interface implementation whose interface name is shadowed by a generated domain type; the normal corpus prints the short form.",
            "none: permanent — a shadowed support type name is a model-specific edge shape, not a corpus domain; the short form is observed and this qualified form reads back through the same grammar"),
        PatternRowEntry.AlwaysNull(CSharp, "member", "method-explicit", 0,
            "Explicit interface implementations carry no attributes from the generator.",
            "none: permanent — an explicit interface implementation cannot carry the kind of attributes the generator prints, and the grammar still reads them through this optional slot"),
        PatternRowEntry.AlwaysNull(CSharp, "member", "method-explicit", 1,
            "Explicit interface implementations carry no modifiers (C# forbids access modifiers on them).",
            "none: permanent — C# forbids access modifiers on explicit interface implementations; the grammar still reads them through this optional slot"),
        PatternRowEntry.AlwaysNull(CSharp, "member", "method-explicit", 3,
            "Explicit interface snapshot methods are non-generic.",
            "none: permanent — the generated explicit interface members are non-generic; the grammar still reads generic parameters through this optional slot"),
        PatternRowEntry.AlwaysNull(CSharp, "member", "nested-record", 0,
            "The generated private snapshot record carries no attributes.",
            "none: permanent — the generator emits a bare private sealed record; the grammar still reads attributes through this optional slot"),
        PatternRowEntry.AlwaysNull(CSharp, "member", "nested-record", 2,
            "The generated private snapshot record is non-generic.",
            "none: permanent — the snapshot record has no generic parameters; the grammar still reads them through this optional slot"),
        PatternRowEntry.AlwaysNull(CSharp, "member", "nested-record", 4,
            "The generated private snapshot record has no lineage.",
            "none: permanent — the snapshot record implements no interfaces and has no base; the grammar still reads lineage through this optional slot"),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "with-list",
            ["list"], "No Render site names the list wrapper; the writer fills the with row's slot.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "with-tail",
            ["tail"], "No Render site names the comma tail; the writer composes the list text.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "with-assignment",
            ["assign"], "No Render site names one assignment; the writer composes the list text.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "collection-element", ["spread", "value"],
            "No Render site names one element; the writer composes the list text.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "expr-relational",
            ["type-is", "type-is-null", "type-is-not-null", "type-as", "is-pattern"],
            "No Render site names this row; the writer prints the form by hand.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "pattern", ["or"],
            "No Render site names this row; the writer composes logical patterns from their tails.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "pattern-or", ["chain"],
            "No Render site names this row; the writer composes the chain text.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "pattern-and", ["chain"],
            "No Render site names this row; the writer composes the chain text.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "pattern-not", ["primary"],
            "No Render site names this row; the writer prints primary patterns directly.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "pattern-constant",
            ["number", "string", "char", "true", "false", "null", "negative", "qualified"],
            "No Render site names the constant-pattern leaf row; the writer prints the constant expression by hand.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "property-list", ["list"],
            "No Render site names the list wrapper; the writer fills the property-clause slot.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "property-tail", ["tail"],
            "No Render site names the comma tail; the writer composes the list text.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "property-pattern", ["named"],
            "No Render site names one property; the writer composes the list text.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "list-pattern-items", ["list"],
            "No Render site names the list wrapper; the writer fills the list-pattern slot.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "list-pattern-tail", ["tail"],
            "No Render site names the comma tail; the writer composes the list text.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "list-pattern-item", ["element"],
            "No Render site names one element; the writer prints the subpattern directly.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "switch-arms", ["list"],
            "No Render site names the arms wrapper; the writer fills the switch tail slot.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "switch-arm-tail", ["tail"],
            "No Render site names the comma tail; the writer composes the arms text.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "switch-label", ["expr", "pattern"],
            "No Render site names the switch label; the writer fills the case row's label slot by hand.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "expr-unary", ["postfix"],
            "No Render site names this row; the writer prints the form by hand.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "postfix-tail", ["conditional-member", "conditional-index", "generic-invoke", "increment"],
            "No Render site names this row; the writer prints the form by hand.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "statement",
            ["block", "local-function", "typed-decl-bare", "empty"],
            "No Render site names this row; the writer prints the form by hand.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "for-init", ["init"],
            "No Render site names this row; the writer prints the form by hand.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "using-resource", ["expr"],
            "No Render site names this row; the writer prints the form by hand.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "method-body", ["block"],
            "No Render site names this row; the writer prints the form by hand.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "ctor-body", ["block"],
            "No Render site names this row; the writer prints the form by hand.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "accessor", ["init-semi"],
            "No Render site names this row; the writer prints the form by hand.", ComposedByHand),
        PatternRowEntry.AlwaysNull(CSharp, "expr-shift", "shift", 1,
            "BinaryChain prints the whole chain into the operand slot; the repeated shift-tail slot is part of that text.",
            "none: permanent — one chain string fills the row by design, as for the LeftAssoc levels; read-back matches the tail rule inside that text"),
        .. AttributesSlot("type-decl", "class"), .. AttributesSlot("type-decl", "record"),
        .. AttributesSlot("type-decl", "record-semi"), .. AttributesSlot("type-decl", "interface"),
        .. AttributesSlot("type-decl", "enum"), .. AttributesSlot("type-decl", "struct"),
        .. AttributesSlot("type-decl", "record-struct"), .. AttributesSlot("type-decl", "record-struct-semi"),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "anonymous-member-list", ["list"],
            "No Render site names the list wrapper; the writer fills the anonymous-object slot.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "anonymous-member-tail", ["tail"],
            "No Render site names the comma tail; the writer composes the list text.", ComposedByHand),
        .. Rows(CSharp, PatternRowEntryKind.ReaderOnly, "anonymous-member", ["named"],
            "No Render site names one anonymous member; the writer composes the list text.", ComposedByHand),
        .. AttributesSlot("member", "field"),
        .. AttributesSlot("member", "property"), .. AttributesSlot("member", "method"),
        .. AttributesSlot("member", "ctor"),
        .. AttributesSlot("member", "extension"), .. AttributesSlot("member", "indexer"),
        .. AttributesSlot("member", "operator"), .. AttributesSlot("member", "conversion-implicit"),
        .. AttributesSlot("member", "conversion-explicit"),
        .. InitializerDefect("new int[] {", "statement", "foreach"),
        .. InitializerDefect("new List<int> {", "statement", "return"),
        .. InitializerDefect("new int[] {", "block", "block"), .. InitializerDefect("new List<int> {", "block", "block"),
        .. InitializerDefect("new int[] {", "member", "method"), .. InitializerDefect("new List<int> {", "member", "method"),
        .. InitializerDefect("new int[] {", "type-body", "body"), .. InitializerDefect("new List<int> {", "type-body", "body"),
        .. InitializerDefect("new int[] {", "type-decl", "class"), .. InitializerDefect("new List<int> {", "type-decl", "class"),
    ];

    /// <summary>Every entry, both surfaces.</summary>
    public static IReadOnlyList<PatternRowEntry> All { get; } = [.. DslEntries, .. CSharpEntries];

    /// <summary>The surfaces the check runs over.</summary>
    public static IReadOnlyList<string> Surfaces { get; } = [Dsl, CSharp];

    /// <summary>The entries of one surface. An unknown surface throws rather than reading as an empty list.</summary>
    public static IReadOnlyList<PatternRowEntry> For(string surface) =>
        [.. All.Where(entry => string.Equals(entry.Surface, KnownSurface(surface), StringComparison.Ordinal))];

    /// <summary><paramref name="surface"/>, when it is one the check runs over; otherwise throws.</summary>
    public static string KnownSurface(string surface) =>
        Surfaces.Contains(surface, StringComparer.Ordinal)
            ? surface
            : throw new ArgumentException($"'{surface}' is not a change-protocol surface ({string.Join(", ", Surfaces)}).", nameof(surface));

    private static IEnumerable<PatternRowEntry> Rows(
        string surface, PatternRowEntryKind kind, string rule, string[] patterns, string reason, string owner) =>
        patterns.Select(pattern => PatternRowEntry.Row(surface, kind, rule, pattern, reason, owner));

    private static IEnumerable<PatternRowEntry> ReaderOnlyRules(params (string Rule, int RowCount)[] rules) =>
        rules.Select(rule => PatternRowEntry.WholeRule(CSharp, PatternRowEntryKind.ReaderOnly, rule.Rule, rule.RowCount,
            "No Render site names a row of this rule; the writer composes the text by hand.", ComposedByHand));

    /// <summary>
    /// A Constant holding an <c>int[]</c> or a <c>List&lt;int&gt;</c> prints as an initializer
    /// (<c>ArrayLiteral</c>, <c>CollectionLiteral</c>) that no C# row reads, so every row whose text
    /// contains one fails read-back.
    /// </summary>
    private static IEnumerable<PatternRowEntry> InitializerDefect(string witness, string rule, string pattern) =>
        [PatternRowEntry.Defect(CSharp, rule, pattern, witness,
            "The writer prints an array or collection initializer by hand (ArrayLiteral, CollectionLiteral); no C# row reads `new T[] { … }` or `new List<T> { … }`, so Read(Write(x)) fails.",
            "G-23c")];

    private static IEnumerable<PatternRowEntry> AttributesSlot(string rule, string pattern) =>
        [PatternRowEntry.AlwaysNull(CSharp, rule, pattern, 0,
            "Attributes print before the row (AttributesText); the row's attributes slot is always empty.",
            "none: permanent — attributes print one per line before the declaration by design; the reader still reads them through this slot, which the parent's read-back covers whenever attributes print")];
}