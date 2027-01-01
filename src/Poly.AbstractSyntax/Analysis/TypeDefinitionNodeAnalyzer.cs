using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.AbstractSyntax.Analysis;

/// <summary>
/// Analyzer that extracts ITypeDefinition instances from TypeDefinitionNode AST nodes.
/// Stores the extracted type definitions in the analysis context for use by other analyzers.
/// The table belongs to one analysis; reach it through <see cref="Poly.AbstractSyntax.Analysis.AnalysisResult.TypeSystem"/>.
/// </summary>
public sealed class TypeDefinitionNodeAnalyzer : INodeAnalyzer {
    public const string Id = "TypeDefinitionNode";
    public string PassName => Id;

    /// <summary>Validates interface implementation for a type definition node (called during type analysis).</summary>
    public static void ValidateInterfaceImplementation(
        AnalysisContext context, TypeDefinitionNode node, AstTypeDefinition definition) =>
        RecordDeclarationValidator.ValidateInterfaceImplementation(context, node, definition);

    public void Analyze(AnalysisContext context, Node node) {
        var registry = context.GetOrAddState(() => {
            var created = new AstTypeRegistry();
            context.AddSource(created);
            return created;
        });

        if (node is TypeDefinitionNode typeDef) {
            RecordFlowAnalysis.For(context);
            // A re-analysis of a type the caller already built must keep that
            // instance. A second Patron is not assignable to the first, so
            // this fails to match a Patron parameter. A type registered by the
            // source passed to this analysis is that same instance. Look up
            // by node, not name: a domain can hold two definitions with the
            // same name (module and runtime shapes), and the source order
            // decides which one a bare name resolves to.
            var existing = context.GetMetadata<TypeDefinitionMetadata>(typeDef)?.TypeDefinition
                    as AstTypeDefinition
                ?? context.TypeDefinitionOf(typeDef) as AstTypeDefinition;
            if (existing is not null) {
                registry.Add(existing);
                if (context.GetMetadata<TypeDefinitionMetadata>(typeDef) is null)
                    context.SetMetadata(typeDef, new TypeDefinitionMetadata(existing));
                RecordDeclarationValidator.Validate(context, typeDef, existing);
            }
            else {
                var definition = new AstTypeDefinition(typeDef, context.Layer, context.TypeSystem);
                registry.Add(definition);
                context.SetMetadata(node, new TypeDefinitionMetadata(definition));
                RecordDeclarationValidator.Validate(context, typeDef, definition);
            }
        }

        this.AnalyzeChildren(context, node);
    }
}

/// <summary>
/// Per-analysis AST type table. Lives on <see cref="AnalysisContext"/> so the
/// shared <see cref="Interpreter.Analyzer"/> instance cannot leak or clear
/// types across concurrent analyses.
/// </summary>
public sealed class AstTypeRegistry : IQualifiedNameSource, ITypeDefinitionNodeProvider, ITypeNameLookup {
    private readonly Dictionary<string, AstTypeDefinition> _types = new(StringComparer.Ordinal);

    internal AstTypeRegistry() { }

    /// <summary>CLR arity suffix so <c>DomainResult</c> and <c>DomainResult&lt;T&gt;</c> both stay registered.</summary>
    public static string Key(string fullName, int arity) =>
        arity <= 0 ? fullName : $"{fullName}`{arity}";

    internal void Add(AstTypeDefinition definition) {
        _types[Key(definition.FullName, definition.GenericParameters.Count())] = definition;
    }

    /// <summary>The declarations stated in <paramref name="namespace"/>: this registry as a type source.</summary>
    public IEnumerable<ITypeDefinition> TypesIn(string? @namespace) =>
        _types.Values.Where(type => string.Equals(type.Namespace, @namespace, StringComparison.Ordinal));

    /// <summary>The declarations this analysis registered, so a compile can put
    /// them and the root in one unit.</summary>
    public IEnumerable<TypeDefinitionNode> GetTypeDefinitionNodes() =>
        _types.Values.Select(static type => type.Syntax);

    /// <summary>The definition built for exactly <paramref name="node"/>, or null.
    /// Node identity, not name: a domain can hold two definitions with the same
    /// name (module and runtime shapes).</summary>
    public ITypeDefinition? GetTypeDefinition(TypeDefinitionNode node) =>
        _types.Values.FirstOrDefault(type => ReferenceEquals(type.Syntax, node));

    public ITypeDefinition? GetTypeDefinition(string typeName) {
        if (_types.TryGetValue(typeName, out var def))
            return def;

        var arity = TryReadArity(typeName, out var bareName);
        AstTypeDefinition? match = null;
        AstTypeDefinition? nonGeneric = null;
        var ambiguous = false;
        foreach (var type in _types.Values) {
            if (!string.Equals(type.Name, bareName, StringComparison.Ordinal)
                && !IsFullName(type.Namespace, type.Name, bareName))
                continue;
            var genericCount = type.GenericParameters.Count();
            if (arity is int required) {
                if (genericCount != required)
                    continue;
                if (match is not null)
                    ambiguous = true;
                else
                    match = type;
                continue;
            }
            // A bare name is an arity-zero lookup: a non-generic declaration beside same-named
            // generic arities wins (DomainResult beside DomainResult<T>); several of one kind
            // with no winner are ambiguous.
            if (genericCount == 0) {
                if (nonGeneric is not null)
                    ambiguous = true;
                else
                    nonGeneric = type;
            }
            else if (match is not null) {
                ambiguous = true;
            }
            else {
                match = type;
            }
        }
        if (ambiguous)
            return null;
        if (arity is null && nonGeneric is not null)
            return nonGeneric;
        return match;
    }

    /// <summary>Whether <paramref name="candidate"/> is the full name <c>Namespace.Name</c> (or <c>Name</c> with no
    /// namespace) without building it: a lookup that misses scans every registered type.</summary>
    private static bool IsFullName(string? @namespace, string name, string candidate) {
        if (@namespace is null)
            return string.Equals(name, candidate, StringComparison.Ordinal);
        var span = candidate.AsSpan();
        return span.Length == @namespace.Length + 1 + name.Length
            && span.StartsWith(@namespace, StringComparison.Ordinal)
            && span[@namespace.Length] == '.'
            && span.EndsWith(name, StringComparison.Ordinal);
    }

    private static int? TryReadArity(string typeName, out string bareName) {
        var tick = typeName.LastIndexOf('`');
        if (tick > 0
            && int.TryParse(typeName.AsSpan(tick + 1), out var parsed)
            && parsed >= 0) {
            bareName = typeName[..tick];
            return parsed;
        }

        bareName = typeName;
        return null;
    }

    ITypeDefinition? IQualifiedNameSource.ByQualifiedName(string name) => GetTypeDefinition(name);

    ITypeDefinition? ITypeNameLookup.Lookup(string name) => GetTypeDefinition(name);
}

/// <summary>Metadata associating a <see cref="TypeDefinitionNode"/> with its
/// resolved <see cref="ITypeDefinition"/>. Set by
/// <see cref="TypeDefinitionNodeAnalyzer"/> during analysis.</summary>
/// <param name="TypeDefinition">The resolved type definition.</param>
public sealed record TypeDefinitionMetadata(ITypeDefinition TypeDefinition) : IAnalysisMetadata;

public static class TypeDefinitionNodeAnalyzerExtensions {
    public static AnalyzerBuilder UseTypeDefinitionNodeAnalyzer(this AnalyzerBuilder builder) {
        builder.AddAnalyzer(new TypeDefinitionNodeAnalyzer());
        return builder;
    }
}

/// <summary>
/// ITypeDefinition implementation backed by a TypeDefinitionNode AST.
/// </summary>
public sealed class AstTypeDefinition : ITypeDefinition, IClrTypeDefinition {
    private readonly TypeDefinitionNode _node;

    /// <summary>The form the declaration is written in (class, struct, interface, enum): its syntax, which the C# system
    /// reads to answer whether a declared type is an enum or a value type (#998 T6a).</summary>
    public TypeDeclarationForm Form => _node.Form;
    private readonly ITypeNameLookup _resolver;
    private readonly ITypeSystem _system;
    private readonly IReadOnlyDictionary<string, ITypeDefinition>? _substitutions;
    private static long _nextOpenId;
    private readonly long _openId;
    private readonly object _closureLock = new();
    private readonly Dictionary<string, AstTypeDefinition> _closures = new(StringComparer.Ordinal);
    private readonly Lazy<ITypeDefinition?> _baseType;
    private readonly Lazy<IReadOnlyList<ITypeDefinition>> _interfaces;
    private readonly Lazy<IReadOnlyList<IParameter>> _genericParameters;
    private readonly Lazy<IReadOnlyList<AstConstructorDefinition>> _constructors;
    private readonly Lazy<IReadOnlyList<AstPropertyDefinition>> _declaredProperties;
    private readonly Lazy<IReadOnlyList<ITypeMethod>> _declaredMethods;
    private readonly Lazy<IReadOnlyList<AstFieldDefinition>> _declaredFields;
    private readonly Lazy<IReadOnlyList<ITypeProperty>> _properties;
    private readonly Lazy<IReadOnlyList<ITypeMethod>> _methods;
    private readonly Lazy<IReadOnlyList<ITypeField>> _fields;
    private readonly Lazy<IReadOnlyList<ITypeMember>> _members;

    public AstTypeDefinition(TypeDefinitionNode node, ITypeNameLookup resolver, ITypeSystem system)
        : this(node, resolver, system, substitutions: null,
            openId: global::System.Threading.Interlocked.Increment(ref _nextOpenId), openDefinition: null) {
    }

    private AstTypeDefinition(
        TypeDefinitionNode node,
        ITypeNameLookup resolver,
        ITypeSystem system,
        IReadOnlyDictionary<string, ITypeDefinition>? substitutions,
        long openId,
        AstTypeDefinition? openDefinition) {
        _node = node;
        _resolver = resolver;
        _system = system;
        _substitutions = substitutions;
        _openId = openId;
        _openDefinition = openDefinition ?? this;
        _baseType = new(() => _node.BaseType is null ? null : ResolveType(_node.BaseType));
        _interfaces = new(() => _node.Interfaces?.Select(ResolveType).ToArray() ?? []);
        _genericParameters = new(() => MapParameters(_node.GenericParameters));
        _constructors = new(() => BuildConstructors());
        _declaredProperties = new(() => BuildDeclaredProperties());
        _declaredMethods = new(() => BuildDeclaredMethods());
        _declaredFields = new(() => BuildDeclaredFields());
        _properties = new(() => BuildProperties());
        _methods = new(() => BuildMethods());
        _fields = new(() => BuildFields());
        _members = new(() => [.. Constructors, .. Properties, .. Methods, .. Fields]);
    }

    public TypeDefinitionNode Syntax => _node;

    /// <summary>The scope this type was resolved against, including sibling AST types.</summary>
    internal ITypeNameLookup ResolutionScope => _resolver;

    /// <summary>
    /// Close this open definition over <paramref name="arguments"/>: a new view with the
    /// same node and its own substitution map and member lazies. Never mutates this
    /// instance. Closed views are resolution products and are never registered. Views
    /// are interned by structural argument identity so two resolutions of the same closed generic
    /// are reference-equal for member matching.
    /// </summary>
    internal AstTypeDefinition Close(IReadOnlyList<ITypeDefinition> arguments) {
        var parameters = _node.GenericParameters;
        if (parameters is null || parameters.Count == 0 || arguments.Count != parameters.Count)
            return this;
        if (_substitutions is not null)
            throw new InvalidOperationException("A closed generic view cannot be closed again.");
        var key = string.Join("|", arguments.Select(ArgumentKey));
        lock (_closureLock) {
            if (_closures.TryGetValue(key, out var cached))
                return cached;
            var substitutions = new Dictionary<string, ITypeDefinition>(StringComparer.Ordinal);
            for (var i = 0; i < parameters.Count; i++)
                substitutions[parameters[i].Name] = arguments[i];
            var closed = new AstTypeDefinition(_node, _resolver, _system, substitutions, _openId, _openDefinition);
            _closures[key] = closed;
            return closed;
        }
    }

    /// <summary>Closes the open declaration this view came from over <paramref name="arguments"/>.</summary>
    internal AstTypeDefinition WithTypeArguments(IReadOnlyList<ITypeDefinition> arguments) =>
        _openDefinition.Close(arguments);

    /// <summary>The argument this closed view substitutes for a bare generic-parameter name, or null.</summary>
    internal ITypeDefinition? TrySubstitute(string name) =>
        _substitutions is not null && _substitutions.TryGetValue(name, out var substituted)
            ? substituted
            : null;

    /// <summary>Structural identity of this definition for closed-view interning.</summary>
    internal string InterningKey {
        get {
            var key = $"ast:{_openId}";
            if (_substitutions is null)
                return key;
            var parameters = _node.GenericParameters;
            if (parameters is null)
                return key;
            var arguments = new List<string>(parameters.Count);
            foreach (var parameter in parameters) {
                arguments.Add(_substitutions.TryGetValue(parameter.Name, out var argument)
                    ? ArgumentKey(argument)
                    : "?");
            }
            return $"{key}<{string.Join("|", arguments)}>";
        }
    }

