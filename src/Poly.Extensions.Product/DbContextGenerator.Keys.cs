using Poly.AbstractSyntax;
using Poly.Extensions.Storage;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Introspection;


using Poly.Interpretation;
namespace Poly.Extensions.Product;

// DbContextGenerator (Keys) — the IStoragePort host half: pending-key set and
// Exists/TryReserve/Record/Release. Every key is KeyCodec.Canonical, so the host and the
// simulator cannot drift on the encoding.
public sealed partial class DbContextGenerator {
    /// <summary>
    /// The context is the host half of <see cref="IStoragePort"/>: <c>Exists</c>
    /// queries the mapped <c>DbSet</c>; <c>TryReserve</c> atomically adds the pending
    /// key a nested create must see before the host saves; <c>Record</c> is the shim
    /// that does the same add; <c>Release</c> drops a pending key this invocation
    /// replaced. The persisted unique index is the authority, so a saved row is left
    /// for the host to reject at commit.
    /// </summary>
    private static FieldDefinitionNode PendingKeysField() =>
        new("_pendingKeys",
            new NamedTypeReference("HashSet", TypeArguments: [TypeReference.To(typeof(string))]),
            DefaultValue: new New(new NamedTypeReference("HashSet", TypeArguments: [TypeReference.To(typeof(string))])),
            IsReadOnly: true,
            AccessModifier: AccessModifier.Private);

    private MethodDefinitionNode ExistsMethod() {
        var entityParam = new Parameter("entity", TypeReference.To(typeof(string)));
        var propertyParam = new Parameter("property", TypeReference.To(typeof(string)));
        var valueParam = new Parameter("value", TypeReference.To(typeof(string)));
        var nodes = new List<Node> {
            new IfStatement(
                new Invoke(
                    new Member(new Member(new ThisReference(), "_pendingKeys"), "Contains"),
                    PendingKey(entityParam, propertyParam, valueParam)),
                new Block([new Return(new Constant(true))]))
        };

        foreach (var store in _storageModel.Entities.OrderBy(e => e.Name, StringComparer.Ordinal)) {
            var unique = store.Columns
                .Where(c => c.IsUnique)
                .OrderBy(c => c.Name, StringComparer.Ordinal)
                .ToList();
            if (unique.Count == 0)
                continue;
            var body = new List<Node>();
            foreach (var column in unique) {
                var row = new Parameter("e");
                var member = new Member(row, column.Name);
                Node match = string.Equals(column.ClrTypeName, "string", StringComparison.Ordinal) && !column.IsEnum
                    ? new Equal(member, valueParam)
                    : new Equal(member, ParsedKey(column, valueParam));
                var any = new Invoke(
                    new Member(new Member(new ThisReference(), Pluralizer.Pluralize(store.Name)), "Any"),
                    new Lambda([row], match));
                body.Add(new IfStatement(
                    new Equal(propertyParam, new Constant(column.Name)),
                    new Block([new Return(any)])));
            }
            body.Add(new Return(new Constant(false)));
            nodes.Add(new IfStatement(
                new Equal(entityParam, new Constant(store.Name)),
                new Block(body)));
        }

        nodes.Add(new Return(new Constant(false)));
        return new MethodDefinitionNode(
            "Exists",
            TypeReference.To(typeof(bool)),
            Parameters: [entityParam, propertyParam, valueParam],
            Body: new Block(nodes));
    }

