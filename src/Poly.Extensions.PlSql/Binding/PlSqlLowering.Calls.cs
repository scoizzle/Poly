using System.Collections.Immutable;
using System.Text;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>Names in expressions: variables, fields, calls, indexes and attributes.</summary>
internal sealed partial class PlSqlLowering {
    /// <summary>BULK_EXCEPTIONS' elements; both fields are integers.</summary>
    private static readonly PlSqlCollection BulkExceptions = new("BULK_EXCEPTIONS",
        new PlSqlRecord("BULK_EXCEPTION", [new("ERROR_INDEX", Integer), new("ERROR_CODE", Integer)]), Integer);

    private static readonly OracleType RowCount = new OracleNumberType(OracleNumberType.MaxPrecision, 0);
    private static readonly PlSqlCollection BulkRowCount = new("BULK_ROWCOUNT", RowCount, Integer);

    /// <summary>An argument as written, and lowered.</summary>
    private readonly record struct PlSqlActual(PlSqlName? Name, PlSqlOperand Value);

    private static Invoke Predefined(string name, params Node[] arguments) => new(new Member(new Variable("STANDARD"), name), arguments);

    /// <summary>A name and what follows it: <c>.name</c>, <c>%name</c> and <c>(arguments)</c>, in source order.</summary>
    private PlSqlOperand LowerDesignator(PlSqlExpression expression, PlSqlScope scope) {
        // Nested to the left without a limit.
        var suffixes = new Stack<PlSqlExpression>();
        var head = expression;
        while (head is PlSqlMemberAccess or PlSqlAttributeAccess or PlSqlCallOrIndex) {
            _visited.Add(head);
            suffixes.Push(head);
            head = head switch {
                PlSqlMemberAccess member => member.Target,
                PlSqlAttributeAccess attribute => attribute.Target,
                PlSqlCallOrIndex call => call.Target,
                _ => throw new UnreachableException(),
            };
        }
        _visited.Add(head);
        PlSqlOperand current;
        if (head is PlSqlNameExpression name) {
            var parts = new List<PlSqlName> { name.Name };
            foreach (var suffix in suffixes) {
                if (suffix is not PlSqlMemberAccess member)
                    break;
                parts.Add(member.Name);
            }
            current = LowerName(parts, suffixes, scope);
        }
        else if (head is PlSqlUnreadExpression)
            current = Unresolved(scope, head.Range, new Variable("remote"));
        else {
            // A bind variable, or a trigger's :NEW: the host gives it its type.
            Report(scope, head.Range, PlSqlReason.Unresolved("bind variable"));
            current = Unresolved(scope, head.Range, new Variable("bind"));
        }
        while (suffixes.TryPop(out var suffix)) {
            current = suffix switch {
                PlSqlMemberAccess member => LowerMember(current, member, suffixes, scope),
                PlSqlAttributeAccess attribute => LowerAttribute(current, attribute.Name, scope, attribute.Range),
                PlSqlCallOrIndex call => LowerIndex(current, ActualsOf(call, scope), scope, call.Range),
                _ => throw new UnreachableException(),
            };
        }
        return current;
    }

    private ImmutableArray<PlSqlActual> ActualsOf(PlSqlCallOrIndex call, PlSqlScope scope) =>
        [.. call.Arguments.Select(argument => new PlSqlActual(argument.Name, Lower(argument.Value, scope)))];

    /// <summary>The arguments that follow, which are taken with their parentheses; none when there are no parentheses.</summary>
    private ImmutableArray<PlSqlActual> TakeActuals(Stack<PlSqlExpression> suffixes, PlSqlScope scope, ref TokenRange range) {
        if (!suffixes.TryPeek(out var next) || next is not PlSqlCallOrIndex call)
            return [];
        suffixes.Pop();
        range = call.Range;
        return ActualsOf(call, scope);
    }

