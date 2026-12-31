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
