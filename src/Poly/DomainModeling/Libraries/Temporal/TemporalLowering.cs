using Poly.DomainModeling.Ontology;
using Poly.Interpretation;

using Add = Poly.DomainModeling.Ontology.Add;
using SN = Poly.AbstractSyntax.Nodes;
using Subtract = Poly.DomainModeling.Ontology.Subtract;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Meaning;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Libraries.Temporal;

/// <summary>A duration as a <see cref="TimeSpan"/>, or the refusal for a duration that has none.</summary>
internal union TimeSpanValueResult(TimeSpanValue, TimeSpanFailure);

/// <summary>A fixed-length duration's <see cref="TimeSpan"/> value.</summary>
internal sealed record TimeSpanValue(TimeSpan Value);

/// <summary>The refusal for months/years or a count outside the <see cref="TimeSpan"/> range.</summary>
internal sealed record TimeSpanFailure(NotSupportedException Error);

/// <summary>Syntax lowering for temporal IR. Registered on session Meaning; core does not name these types.</summary>
internal static class TemporalLowering {
    public static void Register(ExpressionMeaning meaning) {
        ArgumentNullException.ThrowIfNull(meaning);
        meaning.Lowering.Register(new NowLowering());
        meaning.Lowering.Register(new TodayLowering());
        meaning.Lowering.Register(new DateOperationLowering());
        meaning.Lowering.Register(new DurationLowering());
        meaning.Lowering.Register(new DateOffsetLowering(typeof(Add), subtract: false));
        meaning.Lowering.Register(new DateOffsetLowering(typeof(Subtract), subtract: true));
        meaning.Defaults.Register(new NowDefaultResolver());
        meaning.Defaults.Register(new TodayDefaultResolver());
        meaning.Defaults.Register(new DurationDefaultResolver());
    }

    private sealed class NowLowering : IExpressionLoweringHandler {
        public Type ExpressionType => typeof(Now);

        public bool TryLower(
            DomainExpression expression,
            Func<DomainExpression, Node> route,
            Func<string, string?>? propertyTypeResolver,
            out Node result) {
            result = UtcNowMember();
            return true;
        }
    }

    private sealed class TodayLowering : IExpressionLoweringHandler {
        public Type ExpressionType => typeof(Today);

        public bool TryLower(
            DomainExpression expression,
            Func<DomainExpression, Node> route,
            Func<string, string?>? propertyTypeResolver,
            out Node result) {
            result = DateOnlyFromUtcNow();
            return true;
        }
    }

    private sealed class DateOperationLowering : IExpressionLoweringHandler {
        public Type ExpressionType => typeof(DateOperation);

        public bool TryLower(
            DomainExpression expression,
            Func<DomainExpression, Node> route,
            Func<string, string?>? propertyTypeResolver,
            out Node result) {
            var d = (DateOperation)expression;
            var date = route(d.Date);
            var offset = route(d.Offset);
            var family = ResolveDateClrFamily(d.Date, propertyTypeResolver);

            if (family is DateClrFamily.TimeOnly
                && d.Kind is DateOperationKind.AddSeconds or DateOperationKind.AddMilliseconds) {
                var from = d.Kind is DateOperationKind.AddSeconds ? "FromSeconds" : "FromMilliseconds";
                result = new Invoke(
                    new Member(date, "Add"),
                    new Invoke(new Member(TypeReference.To<TimeSpan>(), from), offset));
                return true;
            }

            var (method, arg) = d.Kind switch {
                DateOperationKind.AddMilliseconds => ("AddMilliseconds", offset),
                DateOperationKind.AddSeconds => ("AddSeconds", offset),
                DateOperationKind.AddMinutes => ("AddMinutes", offset),
                DateOperationKind.AddHours => ("AddHours", offset),
                DateOperationKind.AddDays => ("AddDays", offset),
                DateOperationKind.AddWeeks => ("AddDays", ScaleOffset(offset, 7)),
                DateOperationKind.AddMonths => ("AddMonths", offset),
                DateOperationKind.AddYears => ("AddYears", offset),
                DateOperationKind.DiffDays => ("Subtract", offset),
                _ => throw new NotSupportedException($"DateOperation kind '{d.Kind}' is not supported."),
            };

            if (NeedsIntOffset(family, d.Kind))
                arg = Int32Offset(arg);

            result = new Invoke(new Member(date, method), arg);
            return true;
        }
    }