    /// <summary>What the leading dotted name means. It takes the parts it used, and a call's arguments, from <paramref name="suffixes"/>.</summary>
    private PlSqlOperand LowerName(List<PlSqlName> parts, Stack<PlSqlExpression> suffixes, PlSqlScope scope) {
        if (_sql is { } sql && LowerSqlName(sql, parts, suffixes, scope) is { } found)
            return found;
        var reference = FindInScopes(parts, scope);
        if (IsAssumedAgainstAnother(reference, parts, scope))
            reference = new([], 1, IsHidden: true);
        if (reference is { Symbols: [], IsHidden: false }) {
            if (parts[0].Folded == "SQL" && suffixes.TryPeek(out var next) && next is PlSqlAttributeAccess attribute) {
                suffixes.Pop();
                return LowerSqlAttribute(attribute, scope);
            }
            if (LowerPredefined(parts, suffixes, scope) is { } predefined)
                return predefined;
            reference = FindOutside(parts, scope);
        }
        if (reference.Symbols.Count == 0) {
            // Nothing says which of the parts are fields, so the whole name is the finding.
            var range = RangeOf(parts, parts.Count);
            Take(suffixes, parts.Count - 1);
            Report(scope, range, PlSqlReason.Unresolved("name"));
            return LowerUnknown(suffixes, scope, range);
        }
        Take(suffixes, reference.Parts - 1);
        return LowerSymbol(reference.Symbols, RangeOf(parts, reference.Parts), suffixes, scope);
    }

    private static void Take(Stack<PlSqlExpression> suffixes, int count) {
        for (; count > 0; count--)
            suffixes.Pop();
    }

    /// <summary>Something unresolved, with the arguments of its call, which are expressions of their own.</summary>
    /// <param name="before">What stands before it, whose own conversions still count.</param>
    private PlSqlOperand LowerUnknown(
        Stack<PlSqlExpression> suffixes, PlSqlScope scope, TokenRange range, bool isExplainedElsewhere = false, params ReadOnlySpan<PlSqlOperand> before) {
        PlSqlOperand[] parts = [.. before, .. ValuesOf(TakeActuals(suffixes, scope, ref range))];
        return Add(new(new Invoke(new Variable("unknown"), [.. parts.Select(static part => part.Node)]), PlSqlUnresolved.Type, scope, range) {
            IsExplainedElsewhere = isExplainedElsewhere, Depth = DepthOver(parts),
        });
    }

    private static Node[] NodesOf(ImmutableArray<PlSqlActual> actuals) => [.. actuals.Select(static actual => actual.Value.Node)];

    private static PlSqlOperand[] ValuesOf(ImmutableArray<PlSqlActual> actuals) => [.. actuals.Select(static actual => actual.Value)];

    private PlSqlOperand LowerSymbol(IReadOnlyList<PlSqlSymbol> symbols, TokenRange range, Stack<PlSqlExpression> suffixes, PlSqlScope scope) {
        var full = range;
        switch (symbols) {
            case [PlSqlVariableSymbol variable]:
                var type = TypeOf(variable);
                var nullability = variable.Nullability ?? (type is OracleType { NotNull: true } ? ValueNullability.NotNull : ValueNullability.Unknown);
                return Add(new(new Variable(variable.Name), type, scope, range) {
                    IsTarget = !variable.IsConstant, IsNeverNull = variable.IsNeverNull, IsExplainedElsewhere = type is PlSqlUnresolved,
                    Nullability = nullability, NullabilityOrigin = variable.Nullability is null ? ValueNullabilityOrigin.Value : variable.NullabilityOrigin,
                    Symbol = variable,
                });
            case [PlSqlRoutineSymbol, ..] when symbols.All(static symbol => symbol is PlSqlRoutineSymbol):
                var actuals = TakeActuals(suffixes, scope, ref full);
                return LowerCall([.. symbols.Cast<PlSqlRoutineSymbol>()], actuals, scope, range, full);
            case [PlSqlTypeSymbol symbol] when suffixes.TryPeek(out var next) && next is PlSqlCallOrIndex:
                var values = TakeActuals(suffixes, scope, ref full);
                return LowerConstructor(TypeOf(symbol), values, scope, range, full);
            case [PlSqlCursorSymbol cursor] when suffixes.TryPeek(out var next) && next is PlSqlAttributeAccess attribute:
                suffixes.Pop();
                return LowerAttribute(Add(new(new Variable(cursor.Name), PlSqlCursorType.SysRefCursor, scope, range)), attribute.Name, scope, attribute.Range);
            case [PlSqlUnreadSymbol]:
                return LowerUnknown(suffixes, scope, range, isExplainedElsewhere: true);
            case [PlSqlTypeSymbol or PlSqlCursorSymbol or PlSqlExceptionSymbol]:
                Report(scope, range, PlSqlReason.NoConversion("name that is not a value"));
                return LowerUnknown(suffixes, scope, range);
            default:
                // Two declarations of one name in one scope, which Oracle refuses where it is used.
                Report(scope, range, PlSqlReason.Unresolved("name declared twice"));
                return LowerUnknown(suffixes, scope, range);
        }
    }

