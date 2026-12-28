using Poly.AbstractSyntax;
using Poly.Extensions.Storage;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.Extensions.CSharp;
using Poly.Introspection;

using Poly.Interpretation;
namespace Poly.Extensions.Product;

// DbContextGenerator (Keys) — the IStoragePort host half: Exists queries the mapped DbSet
// directly; the database unique index is the authority for races. The context implements no
// key-reservation methods; the in-memory key hooks are interface defaults it does not override.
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

    private static bool IsPolyMinted(StorageColumn column) =>
        column.Constraints.Any(static constraint => constraint is PrefixedConstraint)
        || (column.DomainType is "Text" or "String" or "Uuid" or "Guid"
            && column.Constraints.OfType<DefaultValueConstraint>()
                .Any(static constraint => constraint.Expression is PropertyAccess { Name: "Guid" }));

    private static bool HasUniqueConstraint(StorageColumn column) =>
        column.Constraints.Any(static constraint => constraint is UniqueConstraint);

    /// <summary>
    /// The properties Lowering actually probes through <c>IStoragePort.Exists</c>: an explicit
    /// <c>unique</c> property that is not Poly-minted (<see cref="UniqueConstraintCompiler"/>), and a
    /// single declared key that is neither minted nor already covered by its own unique constraint
    /// (<see cref="DomainModuleLowering.DeclaredKeyContributions"/>).
    /// </summary>
    private static IReadOnlyList<StorageColumn> ExistsProbeColumns(StorageEntity store) {
        var result = new List<StorageColumn>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in store.Columns) {
            if (!HasUniqueConstraint(column) || IsPolyMinted(column))
                continue;
            if (seen.Add(column.Name))
                result.Add(column);
        }
        if (store.KeyIndex is { Columns.Count: 1 } singleKey) {
            var column = singleKey.Columns[0];
            if (!IsPolyMinted(column) && !HasUniqueConstraint(column) && seen.Add(column.Name))
                result.Add(column);
        }
        return result.OrderBy(column => column.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// True when Lowering probes <c>IStoragePort.ExistsKey</c>: only a composite declared key with no
    /// Poly-minted component emits a create guard (<see cref="DomainModuleLowering.DeclaredKeyContributions"/>).
    /// </summary>
    private static bool HasCompositeProbeKey(StorageEntity store) =>
        store.KeyIndex is { Columns.Count: > 1 } keyIndex
        && !keyIndex.Columns.Any(IsPolyMinted);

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
            var unique = ExistsProbeColumns(store);
            if (unique.Count == 0)
                continue;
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

    private MethodDefinitionNode ExistsKeyMethod() {
        var entityParam = new Parameter("entity", TypeReference.To(typeof(string)));
        var propertiesParam = new Parameter("properties",
            new NamedTypeReference("IReadOnlyList", "System.Collections.Generic",
                [TypeReference.To(typeof(string))]));
        var valuesParam = new Parameter("values",
            new NamedTypeReference("IReadOnlyList", "System.Collections.Generic",
                [TypeReference.To(typeof(string))]));
        var nodes = new List<Node> {
            new IfStatement(new Equal(entityParam, new Constant(null)),
                new Block([new ThrowStatement(new New(new NamedTypeReference("ArgumentNullException"), new Constant("entity")))])),
            new IfStatement(new Equal(propertiesParam, new Constant(null)),
                new Block([new ThrowStatement(new New(new NamedTypeReference("ArgumentNullException"), new Constant("properties")))])),
            new IfStatement(new Equal(valuesParam, new Constant(null)),
                new Block([new ThrowStatement(new New(new NamedTypeReference("ArgumentNullException"), new Constant("values")))])),
        };

        foreach (var store in _storageModel.Entities.OrderBy(e => e.Name, StringComparer.Ordinal)) {
            if (!HasCompositeProbeKey(store) || store.KeyIndex is not { } keyIndex)
                continue;
            var body = new List<Node>();
            Node countMismatch = new NotEqual(
                new Member(propertiesParam, "Count"), new Constant(keyIndex.Columns.Count));
            body.Add(new IfStatement(countMismatch,
                new Block([new ThrowStatement(ArgumentExceptionCall(
                    new Constant($"Unknown key properties for entity '{store.Name}'."),
                    "properties"))])));
            Node? nameMismatch = null;
            for (var i = 0; i < keyIndex.Columns.Count; i++) {
                var mismatch = new NotEqual(
                    new IndexAccess(propertiesParam, new Constant(i)),
                    new Constant(keyIndex.Columns[i].Name));
                nameMismatch = nameMismatch is null
                    ? mismatch
                    : new Poly.AbstractSyntax.Nodes.Or(nameMismatch, mismatch);
            }
            if (nameMismatch is not null)
                body.Add(new IfStatement(nameMismatch,
                    new Block([new ThrowStatement(ArgumentExceptionCall(
                        new Constant($"Unknown key properties for entity '{store.Name}'."),
                        "properties"))])));

            var row = new Parameter("e");
            Node? match = null;
            for (var i = 0; i < keyIndex.Columns.Count; i++) {
                var column = keyIndex.Columns[i];
                var value = new IndexAccess(valuesParam, new Constant(i));
                var member = new Member(row, column.Name);
                Node comparison = string.Equals(column.ClrTypeName, "string", StringComparison.Ordinal) && !column.IsEnum
                    ? new Equal(member, value)
                    : new Equal(member, ParsedKey(column, value));
                match = match is null
                    ? comparison
                    : new Poly.AbstractSyntax.Nodes.And(match, comparison);
            }
            body.Add(new Return(new Invoke(
                new Member(new Member(new ThisReference(), Pluralizer.Pluralize(store.Name)), "Any"),
                new Lambda([row], match!))));
            nodes.Add(new IfStatement(
                new Equal(entityParam, new Constant(QualifiedEntityName(store))),
                new Block(body)));
        }

        nodes.Add(new ThrowStatement(ArgumentExceptionCall(
            UnknownEntityMessage(entityParam),
            "entity")));
        return new MethodDefinitionNode(
            "ExistsKey",
            TypeReference.To(typeof(bool)),
            Parameters: [entityParam, propertiesParam, valuesParam],
            Body: new Block(nodes));
    }

    /// <summary>
    /// Parses the port's canonical invariant text back to the column's CLR type for the typed EF comparison.
    /// The module side encodes the same types with the matching invariant format (#1337).
    /// </summary>
    private static Node ParsedKey(StorageColumn column, Node valueParam) {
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
}