    /// <summary>
    /// A bare <c>Duration</c> at an assign or comparison site (analysis admits it nowhere else) lowers to its
    /// <c>TimeSpan</c> construction. Months and years fail closed, as they do for a default.
    /// </summary>
    private sealed class DurationLowering : IExpressionLoweringHandler {
        public Type ExpressionType => typeof(Duration);

        public bool TryLower(
            DomainExpression expression,
            Func<DomainExpression, Node> route,
            Func<string, string?>? propertyTypeResolver,
            out Node result) {
            result = ToTimeSpanNode((Duration)expression);
            return true;
        }
    }

    /// <summary>
    /// <c>DueDate + 14</c> / <c>DueDate - 7</c> → AddDays, and <c>StartsAt + Length</c> / <c>S - L</c> with a
    /// <c>Duration</c> operand → <c>Add(TimeSpan)</c> / <c>Subtract(TimeSpan)</c> (#654). The count and difference
    /// shapes claim only a date-typed property left operand; a Duration offset also claims a clock node, a parameter
    /// and an already-folded date operation, as analysis accepts them. Other Add/Subtract stay core arithmetic.
    /// </summary>
    private sealed class DateOffsetLowering : IExpressionLoweringHandler {
        public Type ExpressionType { get; }
        private readonly bool _subtract;

        public DateOffsetLowering(Type expressionType, bool subtract) {
            ExpressionType = expressionType;
            _subtract = subtract;
        }

        public bool TryLower(
            DomainExpression expression,
            Func<DomainExpression, Node> route,
            Func<string, string?>? propertyTypeResolver,
            out Node result) {
            result = null!;
            DomainExpression leftExpr;
            DomainExpression rightExpr;
            if (_subtract) {
                var s = (Subtract)expression;
                leftExpr = s.Left;
                rightExpr = s.Right;
            }
            else {
                var a = (Add)expression;
                leftExpr = a.Left;
                rightExpr = a.Right;
            }
            if (propertyTypeResolver is null)
                return false;
            if (OperandTypeName(rightExpr, propertyTypeResolver) is "Duration" or "TimeSpan") {
                // A Duration is a TimeSpan on the C# surface: DateTime.Add/Subtract(TimeSpan) is the one
                // lowering the simulator and the printed C# share. Analysis refuses a Date left, so an
                // unresolved or Date left is not a shape to lower here.
                if (ResolveDateClrFamily(leftExpr, propertyTypeResolver) is not DateClrFamily.DateTime)
                    return false;
                var date = route(leftExpr);
                var duration = route(rightExpr);
                result = new Invoke(new Member(date, _subtract ? "Subtract" : "Add"), duration);
                return true;
            }
            if (leftExpr is not PropertyAccess pa
                || propertyTypeResolver.Invoke(pa.Name) is not { } typeName)
                return false;
            var family = FamilyFromTypeName(typeName);
            if (family is not DateClrFamily.DateOnly and not DateClrFamily.DateTime)
                return false;
            if (_subtract
                && rightExpr is PropertyAccess rightPa
                && propertyTypeResolver?.Invoke(rightPa.Name) is { } rightTypeName
                && FamilyFromTypeName(rightTypeName) == family) {
                var minuend = route(leftExpr);
                var subtrahend = route(rightExpr);
                // DateOnly has no Subtract; the day count between two dates is their DayNumber difference.
                result = family is DateClrFamily.DateOnly
                    ? new Invoke(
                        new Member(TypeReference.To<TimeSpan>(), "FromDays"),
                        new SN.Subtract(new Member(minuend, "DayNumber"), new Member(subtrahend, "DayNumber")))
                    : new Invoke(new Member(minuend, "Subtract"), [subtrahend]);
                return true;
            }
            var left = route(leftExpr);
            var right = route(rightExpr);
            var rawArg = _subtract ? (Node)new SN.UnaryMinus(right) : right;
            var typedArg = family is DateClrFamily.DateOnly ? Int32Offset(rawArg) : rawArg;
            result = new Invoke(new Member(left, "AddDays"), [typedArg]);
            return true;
        }
    }

    private sealed class NowDefaultResolver : IExpressionDefaultResolver {
        public Type ExpressionType => typeof(Now);

        public bool TryResolve(
            DomainExpression expression,
            string? propTypeName,
            out object? runtimeValue,
            out Node exportNode) {
            var dateTime = propTypeName is "DateTime" or "Timestamp";
            runtimeValue = dateTime ? DateTime.UtcNow : DateOnly.FromDateTime(DateTime.UtcNow);
            exportNode = dateTime ? UtcNowMember() : DateOnlyFromUtcNow();
            return true;
        }
    }