    // Built-ins.

    /// <summary>A name the language predefines, or null.</summary>
    private PlSqlOperand? LowerPredefined(List<PlSqlName> parts, Stack<PlSqlExpression> suffixes, PlSqlScope scope) {
        var known = WithoutStandard(parts);
        var skipped = parts.Count - known.Count;
        if (known[0].Folded == "DBMS_SQL" && known.Count > 1) {
            Take(suffixes, skipped + 1);
            var range = RangeOf(parts, skipped + 2);
            if (known[1].Folded is "NATIVE" or "V6" or "V7")
                return Add(new(new Variable(known[1].Folded), RowCount, scope, range) { IsNeverNull = true });
            Report(scope, range, PlSqlReason.DynamicSql);
            return LowerUnknown(suffixes, scope, range);
        }
        var used = known[0].Folded == "DBMS_OUTPUT" && known.Count > 1 ? 2 : 1;
        var name = string.Join('.', known.Take(used).Select(static part => part.Folded));
        if (OracleRoutineRules.ContextOf(name) is not { } context)
            return null;
        Take(suffixes, skipped + used - 1);
        var nameRange = RangeOf(parts, skipped + used);
        if (context == (_sql is null ? OracleRoutineContext.Sql : OracleRoutineContext.PlSql)) {
            Report(scope, nameRange, PlSqlReason.Unresolved(_sql is null ? "SQL function outside SQL" : "PL/SQL function in SQL"));
            return LowerUnknown(suffixes, scope, nameRange);
        }
        var full = nameRange;
        if (suffixes.TryPeek(out var next) && next is PlSqlCallOrIndex) {
            var actuals = TakeActuals(suffixes, scope, ref full);
            if (actuals.Any(static actual => actual.Name is not null)) {
                // The names of a built-in's parameters are not in its rule.
                Report(scope, nameRange, PlSqlReason.OverloadUndecided);
                return Unresolved(scope, full, new Invoke(new Variable(name), NodesOf(actuals)), ValuesOf(actuals));
            }
            return CallPredefined(name, ValuesOf(actuals), scope, full, ConversionSites.Argument);
        }
        return OracleRoutineRules.FindNiladic(name) is null && OracleRoutineRules.Find(name, []) is null ? null
            : CallPredefined(name, [], scope, full, ConversionSites.Argument);
    }

    private PlSqlOperand CallPredefined(string name, PlSqlOperand[] arguments, PlSqlScope scope, TokenRange range, string site) {
        foreach (var argument in arguments) {
            // Only a number converts to a text beside ||, and Oracle's literals are NUMBERs there.
            if (argument.Literal is PlSqlNumber && name is OracleRoutineRules.Concatenation && !argument.IsShared)
                argument.Type = Number;
            OperandType(argument);
        }
        var node = Predefined(name, [.. arguments.Select(static argument => argument.Node)]);
        var ruling = OracleRoutineRules.Find(name, [.. arguments.Select(ArgumentOf)]) ?? throw new InvalidOperationException($"No rule for '{name}'.");
        if (Stated(ruling, scope, range, name) is not OracleRoutine routine)
            return Unresolved(scope, range, node, arguments);
        _members.Add((node, routine));
        for (var i = 0; i < arguments.Length; i++)
            Convert(arguments[i], routine.Signature[i].ParameterTypeDefinition, name is "LIKE" ? OperandSite(arguments[i]) : site, arguments[i].Node);
        var isNullHandled = name is "NVL" or "COALESCE" or "DECODE";
        return Add(new(node, SessionSpelling(routine.MemberTypeDefinition), scope, range) {
            IsNeverNull = OracleRoutineRules.IsNeverNull(name, [.. arguments.Select((argument, i) => OracleRoutineRules.KeepsEmptyLob(name, i) ? argument.IsNeverNull : HoldsText(argument))]), Depth = DepthOver(arguments),
            Nullability = isNullHandled ? ValueNullability.Unknown : null,
            NullabilityOrigin = isNullHandled ? ValueNullabilityOrigin.NullHandled : ValueNullabilityOrigin.Value,
        });
    }

