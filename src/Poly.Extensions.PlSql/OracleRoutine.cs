using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql;

/// <summary>What a call passes at one position. An argument has no type when it is the NULL literal, which converts to
/// anything and is never a conversion, or when the front end could not type it, which decides nothing.</summary>
internal readonly record struct OracleArgument {
    private OracleArgument(OracleType? type, bool isNull, object? constant) => (Type, IsNull, Constant) = (type, isNull, constant);

    public static OracleArgument Null { get; } = new(null, isNull: true, constant: null);

    /// <summary>An expression without a type. It is the default value.</summary>
    public static OracleArgument Unresolved => default;

    /// <summary>A typed expression, and its value when it is a constant. An anchor is not a type yet.</summary>
    public static OracleArgument Of(OracleType type, object? constant = null) {
        ArgumentNullException.ThrowIfNull(type);
        return type is OracleAnchorType ? Unresolved : new(type, isNull: false, constant);
    }

    public OracleType? Type { get; }
    public bool IsNull { get; }
    public object? Constant { get; }
}

/// <summary>Where a built-in can be called.</summary>
internal enum OracleRoutineContext {
    Anywhere,
    Sql,
    PlSql,
}

/// <summary>A definition that is no scalar type, so nothing converts to or from it: a package that declares built-ins, or
/// the result a procedure does not have.</summary>
internal sealed class OracleDefinition : ITypeDefinition {
    private OracleDefinition(string name) => Name = name;

    public static OracleDefinition Standard { get; } = new("STANDARD");
    public static OracleDefinition DbmsStandard { get; } = new("DBMS_STANDARD");
    public static OracleDefinition DbmsOutput { get; } = new("DBMS_OUTPUT");
    public static OracleDefinition NoValue { get; } = new("NO VALUE");
    /// <summary>What declares the routines of the source that is read.</summary>
    public static OracleDefinition Source { get; } = new("SOURCE");

    public string Name { get; }
    public ITypeSystem System => OracleTypeSystem.Shared;
    public string? Namespace => null;
    public ITypeDefinition? BaseType => null;
    public IEnumerable<ITypeDefinition> Interfaces => [];
    public IEnumerable<IParameter> GenericParameters => [];
    public IEnumerable<ITypeMember> Members => [];
    public IEnumerable<ITypeOperator> Operators => [];
    public IEnumerable<ITypeConversion> Conversions => [];
}

internal sealed record OracleParameter(int Position, string Name, ITypeDefinition ParameterTypeDefinition) : IParameter {
    public bool IsOptional => false;
    public object? DefaultValue => null;
}

/// <summary>A built-in resolved for one call: one parameter per argument, each what that argument becomes.</summary>
internal sealed record OracleRoutine(
    string Name, ITypeDefinition DeclaringTypeDefinition, IReadOnlyList<OracleParameter> Signature, ITypeDefinition MemberTypeDefinition,
    FailureCallable? Callable = null)
    : ITypeMethod {
    public MemberKind Kind => MemberKind.Method;
    public IEnumerable<IParameter> Parameters => Signature;
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Static;
    public Mutability Mutability => Mutability.Mutable;
}
