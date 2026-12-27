using Poly.AbstractSyntax;
using Poly.Extensions.Storage;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Introspection;

using Poly.Interpretation;
namespace Poly.Extensions.Product;

// DbContextGenerator (Keys) — the IStoragePort host half: Exists queries the mapped DbSet
// directly; the database unique index is the authority for races. Record/Release are no-ops
// because no in-memory reservation set exists.
public sealed partial class DbContextGenerator {
    private string QualifiedEntityName(StorageEntity store) => $"{_domain.Name}.{store.Name}";

    private static Node AddText(Node left, Node right) => new Poly.AbstractSyntax.Nodes.Add(left, right);

    private static Node UnknownPropertyMessage(Node propertyParam, StorageEntity store) =>
        AddText(
            AddText(new Constant("Unknown unique property '"), propertyParam),
            new Constant($"' on entity '{store.Name}'."));

    private static Node UnknownEntityMessage(Node entityParam) =>
        AddText(AddText(new Constant("Unknown entity '"), entityParam), new Constant("'."));

    private static Node ArgumentExceptionCall(Node message, string paramName) =>
        new New(new NamedTypeReference("ArgumentException"), message, new Constant(paramName));

    private MethodDefinitionNode ExistsMethod() {
        var entityParam = new Parameter("entity", TypeReference.To(typeof(string)));
        var propertyParam = new Parameter("property", TypeReference.To(typeof(string)));
        var valueParam = new Parameter("value", TypeReference.To(typeof(string)));
        var nodes = new List<Node> {
            new IfStatement(new Equal(entityParam, new Constant(null)),
                new Block([new ThrowStatement(new New(new NamedTypeReference("ArgumentNullException"), new Constant("entity")))])),
            new IfStatement(new Equal(propertyParam, new Constant(null)),
                new Block([new ThrowStatement(new New(new NamedTypeReference("ArgumentNullException"), new Constant("property")))])),
            new IfStatement(new Equal(valueParam, new Constant(null)),
                new Block([new ThrowStatement(new New(new NamedTypeReference("ArgumentNullException"), new Constant("value")))])),
        };

        foreach (var store in _storageModel.Entities.OrderBy(e => e.Name, StringComparer.Ordinal)) {
            var unique = store.Columns
                .Where(c => c.IsUnique)
                .OrderBy(c => c.Name, StringComparer.Ordinal)
                .ToList();
            var body = new List<Node>();
            foreach (var column in unique) {
                var row = new Parameter("e");
                Node Match(Node member) => string.Equals(column.ClrTypeName, "string", StringComparison.Ordinal) && !column.IsEnum
                    ? new Equal(member, valueParam)
                    : new Equal(member, ParsedKey(column, valueParam));
                body.Add(new IfStatement(
                    new Equal(propertyParam, new Constant(column.Name)),
                    new Block([new Return(new Invoke(
                        new Member(new Member(new ThisReference(), Pluralizer.Pluralize(store.Name)), "Any"),
                        new Lambda([row], Match(new Member(row, column.Name))))) ])));
            }
            body.Add(new ThrowStatement(ArgumentExceptionCall(
                UnknownPropertyMessage(propertyParam, store),
                "property")));
            nodes.Add(new IfStatement(
                new Equal(entityParam, new Constant(QualifiedEntityName(store))),
                new Block(body)));
        }

        nodes.Add(new ThrowStatement(ArgumentExceptionCall(
            UnknownEntityMessage(entityParam),
            "entity")));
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

    private MethodDefinitionNode TryReserveMethod() {
        var entityParam = new Parameter("entity", TypeReference.To(typeof(string)));
        var propertyParam = new Parameter("property", TypeReference.To(typeof(string)));
        var valueParam = new Parameter("value", TypeReference.To(typeof(string)));
        return new MethodDefinitionNode(
            "TryReserve",
            TypeReference.To(typeof(bool)),
            Parameters: [entityParam, propertyParam, valueParam],
            Body: new Block([
                new Return(new Poly.AbstractSyntax.Nodes.Not(
                    new Invoke(new Member(new ThisReference(), "Exists"), entityParam, propertyParam, valueParam))),
            ]));
    }

    private MethodDefinitionNode RecordMethod() {
        var entityParam = new Parameter("entity", TypeReference.To(typeof(string)));
        var propertyParam = new Parameter("property", TypeReference.To(typeof(string)));
        var valueParam = new Parameter("value", TypeReference.To(typeof(string)));
        return new MethodDefinitionNode(
            "Record",
            new TypeReference("void"),
            Parameters: [entityParam, propertyParam, valueParam],
            Body: new Block([]));
    }

    private MethodDefinitionNode ReleaseMethod() {
        var entityParam = new Parameter("entity", TypeReference.To(typeof(string)));
        var propertyParam = new Parameter("property", TypeReference.To(typeof(string)));
        var valueParam = new Parameter("value", TypeReference.To(typeof(string)));
        return new MethodDefinitionNode(
            "Release",
            new TypeReference("void"),
            Parameters: [entityParam, propertyParam, valueParam],
            Body: new Block([]));
    }
}