    // Fields, attributes and collections.

    private PlSqlOperand LowerMember(PlSqlOperand target, PlSqlMemberAccess access, Stack<PlSqlExpression> suffixes, PlSqlScope scope) {
        var node = new Member(target.Node, access.Name.Folded);
        PlSqlOperand[] parts = [target];
        switch (target.Type) {
            case PlSqlUnresolved:
                return LowerUnknown(suffixes, scope, access.Range, target.IsExplainedElsewhere, target);
            case PlSqlRecord record when record.Find(access.Name.Folded) is { } field:
                return Add(new(node, field.Type, scope, access.Range) {
                    IsTarget = target.IsTarget, IsExplainedElsewhere = field.Type is PlSqlUnresolved, Depth = DepthOver(target),
                });
            case PlSqlCollection collection:
                var range = access.Range;
                var actuals = TakeActuals(suffixes, scope, ref range);
                if (LowerCollectionMethod(target, collection, node, actuals, scope, range) is { } call)
                    return call;
                parts = [target, .. ValuesOf(actuals)];
                break;
        }
        Report(scope, access.Name.Range, PlSqlReason.Unresolved("field"));
        return LowerUnknown(suffixes, scope, access.Range, isExplainedElsewhere: false, parts);
    }

    private PlSqlOperand? LowerCollectionMethod(PlSqlOperand target, PlSqlCollection collection, Member member, ImmutableArray<PlSqlActual> actuals, PlSqlScope scope, TokenRange range) {
        (int Min, ITypeDefinition[] Parameters, ITypeDefinition Result)? signature = member.MemberName switch {
            "COUNT" or "LIMIT" => (0, [], Integer),
            "FIRST" or "LAST" => (0, [], OrNull(collection.Index)),
            "PRIOR" or "NEXT" => (1, [collection.Index], OrNull(collection.Index)),
            "EXISTS" => (1, [collection.Index], Boolean),
            "DELETE" => (0, [collection.Index, collection.Index], OracleDefinition.NoValue),
            "EXTEND" => (0, [Integer, Integer], OracleDefinition.NoValue),
            "TRIM" => (0, [Integer], OracleDefinition.NoValue),
            _ => null,
        };
        if (signature is not var (min, parameters, result))
            return null;
        var values = ValuesOf(actuals);
        var node = new Invoke(member, NodesOf(actuals));
        if (values.Length < min || values.Length > parameters.Length || actuals.Any(static actual => actual.Name is not null)) {
            Report(scope, range, PlSqlReason.OverloadUndecided);
            return Unresolved(scope, range, node, values);
        }
        _members.Add((node, new OracleRoutine(member.MemberName, collection,
            [.. values.Select((_, i) => new OracleParameter(i, "index", parameters[i]))], result)));
        for (var i = 0; i < values.Length; i++)
            Convert(values[i], parameters[i], ConversionSites.Argument, values[i].Node);
        return Add(new(node, result, scope, range) {
            IsNeverNull = member.MemberName is "COUNT" or "EXISTS", IsExplainedElsewhere = result is PlSqlUnresolved, Depth = DepthOver([target, .. values]),
        });
    }

    /// <summary>The first or next index is NULL when there is none, whatever the index type says.</summary>
    private static ITypeDefinition OrNull(ITypeDefinition type) => type is OracleType oracle ? oracle.OrNull : type;

    /// <summary><c>target(index)</c>, where the target is a value and so no routine.</summary>
    private PlSqlOperand LowerIndex(PlSqlOperand target, ImmutableArray<PlSqlActual> actuals, PlSqlScope scope, TokenRange range) {
        var values = ValuesOf(actuals);
        var node = new IndexAccess(target.Node, NodesOf(actuals));
        if (target.Type is PlSqlCollection collection && actuals is [{ Name: null, Value: var index }]) {
            _members.Add((node, collection.Item));
            Convert(index, collection.Index, ConversionSites.Argument, index.Node);
            return Add(new(node, collection.Element, scope, range) {
                IsTarget = target.IsTarget, IsExplainedElsewhere = collection.Element is PlSqlUnresolved, Depth = DepthOver(target, index),
            });
        }
        if (!target.IsUnresolved)
            Report(scope, range, PlSqlReason.NoConversion("index"));
        return Unresolved(scope, range, node, [target, .. values]);
    }

