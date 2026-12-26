using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.Interpretation;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Extensions.Storage;

/// <summary>
/// Compiles <c>unique</c> into one storage-port obligation. Create checks and
/// records through the port before and after construction. Assign checks the
/// same port, then releases the previous key and records the new one. The
/// generated context and the simulator both implement the port, so print and
/// simulate run the same guard. A domain with no storage mapping fails closed.
/// An assign that is not the EnsureUnique-then-assign shape fails closed.
/// </summary>
public sealed class UniqueConstraintCompiler : IConstraintCompiler {
    private readonly Dictionary<string, string> _qualifiedEntities = new(StringComparer.Ordinal);

    public UniqueConstraintCompiler(string libraryId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryId);
        LibraryId = libraryId;
    }

    public string LibraryId { get; }

    /// <summary>The support scaffold's storage port, printed fully qualified in the generated app.</summary>
    private static Node StoragePortType => new NamedTypeReference("Poly.Runtime.IStoragePort");

    public bool Applies(Constraint constraint) => constraint is UniqueConstraint;

    public ConstraintContribution Compile(ConstraintCompileRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        var storage = request.RequireStorage();
        var portType = StoragePortType;
        var text = request.TypeReference(typeof(string));

        var entityName = Qualify(request.Domain?.Name ?? request.StorageModel?.DomainName, storage.Name);
        _qualifiedEntities[request.Entity.Name] = entityName;
        var minted = IsPolyMinted(request.Property);
        var propertyName = request.Property.Name;
        var parameterName = DomainTypeMapping.ToCamelCase(propertyName);
        // The value Create has settled on: the effective-value local of a Required or
        // Defaulted property (its default applied), the parameter of an Optional one.
        var created = request.ParameterOn("Create");
        var parameter = created ?? new Parameter(parameterName, text);
        // A generated slot has no caller parameter: its effective-value local is minted in Create.
        var value = EntityStructureFacts.SlotKindFor(request.Property) is CreateSlotKind.Generated
            ? DomainModuleLowering.CreateValueOf(request.Property, parameter)
            : created is null ? parameter : DomainModuleLowering.CreateValueOf(request.Property, created);
        // The port value is the value itself for a Text and its string form otherwise. A slot's
        // parameter is `T?`; the presence guard below narrows it to `T`, so the argument is clean
        // and no nullable value is dereferenced (#634).
        var valueType = parameter.TypeReference is OptionalTypeReference optional ? optional.InnerType : parameter.TypeReference;
        var column = storage.Columns.FirstOrDefault(c => string.Equals(c.Name, propertyName, StringComparison.Ordinal));
        Node portValue = column is null
            ? (IsString(valueType) ? value : new Invoke(new Member(value, "ToString")))
            : CanonicalKeyValue(value, KeyCastType(column, request), column.ClrTypeName);

        var methodName = "ExistsWith" + Poly.DomainModeling.Meaning.DomainTypeMapping.ToPascalCase(propertyName);
        var existsDb = new Parameter("db", portType);
        var existsValue = new Parameter(parameterName, text);
        var exists = new MethodDefinitionNode(
            methodName,
            request.TypeReference(typeof(bool)),
            Parameters: [existsDb, existsValue],
            Body: new Block([
                new Return(ActionScopeCall(
                    "Exists", existsDb,
                    new Constant(entityName),
                    new Constant(propertyName),
                    existsValue))
            ]),
            IsStatic: true);

        var db = new Parameter("db", portType);
        var failureType = new NamedTypeReference(
            "DomainResult", TypeArguments: [new NamedTypeReference(request.Entity.Name)]);
        Node? guard = minted ? null : new IfStatement(
            new Invoke(new Member(new NamedTypeReference(request.Entity.Name), methodName), db, portValue),
            new Block([
                FailureCalls.Return(failureType, FailureKind.Unique, new Constant(Violation(request.Entity.Name, propertyName)), $"{request.Entity.Name}.{propertyName}")
            ]));
        Node record = ActionScopeCall(
            "Record", db, new Constant(entityName), new Constant(propertyName), portValue);
        // An absent optional value is not a key: it is neither checked nor recorded, so any number
        // of instances may omit it and no null is ever stored as a key (#611, #634). A Required or
        // Defaulted slot's value cannot be null here; its own check has already refused a missing one.
        if (guard is not null
            && created is not null
            && EntityStructureFacts.SlotKindFor(request.Property) is CreateSlotKind.Optional) {
            var present = new NotEqual(value, new Constant(null));
            guard = new IfStatement(present, new Block([guard]));
            record = new IfStatement(present, new Block([record]));
        }

        return new ConstraintContribution(
            LibraryId,
            request.Entity.Name,
            new ConstraintAnchor.Create(),
            guard is null ? [] : [guard],
            [record],
            [new ImpliedParameter("db", portType, ThreadToCallers: true)],
            minted ? null : [exists]);
    }

    private static string Qualify(string? domainName, string entityName) =>
        string.IsNullOrEmpty(domainName) ? entityName : $"{domainName}.{entityName}";

    private static Invoke ActionScopeCall(string method, params Node[] arguments) =>
        new(new Member(new NamedTypeReference("Poly.Runtime.ActionScope"), method), arguments);

    /// <summary>A create-minted unique identity (prefixed or <c>default(Guid)</c>) cannot collide with an
    /// existing row, so Create neither probes the port nor calls the unique index-backed existence guard.</summary>
    private static bool IsPolyMinted(Property property) =>
        property.Constraints.Any(static c => c is PrefixedConstraint)
        || (property.Type.TypeName is "Text" or "String" or "Uuid" or "Guid"
            && property.Constraints.OfType<DefaultValueConstraint>()
                .Any(static c => c.Expression is PropertyAccess { Name: "Guid" }));

    public IReadOnlyList<ConstraintContribution> AssignObligations(
        ConstraintCompileRequest request, TypeDefinitionNode type) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(type);
        var propertyName = request.Property.Name;
        List<ConstraintContribution>? obligations = null;
        foreach (var method in type.Methods ?? []) {
            if (method.Body is null || !ContainsAssignOf(method.Body, propertyName))
                continue;
            obligations ??= [];
            obligations.Add(new ConstraintContribution(
                LibraryId,
                request.Entity.Name,
                new ConstraintAnchor.Named(method.Name),
                [],
                [],
                [new ImpliedParameter("db", StoragePortType, ThreadToCallers: true)]));
        }
        return obligations ?? [];
    }

    public ModuleRewrite AfterApply(IReadOnlyList<TypeDefinitionNode> module, ITypeSystem? provider) {
        ArgumentNullException.ThrowIfNull(module);
        var replaced = new List<(Node From, Node To)>();
        List<TypeDefinitionNode>? types = null;
        for (var i = 0; i < module.Count; i++) {
            var next = RewriteType(module[i], replaced, provider);
            if (ReferenceEquals(next, module[i]))
                continue;
            types ??= [.. module];
            types[i] = next;
        }
        return new ModuleRewrite(types ?? module, replaced);
    }

    private TypeDefinitionNode RewriteType(
        TypeDefinitionNode type, List<(Node From, Node To)> replaced, ITypeSystem? provider) {
        if (type.Constructors is not null) {
            foreach (var ctor in type.Constructors) {
                if (ContainsEnsureUnique(ctor.Body))
                    throw new InvalidOperationException(
                        $"Assign of unique property on '{type.Name}' constructor is not the EnsureUnique-then-assign shape.");
            }
        }
        if (type.Methods is null)
            return type;
        List<MethodDefinitionNode>? methods = null;
        for (var i = 0; i < type.Methods.Count; i++) {
            var method = type.Methods[i];
            if (method.Body is null)
                continue;
            var propertyTypes = type.Properties?.ToDictionary(p => p.Name, p => p.MemberType, StringComparer.Ordinal)
                ?? new Dictionary<string, Node>(StringComparer.Ordinal);
            var walk = new AssignWalk(
                type.Name, _qualifiedEntities.TryGetValue(type.Name, out var qualified) ? qualified : type.Name,
                method.Name, replaced,
                StoragePortType, TypeReferenceTo(provider, typeof(object)), propertyTypes);
            var body = walk.Rewrite(method.Body);
            RejectRemaining(body, $"{type.Name}.{method.Name}");
            if (ReferenceEquals(body, method.Body))
                continue;
            if (method.Parameters is null || !method.Parameters.Any(p =>
                    string.Equals(p.Name, "db", StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    $"Assign of unique property on '{type.Name}.{method.Name}' needs the storage port parameter.");
            methods ??= [.. type.Methods];
            methods[i] = method with { Body = body };
        }
        return methods is null ? type : type with { Methods = methods };
    }

    private static bool ContainsAssignOf(Node node, string propertyName) {
        if (node is Invoke {
            Delegate: Member { Value: ThisReference, MemberName: "EnsureUnique" },
            Arguments: [Constant { Value: string name }, _]
        } && string.Equals(name, propertyName, StringComparison.Ordinal))
            return true;
        foreach (var child in node.Children) {
            if (ContainsAssignOf(child, propertyName))
                return true;
        }
        return false;
    }

    private static bool ContainsEnsureUnique(Node? node) {
        if (node is null)
            return false;
        if (node is Invoke { Delegate: Member { Value: ThisReference, MemberName: "EnsureUnique" } })
            return true;
        foreach (var child in node.Children) {
            if (ContainsEnsureUnique(child))
                return true;
        }
        return false;
    }

    private static void RejectRemaining(Node node, string where) {
        if (node is Invoke {
            Delegate: Member { Value: ThisReference, MemberName: "EnsureUnique" },
            Arguments: [Constant { Value: string property }, _]
        })
            throw new InvalidOperationException(
                $"Assign of unique property '{property}' on '{where}' is not the EnsureUnique-then-assign shape.");
        if (node is Invoke { Delegate: Member { Value: ThisReference, MemberName: "EnsureUnique" } })
            throw new InvalidOperationException(
                $"Assign of unique property on '{where}' is not the EnsureUnique-then-assign shape.");
        foreach (var child in node.Children) {
            RejectRemaining(child, where);
        }
    }


    /// <summary>
    /// The failure text a duplicate <paramref name="property"/> on <paramref name="entity"/> produces,
    /// shared by the port guard the library emits and the host's save-time mapping of a unique index's
    /// refusal (#562), so a race and a pre-checked duplicate answer the same body.
    /// </summary>
    public static string Violation(string entity, string property) =>
        $"Unique constraint violated: '{property}' value is already used on another '{entity}'.";

    /// <summary>A reference to <paramref name="type"/> the analysis can resolve: the type system's definition when its
    /// chain has the type, else the CLR host's own.</summary>
    private static Node TypeReferenceTo(ITypeSystem? provider, Type type) =>
        provider?.ClrDefinitionOf(type) is { } definition
            ? new TypeDefinitionReference(definition)
            : TypeReference.To(type);

    private sealed class AssignWalk {
        private readonly string _typeName;
        private readonly string _entityName;
        private readonly string _methodName;
        private readonly Parameter _db;
        private readonly Node _objectType;
        private readonly IReadOnlyDictionary<string, Node> _propertyTypes;
        private readonly List<(Node From, Node To)> _replaced;

        public AssignWalk(string typeName, string entityName, string methodName, List<(Node From, Node To)> replaced, Node portType, Node objectType,
            IReadOnlyDictionary<string, Node> propertyTypes) {
            _typeName = typeName;
            _entityName = entityName;
            _methodName = methodName;
            _replaced = replaced;
            _db = new("db", portType);
            _objectType = objectType;
            _propertyTypes = propertyTypes;
        }

        public Node Rewrite(Node node) => node switch {
            Block block => RewriteBlock(block),
            IfStatement statement => RewriteIf(statement),
            _ => node
        };

        private IfStatement RewriteIf(IfStatement statement) {
            var then = Rewrite(statement.ThenBranch);
            var elseBranch = statement.ElseBranch is null ? null : Rewrite(statement.ElseBranch);
            if (ReferenceEquals(then, statement.ThenBranch) && ReferenceEquals(elseBranch, statement.ElseBranch))
                return statement;
            return new IfStatement(statement.Condition, then, elseBranch);
        }

        private Node RewriteBlock(Block block) {
            var rewritten = new List<Node>(block.Nodes.Count);
            var changed = false;
            foreach (var node in block.Nodes) {
                var next = Rewrite(node);
                rewritten.Add(next);
                changed |= !ReferenceEquals(next, node);
            }

            var nodes = new List<Node>(rewritten.Count);
            var variables = block.Variables.ToList();
            for (var i = 0; i < rewritten.Count; i++) {
                if (!TryTake(rewritten, i, out var match)) {
                    nodes.Add(rewritten[i]);
                    continue;
                }
                changed = true;
                nodes.AddRange(Obligation(match, variables));
                i += 2;
            }
            if (!changed)
                return block;
            DropUnused(variables, nodes);
            var updated = new Block(nodes, variables);
            _replaced.Add((block, updated));
            return updated;
        }

        private bool TryTake(IReadOnlyList<Node> nodes, int index, out AssignMatch match) {
            match = default;
            if (nodes[index] is not Assignment {
                Destination: Variable check,
                Value: Invoke {
                    Delegate: Member { Value: ThisReference, MemberName: "EnsureUnique" },
                    Arguments: var arguments
                }
            })
                return false;

            var where = $"{_typeName}.{_methodName}";
            if (arguments.Length != 2 || arguments[0] is not Constant { Value: string property })
                throw Shape(where);
            var value = arguments[1];
            if (index + 2 < nodes.Count
                && nodes[index + 1] is IfStatement guard
                && guard.Condition is Poly.AbstractSyntax.Nodes.Not {
                    Value: Member { Value: Variable cond, MemberName: "IsSuccess" }
                }
                && string.Equals(cond.Name, check.Name, StringComparison.Ordinal)
                && guard.ElseBranch is null
                && guard.ThenBranch is Block { Nodes: [Return { Value: Invoke failure }] }
                && failure.Delegate is Member { MemberName: "Failure" }
                && nodes[index + 2] is Assignment assignment
                && assignment.Destination is Member { Value: ThisReference, MemberName: var destination }
                && string.Equals(destination, property, StringComparison.Ordinal)
                && ReferenceEquals(assignment.Value, value)) {
                match = new AssignMatch(property, value, assignment, failure);
                return true;
            }
            throw Shape(where, property);
        }

        private static InvalidOperationException Shape(string where, string? property = null) =>
            new(property is null
                ? $"Assign of unique property on '{where}' is not the EnsureUnique-then-assign shape."
                : $"Assign of unique property '{property}' on '{where}' is not the EnsureUnique-then-assign shape.");

        private List<Node> Obligation(AssignMatch match, List<Node> variables) {
            var value = match.Value;
            var previous = new Variable($"uniquePrevious{variables.Count}");
            variables.Add(previous);
            var self = new Member(new ThisReference(), match.Property);
            return [
                new IfStatement(
                    new NotEqual(value, new Constant(null)),
                    new Block([
                        new IfStatement(
                            new Poly.AbstractSyntax.Nodes.Not(ObjectEquals(self, value)),
                            new Block([
                                new IfStatement(
                                    PortCall("Exists", value),
                                    new Block([FailureReturn(match.Failure, match.Property)]))
                            ]))
                    ])),
                new Assignment(previous, self),
                match.Assignment with { Destination = match.Assignment.Destination, Value = value },
                new IfStatement(
                    new Poly.AbstractSyntax.Nodes.And(
                        new NotEqual(previous, new Constant(null)),
                        new Poly.AbstractSyntax.Nodes.Not(ObjectEquals(previous, value))),
                    new Block([PortCall("Release", previous)])),
                new IfStatement(
                    new NotEqual(value, new Constant(null)),
                    new Block([PortCall("Record", value)]))
            ];

            Invoke PortCall(string name, Node argument) =>
                new(
                    new Member(new NamedTypeReference("Poly.Runtime.ActionScope"), name),
                    _db,
                    new Constant(_entityName),
                    new Constant(match.Property),
                    CanonicalKeyValue(argument, match.Property, _propertyTypes));
        }

        private Invoke ObjectEquals(Node left, Node right) =>
            new(new Member(_objectType, "Equals"), left, right);

        private Return FailureReturn(Invoke failure, string property) {
            var call = new Invoke(failure.Delegate, FailureCalls.Call(
                FailureKind.Unique, new Constant(Violation(_typeName, property)), $"{_typeName}.{property}"));
            if (failure.TypeArguments.Count > 0)
                call = call with { TypeArguments = failure.TypeArguments };
            return new Return(call);
        }

        private static void DropUnused(List<Node> variables, IReadOnlyList<Node> nodes) {
            for (var i = variables.Count - 1; i >= 0; i--) {
                if (!Mentions(nodes, variables[i]))
                    variables.RemoveAt(i);
            }
        }

        private static bool Mentions(IReadOnlyList<Node> nodes, Node target) {
            foreach (var node in nodes) {
                if (ReferenceEquals(node, target) || MentionsNode(node, target))
                    return true;
            }
            return false;
        }

        private static bool MentionsNode(Node node, Node target) {
            foreach (var child in node.Children) {
                if (ReferenceEquals(child, target) || MentionsNode(child, target))
                    return true;
            }
            return false;
        }
    }

    private readonly record struct AssignMatch(
        string Property, Node Value, Assignment Assignment, Invoke Failure);

    private static Node CanonicalKeyValue(Node value, string propertyName, IReadOnlyDictionary<string, Node> propertyTypes) {
        if (!propertyTypes.TryGetValue(propertyName, out var declared))
            return new Invoke(new Member(value, "ToString"));
        var inner = declared is OptionalTypeReference optional ? optional.InnerType : declared;
        var typeName = TypeNameOf(inner);
        if (typeName == "string")
            return value;
        return CanonicalKeyValue(value, inner, typeName);
    }

    private static Node CanonicalKeyValue(Node value, Node castType, string clrTypeName) {
        if (string.Equals(clrTypeName, "string", StringComparison.Ordinal))
            return value;
        var cast = new TypeCast(value, castType);
        var invariant = new Member(new TypeReference("System.Globalization.CultureInfo"), "InvariantCulture");
        switch (clrTypeName) {
            case "DateTime":
            case "DateOnly":
            case "TimeOnly":
                return new Invoke(new Member(cast, "ToString"), new Constant("O"), invariant);
            case "TimeSpan":
                return new Invoke(new Member(cast, "ToString"), new Constant("c"), invariant);
            case "byte[]":
                return new Invoke(
                    new Member(new TypeReference("System.Convert"), "ToBase64String"), cast);
            default:
                return new Invoke(
                    new Member(new TypeReference("System.Convert"), "ToString"), cast, invariant);
        }
    }

    private static Node KeyCastType(StorageColumn column, ConstraintCompileRequest request) {
        if (column.IsEnum)
            return new NamedTypeReference(column.ClrTypeName);
        return column.ClrTypeName switch {
            "int" => request.TypeReference(typeof(int)),
            "long" => request.TypeReference(typeof(long)),
            "short" => request.TypeReference(typeof(short)),
            "byte" => request.TypeReference(typeof(byte)),
            "decimal" => request.TypeReference(typeof(decimal)),
            "double" => request.TypeReference(typeof(double)),
            "float" => request.TypeReference(typeof(float)),
            "bool" => request.TypeReference(typeof(bool)),
            "Guid" => request.TypeReference(typeof(Guid)),
            "DateTime" => request.TypeReference(typeof(DateTime)),
            "DateOnly" => request.TypeReference(typeof(DateOnly)),
            "TimeOnly" => request.TypeReference(typeof(TimeOnly)),
            "TimeSpan" => request.TypeReference(typeof(TimeSpan)),
            "byte[]" => request.TypeReference(typeof(byte[])),
            _ => new NamedTypeReference(column.ClrTypeName),
        };
    }

    private static string TypeNameOf(Node type) => type switch {
        NamedTypeReference named => CanonicalClrTypeName(named.TypeName),
        TypeReference reference => CanonicalClrTypeName(reference.TypeName),
        _ => type.ToString() ?? "",
    };

    private static string CanonicalClrTypeName(string name) {
        var dot = name.LastIndexOf('.');
        var shortName = dot < 0 ? name : name[(dot + 1)..];
        return shortName switch {
            "String" => "string",
            "Int32" => "int",
            "Int64" => "long",
            "Boolean" => "bool",
            "Single" => "float",
            "Double" => "double",
            "Decimal" => "decimal",
            "Byte[]" => "byte[]",
            _ => shortName,
        };
    }

    private static bool IsString(Node? type) => type switch {
        TypeDefinitionReference stated => Poly.DomainModeling.Meaning.DomainTypeWords.WordOf(stated.TypeDefinition) is "Text",
        NamedTypeReference named => string.Equals(named.TypeName, "Text", StringComparison.Ordinal),
        _ => false
    };
}