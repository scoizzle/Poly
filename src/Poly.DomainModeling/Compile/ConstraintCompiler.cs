using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;
using Poly.Introspection.CommonLanguageRuntime;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Compile;

/// <summary>
/// Where a constraint contribution lands: a semantic anchor, not a method name.
/// Anchors resolve to every matching lowered method, so a renamed or added
/// create path cannot be silently missed.
/// </summary>
public abstract record ConstraintAnchor {
    /// <summary>
    /// The entity's <c>Create</c> factory. Create-in paths call this factory, so
    /// a guard here covers them; a target type's <c>Create{Nav}</c> method creates
    /// the nav's children and is not this anchor.
    /// </summary>
    public sealed record Create(bool AfterConstruction = false) : ConstraintAnchor;

    /// <summary>A named method on the target type, for a one-off anchor.</summary>
    public sealed record Named(string MethodName, bool AfterConstruction = false) : ConstraintAnchor;

    public override string ToString() => this switch {
        Create c => $"Create({SlotName(c.AfterConstruction)})",
        Named n => $"Named({n.MethodName}, {SlotName(n.AfterConstruction)})",
        _ => GetType().Name
    };

    private static string SlotName(bool after) => after ? "after" : "before";
}

/// <summary>
/// Compiles one domain constraint into AST, plus the parameters that AST
/// requires. Required, length, and pattern compile in the exporter with an
/// empty parameter list. A library compiler is how another constraint, such
/// as <c>unique</c>, joins the same produced method and names what it needs.
/// Core places the statements at the anchor, adds the supporting methods, and
/// threads the parameters marked for callers. The compiler does not walk
/// callers. <see cref="AssignObligations"/> names parameters an assign needs,
/// and <see cref="AfterApply"/> rewrites that assign once those parameters
/// are on the method.
/// </summary>
public interface IConstraintCompiler {
    string LibraryId { get; }

    /// <summary>True when <see cref="Compile"/> should run for this constraint.</summary>
    bool Applies(Constraint constraint);

    /// <summary>
    /// True when <see cref="Compile"/> contributes module AST or parameters. False is an
    /// intentional no-op for a constraint the module enforces outside its bodies (for example
    /// a minted unique identity whose existence guard is not emitted); core still calls
    /// <see cref="AssignObligations"/> so assign-time obligations are installed.
    /// </summary>
    bool NeedsContribution(ConstraintCompileRequest request) => true;

    ConstraintContribution Compile(ConstraintCompileRequest request);

    /// <summary>
    /// Parameters an assign of this constraint needs. Empty when the constraint
    /// has no assign-time obligation. Core installs them before
    /// <see cref="AfterApply"/>.
    /// </summary>
    IReadOnlyList<ConstraintContribution> AssignObligations(
        ConstraintCompileRequest request, TypeDefinitionNode type) => [];

    /// <summary>
    /// Rewrites the module after contributions are installed. The default
    /// returns <paramref name="module"/> unchanged.
    /// </summary>
    /// <param name="types">The analysis' type system, so a rewrite that mints nodes can state a resolved definition.</param>
    ModuleRewrite AfterApply(IReadOnlyList<TypeDefinitionNode> module, ITypeSystem? types = null) =>
        new(module, []);
}

/// <summary>
/// A module after <see cref="IConstraintCompiler.AfterApply"/>.
/// <see cref="Replaced"/> are bodies caches still hold by reference.
/// </summary>
public readonly record struct ModuleRewrite(
    IReadOnlyList<TypeDefinitionNode> Module,
    IReadOnlyList<(Node From, Node To)> Replaced);

/// <summary>
/// One property constraint on one entity, plus the produced parameters that
/// already stand for that property. <see cref="ParameterOn"/> returns the
/// signature parameter of the named method when the property is already an
/// argument there. The neutral request carries the analyzed domain and its
/// <see cref="AnalysisResult"/>, so a library compiler reads its own analysis
/// metadata through that seam instead of a storage-typed core slot.
/// </summary>
public sealed class ConstraintCompileRequest {
    private readonly IReadOnlyDictionary<string, Parameter> _parameters;

    public ConstraintCompileRequest(
        Entity entity,
        Property property,
        Constraint constraint,
        IReadOnlyDictionary<string, Parameter> parameters,
        ITypeSystem? types = null,
        Domain? domain = null,
        AnalysisResult? analysis = null) {
        Entity = entity;
        Property = property;
        Constraint = constraint;
        _parameters = parameters;
        Types = types;
        Domain = domain;
        Analysis = analysis;
    }

    /// <summary>The analysis' type system, so a compiler states a resolved definition instead of a CLR type.</summary>
    public ITypeSystem? Types { get; }

    /// <summary>The analyzed domain the request came from, when compiled by the pipeline.</summary>
    public Domain? Domain { get; }

    /// <summary>The analysis of <see cref="Domain"/>, when compiled by the pipeline.</summary>
    public AnalysisResult? Analysis { get; }

    /// <summary>A tree reference to <paramref name="type"/>: the type system's definition when its chain has the type,
    /// else the CLR host's own.</summary>
    public Node TypeReference(Type type) {
        ArgumentNullException.ThrowIfNull(type);
        return Types?.ClrDefinitionOf(type) is { } definition
            ? new TypeDefinitionReference(definition)
            : Poly.AbstractSyntax.Nodes.TypeReference.To(type);
    }

    public Entity Entity { get; }

    public Property Property { get; }

    public Constraint Constraint { get; }

    public Parameter? ParameterOn(string methodName) {
        ArgumentException.ThrowIfNullOrWhiteSpace(methodName);
        return _parameters.TryGetValue(methodName, out var parameter) ? parameter : null;
    }
}

/// <summary>
/// AST produced by compiling one constraint. <see cref="BeforeStatements"/> run
/// before the anchor method constructs; <see cref="AfterStatements"/> run before
/// its return. <see cref="ImpliedParameters"/> are inserted before the method's
/// first optional parameter and, when marked, threaded through its callers.
/// <see cref="SupportingMethods"/> are added to the same type; they are the
/// methods the statements call.
/// </summary>
public sealed record ConstraintContribution(
    string LibraryId,
    string TargetTypeName,
    ConstraintAnchor Anchor,
    IReadOnlyList<Node> BeforeStatements,
    IReadOnlyList<Node> AfterStatements,
    IReadOnlyList<ImpliedParameter> ImpliedParameters,
    IReadOnlyList<MethodDefinitionNode>? SupportingMethods = null) {
    /// <summary>Set by core to <c>Entity.Property (ConstraintKind)</c>, for diagnostics.</summary>
    public string? Provenance { get; init; }
}

/// <summary>
/// A parameter a compiled constraint needs and the domain did not name.
/// <see cref="ThreadToCallers"/> copies it onto every method that calls the
/// one it was injected into.
/// </summary>
public sealed record ImpliedParameter(string Name, Node Type, bool ThreadToCallers);