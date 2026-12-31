namespace Fixture.Forms;

class InterpolatedForms {
    string Forms(int x, string name) {
        var verbatimDollar = $@"C:\path\{Verbatim.Hole()} ""quoted""";
        var dollarVerbatim = @$"other\{DollarVerbatim.Hole()} ""quoted""";
        var rawSingle = $"""
            value {Raw.Hole()} and "quoted"
            """;
        var rawDouble = $$"""
            literal {{ braces }} and {{Raw.Double.Dollar("arg")}} hole
            """;
        var rawQuotedHole = $"""{Quoted.Hole("value")}""";
        var verbatimQuoteHole = $@"{Nested.Call("a")}";
        return verbatimDollar + dollarVerbatim + rawSingle + rawDouble + rawQuotedHole + verbatimQuoteHole;
    }
}

class RawExtraBraces {
    string Extra(int value) {
        var literalBrace = $$"""{{{Inner}}}""";
        var json = $$"""{"a": {{{Val}}}}""";
        return literalBrace + json + value;
    }
}
