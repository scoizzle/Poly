using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Storage;
using Poly.Interpretation;
using Poly.Introspection;

namespace Poly.Extensions.Product;

// DbContextGenerator (Keys) — the IStoragePort host half: pending-key set and
// Exists/TryReserve/Record/Release. Every key is KeyCodec.Canonical, so the host and the
// simulator cannot drift on the encoding.
public sealed partial class DbContextGenerator {
    // ── Plan ───────────────────────────────────────────────────

    private sealed record KeyColumnPlan(string Name, string ClrTypeName, bool IsEnum);

    private sealed record KeyEntityPlan(
        string Name,
        string QualifiedName,
        string SetName,
        IReadOnlyList<KeyColumnPlan> UniqueColumns);

    private sealed record KeyPlan(IReadOnlyList<KeyEntityPlan> Entities);

    private KeyPlan PlanKeys() =>
        new(_storageModel.Entities
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .Select(store => new KeyEntityPlan(
                store.Name,
                $"{_domain.Name}.{store.Name}",
                Pluralizer.Pluralize(store.Name),
                store.Columns
                    .Where(c => c.IsUnique)
                    .OrderBy(c => c.Name, StringComparer.Ordinal)
                    .Select(c => new KeyColumnPlan(c.Name, c.ClrTypeName, c.IsEnum))
                    .ToList()))
            .ToList());

    // ── Emit ───────────────────────────────────────────────────

    /// <summary>
    /// The context is the host half of <see cref="IStoragePort"/>: <c>Exists</c>
    /// queries the mapped <c>DbSet</c>; <c>TryReserve</c> checks existence and adds the pending
    /// key a nested create must see before the host saves; <c>Record</c> records a committed
    /// action reservation; <c>Release</c> drops a pending key this invocation replaced. The
    /// persisted unique index is the authority, so a saved row is left for the host to reject at commit.
    /// Unknown entities and properties fail closed with <see cref="ArgumentException"/>.
    /// </summary>
    private static FieldDefinitionNode ReservedKeysField() {
        var setType = Cs.NamedType("HashSet", typeArguments: [Cs.ClrType(typeof(string))]);
        return Cs.Field("_reservedKeys", setType, Cs.New(setType), isReadOnly: true, access: AccessModifier.Private);
    }

    private static Expr UnknownPropertyMessage(Expr property, KeyEntityPlan store) =>
        Cs.Add(
            Cs.Add(Cs.Str("Unknown unique property '"), property),
            Cs.Str($"' on entity '{store.Name}'."));

    private static Expr UnknownEntityMessage(Expr entity) =>
        Cs.Add(Cs.Add(Cs.Str("Unknown entity '"), entity), Cs.Str("'."));

    private static Expr ArgumentExceptionCall(Expr message, string paramName) =>
        Cs.New(Cs.NamedType("ArgumentException"), message, Cs.Str(paramName));

    private MethodDefinitionNode ValidateKeyMethod(KeyPlan plan) {
        var entity = Cs.Param("entity", Cs.String);
        var property = Cs.Param("property", Cs.String);
        var nodes = new List<Stmt> {
            Cs.If(
                Cs.Equal(entity, Cs.Null),
                Cs.Block(Cs.ThrowNew(Cs.NamedType("ArgumentNullException"), Cs.Str("entity")))),
            Cs.If(
                Cs.Equal(property, Cs.Null),
                Cs.Block(Cs.ThrowNew(Cs.NamedType("ArgumentNullException"), Cs.Str("property")))),
        };
        foreach (var store in plan.Entities) {
            var body = new List<Stmt>();
            foreach (var column in store.UniqueColumns) {
                body.Add(Cs.If(
                    Cs.Equal(property, Cs.Str(column.Name)),
                    Cs.Block(Cs.Return())));
            }
            body.Add(Cs.Throw(ArgumentExceptionCall(UnknownPropertyMessage(property, store), "property")));
            nodes.Add(Cs.If(
                Cs.Equal(entity, Cs.Str(store.QualifiedName)),
                Cs.Block(body)));
        }
        nodes.Add(Cs.Throw(ArgumentExceptionCall(UnknownEntityMessage(entity), "entity")));
        return Cs.Method("ValidateKey", Cs.Void)
            .With(entity, property)
            .Body(Cs.Block(nodes))
            .Private();
    }

    private MethodDefinitionNode ExistsMethod(KeyPlan plan) {
        var entity = Cs.Param("entity", Cs.String);
        var property = Cs.Param("property", Cs.String);
        var value = Cs.Param("value", Cs.String);
        var nodes = new List<Stmt> {
            Cs.If(
                Cs.This.Member("_reservedKeys").Call("Contains", PendingKey(entity, property, value)),
                Cs.Block(Cs.Return(Cs.True))),
            Cs.Eval(Cs.This.Call("ValidateKey", entity, property)),
        };

        foreach (var store in plan.Entities) {
            var body = new List<Stmt>();
            foreach (var column in store.UniqueColumns) {
                var entry = Cs.Local("entry");
                var pending = Cs.Local("pending");
                Expr Match(Expr member) => string.Equals(column.ClrTypeName, "string", StringComparison.Ordinal) && !column.IsEnum
                    ? Cs.Equal(member, value)
                    : Cs.Equal(member, ParsedKey(column, value));
                var pendingCheck = Cs.ForEach(
                    entry,
                    Cs.This.Member("ChangeTracker").Call("Entries"),
                    Cs.Block(Cs.If(
                        Cs.And(
                            Cs.Equal(
                                entry.Member("State"),
                                Cs.Static(Cs.Type("EntityState")).Member("Added")),
                            Cs.TypeIs(entry.Member("Entity"), Cs.NamedType(store.Name), pending.Name)),
                        Cs.Block(Cs.If(
                            Match(pending.Member(column.Name)),
                            Cs.Block(Cs.Return(Cs.True)))))));
                var row = Cs.Param("e", null);
                var any = Cs.This.Member(store.SetName).Call(
                    "Any",
                    Cs.Lambda(row, Match(row.Member(column.Name))));
                body.Add(Cs.If(
                    Cs.Equal(property, Cs.Str(column.Name)),
                    Cs.Block(
                        pendingCheck,
                        Cs.Return(any))));
            }
            body.Add(Cs.Throw(ArgumentExceptionCall(UnknownPropertyMessage(property, store), "property")));
            nodes.Add(Cs.If(
                Cs.Equal(entity, Cs.Str(store.QualifiedName)),
                Cs.Block(body)));
        }

        nodes.Add(Cs.Throw(ArgumentExceptionCall(UnknownEntityMessage(entity), "entity")));
        return Cs.Method("Exists", Cs.Bool)
            .With(entity, property, value)
            .Body(Cs.Block(nodes));
    }

