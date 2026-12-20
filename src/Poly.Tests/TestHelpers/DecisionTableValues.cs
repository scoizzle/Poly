using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;

using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// Fact lookup plus neutral and violating value synthesis for <see cref="DecisionTable"/>.
/// Values are plain host data (strings, numbers, dates, dictionaries and instances created on
/// this side); nothing here touches a runtime type.
/// </summary>
internal sealed class DecisionTableFacts {
    public Domain Domain { get; }
    public IReadOnlyDictionary<string, EnumType> Enums { get; }
    public IReadOnlyDictionary<string, ValueType> ValueTypes { get; }

    public DecisionTableFacts(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        Domain = domain;
        Enums = domain.Types.OfType<EnumType>().ToDictionary(e => e.Name, StringComparer.Ordinal);
        var valueTypes = new Dictionary<string, ValueType>(StringComparer.Ordinal);
        foreach (var value in domain.Types.OfType<ValueType>())
            valueTypes[value.Name] = value;
        foreach (var contract in domain.ImportedContracts)
            foreach (var value in contract.Types)
                valueTypes[value.Name] = value;
        ValueTypes = valueTypes;
    }

    public static bool IsEntryAssigned(Entity entity, Property property) {
        if (entity.InitialStage is not { } stage)
            return false;
        foreach (var effect in stage.OnEntryEffects) {
            if (effect is AssignEffect { Target: PropertyAccess target }
                && string.Equals(target.Name, property.Name, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool IsCreateRequired(Entity entity, Property property) =>
        !property.Constraints.Any(c => c is OptionalConstraint or DefaultValueConstraint)
        && !IsEntryAssigned(entity, property);

    public static bool HasConstraint<T>(Property property) where T : Constraint =>
        property.Constraints.Any(c => c is T);

    public static T? Constraint<T>(Property property) where T : Constraint =>
        property.Constraints.OfType<T>().FirstOrDefault();

    public static bool NullIsRepresentable(string typeName) =>
        typeName is "Text" or "String" or "string";

    public static string UnknownEnumMember(EnumType enumType) {
        var value = "__unknown__";
        while (enumType.MemberNames.Contains(value, StringComparer.Ordinal))
            value += "_";
        return value;
    }

    public static object? Neutral(Property property, DecisionTableFacts facts, int salt) {
        var typeName = property.Type.TypeName;
        if (facts.Enums.TryGetValue(typeName, out var enumType))
            return enumType.MemberNames.Count > 0 ? enumType.MemberNames[0] : null;
        if (facts.ValueTypes.TryGetValue(typeName, out var valueType))
            return ValueObject(valueType, facts, salt);
        var eq = Constraint<EqualityConstraint>(property)?.ExpectedValue;
        if (eq is not null)
            return eq;
        return typeName switch {
            "Text" or "String" or "string" => NeutralText(property, salt),
            "Number" or "Int" or "Int64" or "Int32" => NeutralNumber(property),
            "Decimal" => NeutralDecimal(property),
            "Boolean" or "Bool" => false,
            "Date" or "DateOnly" => new DateOnly(2026, 1, 15),
            "Time" or "TimeOnly" => new TimeOnly(9, 0),
            "DateTime" or "Timestamp" => new DateTime(2026, 1, 15, 9, 0, 0, DateTimeKind.Utc),
            "Duration" or "TimeSpan" => TimeSpan.FromDays(1),
            "Uuid" or "Guid" => new Guid($"00000000-0000-0000-0000-{salt % 1_000_000_000_000:D12}"),
            "Binary" => new byte[] { 0 },
            _ => throw new InvalidOperationException(
                $"Decision table cannot synthesise a neutral value for property '{property.Name}' of type '{typeName}'."),
        };
    }

    public static Dictionary<string, object?> ValueObject(ValueType valueType, DecisionTableFacts facts, int salt) {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        var index = 0;
        foreach (var field in valueType.Properties)
            fields[field.Name] = Neutral(field, facts, salt + index++);
        return fields;
    }

    static string NeutralText(Property property, int salt) {
        var length = Constraint<LengthConstraint>(property);
        var pattern = Constraint<PatternConstraint>(property);
        var min = length?.MinLength ?? 0;
        var max = length?.MaxLength ?? int.MaxValue;
        if (pattern is not null)
            return PatternValue(pattern.Pattern, min, max, salt);
        if (max == 0)
            return "";
        var stem = "v" + salt.ToString(CultureInfo.InvariantCulture);
        var target = Math.Max(min, Math.Min(stem.Length, max));
        if (stem.Length > target) {
            if (target == 0)
                return "";
            var chars = new char[target];
            for (var i = 0; i < chars.Length; i++)
                chars[i] = (char)('a' + ((salt + i * 7) % 26));
            return new string(chars);
        }
        if (stem.Length < target)
            stem += new string('x', target - stem.Length);
        return stem;
    }

    static long NeutralNumber(Property property) {
        var range = Constraint<RangeConstraint>(property);
        if (range is null)
            return 1L;
        if (range.Minimum is not null)
            return Convert.ToInt64(range.Minimum, CultureInfo.InvariantCulture);
        if (range.Maximum is not null)
            return Convert.ToInt64(range.Maximum, CultureInfo.InvariantCulture);
        return 1L;
    }

    static decimal NeutralDecimal(Property property) {
        var range = Constraint<RangeConstraint>(property);
        if (range is null)
            return 1m;
        if (range.Minimum is not null)
            return Convert.ToDecimal(range.Minimum, CultureInfo.InvariantCulture);
        if (range.Maximum is not null)
            return Convert.ToDecimal(range.Maximum, CultureInfo.InvariantCulture);
        return 1m;
    }

    public static object Below(ConstraintInput input, RangeConstraint range) {
        var min = range.Minimum ?? throw new InvalidOperationException("Range has no minimum.");
        if (input.TypeName is "Decimal")
            return Convert.ToDecimal(min, CultureInfo.InvariantCulture) - 1m;
        return Convert.ToInt64(min, CultureInfo.InvariantCulture) - 1L;
    }

    public static object Above(ConstraintInput input, RangeConstraint range) {
        var max = range.Maximum ?? throw new InvalidOperationException("Range has no maximum.");
        if (input.TypeName is "Decimal")
            return Convert.ToDecimal(max, CultureInfo.InvariantCulture) + 1m;
        return Convert.ToInt64(max, CultureInfo.InvariantCulture) + 1L;
    }

    public static string ViolateLength(ConstraintInput input, LengthConstraint length) {
        if (length.MinLength > 0)
            return new string('a', length.MinLength - 1);
        if (length.MaxLength == int.MaxValue)
            throw new InvalidOperationException(
                $"Decision table cannot violate open upper length on '{input.Name}' (no maximum bound).");
        return new string('a', length.MaxLength + 1);
    }

    public static string ViolatePattern(ConstraintInput input, PatternConstraint pattern) {
        var length = input.Constraints.OfType<LengthConstraint>().FirstOrDefault();
        var target = length is null ? 9 : Math.Max(length.MinLength, Math.Min(length.MaxLength, Math.Max(1, length.MinLength)));
        if (target == 0)
            target = 1;
        var value = new string('!', target);
        if (Regex.IsMatch(value, pattern.Pattern))
            value = "!" + value;
        if (Regex.IsMatch(value, pattern.Pattern))
            throw new InvalidOperationException(
                $"Decision table could not build a value outside pattern '{pattern.Pattern}' on '{input.Name}'.");
        return value;
    }

    public static object ViolateEquality(EqualityConstraint equality) {
        if (equality.ExpectedValue is string s)
            return string.Equals(s, "USD", StringComparison.Ordinal) ? "EUR" : "not-" + s;
        if (equality.ExpectedValue is long l)
            return l + 1;
        if (equality.ExpectedValue is int i)
            return i + 1;
        if (equality.ExpectedValue is decimal d)
            return d + 1m;
        if (equality.ExpectedValue is bool b)
            return !b;
        return "not-" + equality.ExpectedValue;
    }

    static string PatternValue(string pattern, int minLength, int maxLength, int salt) {
        var tokens = ParsePattern(pattern);
        var counts = tokens.Select(t => t.Min).ToArray();
        int Length() {
            var total = 0;
            for (var i = 0; i < tokens.Count; i++)
                total += counts[i] * tokens[i].Atom.Width;
            return total;
        }
        while (Length() < minLength) {
            var grew = false;
            for (var i = 0; i < tokens.Count; i++) {
                if (counts[i] >= tokens[i].Max)
                    continue;
                counts[i]++;
                grew = true;
                if (Length() >= minLength)
                    break;
            }
            if (!grew)
                throw new InvalidOperationException(
                    $"Decision table cannot meet minimum length {minLength} for pattern '{pattern}'.");
        }
        if (Length() > maxLength)
            throw new InvalidOperationException(
                $"Decision table cannot meet maximum length {maxLength} for pattern '{pattern}'.");
        var value = BuildPattern(tokens, counts, salt);
        if (!Regex.IsMatch(value, pattern))
            throw new InvalidOperationException(
                $"Decision table generated '{value}' which does not match pattern '{pattern}'.");
        return value;
    }

    static string BuildPattern(IReadOnlyList<PatternToken> tokens, IReadOnlyList<int> counts, int salt) {
        var sb = new StringBuilder();
        long divisor = 1;
        for (var t = 0; t < tokens.Count; t++) {
            var token = tokens[t];
            for (var r = 0; r < counts[t]; r++) {
                if (token.Atom.Chars is { } chars) {
                    sb.Append(chars[(int)((salt / divisor) % chars.Count)]);
                    if (divisor <= long.MaxValue / chars.Count)
                        divisor *= chars.Count;
                }
                else {
                    sb.Append(token.Atom.Literal);
                }
            }
        }
        return sb.ToString();
    }

    sealed record PatternAtom(char Literal, IReadOnlyList<char>? Chars = null) {
        public int Width => 1;
    }

    sealed record PatternToken(PatternAtom Atom, int Min, int Max);

    static IReadOnlyList<PatternToken> ParsePattern(string pattern) {
        var tokens = new List<PatternToken>();
        var i = 0;
        var end = pattern.Length;
        if (i < end && pattern[i] == '^')
            i++;
        if (end > i && pattern[end - 1] == '$')
            end--;
        while (i < end) {
            PatternAtom atom;
            if (pattern[i] == '\\') {
                i++;
                if (i >= end)
                    throw new InvalidOperationException($"Dangling escape in pattern '{pattern}'.");
                var escape = pattern[i++];
                atom = escape switch {
                    'd' => new PatternAtom('\0', [.. "0123456789"]),
                    'w' => new PatternAtom('\0', [.. "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_"]),
                    's' => new PatternAtom(' '),
                    _ => new PatternAtom(escape),
                };
            }
            else if (pattern[i] == '[') {
                var close = pattern.IndexOf(']', i + 1);
                if (close < 0)
                    throw new InvalidOperationException($"Unclosed character class in pattern '{pattern}'.");
                var inner = pattern[(i + 1)..close];
                var negated = inner.StartsWith('^');
                if (negated)
                    inner = inner[1..];
                var chars = ExpandClass(inner, negated);
                atom = new PatternAtom('\0', chars);
                i = close + 1;
            }
            else {
                atom = new PatternAtom(pattern[i++]);
            }
            var min = 1;
            var max = 1;
            if (i < end && pattern[i] == '{') {
                var close = pattern.IndexOf('}', i);
                if (close < 0)
                    throw new InvalidOperationException($"Unclosed quantifier in pattern '{pattern}'.");
                var body = pattern[(i + 1)..close];
                var comma = body.IndexOf(',');
                if (comma < 0) {
                    min = max = int.Parse(body, CultureInfo.InvariantCulture);
                }
                else {
                    min = int.Parse(body[..comma], CultureInfo.InvariantCulture);
                    max = comma + 1 < body.Length
                        ? int.Parse(body[(comma + 1)..], CultureInfo.InvariantCulture)
                        : int.MaxValue;
                }
                i = close + 1;
            }
            else if (i < end) {
                switch (pattern[i]) {
                    case '+': min = 1; max = int.MaxValue; i++; break;
                    case '*': min = 0; max = int.MaxValue; i++; break;
                    case '?': min = 0; max = 1; i++; break;
                }
            }
            tokens.Add(new PatternToken(atom, min, max));
        }
        return tokens;
    }

    static IReadOnlyList<char> ExpandClass(string inner, bool negated) {
        var result = new List<char>();
        for (var i = 0; i < inner.Length; i++) {
            var c = inner[i];
            if (c == '\\' && i + 1 < inner.Length) {
                var escape = inner[++i];
                if (escape == 'd')
                    result.AddRange("0123456789");
                else if (escape == 'w')
                    result.AddRange("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_");
                else
                    result.Add(escape);
            }
            else if (i + 2 < inner.Length && inner[i + 1] == '-') {
                for (var ch = c; ch <= inner[i + 2]; ch++)
                    result.Add(ch);
                i += 2;
            }
            else {
                result.Add(c);
            }
        }
        if (negated) {
            const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            var excluded = result.ToHashSet();
            result = [.. alphabet.Where(c => !excluded.Contains(c))];
        }
        if (result.Count == 0)
            throw new InvalidOperationException($"Character class '{inner}' has no members.");
        return [.. result.Distinct()];
    }
}