    private PlSqlOperand LowerAttribute(PlSqlOperand target, PlSqlName name, PlSqlScope scope, TokenRange range) {
        var type = AttributeType(name);
        if (type is null)
            Report(scope, name.Range, PlSqlReason.Unresolved("attribute"));
        else if (target.Type is not (PlSqlCursorType or PlSqlUnresolved))
            Report(scope, range, PlSqlReason.NoConversion("attribute of a value that is no cursor"));
        return Add(new(new Member(target.Node, $"%{name.Folded}"), (ITypeDefinition?)type ?? PlSqlUnresolved.Type, scope, range) { Depth = DepthOver(target) });
    }

    private static OracleType? AttributeType(PlSqlName name) => name.Folded switch {
        "FOUND" or "NOTFOUND" or "ISOPEN" => Boolean,
        "ROWCOUNT" => RowCount,
        _ => null,
    };

    /// <summary><c>SQL%name</c>: the attributes of the last SQL statement.</summary>
    private PlSqlOperand LowerSqlAttribute(PlSqlAttributeAccess attribute, PlSqlScope scope) {
        ITypeDefinition? type = attribute.Name.Folded switch {
            "BULK_ROWCOUNT" => BulkRowCount,
            "BULK_EXCEPTIONS" => BulkExceptions,
            _ => AttributeType(attribute.Name),
        };
        if (type is null)
            Report(scope, attribute.Name.Range, PlSqlReason.Unresolved("attribute"));
        return Add(new(new Member(new Variable("SQL"), $"%{attribute.Name.Folded}"), type ?? PlSqlUnresolved.Type, scope, attribute.Range));
    }

    /// <summary>A value of a collection or record type from its elements.</summary>
    private PlSqlOperand LowerConstructor(ITypeDefinition type, ImmutableArray<PlSqlActual> actuals, PlSqlScope scope, TokenRange name, TokenRange range) {
        var values = ValuesOf(actuals);
        var node = new Invoke(new Variable(type.Name), NodesOf(actuals));
        var targets = new ITypeDefinition[values.Length];
        switch (type) {
            case PlSqlCollection collection when actuals.All(static actual => actual.Name is null) && (values.Length == 0 || !collection.IsAssociative):
                Array.Fill(targets, collection.Element);
                break;
            // 19c gives a field its default when the record is declared, and does not say that a constructor may leave it out.
            case PlSqlRecord record when Fill([.. record.Fields.Select(static field => field.Name)], actuals) is { } filled && !filled.Contains(-1):
                for (var i = 0; i < filled.Length; i++)
                    targets[filled[i]] = record.Fields[i].Type;
                break;
            case PlSqlUnresolved:
                return Add(new(node, type, scope, range) { IsExplainedElsewhere = true, Depth = DepthOver(values) });
            case PlSqlCollection or PlSqlRecord:
                // Also t(key => value), whose key is an expression that the reader took for a name.
                Report(scope, name, PlSqlReason.OverloadUndecided);
                return Unresolved(scope, range, node, values);
            default:
                Report(scope, name, PlSqlReason.NoConversion("constructor"));
                return Unresolved(scope, range, node, values);
        }
        _members.Add((node, new OracleRoutine(type.Name, type, [.. targets.Select(static (target, i) => new OracleParameter(i, "element", target))], type)));
        for (var i = 0; i < values.Length; i++)
            Convert(values[i], targets[i], ConversionSites.Argument, values[i].Node);
        return Add(new(node, type, scope, range) { Depth = DepthOver(values) });
    }

    // The source's own routines.

    /// <summary>How far an argument is from a parameter.</summary>
    private enum Match { None, Converted, Family }

    /// <summary>A routine whose parameters the arguments fill: for each parameter its argument, or -1 for one that is left
    /// to its default.</summary>
    private sealed record Candidate(PlSqlRoutineSymbol Routine, int[] Arguments);