    /// <summary>
    /// Parses the port's canonical invariant text back to the column's CLR type for the typed EF comparison.
    /// The module side encodes the same types with the matching invariant format (#1337).
    /// </summary>
    private static Node ParsedKey(StorageColumn column, Parameter valueParam) {
        if (column.IsEnum) {
            var enumType = new NamedTypeReference(column.ClrTypeName);
            return new TypeCast(
                new Invoke(new Member(new TypeReference("System.Enum"), "Parse"),
                    new TypeOf(enumType), valueParam),
                enumType);
        }
        var invariant = new Member(new TypeReference("System.Globalization.CultureInfo"), "InvariantCulture");
        Node Convert(string method) => new Invoke(
            new Member(new TypeReference("System.Convert"), method), valueParam, invariant);
        return column.ClrTypeName switch {
            "int" => Convert("ToInt32"),
            "long" => Convert("ToInt64"),
            "short" => Convert("ToInt16"),
            "byte" => Convert("ToByte"),
            "decimal" => Convert("ToDecimal"),
            "double" => Convert("ToDouble"),
            "float" => Convert("ToSingle"),
            "bool" => Convert("ToBoolean"),
            "Guid" => new Invoke(new Member(new TypeReference("System.Guid"), "Parse"), valueParam),
            "DateTime" => new Invoke(new Member(new TypeReference("System.DateTime"), "Parse"),
                valueParam, invariant,
                new Member(new TypeReference("System.Globalization.DateTimeStyles"), "RoundtripKind")),
            "DateOnly" => new Invoke(new Member(new TypeReference("System.DateOnly"), "Parse"),
                valueParam, invariant),
            "TimeOnly" => new Invoke(new Member(new TypeReference("System.TimeOnly"), "Parse"),
                valueParam, invariant),
            "TimeSpan" => new Invoke(new Member(new TypeReference("System.TimeSpan"), "Parse"),
                valueParam, invariant),
            "byte[]" => new Invoke(
                new Member(new TypeReference("System.Convert"), "FromBase64String"), valueParam),
            _ => new Invoke(new Member(valueParam, "ToString")),
        };
    }

    private static MethodDefinitionNode TryReserveMethod() {
        var entityParam = new Parameter("entity", TypeReference.To(typeof(string)));
        var propertyParam = new Parameter("property", TypeReference.To(typeof(string)));
        var valueParam = new Parameter("value", TypeReference.To(typeof(string)));
        return new MethodDefinitionNode(
            "TryReserve",
            TypeReference.To(typeof(bool)),
            Parameters: [entityParam, propertyParam, valueParam],
            Body: new Block([
                new Return(new Invoke(
                    new Member(new Member(new ThisReference(), "_pendingKeys"), "Add"),
                    PendingKey(entityParam, propertyParam, valueParam)))
            ]));
    }

    private static MethodDefinitionNode RecordMethod() {
        var entityParam = new Parameter("entity", TypeReference.To(typeof(string)));
        var propertyParam = new Parameter("property", TypeReference.To(typeof(string)));
        var valueParam = new Parameter("value", TypeReference.To(typeof(string)));
        return new MethodDefinitionNode(
            "Record",
            new TypeReference("void"),
            Parameters: [entityParam, propertyParam, valueParam],
            Body: new Block([
                new Invoke(
                    new Member(new Member(new ThisReference(), "_pendingKeys"), "Add"),
                    PendingKey(entityParam, propertyParam, valueParam))
            ]));
    }

    private static MethodDefinitionNode ReleaseMethod() {
        var entityParam = new Parameter("entity", TypeReference.To(typeof(string)));
        var propertyParam = new Parameter("property", TypeReference.To(typeof(string)));
        var valueParam = new Parameter("value", TypeReference.To(typeof(string)));
        return new MethodDefinitionNode(
            "Release",
            new TypeReference("void"),
            Parameters: [entityParam, propertyParam, valueParam],
            Body: new Block([
                new Invoke(
                    new Member(new Member(new ThisReference(), "_pendingKeys"), "Remove"),
                    PendingKey(entityParam, propertyParam, valueParam))
            ]));
    }

    // One encoding for the host and the simulator: the length-prefixed KeyCodec key.
    private static Node PendingKey(Node entity, Node property, Node value) =>
        new Invoke(
            new Member(new NamedTypeReference("KeyCodec", "Poly.Runtime"), "Canonical"),
            entity, property, value);
}