    internal static string ArgumentKey(ITypeDefinition argument) => argument switch {
        AstTypeDefinition ast => ast.InterningKey,
        AstCollectionTypeDefinition collection => $"collection:{collection.Kind}:{ArgumentKey(collection.ElementType)}",
        AstGenericParameterTypeDefinition parameter => parameter.OwnerKey is { } ownerKey
            ? $"parameter:{parameter.Name}@{DeclaringKey(parameter.DeclaringType)}@{ownerKey}"
            : $"parameter:{parameter.Name}@{DeclaringKey(parameter.DeclaringType)}",
        _ => $"clr:{argument.GetRuntimeTypeOrThrow()}"
    };

    private static string DeclaringKey(ITypeDefinition declaring) =>
        declaring is AstTypeDefinition ast
            ? ast.InterningKey
            : $"clr:{declaring.GetRuntimeTypeOrThrow()}";

    /// <summary>Closed owner this definition was interned from (itself for an open declaration).</summary>
    private readonly AstTypeDefinition _openDefinition;

    /// <summary>True when this is a closed generic view over <see cref="Syntax"/> with concrete arguments.</summary>
    public bool IsClosedGeneric => _substitutions is not null;

    /// <summary>Structural identity of this definition, including closed generic arguments.</summary>
    public string TypeIdentity => InterningKey;

    /// <summary>Closes this open generic declaration so that it implements the closed interface
    /// <paramref name="closedInterface"/>: structurally unifies each interface the declaration
    /// (through its base list) implements against the closed interface to solve this declaration's
    /// generic parameters. Returns null when no single substitution is solved.</summary>
    public AstTypeDefinition? CloseToImplement(AstTypeDefinition closedInterface) {
        if (IsClosedGeneric
            || !closedInterface.IsClosedGeneric
            || _node.GenericParameters is not { Count: > 0 } parameters
            || closedInterface.ClosedTypeArguments is not { } targetArguments)
            return null;
        var solutions = new Dictionary<string, AstTypeDefinition>(StringComparer.Ordinal);
        foreach (var pattern in ImplementedInterfacePatterns(this)) {
            if (!ReferenceEquals(pattern.Syntax, closedInterface.Syntax)
                || pattern.ClosedTypeArguments is not { } patternArguments
                || patternArguments.Count != targetArguments.Count)
                continue;
            var substitutions = new Dictionary<string, ITypeDefinition>(StringComparer.Ordinal);
            var matched = true;
            for (var i = 0; i < patternArguments.Count && matched; i++)
                matched = UnifyInterfaceArgument(patternArguments[i], targetArguments[i], parameters, this, substitutions);
            if (!matched || substitutions.Count != parameters.Count)
                continue;
            var arguments = new ITypeDefinition[parameters.Count];
            for (var i = 0; i < parameters.Count; i++) {
                if (!substitutions.TryGetValue(parameters[i].Name, out var argument)) {
                    matched = false;
                    break;
                }
                arguments[i] = argument;
            }
            if (!matched)
                continue;
            var closed = Close(arguments);
            solutions[closed.TypeIdentity] = closed;
        }
        return solutions.Count == 1 ? solutions.Values.First() : null;
    }

    private static List<AstTypeDefinition> ImplementedInterfacePatterns(AstTypeDefinition type) {
        var seen = new HashSet<ITypeDefinition>();
        var result = new List<AstTypeDefinition>();
        void Visit(AstTypeDefinition iface) {
            if (!seen.Add(iface))
                return;
            result.Add(iface);
            if (iface.BaseType is AstTypeDefinition { Form: TypeDeclarationForm.Interface } baseInterface)
                Visit(baseInterface);
            foreach (var parent in iface.Interfaces.OfType<AstTypeDefinition>())
                Visit(parent);
        }
        for (var current = type; current is not null; current = current.BaseType as AstTypeDefinition) {
            if (current.Form == TypeDeclarationForm.Interface) {
                Visit(current);
                break;
            }
            if (current.BaseType is AstTypeDefinition { Form: TypeDeclarationForm.Interface } directInterface)
                Visit(directInterface);
            foreach (var iface in current.Interfaces.OfType<AstTypeDefinition>())
                Visit(iface);
        }
        return result;
    }

    private static bool UnifyInterfaceArgument(
        ITypeDefinition pattern, ITypeDefinition target, IReadOnlyList<Parameter> parameters,
        AstTypeDefinition owner, Dictionary<string, ITypeDefinition> substitutions) {
        if (pattern is AstGenericParameterTypeDefinition parameter
            && parameter.DeclaringType is AstTypeDefinition parameterOwner
            && ReferenceEquals(parameterOwner.Syntax, owner.Syntax)
            && parameters.Any(own => string.Equals(own.Name, parameter.Name, StringComparison.Ordinal))) {
            if (substitutions.TryGetValue(parameter.Name, out var existing))
                return TypeDefinitionExtensions.IsSameType(existing, target);
            substitutions[parameter.Name] = target;
            return true;
        }
        if (pattern is AstCollectionTypeDefinition patternCollection) {
            if (!TryCollectionShape(target, out _, out var element)
                || !TypeDefinitionExtensions.IsSameType(
                    AstTypeReferenceResolver.CloseCollection(element, patternCollection.Kind), target))
                return false;
            return UnifyInterfaceArgument(patternCollection.ElementType, element, parameters, owner, substitutions);
        }
        if (pattern is AstTypeDefinition patternType && patternType.GenericParameters.Any()) {
            if (target is not AstTypeDefinition targetType
                || !ReferenceEquals(patternType.Syntax, targetType.Syntax)
                || patternType.ClosedTypeArguments is not { } patternArguments
                || targetType.ClosedTypeArguments is not { } targetArguments
                || patternArguments.Count != targetArguments.Count)
                return false;
            for (var i = 0; i < patternArguments.Count; i++)
                if (!UnifyInterfaceArgument(patternArguments[i], targetArguments[i], parameters, owner, substitutions))
                    return false;
            return true;
        }
        return TypeDefinitionExtensions.IsSameType(pattern, target);
    }

    private static bool TryCollectionShape(ITypeDefinition type, out CollectionKind kind, out ITypeDefinition element) {
        if (type is AstCollectionTypeDefinition collection) {
            kind = collection.Kind;
            element = collection.ElementType;
            return true;
        }
        kind = default;
        element = null!;
        if (type.System.ElementType(type) is not { } sequenceElement)
            return false;
        element = sequenceElement;
        return true;
    }

    /// <summary>Substitutes the generic parameters of <paramref name="closedOwner"/> with its closed
    /// arguments throughout this type reference. Returns null when a type parameter from another owner
    /// (or an open generic declaration) remains.</summary>
    public ITypeDefinition? CloseWithOwner(AstTypeDefinition? closedOwner) {
        Dictionary<string, ITypeDefinition>? map = null;
        if (closedOwner is { IsClosedGeneric: true }
            && closedOwner.Syntax.GenericParameters is { Count: > 0 } ownerParameters
            && closedOwner.ClosedTypeArguments is { } ownerArguments
            && ownerArguments.Count == ownerParameters.Count) {
            map = new Dictionary<string, ITypeDefinition>(StringComparer.Ordinal);
            for (var i = 0; i < ownerParameters.Count; i++)
                map[ownerParameters[i].Name] = ownerArguments[i];
        }
        return SubstituteOwnerParameters(this, map, closedOwner);
    }

    private static ITypeDefinition? SubstituteOwnerParameters(
        ITypeDefinition type, Dictionary<string, ITypeDefinition>? map, AstTypeDefinition? closedOwner) {
        switch (type) {
            case AstGenericParameterTypeDefinition parameter:
                if (map is not null
                    && parameter.DeclaringType is AstTypeDefinition declaring
                    && closedOwner is not null
                    && ReferenceEquals(declaring.Syntax, closedOwner.Syntax)
                    && map.TryGetValue(parameter.Name, out var mapped))
                    return mapped;
                return null;
            case AstCollectionTypeDefinition collection: {
                    var element = SubstituteOwnerParameters(collection.ElementType, map, closedOwner);
                    if (element is null)
                        return null;
                    return ReferenceEquals(element, collection.ElementType)
                        ? collection
                        : AstTypeReferenceResolver.CloseCollection(element, collection.Kind);
                }
            case AstTypeDefinition ast: {
                    if (!ast.GenericParameters.Any())
                        return ast;
                    if (closedOwner is not null
                        && !ast.IsClosedGeneric
                        && ReferenceEquals(ast.Syntax, closedOwner.Syntax))
                        return closedOwner;
                    if (!ast.IsClosedGeneric || ast.ClosedTypeArguments is not { } arguments)
                        return null;
                    var substituted = new ITypeDefinition[arguments.Count];
                    var changed = false;
                    for (var i = 0; i < arguments.Count; i++) {
                        var argument = SubstituteOwnerParameters(arguments[i], map, closedOwner);
                        if (argument is null)
                            return null;
                        substituted[i] = argument;
                        changed |= !ReferenceEquals(argument, arguments[i]);
                    }
                    if (!changed)
                        return ast;
                    return ast._openDefinition.Close(substituted);
                }
            default:
                return type;
        }
    }

    /// <summary>The concrete closed type arguments of a closed generic view, or null for an open declaration.</summary>
    public IReadOnlyList<ITypeDefinition>? ClosedTypeArguments {
        get {
            if (_substitutions is null)
                return null;
            var parameters = _node.GenericParameters;
            if (parameters is null)
                return [];
            var arguments = new ITypeDefinition[parameters.Count];
            for (int i = 0; i < parameters.Count; i++) {
                if (!_substitutions.TryGetValue(parameters[i].Name, out var argument))
                    return null;
                arguments[i] = argument;
            }
            return arguments;
        }
    }

    /// <summary>True when a closed view's type arguments include an open type parameter.</summary>
    public bool HasOpenTypeArguments =>
        _substitutions is not null && _substitutions.Values.Any(IsOpenTypeArgument);

    /// <summary>True when a closed view uses an open type parameter declared by another type.</summary>
    public bool HasForeignOpenTypeArguments =>
        _substitutions is not null && _substitutions.Values.Any(IsForeignOpenTypeArgument);

    private bool IsForeignOpenTypeArgument(ITypeDefinition type) => type switch {
        AstGenericParameterTypeDefinition parameter =>
            parameter.DeclaringType is not AstTypeDefinition declaring
            || !ReferenceEquals(declaring.Syntax, Syntax),
        AstTypeDefinition ast => ast.HasOpenTypeArguments,
        AstCollectionTypeDefinition collection => IsForeignOpenTypeArgument(collection.ElementType),
        _ => false
    };

    private static bool IsOpenTypeArgument(ITypeDefinition type) => type switch {
        AstGenericParameterTypeDefinition => true,
        AstTypeDefinition ast => ast.HasOpenTypeArguments,
        AstCollectionTypeDefinition collection => IsOpenTypeArgument(collection.ElementType),
        _ => false
    };

    public string Name => _node.Name;
    public string? Namespace => _node.Namespace;
    public string FullName => _node.FullName;
    public AccessModifier AccessModifier => _node.AccessModifier;

    public IEnumerable<ITypeMember> Members => _members.Value;

    public IEnumerable<ITypeField> Fields => _fields.Value;
    public IEnumerable<ITypeProperty> Properties => _properties.Value;
    public IEnumerable<ITypeMethod> Methods => _methods.Value;
    public IEnumerable<ITypeConstructor> Constructors => _constructors.Value;

    /// <summary>
    /// The declared static methods marked as an operator (<see cref="MethodDefinitionNode.Operator"/>) whose parameter
    /// count is the operator's arity. A method's name never makes it an operator.
    /// </summary>
    public IEnumerable<ITypeOperator> Operators {
        get {
            var declared = _declaredMethods.Value
                .OfType<AstMethodDefinition>()
                .Where(static method => method.IsStatic
                    && method.DefinitionNode.Operator is { } kind
                    && method.Parameters.Count() == OperatorShape.ArityOf(kind))
                .Select(static method => new AstOperatorDefinition(method.DefinitionNode.Operator!.Value, method));
            if (_node.Form != TypeDeclarationForm.Record)
                return declared;
            var existing = _declaredMethods.Value
                .OfType<AstMethodDefinition>()
                .Where(static method => method.IsStatic && method.DefinitionNode.Operator is OperatorKind.Equal or OperatorKind.NotEqual)
                .Select(static method => method.DefinitionNode.Operator!.Value)
                .ToHashSet();
            var recordOps = new List<ITypeOperator>();
            foreach (var kind in new[] { OperatorKind.Equal, OperatorKind.NotEqual }) {
                if (existing.Contains(kind))
                    continue;
                var name = kind == OperatorKind.Equal ? "op_Equality" : "op_Inequality";
                var boolType = DeclaredTypeVocabulary.Word(_system, "bool") ?? DeclaredTypeVocabulary.Word(_system, "object") ?? this;
                var method = new AstSynthesizedRecordMethod(
                    kind == OperatorKind.Equal ? AstSynthesizedRecordMemberKind.EqualityOperator : AstSynthesizedRecordMemberKind.InequalityOperator,
                    this, name, boolType,
                    [new AstSynthesizedRecordParameter("left", this, false, 0), new AstSynthesizedRecordParameter("right", this, false, 1)]);
                recordOps.Add(new AstOperatorDefinition(kind, method));
            }
            return declared.Concat(recordOps);
        }
    }