    private PlSqlOperand LowerCall(
        IReadOnlyList<PlSqlRoutineSymbol> overloads, ImmutableArray<PlSqlActual> actuals, PlSqlScope scope, TokenRange name, TokenRange range) {
        var values = ValuesOf(actuals);
        var distinct = new List<PlSqlRoutineSymbol>();
        foreach (var overload in overloads) {
            if (!distinct.Exists(other => HasSameSignature(other, overload)))
                distinct.Add(overload);
        }
        if (distinct.Exists(static routine => !routine.Subprogram.Header.IsRead))
            return Unknown(isExplainedElsewhere: true);

        var fitting = Fitting(distinct, actuals, values);
        if (fitting is [var only]) {
            // An overload that the missing specification may not declare here must not change what the others decide.
            var visible = distinct.FindAll(routine => !routine.Scope.IsAssumed(routine, scope, name.Start));
            if (visible.Count == distinct.Count || Fitting(visible, actuals, values) is not [var other] || ReferenceEquals(other.Routine, only.Routine)
                || MatchOf(other, values) is Match.None)
                return LowerCall(only, values, scope, range);
        }
        // What an unresolved argument is could decide it, and that is in the ledger already.
        if (fitting.Count > 1 && Array.Exists(values, static value => value.IsUnresolved))
            return Unknown(isExplainedElsewhere: IsExplainedBy(values));
        Report(scope, name, PlSqlReason.OverloadUndecided);
        return Unknown(isExplainedElsewhere: false);

        PlSqlOperand Unknown(bool isExplainedElsewhere) => Add(new(new Invoke(new Variable(overloads[0].Name), NodesOf(actuals)), PlSqlUnresolved.Type, scope, range) {
            IsExplainedElsewhere = isExplainedElsewhere, Depth = DepthOver(values),
        });
    }

    /// <summary>The overloads the arguments fit: one when they decide it.</summary>
    private List<Candidate> Fitting(List<PlSqlRoutineSymbol> overloads, ImmutableArray<PlSqlActual> actuals, PlSqlOperand[] values) {
        List<Candidate> fitting = [.. overloads.Select(routine => Fill(routine, actuals)).OfType<Candidate>()];
        return fitting.Count > 1 && Choose(fitting, values) is { } chosen ? [chosen] : fitting;
    }

    private static Candidate? Fill(PlSqlRoutineSymbol routine, ImmutableArray<PlSqlActual> actuals) =>
        Fill([.. routine.Formals.Select(static formal => formal.Variable.Name)], actuals) is { } filled
            && !filled.Index().Any(at => at.Item < 0 && routine.Formals[at.Index].Variable.Initializer is null) ? new(routine, filled) : null;

    /// <summary>For each name the argument that is its value, or -1. Null when they do not fit: a positional one after a named
    /// one, one too many, an unknown name, or two values for one name.</summary>
    private static int[]? Fill(string?[] names, ImmutableArray<PlSqlActual> actuals) {
        var filled = new int[names.Length];
        Array.Fill(filled, -1);
        var isNamed = false;
        for (var i = 0; i < actuals.Length; i++) {
            var at = i;
            if (actuals[i].Name is { } name) {
                isNamed = true;
                at = Array.IndexOf(names, name.Folded);
            }
            else if (isNamed)
                return null;
            if (at < 0 || at >= filled.Length || filled[at] >= 0)
                return null;
            filled[at] = i;
        }
        return filled;
    }

    /// <summary>
    /// The overload Oracle runs: one whose parameters are all of their arguments' families before one that needs a
    /// conversion between families, and among numeric ones the nearest. Null when that does not leave one.
    /// </summary>
    private Candidate? Choose(List<Candidate> candidates, PlSqlOperand[] values) {
        var matches = candidates.ConvertAll(candidate => (Candidate: candidate, Match: MatchOf(candidate, values)));
        var best = matches.Max(static match => match.Match);
        if (best is Match.None)
            return null;
        var nearest = matches.Where(match => match.Match == best).Select(static match => match.Candidate).ToList();
        if (nearest is [var only])
            return Array.Exists(values, static value => value.IsUnresolved) && matches.Exists(match => match.Match is not Match.None && match.Candidate != only) ? null : only;
        if (best is not Match.Family || Array.Exists(values, static value => value.IsUnresolved))
            return null;
        return nearest.Find(candidate => nearest.TrueForAll(other => ReferenceEquals(other, candidate) || IsNearer(candidate, other, values)));
    }