    private sealed class TodayDefaultResolver : IExpressionDefaultResolver {
        public Type ExpressionType => typeof(Today);

        public bool TryResolve(
            DomainExpression expression,
            string? propTypeName,
            out object? runtimeValue,
            out Node exportNode) {
            var dateTime = propTypeName is "DateTime" or "Timestamp";
            runtimeValue = dateTime ? DateTime.UtcNow : DateOnly.FromDateTime(DateTime.UtcNow);
            exportNode = dateTime ? UtcNowMember() : DateOnlyFromUtcNow();
            return true;
        }
    }

    /// <summary>
    /// A bare <c>Duration</c> default on a <c>Duration</c> property
    /// (<c>Budget: Duration default(30 Minutes)</c>) lowers to its
    /// <c>TimeSpan</c> construction. Without this the constant is not a literal or
    /// an enum member, so the exporter would drop it and the create factory would
    /// lose its default. Months and years have no fixed <c>TimeSpan</c> length and
    /// fail closed instead of approximating a calendar span.
    /// </summary>
    private sealed class DurationDefaultResolver : IExpressionDefaultResolver {
        public Type ExpressionType => typeof(Duration);

        public bool TryResolve(
            DomainExpression expression,
            string? propTypeName,
            out object? runtimeValue,
            out Node exportNode) {
            runtimeValue = null;
            exportNode = null!;
            if (expression is not Duration duration)
                return false;
            if (propTypeName is not ("Duration" or "TimeSpan"))
                return false;
            if (TryToTimeSpan(duration) is not TimeSpanValue { Value: var timeSpan })
                return false;
            runtimeValue = timeSpan;
            exportNode = ToTimeSpanNode(duration);
            return true;
        }
    }

    /// <summary>False for a fixed-length duration a <c>TimeSpan</c> cannot hold (a host throws on it at define or run time).</summary>
    internal static bool FitsATimeSpan(Duration d) {
        // The tick count is the answer; months and years have no fixed length, and a count outside
        // the TimeSpan range does not fit. Checked directly, not by asking the factory to throw.
        var ticksPerUnit = d.Unit switch {
            DurationUnit.Milliseconds => TimeSpan.TicksPerMillisecond,
            DurationUnit.Seconds => TimeSpan.TicksPerSecond,
            DurationUnit.Minutes => TimeSpan.TicksPerMinute,
            DurationUnit.Hours => TimeSpan.TicksPerHour,
            DurationUnit.Days => TimeSpan.TicksPerDay,
            DurationUnit.Weeks => TimeSpan.TicksPerDay * 7,
            _ => 0L,
        };
        if (ticksPerUnit == 0)
            return false;
        // Integer division keeps the product from overflowing: amount × ticksPerUnit fits exactly
        // when amount lies inside the TimeSpan tick range divided by the unit's tick count.
        return d.Amount <= TimeSpan.MaxValue.Ticks / ticksPerUnit
            && d.Amount >= long.MinValue / ticksPerUnit;
    }

    /// <summary>
    /// The failure-returning form of the duration-to-<c>TimeSpan</c> construction: false with the refusal's
    /// error for months and years (no fixed length) or a count outside the <c>TimeSpan</c> range, instead of
    /// throwing it past this entry. Analysis owns the user-facing diagnostic for that input
    /// (<see cref="TemporalMeaning"/>); a caller that cannot apply the default reports the same refusal.
    /// </summary>
    internal static TimeSpanValueResult TryToTimeSpan(Duration d) {
        if (!FitsATimeSpan(d))
            return new TimeSpanFailure(UnsupportedDurationDefault(d));
        return new TimeSpanValue(d.Unit switch {
            DurationUnit.Milliseconds => TimeSpan.FromMilliseconds(d.Amount),
            DurationUnit.Seconds => TimeSpan.FromSeconds(d.Amount),
            DurationUnit.Minutes => TimeSpan.FromMinutes(d.Amount),
            DurationUnit.Hours => TimeSpan.FromHours(d.Amount),
            DurationUnit.Days => TimeSpan.FromDays(d.Amount),
            DurationUnit.Weeks => TimeSpan.FromDays(d.Amount * 7),
            // Unreachable: FitsATimeSpan is false for every other unit.
            _ => default,
        });
    }