    /// <summary>
    /// The conversions this type states: its static methods marked <see cref="MethodDefinitionNode.Conversion"/> with
    /// one parameter, either end. A method's name never makes it a conversion, and a modeled definition has no
    /// platform-applied conversions, so there is nothing else to state.
    /// </summary>
    IEnumerable<ITypeConversion> ITypeDefinition.Conversions => _declaredMethods.Value
        .OfType<AstMethodDefinition>()
        .Where(static method => method.IsStatic
            && method.DefinitionNode.Conversion is { } kind
            && method.Parameters.Count() == 1)
        .Select(static method => (ITypeConversion)new AstConversionDefinition(
            method.DefinitionNode.Conversion!.Value, method));


    // A declaration answers the shape its form declares; it is never a ground type.

    /// <summary>Each declaration builds one definition, so a declaration and its definition are one instance; a closed
    /// generic is that definition closed, a distinct instance.</summary>
    /// <summary>The analysis layer whose own source declared this type (#998 T12c): a declaration is the analysis' own
    /// type, so identity, its implicit base and its member types are that layer's.</summary>
    public ITypeSystem System => _system;

    // AST-based types are dictionary-backed at runtime; a Syntax enum is the lowered string-member
    // family (its members are string constants), not a bag.
    private Type BagRuntimeType => typeof(IDictionary<string, object>);
    public Type RuntimeType => _node.Form == TypeDeclarationForm.Enum
        ? Type.GetType("System.String")!
        : BagRuntimeType;

    public ITypeDefinition? BaseType => _baseType.Value;
    public IEnumerable<ITypeDefinition> Interfaces => _interfaces.Value;
    public IEnumerable<IParameter> GenericParameters => _genericParameters.Value;


    /// <summary>A modeled definition states no nullable form; optionality is the caller's (T-06).</summary>

    private List<AstPropertyDefinition> BuildDeclaredProperties() {
        var properties = new List<PropertyDefinitionNode>();

        if (_node.Properties is not null) {
            properties.AddRange(_node.Properties);
        }

        if (_node.PrimaryConstructorParameters is not null) {
            var explicitPropertyNames = new HashSet<string>(properties.Select(static property => property.Name), StringComparer.Ordinal);
            foreach (var parameter in _node.PrimaryConstructorParameters) {
                if (parameter.TypeReference is null || !explicitPropertyNames.Add(parameter.Name)) {
                    continue;
                }

                properties.Add(new PropertyDefinitionNode(
                    parameter.Name,
                    parameter.TypeReference,
                    Getter: new PropertyGetterDefinitionNode(),
                    Initializer: _node.Form == TypeDeclarationForm.Record
                        ? new PropertyInitializerDefinitionNode()
                        : null));
            }
        }

        return [.. properties.Select(p => new AstPropertyDefinition(p, this))];
    }

    private List<AstConstructorDefinition> BuildConstructors() {
        var constructors = new List<ConstructorDefinitionNode>();

        if (_node.PrimaryConstructorParameters is { Count: > 0 }) {
            constructors.Add(new ConstructorDefinitionNode(_node.PrimaryConstructorParameters));
        }

        if (_node.Constructors is not null) {
            constructors.AddRange(_node.Constructors);
        }

        if (_node.Form == TypeDeclarationForm.Record
            && constructors.Count == 0
            && _node.PrimaryConstructorParameters is not { Count: > 0 })
            constructors.Add(new ConstructorDefinitionNode());

        return [.. constructors.Select(constructor => new AstConstructorDefinition(constructor, this))];
    }

    /// <summary>The method view for a declared method node without composing inherited members (which would
    /// resolve the base chain and can recurse through a cyclic base declaration).</summary>
    internal IReadOnlyList<ITypeMethod> DeclaredMethods => _declaredMethods.Value;

    internal IReadOnlyList<AstPropertyDefinition> DeclaredProperties => _declaredProperties.Value;

    public AstMethodDefinition? FindDeclaredMethod(MethodDefinitionNode node) =>
        _declaredMethods.Value.OfType<AstMethodDefinition>()
            .FirstOrDefault(method => ReferenceEquals(method.DefinitionNode, node));

    private List<ITypeMethod> BuildDeclaredMethods() {
        var methods = _node.Methods?
            .Select(m => (ITypeMethod)new AstMethodDefinition(m, this))
            .ToList() ?? [];
        if (_node.Form == TypeDeclarationForm.Record)
            AddSynthesizedRecordMethods(methods);
        return methods;
    }

    private void AddSynthesizedRecordMethods(List<ITypeMethod> methods) {
        var user = methods.OfType<AstMethodDefinition>().ToArray();
        bool HasInstance(string name, Func<ITypeMethod, bool> match) =>
            user.Any(m => string.Equals(m.Name, name, StringComparison.Ordinal)
                && !m.IsStatic && match(m));

        var objectType = DeclaredTypeVocabulary.Word(_system, "object");
        var boolType = DeclaredTypeVocabulary.Word(_system, "bool") ?? DeclaredTypeVocabulary.Word(_system, "object") ?? this;
        bool HasEqualsObject = HasInstance("Equals", m => m.Parameters.Count() == 1
            && objectType is not null
            && TypeDefinitionExtensions.IsSameType(m.Parameters.First().ParameterTypeDefinition, objectType));
        bool HasEqualsTyped = HasInstance("Equals", m => m.Parameters.Count() == 1
            && TypeDefinitionExtensions.IsSameType(m.Parameters.First().ParameterTypeDefinition, this));
        if (!HasEqualsObject)
            methods.Add(new AstSynthesizedRecordMethod(
                AstSynthesizedRecordMemberKind.EqualsObject, this, "Equals",
                boolType, [new AstSynthesizedRecordParameter("obj", objectType ?? this, false, 0)]));
        if (!HasEqualsTyped)
            methods.Add(new AstSynthesizedRecordMethod(
                AstSynthesizedRecordMemberKind.EqualsTyped, this, "Equals",
                boolType, [new AstSynthesizedRecordParameter("other", this, false, 0)]));
        if (!HasInstance("GetHashCode", m => m.Parameters.Count() == 0))
            methods.Add(new AstSynthesizedRecordMethod(
                AstSynthesizedRecordMemberKind.GetHashCode, this, "GetHashCode",
                DeclaredTypeVocabulary.Int(_system, $"GetHashCode of record '{Name}'"), []));
        if (!HasInstance("ToString", m => m.Parameters.Count() == 0) && !BaseSealsToString())
            methods.Add(new AstSynthesizedRecordMethod(
                AstSynthesizedRecordMemberKind.ToString, this, "ToString",
                DeclaredTypeVocabulary.Word(_system, "string") ?? DeclaredTypeVocabulary.Word(_system, "object") ?? this, []));
        var stringBuilder = _resolver.Lookup("System.Text.StringBuilder");
        bool HasPrintMembers = HasInstance("PrintMembers", m => m.Parameters.Count() == 1
            && stringBuilder is not null
            && TypeDefinitionExtensions.IsSameType(m.Parameters.First().ParameterTypeDefinition, stringBuilder));
        if (!HasPrintMembers)
            methods.Add(new AstSynthesizedRecordMethod(
                AstSynthesizedRecordMemberKind.PrintMembers, this, "PrintMembers",
                boolType, [new AstSynthesizedRecordParameter("builder", stringBuilder ?? objectType ?? this, false, 0)]));
        if (_node.PrimaryConstructorParameters is { Count: > 0 } primary
            && !HasInstance("Deconstruct", _ => true)) {
            var parameters = new List<IParameter>(primary.Count);
            for (var i = 0; i < primary.Count; i++) {
                var parameter = primary[i];
                var type = parameter.TypeReference is null ? objectType ?? this : ResolveType(parameter.TypeReference);
                parameters.Add(new AstSynthesizedRecordParameter(parameter.Name, type, true, i));
            }
            methods.Add(new AstSynthesizedRecordMethod(
                AstSynthesizedRecordMemberKind.Deconstruct, this, "Deconstruct",
                DeclaredTypeVocabulary.Void(_system, $"Deconstruct of record '{Name}'"), parameters));
        }
    }

    private bool BaseSealsToString() {
        for (var current = BaseType as AstTypeDefinition; current is not null; current = current.BaseType as AstTypeDefinition) {
            if (current.Syntax.Methods is { } methods
                && methods.Any(m => !m.IsStatic
                    && string.Equals(m.Name, "ToString", StringComparison.Ordinal)
                    && (m.Parameters?.Count ?? 0) == 0
                    && m.IsSealed))
                return true;
        }
        return false;
    }

    private List<AstFieldDefinition> BuildDeclaredFields() {
        return _node.Fields?
            .Select(f => new AstFieldDefinition(f, this))
            .ToList() ?? [];
    }

    private List<ITypeProperty> BuildProperties() {
        return ComposeInheritedMembers(
            _declaredProperties.Value,
            static typeDefinition => typeDefinition.Properties,
            static property => $"{property.Name}|{property.LifetimeModifier}|{GetParameterSignature(property.Parameters)}");
    }

    private List<ITypeMethod> BuildMethods() {
        return ComposeInheritedMembers(
            _declaredMethods.Value,
            static typeDefinition => typeDefinition.Methods,
            static method => $"{method.Name}|{method.LifetimeModifier}|{GetParameterSignature(method.Parameters)}",
            static method => method.AccessModifier == AccessModifier.Public && !method.IsStatic);
    }

    private List<ITypeField> BuildFields() {
        return ComposeInheritedMembers(
            _declaredFields.Value,
            static typeDefinition => typeDefinition.Fields,
            static field => $"{field.Name}|{field.LifetimeModifier}");
    }

    private List<TMember> ComposeInheritedMembers<TMember>(
        IEnumerable<TMember> declaredMembers,
        Func<ITypeDefinition, IEnumerable<TMember>> inheritedMemberSelector,
        Func<TMember, string> keySelector,
        Func<TMember, bool>? inheritedFilter = null) {
        ArgumentNullException.ThrowIfNull(declaredMembers);
        ArgumentNullException.ThrowIfNull(inheritedMemberSelector);
        ArgumentNullException.ThrowIfNull(keySelector);

        var members = new List<TMember>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        AddMembers(declaredMembers);

        if (BaseType is not null) {
            AddMembers(inheritedMemberSelector(BaseType));
        }
        else if (DeclaredTypeVocabulary.Word(_system, "object") is { } topType) {
            // A type with no declared base takes its analysis system's top type (#998 T12c, owner ruling 14): under C#
            // System.Object, whose members (ToString, Equals, GetHashCode, GetType) an AST type has too; nothing under a
            // target that binds no such word. Declared members already added above still win by key.
            var inherited = inheritedMemberSelector(topType);
            if (inheritedFilter is not null)
                inherited = inherited.Where(inheritedFilter);
            AddMembers(inherited);
        }

        foreach (var implementedInterface in Interfaces) {
            AddMembers(inheritedMemberSelector(implementedInterface));
        }

        return members;

        void AddMembers(IEnumerable<TMember> source) {
            foreach (var member in source) {
                if (seen.Add(keySelector(member))) {
                    members.Add(member);
                }
            }
        }
    }

    private static string GetParameterSignature(IEnumerable<IParameter> parameters) {
        return string.Join(",", parameters.Select(static parameter => parameter.ParameterTypeDefinition.FullName));
    }

    internal ITypeDefinition ResolveType(Node typeNode) =>
        AstTypeReferenceResolver.Resolve(typeNode, _resolver, _system, this);

    internal IReadOnlyList<IParameter> MapParameters(IReadOnlyList<Parameter>? parameters) {
        return parameters?
            .Select((parameter, index) => new AstParameterDefinition(parameter, index, this))
            .Cast<IParameter>()
            .ToArray() ?? [];
    }
}

public sealed class AstConstructorDefinition : ITypeConstructor {
    private readonly ConstructorDefinitionNode _node;
    private readonly AstTypeDefinition _declaringType;
    private readonly Lazy<IReadOnlyList<IParameter>> _parameters;

    internal AstConstructorDefinition(ConstructorDefinitionNode node, AstTypeDefinition declaringType) {
        _node = node;
        _declaringType = declaringType;
        _parameters = new(() => _declaringType.MapParameters(_node.Parameters));
    }

    public ConstructorDefinitionNode Definition => _node;

    public string Name => _declaringType.Name;
    public ITypeDefinition MemberTypeDefinition => _declaringType;
    public ITypeDefinition DeclaringTypeDefinition => _declaringType;
    public MemberKind Kind => MemberKind.Constructor;
    public IEnumerable<IParameter> Parameters => _parameters.Value;
    public AccessModifier AccessModifier => _node.AccessModifier;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Instance;

    public Mutability Mutability => Mutability.Mutable;
}

internal sealed class AstParameterDefinition : IParameter {
    private readonly Parameter _node;
    private readonly AstTypeDefinition _declaringType;
    private readonly Lazy<ITypeDefinition> _parameterType;
    private readonly Lazy<object?> _defaultValue;

