namespace Fixture.Holes;

class HoleExamples {
    string Plain(string name, int value, int pad, bool flag) {
        var quoted = $"{(name == "Target" ? Other.Select(x => x.Name) : "none")}";
        var call = $"don't {Lib.Api.Join(name)} http://example";
        var escaped = $"{{literal}} {Outer.Inner()}";
        var format = $"{value:X8} {value,pad:N2}";
        var ternary = $"{(flag ? Join.Value : Replace.Value)}";
        var pattern = $"{(name is "domain" or "uses" ? name.Length : value)}";
        var pattern2 = $"{value is >= 0 and <= 9 or 10}";
        var discarded = $"{name switch { _ => Join.Value }}";
        var chars = $"'\u007d' {CharHelper.Value}";
        var comments = $"{/* Note.Hidden */ Join.Value}";
        var nested = $"{$"inner {Nested.Hole()}"}";
        return quoted + call + escaped + format + ternary + pattern + pattern2 + discarded + chars + comments + nested;
    }
}

class HoleKeywordEdges {
    void M(object x, object o, object[] xs, object a) {
        var a1 = $"{(from x in xs select x).Concat(by)}";
        var a2 = $"{x is null || not}";
        var a3 = $"{(o is A) && and}";
        var a4 = $"{F(a, _ => 1)}";
        var a5 = $"{x is { A: 1 } or null}";
        var a6 = $"{o switch { A when Guard => 1 }}";
    }
}