    private static Node ToTimeSpanNode(Duration d) {
        var (factory, amount) = d.Unit switch {
            DurationUnit.Milliseconds => ("FromMilliseconds", d.Amount),
            DurationUnit.Seconds => ("FromSeconds", d.Amount),
            DurationUnit.Minutes => ("FromMinutes", d.Amount),
            DurationUnit.Hours => ("FromHours", d.Amount),
            DurationUnit.Days => ("FromDays", d.Amount),
            DurationUnit.Weeks => ("FromDays", WeeksAsDays(d.Amount, d.Unit)),
            _ => throw UnsupportedDurationDefault(d),
        };
        return new Invoke(
            new Member(TypeReference.To<TimeSpan>(), factory),
            new Constant(amount));
    }

    private static long WeeksAsDays(long weeks, DurationUnit unit) {
        if (weeks > long.MaxValue / 7 || weeks < long.MinValue / 7)
            throw UnsupportedDurationDefault(new Duration(weeks, unit));
        return weeks * 7;
    }

    private static NotSupportedException UnsupportedDurationDefault(Duration d) =>
        new($"{d.Amount} {d.Unit} cannot be lowered to a TimeSpan: months and years have no fixed length.");

    private enum DateClrFamily { Unknown, DateOnly, DateTime, TimeOnly }

    private static DateClrFamily ResolveDateClrFamily(
        DomainExpression dateExpr,
        Func<string, string?>? propertyTypeResolver) {
        if (dateExpr is Now)
            return DateClrFamily.DateTime;
        if (dateExpr is Today)
            return DateClrFamily.DateOnly;
        if (DateOperandName(dateExpr) is { } name
            && propertyTypeResolver?.Invoke(name) is { } typeName)
            return FamilyFromTypeName(typeName);
        if (dateExpr is DateOperation nested)
            return ResolveDateClrFamily(nested.Date, propertyTypeResolver);
        // A nested offset (`(StartsAt + Gap) + Gap2`) keeps the family of its own left operand.
        if (dateExpr is Add nestedAdd)
            return ResolveDateClrFamily(nestedAdd.Left, propertyTypeResolver);
        if (dateExpr is Subtract nestedSubtract)
            return ResolveDateClrFamily(nestedSubtract.Left, propertyTypeResolver);
        return DateClrFamily.Unknown;
    }

    private static string? DateOperandName(DomainExpression dateExpr) => dateExpr switch {
        PropertyAccess pa => pa.Name,
        ParameterAccess pa => pa.Name,
        _ => null,
    };

    /// <summary>
    /// The declared type name of a right operand that is a property, a parameter, or a date difference
    /// (<c>Stamp + (Finished - Started)</c>, a <c>TimeSpan</c>).
    /// </summary>
    private static string? OperandTypeName(
        DomainExpression operand, Func<string, string?> propertyTypeResolver) {
        if (DateOperandName(operand) is { } name)
            return propertyTypeResolver(name);
        if (operand is Subtract difference
            && DateOperandName(difference.Left) is { } leftName
            && DateOperandName(difference.Right) is { } rightName
            && propertyTypeResolver(leftName) is { } leftType
            && propertyTypeResolver(rightName) is { } rightType
            && FamilyFromTypeName(leftType) is var family
            && family is not DateClrFamily.Unknown
            && family == FamilyFromTypeName(rightType))
            return "Duration";
        return null;
    }

    private static DateClrFamily FamilyFromTypeName(string typeName) => typeName switch {
        "Date" or "DateOnly" => DateClrFamily.DateOnly,
        "DateTime" or "Timestamp" => DateClrFamily.DateTime,
        "Time" or "TimeOnly" => DateClrFamily.TimeOnly,
        _ => DateClrFamily.Unknown,
    };

    private static bool NeedsIntOffset(DateClrFamily family, DateOperationKind kind) {
        if (kind is DateOperationKind.AddMonths or DateOperationKind.AddYears)
            return family is not DateClrFamily.TimeOnly;
        return family is DateClrFamily.DateOnly
            && kind is DateOperationKind.AddDays or DateOperationKind.AddWeeks;
    }

    private static Node Int32Offset(Node rawArg) =>
        new TypeCast(rawArg, TypeReference.To(typeof(int)));

    private static Node ScaleOffset(Node offset, int factor) => offset switch {
        Constant { Value: long n } => new Constant(n * factor),
        Constant { Value: int n } => new Constant(n * factor),
        _ => new SN.Multiply(offset, new Constant((long)factor)),
    };

    private static Node UtcNowMember() =>
        new Member(TypeReference.To<DateTime>(), "UtcNow");

    private static Node DateOnlyFromUtcNow() =>
        new Invoke(
            new Member(TypeReference.To<DateOnly>(), "FromDateTime"),
            UtcNowMember());
}