    public AstParameterDefinition(Parameter node, int position, AstTypeDefinition declaringType) {
        _node = node;
        _declaringType = declaringType;
        Position = position;
        _parameterType = new(() => _node.TypeReference is null
            ? DeclaredTypeVocabulary.Object(_declaringType.System, $"parameter '{_node.Name}' of '{_declaringType.Name}'")
            : _declaringType.ResolveType(_node.TypeReference));
        _defaultValue = new(() => _node.DefaultValue is Constant constant ? constant.Value : null);
    }

    public int Position { get; }
    public string Name => _node.Name;
    public ITypeDefinition ParameterTypeDefinition => _parameterType.Value;
    public bool IsOptional => _node.DefaultValue is not null;
    public object? DefaultValue => _defaultValue.Value;
}

/// <summary>
/// ITypeProperty implementation backed by a PropertyDefinitionNode AST.
/// At runtime the declaring type is dictionary-backed (IDictionary&lt;string, object&gt;),
/// so the Read delegate indexes into the dictionary by property name.
/// </summary>
public sealed class AstPropertyDefinition : ITypeProperty {
    private readonly PropertyDefinitionNode _node;
    private readonly AstTypeDefinition _declaring;
    private readonly Lazy<ITypeDefinition> _memberType;

    internal AstPropertyDefinition(PropertyDefinitionNode node, AstTypeDefinition declaring) {
        _node = node;
        _declaring = declaring;
        _memberType = new(() => declaring.ResolveType(node.MemberType));
    }

    public string Name => _node.Name;
    public ITypeDefinition MemberTypeDefinition => _memberType.Value;
    public ITypeDefinition DeclaringTypeDefinition => _declaring;

    public PropertyDefinitionNode Definition => _node;

    public MemberKind Kind => _node.IndexParameters is { Count: > 0 } ? MemberKind.Indexer : MemberKind.Property;

    public ITypeDefinition? TryGetCollectionElementType() =>
        _node.MemberType is CollectionTypeReference col
            ? _declaring.ResolveType(col.ElementType)
            : null;

    public IEnumerable<IParameter> Parameters => _node.IndexParameters is null ? [] : _declaring.MapParameters(_node.IndexParameters);

    public AccessModifier AccessModifier => _node.AccessModifier;
    public LifetimeModifier LifetimeModifier => _node.IsStatic ? LifetimeModifier.Static : LifetimeModifier.Instance;
    public bool IsStatic => _node.IsStatic;

    public Mutability Mutability => _node.Mutability;
}

/// <summary>
/// ITypeMethod implementation backed by a MethodDefinitionNode AST. A generic method declaration is open (its
/// type parameters are <see cref="AstGenericParameterTypeDefinition"/> placeholders); <see cref="Close"/> returns an
/// interned closed view whose parameter and return types substitute the supplied type arguments, the method analogue
/// of <see cref="AstTypeDefinition.Close"/>.
/// </summary>
public sealed class AstMethodDefinition : ITypeMethod {
    private static long _nextOpenId;

    private readonly MethodDefinitionNode _node;
    private readonly AstTypeDefinition _declaring;
    private readonly IReadOnlyDictionary<string, ITypeDefinition>? _substitutions;
    private readonly AstMethodDefinition _openDefinition;
    private readonly string _ownerKey;
    private readonly object _closureLock = new();
    private readonly Dictionary<string, AstMethodDefinition> _closures = new(StringComparer.Ordinal);
    private readonly Lazy<ITypeDefinition> _returnType;
    private readonly Lazy<IReadOnlyList<IParameter>> _parameters;
    private readonly Lazy<IReadOnlyList<ITypeDefinition>> _genericParameterTypes;

    internal AstMethodDefinition(MethodDefinitionNode node, AstTypeDefinition declaring)
        : this(node, declaring, substitutions: null,
            ownerKey: $"method:{Interlocked.Increment(ref _nextOpenId)}@{declaring.TypeIdentity}",
            openDefinition: null) {
    }

    private AstMethodDefinition(
        MethodDefinitionNode node,
        AstTypeDefinition declaring,
        IReadOnlyDictionary<string, ITypeDefinition>? substitutions,
        string ownerKey,
        AstMethodDefinition? openDefinition) {
        _node = node;
        _declaring = declaring;
        _substitutions = substitutions;
        _ownerKey = ownerKey;
        _openDefinition = openDefinition ?? this;
        _returnType = new(() => ResolveType(_node.ReturnType));
        _parameters = new(() => _node.Parameters is { } parameters
            ? parameters.Select((parameter, index) => (IParameter)new AstMethodParameterDefinition(parameter, index, this)).ToArray()
            : []);
        _genericParameterTypes = new(() => ClosedTypeArguments ?? CreateGenericParameterTypes());
    }

    public MethodDefinitionNode DefinitionNode => _node;
    public string Name => _node.Name;
    public ITypeDefinition MemberTypeDefinition => _returnType.Value;
    public ITypeDefinition DeclaringTypeDefinition => _declaring;
    public MemberKind Kind => MemberKind.Method;
    public IEnumerable<IParameter> Parameters => _parameters.Value;
    public AccessModifier AccessModifier => _node.AccessModifier;
    public LifetimeModifier LifetimeModifier => _node.IsStatic ? LifetimeModifier.Static : LifetimeModifier.Instance;
    public bool IsStatic => _node.IsStatic;
    public Mutability Mutability => Mutability.Mutable;

    /// <summary>The method's generic parameter declarations (empty for a non-generic method).</summary>
    public IReadOnlyList<IParameter> GenericParameters => _node.GenericParameters is { } parameters
        ? parameters.Select((parameter, index) => (IParameter)new AstMethodGenericParameterDefinition(parameter, index)).ToArray()
        : [];

    /// <summary>The generic parameter marker (or closed argument) for each method type parameter, in order.</summary>
    public IReadOnlyList<ITypeDefinition> GenericParameterTypes => _genericParameterTypes.Value;

    /// <summary>True when this is a closed view over concrete type arguments.</summary>
    public bool IsClosedGeneric => _substitutions is not null;

    /// <summary>The concrete type arguments of a closed generic method view, or null for an open declaration.</summary>
    public IReadOnlyList<ITypeDefinition>? ClosedTypeArguments {
        get {
            if (_substitutions is null)
                return null;
            var parameters = _node.GenericParameters;
            if (parameters is null)
                return [];
            var arguments = new ITypeDefinition[parameters.Count];
            for (var i = 0; i < parameters.Count; i++) {
                if (!_substitutions.TryGetValue(parameters[i].Name, out var argument))
                    return null;
                arguments[i] = argument;
            }
            return arguments;
        }
    }

    /// <summary>Structural identity of this method view, including its closed type arguments.</summary>
    public string TypeIdentity {
        get {
            if (_substitutions is null)
                return $"ast-method:{_ownerKey}";
            var arguments = ClosedTypeArguments;
            return arguments is null
                ? $"ast-method:{_ownerKey}<?>"
                : $"ast-method:{_ownerKey}<{string.Join("|", arguments.Select(AstTypeDefinition.ArgumentKey))}>";
        }
    }

    /// <summary>Closes this generic method declaration over <paramref name="arguments"/>, returning an interned view
    /// whose signature substitutes the method's type parameters. A non-generic method closes to itself.</summary>
    public AstMethodDefinition Close(IReadOnlyList<ITypeDefinition> arguments) {
        ArgumentNullException.ThrowIfNull(arguments);
        var parameters = _node.GenericParameters;
        if (parameters is null || parameters.Count == 0)
            return this;
        if (arguments.Count != parameters.Count)
            throw new ArgumentException(
                $"Method '{_node.Name}' has {parameters.Count} type parameter(s), not {arguments.Count}.",
                nameof(arguments));
        if (_substitutions is not null)
            throw new InvalidOperationException("A closed generic method view cannot be closed again.");
        var key = string.Join("|", arguments.Select(AstTypeDefinition.ArgumentKey));
        lock (_closureLock) {
            if (_closures.TryGetValue(key, out var cached))
                return cached;
            var substitutions = new Dictionary<string, ITypeDefinition>(StringComparer.Ordinal);
            for (var i = 0; i < parameters.Count; i++)
                substitutions[parameters[i].Name] = arguments[i];
            var closed = new AstMethodDefinition(_node, _declaring, substitutions, _ownerKey, _openDefinition);
            _closures[key] = closed;
            return closed;
        }
    }

    /// <summary>Substitutes this closed method's type arguments through a resolved type definition (including a
    /// <see cref="ClrGenericTypePattern"/> or synthetic collection built over its markers).</summary>
    public ITypeDefinition CloseType(ITypeDefinition type) {
        ArgumentNullException.ThrowIfNull(type);
        if (_substitutions is null)
            return type;
        return SubstituteMethodType(type);
    }

    private ITypeDefinition SubstituteMethodType(ITypeDefinition type) {
        switch (type) {
            case AstGenericParameterTypeDefinition parameter:
                return parameter.OwnerKey == _ownerKey
                    && _substitutions!.TryGetValue(parameter.Name, out var mapped)
                    ? mapped
                    : type;
            case AstCollectionTypeDefinition collection: {
                    var element = SubstituteMethodType(collection.ElementType);
                    return ReferenceEquals(element, collection.ElementType)
                        ? collection
                        : new AstCollectionTypeDefinition(element, collection.Kind);
                }
            case ClrGenericTypePattern pattern: {
                    var arguments = new ITypeDefinition[pattern.TypeArguments.Count];
                    var changed = false;
                    for (var i = 0; i < arguments.Length; i++) {
                        arguments[i] = SubstituteMethodType(pattern.TypeArguments[i]);
                        changed |= !ReferenceEquals(arguments[i], pattern.TypeArguments[i]);
                    }
                    return changed
                        ? AstTypeReferenceResolver.CloseGeneric(pattern.OpenDefinition, arguments)
                        : pattern;
                }
            case AstTypeDefinition ast when ast.IsClosedGeneric
                && ast.ClosedTypeArguments is { Count: > 0 } closedArguments: {
                    var newArguments = new ITypeDefinition[closedArguments.Count];
                    var changed = false;
                    for (var i = 0; i < closedArguments.Count; i++) {
                        newArguments[i] = SubstituteMethodType(closedArguments[i]);
                        changed |= !ReferenceEquals(newArguments[i], closedArguments[i]);
                    }
                    return changed ? ast.WithTypeArguments(newArguments) : ast;
                }
            default:
                return type;
        }
    }

    /// <summary>Resolves a type reference in this method's signature or body against the method's generic scope.</summary>
    public ITypeDefinition? TryResolveType(Node typeNode) =>
        AstTypeReferenceResolver.TryResolveInMethod(typeNode, _declaring.ResolutionScope, _declaring.System, this);

    internal ITypeDefinition ResolveType(Node typeNode) =>
        AstTypeReferenceResolver.ResolveInMethod(typeNode, _declaring.ResolutionScope, _declaring.System, this);

    internal ITypeDefinition? TryResolveGenericParameter(string name) {
        if (_substitutions is not null && _substitutions.TryGetValue(name, out var substituted))
            return substituted;
        if (_node.GenericParameters is not { } parameters)
            return null;
        foreach (var parameter in parameters) {
            if (string.Equals(parameter.Name, name, StringComparison.Ordinal))
                return new AstGenericParameterTypeDefinition(parameter.Name, _declaring, _ownerKey);
        }
        return null;
    }

    private IReadOnlyList<ITypeDefinition> CreateGenericParameterTypes() {
        if (_node.GenericParameters is not { Count: > 0 } parameters)
            return [];
        var types = new ITypeDefinition[parameters.Count];
        for (var i = 0; i < parameters.Count; i++)
            types[i] = new AstGenericParameterTypeDefinition(parameters[i].Name, _declaring, _ownerKey);
        return types;
    }
}

internal sealed class AstMethodParameterDefinition : IParameter {
    private readonly Parameter _node;
    private readonly AstMethodDefinition _declaring;
    private readonly Lazy<ITypeDefinition> _parameterType;
    private readonly Lazy<object?> _defaultValue;

    public AstMethodParameterDefinition(Parameter node, int position, AstMethodDefinition declaring) {
        _node = node;
        _declaring = declaring;
        Position = position;
        _parameterType = new(() => _node.TypeReference is null
            ? DeclaredTypeVocabulary.Object(declaring.DeclaringTypeDefinition.System, $"parameter '{_node.Name}' of '{declaring.Name}'")
            : declaring.ResolveType(_node.TypeReference));
        _defaultValue = new(() => _node.DefaultValue is Constant constant ? constant.Value : null);
    }

    public int Position { get; }
    public string Name => _node.Name;
    public ITypeDefinition ParameterTypeDefinition => _parameterType.Value;
    public bool IsOptional => _node.DefaultValue is not null;
    public object? DefaultValue => _defaultValue.Value;
}

internal sealed class AstMethodGenericParameterDefinition : IParameter {
    public AstMethodGenericParameterDefinition(Parameter node, int position) {
        Name = node.Name;
        Position = position;
    }

    public int Position { get; }
    public string Name { get; }
    public ITypeDefinition ParameterTypeDefinition => throw new InvalidOperationException(
        $"the generic parameter '{Name}' has no parameter type.");
    public bool IsOptional => false;
    public object? DefaultValue => null;
}

/// <summary>Which record member a synthesized <see cref="AstSynthesizedRecordMethod"/> stands for.</summary>
public enum AstSynthesizedRecordMemberKind {
    EqualsObject,
    EqualsTyped,
    GetHashCode,
    ToString,
    PrintMembers,
    Deconstruct,
    EqualityOperator,
    InequalityOperator,
}

