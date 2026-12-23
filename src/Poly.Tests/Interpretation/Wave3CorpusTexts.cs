namespace Poly.Tests.Interpretation;

/// <summary>Wave 3 corpus texts, kept beside the pre-Wave-3 list so existing NodeFactCorpus ordinal keys stay stable.</summary>
internal static class Wave3CorpusTexts {
    public static readonly (string Kind, string Text)[] AddedTexts = [
            ("TargetTypedNew", "{ System.Collections.Generic.List<long> xs = new(); }"),
            ("CollectionExpression", "{ long[] xs = [1L, 2L]; }"),
            ("SwitchExpression", "{ long n = 1L; long x = n switch { 1L => 2L, _ => 3L }; }"),
            ("IsPattern", "1L is > 0 and (0L or >= 1L) and <= 2L and < 3L;"),
            ("DiscardPattern", "class C { bool M(object o) { return o is _; } }"),
            ("ConstantPattern", "class C { bool M(long x) { return x is not 5; } }"),
            ("RelationalPattern", "class C { bool M(long x) { return x is > 5; } }"),
            ("TypePattern", "class C { bool M(object o) { var b = o switch { string => true, _ => false }; switch (o) { case long n: return n > 0; } return b; } }"),
            ("VarPattern", "class C { bool M(object o) { switch (o) { case var x: return x != null; } return false; } }"),
            ("LogicalPattern", "class C { bool M(long x) { return x is > 0 and < 10; } }"),
            ("PropertyPattern", "class C { public long X { get; set; } bool M(C c) { return c is { X: 5 } || c is { X: 5 } v || c is C { X: 5 } || (c is C { X: 5 } v && v.X > 0); } }"),
            ("ListPattern", "class C { bool M(long[] a) { return a is [1, .., 2]; } }"),
            ("SlicePattern", "class C { bool M(long[] a) { return a is [1, .., 2]; } }"),
            ("SwitchExpression", "1L switch { > 0 when 1L < 2L => 1L, _ => 0L };"),
    ];
}