    /// <summary>The furthest of its arguments.</summary>
    private Match MatchOf(Candidate candidate, PlSqlOperand[] values) => candidate.Routine.Formals
        .Select((formal, i) => candidate.Arguments[i] is var at and >= 0 ? MatchOf(values[at], formal) : Match.Family).DefaultIfEmpty(Match.Family).Min();

    private Match MatchOf(PlSqlOperand actual, PlSqlFormal formal) {
        if (actual.IsNull || actual.IsUnresolved || TypeOf(formal.Variable) is PlSqlUnresolved)
            return Match.Family;
        if (formal.Mode is not PlSqlParameterMode.In && !actual.IsTarget)
            return Match.None;
        var target = TypeOf(formal.Variable);
        if (actual.Type is not OracleType from || target is not OracleType to)
            return ReferenceEquals(actual.Type, target) || (actual.Type is PlSqlCursorType && target is PlSqlCursorType) ? Match.Family : Match.None;
        if (IsOneFamily(from, to))
            return Match.Family;
        var types = OracleTypeSystem.Shared;
        var goesIn = formal.Mode is PlSqlParameterMode.Out || types.IsAssignableWithoutConversion(to, from) || types.Conversion(from, to) is not null;
        var goesOut = formal.Mode is PlSqlParameterMode.In || types.IsAssignableWithoutConversion(from, to) || types.Conversion(to, from) is not null;
        return goesIn && goesOut ? Match.Converted : Match.None;
    }

    private static bool IsOneFamily(OracleType left, OracleType right) => (left, right) switch {
        (OracleCharacterType first, OracleCharacterType second) => first.IsNational == second.IsNational,
        (OracleTimestampType first, OracleTimestampType second) => first.TimeZone == second.TimeZone,
        _ when OracleNumerics.Is(left) => OracleNumerics.Is(right),
        (OracleSimpleType first, OracleSimpleType second) => first.Kind == second.Kind,
        _ => left.GetType() == right.GetType(),
    };

    /// <summary>Whether no argument is further from its parameter in the first, and one is nearer. "PL/SQL looks for matching
    /// numeric parameters in this order: PLS_INTEGER, NUMBER, BINARY_FLOAT, BINARY_DOUBLE"; a type below the argument's comes last.</summary>
    private bool IsNearer(Candidate candidate, Candidate other, PlSqlOperand[] values) {
        var isNearer = false;
        for (var i = 0; i < values.Length; i++) {
            var (first, second) = (Distance(candidate, i), Distance(other, i));
            if (first > second)
                return false;
            isNearer |= first < second;
        }
        return isNearer;

        int Distance(Candidate of, int argument) {
            var formal = of.Routine.Formals[Array.IndexOf(of.Arguments, argument)];
            if (values[argument].Type is not OracleType from || TypeOf(formal.Variable) is not OracleType to
                || OracleNumerics.RankOf(from) is not { } source || OracleNumerics.RankOf(to) is not { } target)
                return 0;
            return target >= source ? target - source : OracleNumerics.BinaryDouble + source - target;
        }
    }

    /// <summary>The same routine declared twice: in a specification or forward, and with its body.</summary>
    private bool HasSameSignature(PlSqlRoutineSymbol left, PlSqlRoutineSymbol right) {
        var (first, second) = (left.Subprogram.Header, right.Subprogram.Header);
        return first.IsRead && second.IsRead && first.IsFunction == second.IsFunction && left.Formals.Count == right.Formals.Count
            && left.Formals.Zip(right.Formals).All(pair => pair.First.Mode == pair.Second.Mode && pair.First.Variable.Name == pair.Second.Variable.Name
                && (PlSqlSourceSet.HasSameTokens(left.Scope.Document, pair.First.Variable.TypeReference!.Range, right.Scope.Document, pair.Second.Variable.TypeReference!.Range)
                    || OracleTypeSystem.Shared.IsSame(TypeOf(pair.First.Variable), TypeOf(pair.Second.Variable))));
    }

    private PlSqlOperand LowerCall(Candidate call, PlSqlOperand[] values, PlSqlScope scope, TokenRange range) =>
        LowerCall(call.Routine.Name, call.Routine.Formals, call.Arguments, values,
            ReturnTypeOf(call.Routine) ?? OracleDefinition.NoValue, scope, range, CallableOf(call.Routine.Subprogram));