/// <summary>A record member the VM synthesizes from the declared fields, never written in source.</summary>
public sealed class AstSynthesizedRecordMethod : ITypeMethod {
    private readonly IReadOnlyList<IParameter> _parameters;

    internal AstSynthesizedRecordMethod(
        AstSynthesizedRecordMemberKind kind, AstTypeDefinition declaring, string name,
        ITypeDefinition returnType, IReadOnlyList<IParameter> parameters) {
        Kind = kind;
        DeclaringTypeDefinition = declaring;
        Name = name;
        MemberTypeDefinition = returnType;
        _parameters = parameters;
    }

    public AstSynthesizedRecordMemberKind Kind { get; }
    public AstTypeDefinition DeclaringTypeDefinition { get; }
    ITypeDefinition ITypeMember.DeclaringTypeDefinition => DeclaringTypeDefinition;
    public string Name { get; }
    public ITypeDefinition MemberTypeDefinition { get; }
    public MemberKind KindOf => MemberKind.Method;
    MemberKind ITypeMember.Kind => MemberKind.Method;
    public IEnumerable<IParameter> Parameters => _parameters;
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => Kind is AstSynthesizedRecordMemberKind.EqualityOperator or AstSynthesizedRecordMemberKind.InequalityOperator
        ? LifetimeModifier.Static : LifetimeModifier.Instance;
    public bool IsStatic => LifetimeModifier == LifetimeModifier.Static;
    public Mutability Mutability => Mutability.Mutable;
}

/// <summary>A synthetic record parameter (an <c>out</c> parameter of synthesized <c>Deconstruct</c>, or a value parameter).</summary>
public sealed class AstSynthesizedRecordParameter : IParameter {
    public AstSynthesizedRecordParameter(string name, ITypeDefinition type, bool isOut, int position) {
        Name = name;
        ParameterTypeDefinition = type;
        IsOut = isOut;
        Position = position;
    }

    public string Name { get; }
    public ITypeDefinition ParameterTypeDefinition { get; }
    public bool IsOut { get; }
    public int Position { get; }
    public bool IsOptional => false;
    public object? DefaultValue => null;
}

/// <summary>Validates the record declarations C# rejects so the analysis fails closed.</summary>
internal static class RecordDeclarationValidator {
    public static void Validate(AnalysisContext context, TypeDefinitionNode node, AstTypeDefinition definition) {
        if (node.IsSealed && node.Form == TypeDeclarationForm.Interface)
            context.ReportError(node, $"interface '{node.Name}' cannot be sealed.");
        if (node.IsStatic && node.IsSealed)
            context.ReportError(node, $"static class '{node.Name}' cannot be sealed.");
        if (node.Form != TypeDeclarationForm.Interface) {
            foreach (var method in node.Methods ?? []) {
                if (method.IsSealed && !method.IsOverride)
                    context.ReportError(node, $"member '{node.Name}.{method.Name}' cannot be sealed because it is not an override.");
            }
            foreach (var property in node.Properties ?? []) {
                if (property.IsSealed)
                    context.ReportError(node, $"member '{node.Name}.{property.Name}' cannot be sealed because it is not an override.");
            }
        }
        if (node.IsStatic) {
            if (node.Form != TypeDeclarationForm.Class)
                context.ReportError(node, $"only a class can be declared static; '{node.Name}' is a {node.Form.ToString().ToLowerInvariant()}.");
            if (node.BaseType is not null || node.Interfaces is { Count: > 0 })
                context.ReportError(node, $"static class '{node.Name}' cannot have a base type or implement interfaces.");
            if (node.PrimaryConstructorParameters is { Count: > 0 })
                context.ReportError(node, $"static class '{node.Name}' cannot declare instance constructors.");
            foreach (var member in node.Members) {
                bool isStatic;
                if (member is MemberDefinitionNode memberNode)
                    isStatic = memberNode.IsStatic;
                else if (member is ConstructorDefinitionNode)
                    isStatic = false;
                else
                    throw new InvalidOperationException($"unexpected member kind '{member.GetType().Name}' on '{node.Name}'.");
                if (!isStatic)
                    context.ReportError(node, $"static class '{node.Name}' cannot declare instance member.");
            }
        }
        // Sealed/static base types cannot be derived from; a record may only derive from a record.
        AstTypeDefinition? baseDefinition = null;
        try {
            baseDefinition = definition.BaseType as AstTypeDefinition;
        }
        catch (InvalidOperationException) {
            // A forward or cyclic base reference is settled by the type pass; nothing to validate here.
        }
        if (baseDefinition is { Syntax: var baseSyntax }) {
            if (baseSyntax.IsSealed)
                context.ReportError(node, $"'{node.Name}' cannot derive from sealed type '{baseDefinition.Name}'.");
            if (baseSyntax.IsStatic)
                context.ReportError(node, $"'{node.Name}' cannot derive from static class '{baseDefinition.Name}'.");
            if (node.Form == TypeDeclarationForm.Record
                && baseSyntax.Form is not (TypeDeclarationForm.Record or TypeDeclarationForm.Interface)
                && baseDefinition.Name is not "Object" and not "object")
                context.ReportError(node, $"record '{node.Name}' may only inherit from object, another record, or interfaces, not '{baseDefinition.Name}'.");
        }
        if (node.Form != TypeDeclarationForm.Record)
            return;
        foreach (var method in node.Methods ?? []) {
            if (method.IsStatic)
                continue;
            var paramCount = method.Parameters?.Count ?? 0;
            var name = method.Name;
            if (name is "ToString" && paramCount == 0) {
                if (!IsNamed(method.ReturnType, "System.String") && !IsNamed(method.ReturnType, "string"))
                    context.ReportError(node, $"record member 'ToString' must return string.");
            }
            else if (name == "GetHashCode" && paramCount == 0) {
                if (!IsNamed(method.ReturnType, "int"))
                    context.ReportError(node, $"record member 'GetHashCode' must return int.");
            }
            else if (name == "Equals" && paramCount == 1) {
                if (!IsNamed(method.ReturnType, "bool") && !IsNamed(method.ReturnType, "Boolean"))
                    context.ReportError(node, $"record member 'Equals' must return bool.");
                if (IsNamed(method.Parameters![0].TypeReference!, "object"))
                    context.ReportError(node, $"record '{node.Name}' may not declare 'Equals(object)'; the compiler synthesizes it (C# CS0111).");
            }
            else if (name == "PrintMembers" && paramCount == 1) {
                if (!node.IsSealed && !method.IsOverride)
                    context.ReportError(node, $"record member 'PrintMembers' must be virtual in a non-sealed record (C# CS8872).");
                if (!IsNamed(method.ReturnType, "bool"))
                    context.ReportError(node, $"record member 'PrintMembers' must return bool.");
                var p = method.Parameters![0].TypeReference;
                var takesBuilder = p is not null && (IsNamed(p, "StringBuilder")
                    || p.ToString()?.EndsWith("StringBuilder", StringComparison.Ordinal) == true);
                if (!takesBuilder)
                    context.ReportError(node, $"record member 'PrintMembers' must take a StringBuilder.");
            }
        }
        // Paired equality operators: C# requires both or neither.
        bool hasEq = (node.Methods ?? []).Any(m => m.IsStatic && m.Operator == OperatorKind.Equal);
        bool hasNe = (node.Methods ?? []).Any(m => m.IsStatic && m.Operator == OperatorKind.NotEqual);
        if (hasEq != hasNe)
            context.ReportError(node, $"record '{node.Name}' must declare both 'operator ==' and 'operator !=', or neither.");
    }

    /// <summary>
    /// A class/record cannot satisfy an abstract interface member through an unrelated interface's
    /// default implementation (C# CS0535); diagnostics are reported on the declaring type node.
    /// </summary>
    public static void ValidateInterfaceImplementation(
        AnalysisContext context, TypeDefinitionNode node, AstTypeDefinition definition) {
        if (node.BaseType is not null && definition.Form is not (TypeDeclarationForm.Interface or TypeDeclarationForm.Enum)) {
            var resolved = false;
            try {
                resolved = AstTypeReferenceResolver.TryResolve(
                    node.BaseType, definition.ResolutionScope, definition.System, definition) is not null;
            }
            catch (InvalidOperationException) {
            }
            if (!resolved) {
                var spelled = node.BaseType switch {
                    NamedTypeReference named => named.FullName,
                    TypeReference reference => reference.TypeName,
                    _ => node.BaseType.ToString() ?? "?"
                };
                context.ReportError(node, $"base type '{spelled}' of '{node.Name}' cannot be resolved.", "CS0246");
            }
        }
        if (definition.Form is TypeDeclarationForm.Interface or TypeDeclarationForm.Enum)
            return;
        var interfaces = ImplementedInterfaces(definition).ToArray();
        foreach (var interfaceDef in interfaces) {
            foreach (var contract in interfaceDef.Methods.OfType<AstMethodDefinition>()) {
                if (!ReferenceEquals(contract.DeclaringTypeDefinition, interfaceDef)
                    || contract.IsStatic || contract.AccessModifier != AccessModifier.Public
                    || HasExecutableBody(contract.DefinitionNode.Body))
                    continue;
                if (HasConcreteMethod(definition, contract.Name, contract.Parameters.ToArray()))
                    continue;
                if (HasDefaultElsewhere(definition, interfaceDef, contract.Name, contract.Parameters.ToArray()))
                    context.ReportError(node,
                        $"class '{node.Name}' does not implement interface member '{interfaceDef.Name}.{contract.Name}' (C# CS0535); another interface's default member does not satisfy it.",
                        "CS0535");
            }
            foreach (var contractProperty in interfaceDef.Properties.OfType<AstPropertyDefinition>()) {
                if (!ReferenceEquals(contractProperty.DeclaringTypeDefinition, interfaceDef)
                    || contractProperty.IsStatic || contractProperty.AccessModifier != AccessModifier.Public
                    || contractProperty.Definition.Getter?.Body is not null
                    || contractProperty.Definition.Getter is null)
                    continue;
                if (HasConcreteProperty(definition, contractProperty.Name))
                    continue;
                if (HasDefaultPropertyElsewhere(definition, interfaceDef, contractProperty.Name))
                    context.ReportError(node,
                        $"class '{node.Name}' does not implement interface member '{interfaceDef.Name}.{contractProperty.Name}' (C# CS0535); another interface's default member does not satisfy it.",
                        "CS0535");
            }
        }
    }

    /// <summary>The declared base when it resolves; an unresolved base was reported on the declaration.</summary>
    private static AstTypeDefinition? ResolvedBase(AstTypeDefinition type) {
        try {
            return type.BaseType as AstTypeDefinition;
        }
        catch (InvalidOperationException) {
            return null;
        }
    }

    private static IEnumerable<AstTypeDefinition> ResolvedInterfaces(AstTypeDefinition definition) {
        foreach (var interfaceNode in definition.Syntax.Interfaces ?? []) {
            AstTypeDefinition? interfaceDef = null;
            try {
                interfaceDef = definition.ResolveType(interfaceNode) as AstTypeDefinition;
            }
            catch (InvalidOperationException) {
                // An unresolved interface has no contract to check here.
            }
            if (interfaceDef is not null)
                yield return interfaceDef;
        }
    }

    private static IEnumerable<AstTypeDefinition> ImplementedInterfaces(AstTypeDefinition definition) {
        if (ResolvedBase(definition) is { Form: TypeDeclarationForm.Interface } baseInterface)
            yield return baseInterface;
        foreach (var interfaceDef in ResolvedInterfaces(definition))
            yield return interfaceDef;
    }

    private static bool HasExecutableBody(Node? body) =>
        body is not null && body is not Block { Nodes.Count: 0 };

    private static bool HasConcreteMethod(AstTypeDefinition type, string name, IParameter[] parameters) {
        for (var current = type; current is not null; current = ResolvedBase(current)) {
            if (current.Form is TypeDeclarationForm.Interface or TypeDeclarationForm.Enum)
                break;
            foreach (var method in current.DeclaredMethods.OfType<AstMethodDefinition>()) {
                if (ReferenceEquals(method.DeclaringTypeDefinition, current)
                    && !method.IsStatic && method.AccessModifier == AccessModifier.Public
                    && string.Equals(method.Name, name, StringComparison.Ordinal)
                    && ParametersMatch(method.Parameters.ToArray(), parameters)
                    && HasExecutableBody(method.DefinitionNode.Body))
                    return true;
            }
        }
        return false;
    }

    private static bool ParametersMatch(IParameter[] left, IParameter[] right) {
        if (left.Length != right.Length)
            return false;
        for (var i = 0; i < left.Length; i++)
            if (!TypeDefinitionExtensions.IsSameType(left[i].ParameterTypeDefinition, right[i].ParameterTypeDefinition))
                return false;
        return true;
    }