    /// <summary>
    /// Parses the port's canonical invariant text back to the column's CLR type for the typed EF comparison.
    /// The module side encodes the same types with the matching invariant format (#1337).
    /// </summary>
    private static Expr ParsedKey(KeyColumnPlan column, Param value) {
        if (column.IsEnum) {
            var enumType = Cs.NamedType(column.ClrTypeName);
            return Cs.Cast(
                Cs.Static(Cs.Type("System.Enum")).Call("Parse", Cs.TypeOf(enumType), value),
                enumType);
        }
        var invariant = Cs.Static(Cs.Type("System.Globalization.CultureInfo")).Member("InvariantCulture");
        Expr Convert(string method) =>
            Cs.Static(Cs.Type("System.Convert")).Call(method, value, invariant);
        return column.ClrTypeName switch {
            "int" => Convert("ToInt32"),
            "long" => Convert("ToInt64"),
            "short" => Convert("ToInt16"),
            "byte" => Convert("ToByte"),
            "decimal" => Convert("ToDecimal"),
            "double" => Convert("ToDouble"),
            "float" => Convert("ToSingle"),
            "bool" => Convert("ToBoolean"),
            "Guid" => Cs.Static(Cs.Type("System.Guid")).Call("Parse", value),
            "DateTime" => Cs.Static(Cs.Type("System.DateTime")).Call("Parse",
                value, invariant,
                Cs.Static(Cs.Type("System.Globalization.DateTimeStyles")).Member("RoundtripKind")),
            "DateOnly" => Cs.Static(Cs.Type("System.DateOnly")).Call("Parse", value, invariant),
            "TimeOnly" => Cs.Static(Cs.Type("System.TimeOnly")).Call("Parse", value, invariant),
            "TimeSpan" => Cs.Static(Cs.Type("System.TimeSpan")).Call("Parse", value, invariant),
            "byte[]" => Cs.Static(Cs.Type("System.Convert")).Call("FromBase64String", value),
            _ => value.Member("ToString").Invoke(),
        };
    }

    private MethodDefinitionNode TryReserveMethod() {
        var entity = Cs.Param("entity", Cs.String);
        var property = Cs.Param("property", Cs.String);
        var value = Cs.Param("value", Cs.String);
        return Cs.Method("TryReserve", Cs.Bool)
            .With(entity, property, value)
            .Body(Cs.Block(
                Cs.Eval(Cs.This.Call("ValidateKey", entity, property)),
                Cs.If(
                    Cs.This.Call("Exists", entity, property, value),
                    Cs.Block(Cs.Return(Cs.False))),
                Cs.Return(Cs.This.Member("_reservedKeys").Call("Add", PendingKey(entity, property, value)))));
    }

    private MethodDefinitionNode RecordMethod() {
        var entity = Cs.Param("entity", Cs.String);
        var property = Cs.Param("property", Cs.String);
        var value = Cs.Param("value", Cs.String);
        return Cs.Method("Record", Cs.Void)
            .With(entity, property, value)
            .Body(Cs.Block(
                Cs.Eval(Cs.This.Call("ValidateKey", entity, property)),
                Cs.Eval(Cs.This.Member("_reservedKeys").Call("Remove", PendingKey(entity, property, value)))));
    }

    private MethodDefinitionNode ReleaseMethod() {
        var entity = Cs.Param("entity", Cs.String);
        var property = Cs.Param("property", Cs.String);
        var value = Cs.Param("value", Cs.String);
        return Cs.Method("Release", Cs.Void)
            .With(entity, property, value)
            .Body(Cs.Block(
                Cs.Eval(Cs.This.Call("ValidateKey", entity, property)),
                Cs.Eval(Cs.This.Member("_reservedKeys").Call("Remove", PendingKey(entity, property, value)))));
    }

    private MethodDefinitionNode ClearReservationsMethod() =>
        Cs.Method("ClearReservations", Cs.Void)
            .Body(Cs.Block(Cs.Eval(Cs.This.Member("_reservedKeys").Call("Clear"))))
            .Private();

    // One encoding for the host and the simulator: the length-prefixed KeyCodec key.
    private static Expr PendingKey(Expr entity, Expr property, Expr value) =>
        Cs.Call(Cs.Static(Cs.NamedType("KeyCodec", "Poly.Runtime")), "Canonical", entity, property, value);
}