    private FailureCallable? CallableOf(PlSqlSubprogram subprogram) {
        if (_callableOfSubprogram.TryGetValue(subprogram, out var cached))
            return cached;
        var member = _set.Members.FirstOrDefault(candidate =>
            ReferenceEquals(candidate.Specification?.Subprogram, subprogram)
            || ReferenceEquals(candidate.Body?.Subprogram, subprogram));
        FailureCallable? callable = null;
        if (member is not null) {
            var document = member.Specification?.Document ?? member.Body?.Document;
            if (document is not null) {
                var parameters = member.Header.Parameters
                    .Select(parameter => ParameterSpelling(document, parameter.Type))
                    .ToArray();
                var qualified = member.Package is null ? member.Name : $"{member.Package}.{member.Name}";
                callable = new FailureCallable("plsql", qualified, parameters);
            }
            _callableOfSubprogram[subprogram] = callable;
            if (member.Specification is { } specification)
                _callableOfSubprogram[specification.Subprogram] = callable;
            if (member.Body is { } body)
                _callableOfSubprogram[body.Subprogram] = callable;
        }
        _callableOfSubprogram[subprogram] = callable;
        return callable;
    }

    private static string ParameterSpelling(PlSqlDocument document, PlSqlTypeReference type) {
        var text = new StringBuilder();
        for (var i = type.Range.Start; i < type.Range.End; i++) {
            var token = document.Tokens[i];
            if (text.Length > 0)
                text.Append(' ');
            if (token.IsName)
                text.Append(token.Folded());
            else
                text.Append(token.Text.ToString().ToUpperInvariant());
        }
        return text.ToString();
    }

    /// <param name="name">What is called: a routine, or a cursor that is opened.</param>
    /// <param name="formals">Its parameters.</param>
    /// <param name="filled">For each its argument, or -1 for its default.</param>
    /// <param name="values">The arguments.</param>
    /// <param name="result">What it returns.</param>
    /// <param name="scope">The scope of the call.</param>
    /// <param name="range">The call.</param>
    private PlSqlOperand LowerCall(
        string name, IReadOnlyList<PlSqlFormal> formals, int[] filled, PlSqlOperand[] values, ITypeDefinition result,
        PlSqlScope scope, TokenRange range, FailureCallable? callable = null) {
        var arguments = new Node[filled.Length];
        var parameters = new OracleParameter[arguments.Length];
        for (var i = 0; i < arguments.Length; i++) {
            var (mode, variable) = formals[i];
            var type = TypeOf(variable);
            parameters[i] = new(i, variable.Name, type);
            var actual = filled[i] < 0 ? null : values[filled[i]];
            // A default is a value of the parameter's own type, and so is what an OUT parameter starts as.
            if (actual is null || mode is PlSqlParameterMode.Out)
                arguments[i] = ValueOf(type);
            else {
                arguments[i] = actual.Node;
                Convert(actual, type, ConversionSites.Argument, actual.Node);
            }
            if (actual is null || mode is PlSqlParameterMode.In)
                continue;
            if (!actual.IsTarget && !actual.IsUnresolved) {
                Defer(scope, actual.Range, PlSqlReason.NoConversion("OUT argument that is not a variable"));
                if (mode is PlSqlParameterMode.Out)
                    _following.Add(actual.Node);
            }
            else
                _following.AddRange(Assign(actual, Add(new(ValueOf(type), type, scope, actual.Range) { IsExplainedElsewhere = type is PlSqlUnresolved }), PlSqlSites.OutArgument));
        }
        var node = new Invoke(new Variable(name), arguments);
        _members.Add((node, new OracleRoutine(name, OracleDefinition.Source, parameters, result, callable)));
        if (callable is not null)
            _failureSites[node.Id] = new("call", scope.Document.SpanOf(range), scope.Member);
        return Add(new(node, result, scope, range) { IsExplainedElsewhere = result is PlSqlUnresolved, Depth = DepthOver(values) });
    }

    private Node ValueOf(ITypeDefinition type) {
        var node = new Default(TypeNode(type));
        if (type is not PlSqlUnresolved)
            _types.Add((node, type));
        return node;
    }
}