    private static bool HasConcreteProperty(AstTypeDefinition type, string name) {
        for (var current = type; current is not null; current = ResolvedBase(current)) {
            if (current.Form is TypeDeclarationForm.Interface or TypeDeclarationForm.Enum)
                break;
            if (current.DeclaredProperties.Any(p =>
                ReferenceEquals(p.DeclaringTypeDefinition, current) && !p.IsStatic
                && p.AccessModifier == AccessModifier.Public
                && string.Equals(p.Name, name, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    private static bool HasDefaultElsewhere(
        AstTypeDefinition type, AstTypeDefinition contract, string name, IParameter[] parameters) {
        var seen = new HashSet<AstTypeDefinition>();
        foreach (var iface in AllInterfaces(type)) {
            if (ReferenceEquals(iface, contract) || !seen.Add(iface))
                continue;
            foreach (var method in iface.Methods.OfType<AstMethodDefinition>()) {
                if (ReferenceEquals(method.DeclaringTypeDefinition, iface)
                    && !method.IsStatic && method.AccessModifier == AccessModifier.Public
                    && string.Equals(method.Name, name, StringComparison.Ordinal)
                    && ParametersMatch(method.Parameters.ToArray(), parameters)
                    && HasExecutableBody(method.DefinitionNode.Body))
                    return true;
            }
        }
        return false;
    }

    private static bool HasDefaultPropertyElsewhere(
        AstTypeDefinition type, AstTypeDefinition contract, string name) {
        var seen = new HashSet<AstTypeDefinition>();
        foreach (var iface in AllInterfaces(type)) {
            if (ReferenceEquals(iface, contract) || !seen.Add(iface))
                continue;
            if (iface.Properties.OfType<AstPropertyDefinition>().Any(p =>
                ReferenceEquals(p.DeclaringTypeDefinition, iface) && !p.IsStatic
                && p.AccessModifier == AccessModifier.Public
                && string.Equals(p.Name, name, StringComparison.Ordinal)
                && p.Definition.Getter?.Body is not null))
                return true;
        }
        return false;
    }

    private static IEnumerable<AstTypeDefinition> AllInterfaces(AstTypeDefinition type) {
        var seen = new HashSet<AstTypeDefinition>();
        var list = new List<AstTypeDefinition>();
        void Visit(ITypeDefinition definition) {
            if (definition is not AstTypeDefinition iface || !seen.Add(iface))
                return;
            list.Add(iface);
            if (ResolvedBase(iface) is { Form: TypeDeclarationForm.Interface } baseInterface)
                Visit(baseInterface);
            foreach (var parent in ResolvedInterfaces(iface))
                Visit(parent);
        }
        for (var current = type; current is not null; current = ResolvedBase(current)) {
            if (current.Form is TypeDeclarationForm.Interface)
                break;
            if (ResolvedBase(current) is { Form: TypeDeclarationForm.Interface } baseInterface)
                Visit(baseInterface);
            foreach (var iface in ResolvedInterfaces(current))
                Visit(iface);
        }
        return list;
    }

    private static bool IsNamed(Node node, string name) {
        string? spelled;
        if (node is NamedTypeReference named)
            spelled = named.FullName;
        else if (node is TypeReference reference)
            spelled = reference.TypeName;
        else
            spelled = null;
        if (spelled is null)
            return false;
        var alias = name switch {
            "bool" => "Boolean",
            "int" => "Int32",
            "string" => "String",
            "object" => "Object",
            _ => name,
        };
        return spelled == name || spelled == "System." + alias || spelled.EndsWith("." + name, StringComparison.Ordinal)
            || spelled == alias || spelled.EndsWith("." + alias, StringComparison.Ordinal);
    }
}

/// <summary>
/// ITypeOperator implementation backed by a MethodDefinitionNode AST marked as an operator.
/// </summary>
internal sealed class AstOperatorDefinition(OperatorKind kind, ITypeMethod method) : ITypeOperator {
    public OperatorKind Kind => kind;
    public ITypeDefinition DeclaringTypeDefinition => method.DeclaringTypeDefinition;
    public IEnumerable<IParameter> Parameters => method.Parameters;
    public ITypeDefinition ResultTypeDefinition => method.MemberTypeDefinition;
    public ITypeMethod? Method => method;
}

/// <summary>
/// ITypeConversion implementation backed by a MethodDefinitionNode AST marked as a conversion.
/// </summary>
internal sealed class AstConversionDefinition(ConversionOperatorKind kind, AstMethodDefinition method) : ITypeConversion {
    public ConversionOperatorKind Kind => kind;
    public ITypeDefinition SourceTypeDefinition => method.Parameters.Single().ParameterTypeDefinition;
    public ITypeDefinition ResultTypeDefinition => method.MemberTypeDefinition;
    public ITypeMethod? Method => method;
}

/// <summary>
/// ITypeField implementation backed by a FieldDefinitionNode AST.
/// </summary>
public sealed class AstFieldDefinition : ITypeField {
    private readonly FieldDefinitionNode _node;
    private readonly AstTypeDefinition _declaring;
    private readonly Lazy<ITypeDefinition> _fieldType;

    internal AstFieldDefinition(FieldDefinitionNode node, AstTypeDefinition declaring) {
        _node = node;
        _declaring = declaring;
        _fieldType = new(() => declaring.ResolveType(node.FieldType));
    }

    public string Name => _node.Name;
    public ITypeDefinition MemberTypeDefinition => _fieldType.Value;
    public ITypeDefinition DeclaringTypeDefinition => _declaring;
    public IEnumerable<IParameter> Parameters => [];

    public FieldDefinitionNode Definition => _node;

    public MemberKind Kind => MemberKind.Field;

    public AccessModifier AccessModifier => _node.AccessModifier;
    public LifetimeModifier LifetimeModifier => _node.IsStatic ? LifetimeModifier.Static : LifetimeModifier.Instance;
    public bool IsStatic => _node.IsStatic;

    public Mutability Mutability => _node.Mutability;
}

/// <summary>
/// Utility class to resolve AST type reference nodes to ITypeDefinition.
/// </summary>
public static class AstTypeReferenceResolver {
    internal static ITypeDefinition Resolve(
        Node typeNode,
        ITypeNameLookup resolver,
        ITypeSystem system,
        ITypeDefinition? enclosing = null) {
        return TryResolve(typeNode, resolver, system, enclosing)
            ?? throw new InvalidOperationException(
                $"Type with name '{TypeNameOf(typeNode)}' not found.");
    }

    internal static ITypeDefinition ResolveInMethod(
        Node typeNode,
        ITypeNameLookup resolver,
        ITypeSystem system,
        AstMethodDefinition method) {
        return TryResolveInMethod(typeNode, resolver, system, method)
            ?? throw new InvalidOperationException(
                $"Type with name '{TypeNameOf(typeNode)}' not found.");
    }

    public static ITypeDefinition? TryResolve(
        Node typeNode,
        ITypeNameLookup resolver,
        ITypeSystem system,
        ITypeDefinition? enclosing = null) =>
        TryResolveCore(typeNode, resolver, system, enclosing, method: null);

    internal static ITypeDefinition? TryResolveInMethod(
        Node typeNode,
        ITypeNameLookup resolver,
        ITypeSystem system,
        AstMethodDefinition method) =>
        TryResolveCore(typeNode, resolver, system, method.DeclaringTypeDefinition, method);

    private static ITypeDefinition? TryResolveCore(
        Node typeNode,
        ITypeNameLookup resolver,
        ITypeSystem system,
        ITypeDefinition? enclosing,
        AstMethodDefinition? method) {
        if (typeNode is CollectionTypeReference collection)
            return ResolveCollection(collection, resolver, system, enclosing, method);
        if (typeNode is MapTypeReference map)
            return ResolveMap(map, resolver, system, enclosing, method);
        if (typeNode is UnionTypeReference union)
            return ResolveUnion(union, resolver, system, enclosing, method);
        if (typeNode is OptionalTypeReference optional)
            return ResolveOptional(optional, resolver, system, enclosing, method);
        if (typeNode is NamedTypeReference named)
            return ResolveNamed(named, resolver, system, enclosing, method);
        if (typeNode is TypeDefinitionReference declared)
            return declared.TypeDefinition;
        if (typeNode is TypeReference reference) {
            if (method is not null && method.TryResolveGenericParameter(reference.TypeName) is { } methodParameter)
                return methodParameter;
            if (enclosing is AstTypeDefinition enclosingType) {
                if (enclosingType.TrySubstitute(reference.TypeName) is { } substituted)
                    return substituted;
                foreach (var genericParameter in enclosingType.GenericParameters) {
                    if (string.Equals(genericParameter.Name, reference.TypeName, StringComparison.Ordinal))
                        return new AstGenericParameterTypeDefinition(genericParameter, enclosingType);
                }
            }
            return ResolveByName(reference.TypeName, resolver, system);
        }
        return DeclaredTypeVocabulary.Word(system, "object");
    }

    private static string TypeNameOf(Node typeNode) => typeNode switch {
        NamedTypeReference named => named.FullName,
        TypeReference tr => tr.TypeName,
        _ => typeNode.ToString() ?? typeNode.GetType().Name
    };

    private static ITypeDefinition? ResolveNamed(
        NamedTypeReference named,
        ITypeNameLookup resolver,
        ITypeSystem system,
        ITypeDefinition? enclosing,
        AstMethodDefinition? method) {
        if (named.TypeArguments is { Count: > 0 } args) {
            var resolvedArgs = new ITypeDefinition[args.Count];
            ITypeDefinition? open = null;
            for (var i = 0; i < args.Count; i++) {
                var resolved = TryResolveCore(args[i], resolver, system, enclosing, method);
                if (resolved is null && !TryCollectionKind(named.TypeName, out _)) {
                    // DomainResult<T> inside the open definition: T is that definition's parameter,
                    // not a separate type. An unknown name still fails.
                    open ??= LookupOpenGeneric(named, args.Count, resolver);
                    resolved = open is null ? null : TypeParameterOf(open, args[i]);
                }
                if (resolved is null)
                    return null;
                resolvedArgs[i] = resolved;
            }
            // A closed collection follows its argument (#998 T12c, owner ruling 13): a declared one makes it the
            // analysis layer's, a CLR one leaves it C#'s.
            if (args.Count == 1 && TryCollectionKind(named.TypeName, out var kind))
                return CloseCollection(resolvedArgs[0], kind);
            return CloseNamed(named, resolvedArgs, resolver, system, enclosing);
        }

        return LookupNamed(named, resolver, system, enclosing, allowTypeParameter: true, method);
    }

    private static ITypeDefinition? LookupNamed(
        NamedTypeReference named,
        ITypeNameLookup resolver,
        ITypeSystem system,
        ITypeDefinition? enclosing,
        bool allowTypeParameter,
        AstMethodDefinition? method = null) {
        if (named.Namespace is null
            && string.Equals(named.TypeName, "void", StringComparison.OrdinalIgnoreCase))
            return system.Resolve("System.Void");

        if (allowTypeParameter && method is not null && named.Namespace is null
            && method.TryResolveGenericParameter(named.TypeName) is { } methodParameter)
            return methodParameter;

        if (allowTypeParameter && enclosing is not null && named.Namespace is null) {
            // A closed view's own argument overrides the open parameter scan:
            // `T` inside `Box<Widget>` is `Widget`, not the open `T`.
            if (enclosing is AstTypeDefinition closed
                && closed.TrySubstitute(named.TypeName) is { } substituted)
                return substituted;
            foreach (var genericParameter in enclosing.GenericParameters) {
                if (string.Equals(genericParameter.Name, named.TypeName, StringComparison.Ordinal))
                    return new AstGenericParameterTypeDefinition(genericParameter, enclosing);
            }
        }

        return resolver.Lookup(named.FullName)
            ?? (named.Namespace is not null ? resolver.Lookup(named.TypeName) : null);
    }

    private static ITypeDefinition? CloseNamed(
        NamedTypeReference named,
        ITypeDefinition[] args,
        ITypeNameLookup resolver,
        ITypeSystem system,
        ITypeDefinition? enclosing) {
        // A scope that declares an arity key as an already-constructed CLR generic
        // (the VM's DomainResult`1 -> DomainResult<object>) is the answer itself: closing
        // it again over the argument types would rebuild a different closed type.
        if (LookupConstructedGeneric(named, args.Length, resolver) is { } constructed)
            return constructed;

        var open = LookupOpenGeneric(named, args.Length, resolver);
        if (open is null) {
            // The analysis' own declaration answers its name first: `Action<int>` beside a declared non-generic `Action`
            // is never the host's Action`1. It is an error, which the type pass reports at the reference
            // (DeclaredWithAnotherArity; owner, 2026-11-20). The declaration stays the reference's answer so that a
            // later read of a member typed this way has a definition to read: answering no type made that read throw
            // out of the analysis, and the diagnostic was lost with it.
            var bare = LookupNamed(named, resolver, system, enclosing, allowTypeParameter: false);
            open = bare is AstTypeDefinition ? bare : LookupClrOpenGeneric(named, args.Length, resolver) ?? bare;
        }
        if (open is null)
            return null;
        return CloseGeneric(open, args);
    }

    /// <summary>The analysis' own declaration a generic name spells with a number of type arguments it does not declare
    /// (<c>Action&lt;int&gt;</c> beside a declared non-generic <c>Action</c>; C#'s CS0308 and CS0305), else null. The
    /// same lookups, in the same order, as <see cref="CloseNamed"/>, which answers that declaration for it; the type
    /// pass reports the error.</summary>
    public static AstTypeDefinition? DeclaredWithAnotherArity(
        NamedTypeReference named,
        ITypeNameLookup resolver,
        ITypeSystem system) {
        if (named.TypeArguments is not { Count: > 0 } args)
            return null;
        if (args.Count == 1 && TryCollectionKind(named.TypeName, out _))
            return null;
        if (LookupConstructedGeneric(named, args.Count, resolver) is not null
            || LookupOpenGeneric(named, args.Count, resolver) is not null)
            return null;
        return LookupNamed(named, resolver, system, enclosing: null, allowTypeParameter: false) as AstTypeDefinition;
    }

    private static ITypeDefinition? TypeParameterOf(ITypeDefinition open, Node argument) {
        if (argument is not NamedTypeReference named || named.Namespace is not null || named.TypeArguments is { Count: > 0 })
            return null;
        foreach (var parameter in open.GenericParameters) {
            if (string.Equals(parameter.Name, named.TypeName, StringComparison.Ordinal))
                return new AstGenericParameterTypeDefinition(parameter, open);
        }
        return null;
    }

    private static ITypeDefinition? LookupConstructedGeneric(
        NamedTypeReference named,
        int arity,
        ITypeNameLookup resolver) {
        if (arity <= 0)
            return null;

        if (AsConstructedClr(resolver.Lookup(AstTypeRegistry.Key(named.FullName, arity))) is { } full)
            return full;
        return named.FullName == named.TypeName
            ? null
            : AsConstructedClr(resolver.Lookup(AstTypeRegistry.Key(named.TypeName, arity)));
    }

    private static ITypeDefinition? AsConstructedClr(ITypeDefinition? definition) =>
        // Only a CLR definition is accepted: an AST definition also reports a constructed RuntimeType
        // (IDictionary<,>), but it closes through its own substitution map.
        definition is ClrTypeDefinition { RuntimeType: { IsConstructedGenericType: true, ContainsGenericParameters: false } }
            ? definition
            : null;

    private static ITypeDefinition? LookupOpenGeneric(
        NamedTypeReference named,
        int arity,
        ITypeNameLookup resolver) {
        if (arity <= 0)
            return null;

        // Only the analysis' own generic declaration answers here. A constructed CLR hit on `Name`1` was taken by
        // LookupConstructedGeneric before this, and the host's open generic is asked after the bare name
        // (LookupClrOpenGeneric), so neither is closed a second time.
        var fullKey = AstTypeRegistry.Key(named.FullName, arity);
        if (resolver.Lookup(fullKey) is AstTypeDefinition full)
            return full;
        if (named.FullName == named.TypeName)
            return null;

        var shortKey = AstTypeRegistry.Key(named.TypeName, arity);
        return resolver.Lookup(shortKey) as AstTypeDefinition;
    }

    /// <summary>The CLR's open generic of this name and arity (<c>Action`1</c> for <c>Action&lt;int&gt;</c>), asked through
    /// the scope before the bare name is (#998 S2): the non-generic type of the same name is a different type, and a
    /// type that exists only with arguments (<c>Dictionary</c>) has no bare name at all. An arity key names only an
    /// open generic, so any CLR answer to it is one.</summary>
    private static ITypeDefinition? LookupClrOpenGeneric(
        NamedTypeReference named,
        int arity,
        ITypeNameLookup resolver) =>
        resolver.Lookup(AstTypeRegistry.Key(named.FullName, arity)) is ClrTypeDefinition open
            ? open
            : null;

    private static bool TryCollectionKind(string typeName, out CollectionKind kind) {
        switch (typeName) {
            case "List":
            case "IList":
            case "ICollection":
            case "IEnumerable":
            case "IReadOnlyList":
            case "IReadOnlyCollection":
                kind = CollectionKind.List;
                return true;
            case "HashSet":
            case "ISet":
                kind = CollectionKind.Set;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    internal static ITypeDefinition CloseCollection(
        ITypeDefinition element,
        CollectionKind kind) {
        if (element is AstTypeDefinition or AstCollectionTypeDefinition or AstGenericParameterTypeDefinition)
            return new AstCollectionTypeDefinition(element, kind);

        var elementClrType = element.GetRuntimeTypeOrThrow();
        var collectionClrType = kind switch {
            CollectionKind.Array => elementClrType.MakeArrayType(),
            CollectionKind.List => typeof(List<>).MakeGenericType(elementClrType),
            CollectionKind.Set => typeof(HashSet<>).MakeGenericType(elementClrType),
            _ => typeof(IEnumerable<>).MakeGenericType(elementClrType)
        };
        return ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(collectionClrType);
    }

    internal static ITypeDefinition CloseGeneric(
        ITypeDefinition open,
        ITypeDefinition[] args) {
        // An AST generic closes through its own substitution map; the CLR branch below
        // would otherwise close it through its RuntimeType (IDictionary<,> for 2-arity).
        if (open is AstTypeDefinition astOpen)
            return astOpen.Close(args);
        if (open is not IClrTypeDefinition clrOpen)
            return open;

        var runtimeType = clrOpen.RuntimeType;
        var definition = runtimeType.IsGenericTypeDefinition
            ? runtimeType
            : runtimeType.IsGenericType ? runtimeType.GetGenericTypeDefinition() : null;
        if (definition is null || definition.GetGenericArguments().Length != args.Length)
            return open;

        var clrArgs = new Type[args.Length];
        for (var i = 0; i < args.Length; i++)
            clrArgs[i] = args[i].GetRuntimeType() ?? typeof(object);
        var closed = ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(definition.MakeGenericType(clrArgs));
        return args.Any(ContainsOpenGenericParameter) && open is ITypeDefinition openDefinition
            ? new ClrGenericTypePattern(openDefinition, args, closed)
            : closed;
    }

    internal static bool ContainsOpenGenericParameter(ITypeDefinition type) => type switch {
        AstGenericParameterTypeDefinition => true,
        AstCollectionTypeDefinition collection => ContainsOpenGenericParameter(collection.ElementType),
        AstTypeDefinition ast => ast.IsClosedGeneric
            && ast.ClosedTypeArguments?.Any(ContainsOpenGenericParameter) == true,
        ClrGenericTypePattern pattern => pattern.TypeArguments.Any(ContainsOpenGenericParameter),
        _ => false,
    };

    private static ITypeDefinition ResolveOptional(
        OptionalTypeReference opt,
        ITypeNameLookup resolver,
        ITypeSystem system,
        ITypeDefinition? enclosing,
        AstMethodDefinition? method) {
        var innerType = TryResolveCore(opt.InnerType, resolver, system, enclosing, method)
            ?? throw new InvalidOperationException(
                $"Type with name '{TypeNameOf(opt.InnerType)}' not found.");
        if (IsUnconstrainedGenericParameter(opt.InnerType, enclosing, method))
            return innerType;
        var innerClrType = innerType.GetRuntimeTypeOrThrow();

        if (!innerClrType.IsValueType || Nullable.GetUnderlyingType(innerClrType) != null)
            return innerType;

        var nullableType = typeof(Nullable<>).MakeGenericType(innerClrType);
        return ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(nullableType);
    }

    /// <summary>An unconstrained generic parameter's <c>T?</c> is the annotated type T, never
    /// <c>Nullable&lt;T&gt;</c>; the reader records no constraints, so any owner parameter reference
    /// stays unconstrained.</summary>
    private static bool IsUnconstrainedGenericParameter(
        Node typeNode, ITypeDefinition? enclosing, AstMethodDefinition? method = null) {
        var name = typeNode switch {
            TypeReference reference => reference.TypeName,
            NamedTypeReference { Namespace: null, TypeArguments: null or { Count: 0 } } named => named.TypeName,
            _ => null,
        };
        if (name is null)
            return false;
        if (method is not null
            && method.DefinitionNode.GenericParameters?.Any(parameter => string.Equals(parameter.Name, name, StringComparison.Ordinal)) == true)
            return true;
        return enclosing is AstTypeDefinition owner
            && owner.GenericParameters.Any(parameter => string.Equals(parameter.Name, name, StringComparison.Ordinal));
    }

    private static ITypeDefinition? ResolveByName(
        string name, ITypeNameLookup resolver, ITypeSystem system) {
        if (string.Equals(name, "void", StringComparison.OrdinalIgnoreCase))
            return system.Resolve("System.Void");
        return resolver.Lookup(name);
    }

    private static ITypeDefinition ResolveCollection(
        CollectionTypeReference col,
        ITypeNameLookup resolver,
        ITypeSystem system,
        ITypeDefinition? enclosing,
        AstMethodDefinition? method) {
        var elementType = TryResolveCore(col.ElementType, resolver, system, enclosing, method)
            ?? throw new InvalidOperationException(
                $"Type with name '{TypeNameOf(col.ElementType)}' not found.");
        return CloseCollection(elementType, col.Kind);
    }

    private static ClrTypeDefinition ResolveMap(
        MapTypeReference map,
        ITypeNameLookup resolver,
        ITypeSystem system,
        ITypeDefinition? enclosing,
        AstMethodDefinition? method) {
        var keyType = TryResolveCore(map.KeyType, resolver, system, enclosing, method)
            ?? throw new InvalidOperationException(
                $"Type with name '{TypeNameOf(map.KeyType)}' not found.");
        var valueType = TryResolveCore(map.ValueType, resolver, system, enclosing, method)
            ?? throw new InvalidOperationException(
                $"Type with name '{TypeNameOf(map.ValueType)}' not found.");

        var dictType = typeof(Dictionary<,>).MakeGenericType(
            keyType.GetRuntimeTypeOrThrow(),
            valueType.GetRuntimeTypeOrThrow()
        );
        return ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(dictType);
    }

    private static ITypeDefinition ResolveUnion(
        UnionTypeReference union,
        ITypeNameLookup resolver,
        ITypeSystem system,
        ITypeDefinition? enclosing,
        AstMethodDefinition? method) {
        if (union.Options.Count == 0) {
            return DeclaredTypeVocabulary.Object(system, "a union type with no options");
        }

        var optionTypes = union.Options.Select(option =>
            TryResolveCore(option, resolver, system, enclosing, method)
                ?? throw new InvalidOperationException(
                    $"Type with name '{TypeNameOf(option)}' not found.")).ToArray();
        var firstRuntimeType = optionTypes[0].GetRuntimeTypeOrThrow();

        // Preserve precision only when all options collapse to the same CLR runtime type.
        var allSameRuntimeType = optionTypes.All(type => type.GetRuntimeTypeOrThrow() == firstRuntimeType);
        return allSameRuntimeType
            ? optionTypes[0]
            : DeclaredTypeVocabulary.Object(system, "a union whose options are different runtime types");
    }
}

/// <summary>
/// The definitions an AST declaration needs from the analysis' own type system (#998 T12c): C#'s <c>object</c>,
/// <c>int</c> and <c>void</c> under the C# target, and the target's own words otherwise. A declaration under a target
/// that binds none fails closed, naming the declaration that needed it; it never invents a CLR type.
/// </summary>
internal static class DeclaredTypeVocabulary {
    /// <summary>The definition the first system down <paramref name="system"/>'s target chain binds <paramref name="word"/>
    /// to: a layer's words are its own (the domain binds Text, not object), and what it does not own its target answers,
    /// so a domain session's declarations take C#'s object while a ledger, with no word and no target, gives none.</summary>
    public static ITypeDefinition? Word(ITypeSystem system, string word) {
        for (var current = system; current is not null; current = current.Target) {
            if (current.Bind(word) is { } definition)
                return definition;
        }
        return null;
    }

    public static ITypeDefinition Object(ITypeSystem system, string need) =>
        Word(system, "object") ?? throw Unbound(system, "object", need);

    public static ITypeDefinition Int(ITypeSystem system, string need) =>
        Word(system, "int") ?? throw Unbound(system, "int", need);

    public static ITypeDefinition Bool(ITypeSystem system, string need) =>
        Word(system, "bool") ?? throw Unbound(system, "bool", need);

    public static ITypeDefinition Void(ITypeSystem system, string need) =>
        system.Resolve("System.Void") ?? throw Unbound(system, "System.Void", need);

    private static InvalidOperationException Unbound(ITypeSystem system, string typeName, string need) =>
        new($"'{need}' needs the type '{typeName}', which the analysis type system ({system.GetType().Name}) does not bind.");
}

public sealed class AstCollectionTypeDefinition : ITypeDefinition, IClrTypeDefinition, IClrCollectionTypeDefinition {
    private readonly AstCollectionItemProperty _item;
    private readonly ITypeProperty? _count;
    private readonly ITypeProperty? _length;
    private readonly ITypeConstructor _ctor;
    private readonly ITypeConstructor _copy;
    private readonly ITypeMethod _add;
    private readonly ITypeMethod _addRange;
    private readonly ITypeMethod _toArray;
    private readonly ITypeMethod _remove;
    private readonly ITypeMethod _contains;

    internal AstCollectionTypeDefinition(ITypeDefinition element, CollectionKind kind) {
        ElementType = element;
        Kind = kind;
        _item = new AstCollectionItemProperty(this, element);
        var listType = typeof(System.Collections.IList);
        _count = ClrTypeDefinitionRegistry.Shared
            .GetTypeDefinition(listType)
            ?.Properties.FirstOrDefault(p => string.Equals(p.Name, "Count", StringComparison.Ordinal));
        _length = ClrTypeDefinitionRegistry.Shared
            .GetTypeDefinition(listType.MakeArrayType())
            ?.Properties.FirstOrDefault(p => string.Equals(p.Name, "Length", StringComparison.Ordinal));
        _ctor = new AstCollectionParameterlessConstructor(this);
        // new List<T>(items ?? new List<T>()) on a printed entity constructor.
        _copy = new AstCollectionCopyConstructor(this);
        _add = new AstCollectionAddMethod(this);
        _addRange = new AstCollectionAddRangeMethod(this);
        _toArray = new AstCollectionToArrayMethod(this);
        _remove = new AstCollectionRemoveMethod(this);
        _contains = new AstCollectionContainsMethod(this);
    }

    public ITypeDefinition ElementType { get; }
    public CollectionKind Kind { get; }
    public string Name => Kind == CollectionKind.Array ? $"{ElementType.Name}[]" : $"List<{ElementType.Name}>";
    public string? Namespace => null;
    public AccessModifier AccessModifier => AccessModifier.Public;
    public ITypeDefinition? BaseType => null;
    public IEnumerable<ITypeDefinition> Interfaces => [];
    public IEnumerable<IParameter> GenericParameters => [];
    public IEnumerable<ITypeMember> Members {
        get {
            var members = new List<ITypeMember> { _item };
            if (_count is not null)
                members.Add(_count);
            if (Kind == CollectionKind.Array && _length is not null)
                members.Add(_length);
            members.Add(_ctor);
            members.Add(_copy);
            members.Add(_add);
            if (Kind != CollectionKind.Array) {
                members.Add(_addRange);
                members.Add(_toArray);
                members.Add(_remove);
                members.Add(_contains);
            }
            return members;
        }
    }
    public IEnumerable<ITypeField> Fields => [];
    public IEnumerable<ITypeProperty> Properties {
        get {
            var properties = new List<ITypeProperty> { _item };
            if (_count is not null)
                properties.Add(_count);
            if (Kind == CollectionKind.Array && _length is not null)
                properties.Add(_length);
            return properties;
        }
    }
    public IEnumerable<ITypeMethod> Methods => Kind == CollectionKind.Array
        ? [_add]
        : [_add, _addRange, _toArray, _remove, _contains];
    public IEnumerable<ITypeConstructor> Constructors => [_ctor, _copy];
    public IEnumerable<ITypeOperator> Operators => [];
    IEnumerable<ITypeConversion> ITypeDefinition.Conversions => [];

    /// <summary>
    /// Two synthetic collections of one kind and element are the same type: each resolve builds a fresh instance, so
    /// reference equality alone never matches an omitted collection argument. A nested collection compares by this
    /// notion again (its name does not carry its element's namespace).
    /// </summary>
    /// <summary>A synthetic collection follows its element (#998 T12c, owner ruling 13): an element an analysis layer
    /// owns (a declared type, or a collection over one) makes the collection that layer's; any other element leaves it
    /// the neutral CLR system's, so it is the same type across analyses (owner ruling 2026-12-17).</summary>
    public ITypeSystem System => ElementType.System is Poly.AbstractSyntax.Analysis.AnalysisTypeSystem layer
        ? layer
        : ClrTypeSystem.Shared;
    string IClrCollectionTypeDefinition.CollectionShape => Kind.ToString();
    public Type RuntimeType => typeof(System.Collections.IList);
}

/// <summary>Parameterless constructor for a synthetic collection type.</summary>
public sealed class AstCollectionParameterlessConstructor : ITypeConstructor {
    private readonly AstCollectionTypeDefinition _declaring;

    internal AstCollectionParameterlessConstructor(AstCollectionTypeDefinition declaring) {
        _declaring = declaring;
    }

    public string Name => _declaring.Name;
    public ITypeDefinition MemberTypeDefinition => _declaring;
    public ITypeDefinition DeclaringTypeDefinition => _declaring;
    public MemberKind Kind => MemberKind.Constructor;
    public IEnumerable<IParameter> Parameters => [];
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Instance;
    public Mutability Mutability => Mutability.Mutable;
}

/// <summary><c>new List&lt;T&gt;(items)</c> for a synthetic collection type.</summary>
public sealed class AstCollectionCopyConstructor : ITypeConstructor {
    private readonly AstCollectionTypeDefinition _declaring;

    internal AstCollectionCopyConstructor(AstCollectionTypeDefinition declaring) {
        _declaring = declaring;
    }

    public string Name => _declaring.Name;
    public ITypeDefinition MemberTypeDefinition => _declaring;
    public ITypeDefinition DeclaringTypeDefinition => _declaring;
    public MemberKind Kind => MemberKind.Constructor;
    public IEnumerable<IParameter> Parameters => [new AstCollectionSourceParameter(_declaring)];
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Instance;
    public Mutability Mutability => Mutability.Mutable;
}

/// <summary>The source sequence of <c>new List&lt;T&gt;(items)</c>.</summary>
internal sealed class AstCollectionSourceParameter(AstCollectionTypeDefinition source) : IParameter {
    public int Position => 0;
    public string Name => "collection";
    public ITypeDefinition ParameterTypeDefinition => source;
    public bool IsOptional => false;
    public object? DefaultValue => null;
}

/// <summary><c>Add(X)</c> on a synthetic collection type. Its <c>object</c> argument and its <c>void</c> result are the
/// analysis system's words (#998 T12c): <c>DomainResult.Value</c> is object, so Add still has to accept the entity.</summary>
internal sealed class AstCollectionAddMethod(AstCollectionTypeDefinition declaring) : ITypeMethod {
    private readonly Lazy<ITypeDefinition> _returnType =
        new(() => DeclaredTypeVocabulary.Void(declaring.System, $"'{declaring.Name}' Add"));
    private readonly Lazy<IParameter> _parameter = new(() => new AstCollectionElementParameter(
        DeclaredTypeVocabulary.Object(declaring.System, $"'{declaring.Name}' Add")));

    public string Name => "Add";
    public ITypeDefinition MemberTypeDefinition => _returnType.Value;
    public ITypeDefinition DeclaringTypeDefinition => declaring;
    public MemberKind Kind => MemberKind.Method;
    public IEnumerable<IParameter> Parameters => [_parameter.Value];
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Instance;
    public bool IsStatic => false;
    public Mutability Mutability => Mutability.Mutable;
}

/// <summary><c>AddRange(items)</c> on a synthetic collection type: appends every element of another
/// synthetic collection of the same element type, the in-place restore shape.</summary>
internal sealed class AstCollectionAddRangeMethod(AstCollectionTypeDefinition declaring) : ITypeMethod {
    private readonly Lazy<ITypeDefinition> _returnType =
        new(() => DeclaredTypeVocabulary.Void(declaring.System, $"'{declaring.Name}' AddRange"));
    private readonly Lazy<IParameter> _parameter = new(() => new AstCollectionSourceParameter(declaring));

    public string Name => "AddRange";
    public ITypeDefinition MemberTypeDefinition => _returnType.Value;
    public ITypeDefinition DeclaringTypeDefinition => declaring;
    public MemberKind Kind => MemberKind.Method;
    public IEnumerable<IParameter> Parameters => [_parameter.Value];
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Instance;
    public bool IsStatic => false;
    public Mutability Mutability => Mutability.Mutable;
}

/// <summary><c>ToArray()</c> on a synthetic collection type.</summary>
internal sealed class AstCollectionToArrayMethod(AstCollectionTypeDefinition declaring) : ITypeMethod {
    private readonly Lazy<ITypeDefinition> _returnType =
        new(() => new AstCollectionTypeDefinition(declaring.ElementType, CollectionKind.Array));

    public string Name => "ToArray";
    public ITypeDefinition MemberTypeDefinition => _returnType.Value;
    public ITypeDefinition DeclaringTypeDefinition => declaring;
    public MemberKind Kind => MemberKind.Method;
    public IEnumerable<IParameter> Parameters => [];
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Instance;
    public bool IsStatic => false;
    public Mutability Mutability => Mutability.Mutable;
}

/// <summary><c>Remove(X)</c> on a synthetic list: removes the first equal element and answers whether one was removed.</summary>
internal sealed class AstCollectionRemoveMethod(AstCollectionTypeDefinition declaring) : ITypeMethod {
    private readonly Lazy<ITypeDefinition> _returnType =
        new(() => DeclaredTypeVocabulary.Bool(declaring.System, $"'{declaring.Name}' Remove"));
    private readonly Lazy<IParameter> _parameter = new(() => new AstCollectionElementParameter(
        DeclaredTypeVocabulary.Object(declaring.System, $"'{declaring.Name}' Remove")));

    public string Name => "Remove";
    public ITypeDefinition MemberTypeDefinition => _returnType.Value;
    public ITypeDefinition DeclaringTypeDefinition => declaring;
    public MemberKind Kind => MemberKind.Method;
    public IEnumerable<IParameter> Parameters => [_parameter.Value];
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Instance;
    public bool IsStatic => false;
    public Mutability Mutability => Mutability.Mutable;
}

/// <summary><c>Contains(X)</c> on a synthetic list: answers whether an equal element is present.</summary>
internal sealed class AstCollectionContainsMethod(AstCollectionTypeDefinition declaring) : ITypeMethod {
    private readonly Lazy<ITypeDefinition> _returnType =
        new(() => DeclaredTypeVocabulary.Bool(declaring.System, $"'{declaring.Name}' Contains"));
    private readonly Lazy<IParameter> _parameter = new(() => new AstCollectionElementParameter(
        DeclaredTypeVocabulary.Object(declaring.System, $"'{declaring.Name}' Contains")));

    public string Name => "Contains";
    public ITypeDefinition MemberTypeDefinition => _returnType.Value;
    public ITypeDefinition DeclaringTypeDefinition => declaring;
    public MemberKind Kind => MemberKind.Method;
    public IEnumerable<IParameter> Parameters => [_parameter.Value];
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Instance;
    public bool IsStatic => false;
    public Mutability Mutability => Mutability.Mutable;
}

/// <summary>The element parameter of <c>Add(X)</c>.</summary>
internal sealed class AstCollectionElementParameter(ITypeDefinition element) : IParameter {
    public int Position => 0;
    public string Name => "item";
    public ITypeDefinition ParameterTypeDefinition => element;
    public bool IsOptional => false;
    public object? DefaultValue => null;
}

internal sealed class AstGenericParameterTypeDefinition : ITypeDefinition, IClrTypeDefinition {
    public AstGenericParameterTypeDefinition(IParameter parameter, ITypeDefinition declaringType, string? ownerKey = null)
        : this(parameter.Name, declaringType, ownerKey) {
    }

    public AstGenericParameterTypeDefinition(string name, ITypeDefinition declaringType, string? ownerKey = null) {
        Name = name;
        DeclaringType = declaringType;
        OwnerKey = ownerKey;
    }

    public string Name { get; }
    public ITypeDefinition DeclaringType { get; }

    /// <summary>Distinguishes a method-level type parameter from a type-level one of the same name; null for a
    /// type-level parameter (and for a definition built without a declaring member).</summary>
    public string? OwnerKey { get; }
    public string? Namespace => null;
    public AccessModifier AccessModifier => AccessModifier.Public;
    public ITypeDefinition? BaseType => null;
    public IEnumerable<ITypeDefinition> Interfaces => [];
    public IEnumerable<IParameter> GenericParameters => [];
    public IEnumerable<ITypeMember> Members => [];
    public IEnumerable<ITypeField> Fields => [];
    public IEnumerable<ITypeProperty> Properties => [];
    public IEnumerable<ITypeMethod> Methods => [];
    public IEnumerable<ITypeConstructor> Constructors => [];
    public IEnumerable<ITypeOperator> Operators => [];
    IEnumerable<ITypeConversion> ITypeDefinition.Conversions => [];

    /// <summary>
    /// A generic parameter is its name on its declaring type. The definition holds no declaring member, so two
    /// method-level parameters of one name on one type are the same type here: a stated limitation, and no DSL
    /// construct declares a method-level type parameter.
    /// </summary>
    /// <summary>A generic parameter belongs to the system its declaring type does (#998 T12c, owner ruling 13).</summary>
    public ITypeSystem System => DeclaringType.System;

    public Type RuntimeType => typeof(object);
}

internal sealed class AstCollectionItemProperty : ITypeProperty {
    private readonly Lazy<IParameter> _index;

    public AstCollectionItemProperty(ITypeDefinition declaring, ITypeDefinition element) {
        MemberTypeDefinition = element;
        DeclaringTypeDefinition = declaring;
        _index = new(() => new AstIndexParameter(
            DeclaredTypeVocabulary.Int(declaring.System, $"the indexer of '{declaring.Name}'")));
    }

    public string Name => "Item";
    public ITypeDefinition MemberTypeDefinition { get; }
    public ITypeDefinition DeclaringTypeDefinition { get; }
    public MemberKind Kind => MemberKind.Indexer;
    public IEnumerable<IParameter> Parameters => [_index.Value];
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Instance;
    public Mutability Mutability => Mutability.Mutable;
}

internal sealed class AstIndexParameter(ITypeDefinition type) : IParameter {
    public int Position => 0;
    public string Name => "index";
    public ITypeDefinition ParameterTypeDefinition { get; } = type;
    public bool IsOptional => false;
    public object? DefaultValue => null;
}