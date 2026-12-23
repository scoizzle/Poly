using Poly.AbstractSyntax.Analysis;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Extensions.CSharp;

/// <summary>C#'s generic method type-argument inference (§12.6.3.2) over the neutral analysis markers.</summary>
internal sealed class CSharpGenericMethodInferenceRules : IGenericMethodInferenceRules {
    public static CSharpGenericMethodInferenceRules Instance { get; } = new();

    public ITypeMethod? CloseGenericMethod(
        ITypeSystem system,
        ITypeMethod method,
        IReadOnlyList<ITypeDefinition> typeArguments,
        out string? failureMessage) {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(typeArguments);
        failureMessage = null;
        if (method is AstMethodDefinition ast) {
            try {
                return ast.Close(typeArguments);
            }
            catch (ArgumentException exception) {
                failureMessage = exception.Message;
                return null;
            }
        }
        if (method is ClrMethod clr) {
            var runtimeArguments = new Type[typeArguments.Count];
            for (var i = 0; i < typeArguments.Count; i++) {
                if (typeArguments[i] is AstTypeDefinition or AstCollectionTypeDefinition
                    || typeArguments[i].GetRuntimeType() is not { } runtime
                    || runtime.IsGenericParameter
                    || runtime.ContainsGenericParameters)
                    runtimeArguments[i] = typeof(object);
                else
                    runtimeArguments[i] = runtime;
            }
            try {
                var closedInfo = clr.MethodInfo.MakeGenericMethod(runtimeArguments);
                if (clr.DeclaringTypeDefinition is ClrTypeDefinition declaring
                    && declaring.GetMethod(closedInfo) is { } closed)
                    return closed;
                failureMessage = $"cannot close method '{method.Name}' over its type arguments.";
                return null;
            }
            catch (ArgumentException exception) {
                failureMessage = $"the type arguments for method '{method.Name}' violate its constraints: {exception.Message}";
                return null;
            }
        }
        failureMessage = $"method '{method.Name}' is generic but cannot be closed.";
        return null;
    }

    public IReadOnlyList<ITypeDefinition>? InferTypeArguments(
        ITypeSystem system,
        IReadOnlyList<ITypeDefinition> typeParameters,
        IReadOnlyList<ITypeDefinition> parameterTypes,
        IReadOnlyList<ITypeDefinition?> argumentTypes,
        out string? failureMessage) {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(typeParameters);
        ArgumentNullException.ThrowIfNull(parameterTypes);
        ArgumentNullException.ThrowIfNull(argumentTypes);
        failureMessage = null;
        if (parameterTypes.Count != argumentTypes.Count) {
            failureMessage = "the argument list does not match the parameter list.";
            return null;
        }
        var bounds = new List<ITypeDefinition>?[typeParameters.Count];
        for (var i = 0; i < parameterTypes.Count; i++) {
            if (argumentTypes[i] is not { } argument)
                continue;
            if (!Unify(system, typeParameters, bounds, parameterTypes[i], argument, out var error)) {
                failureMessage = error;
                return null;
            }
        }
        var inferred = new ITypeDefinition[typeParameters.Count];
        for (var i = 0; i < typeParameters.Count; i++) {
            if (bounds[i] is not { Count: > 0 } candidates) {
                failureMessage = $"type parameter '{typeParameters[i].Name}' could not be inferred from the arguments.";
                return null;
            }
            if (SelectBestBound(system, candidates) is not { } selected) {
                failureMessage = $"type parameter '{typeParameters[i].Name}' has conflicting inferred type arguments.";
                return null;
            }
            inferred[i] = selected;
        }
        return inferred;
    }

    private static bool Unify(
        ITypeSystem system,
        IReadOnlyList<ITypeDefinition> typeParameters,
        List<ITypeDefinition>?[] bounds,
        ITypeDefinition pattern,
        ITypeDefinition argument,
        out string? error) {
        error = null;
        var marker = FindMarker(system, typeParameters, pattern);
        if (marker >= 0) {
            var list = bounds[marker] ??= [];
            if (!list.Any(existing => system.IsSame(existing, argument)))
                list.Add(argument);
            return true;
        }
        // Nullable<T> patterns recurse into the underlying form; a non-nullable argument still constrains T.
        var patternNullable = system.NullableOf(pattern);
        var argumentNullable = system.NullableOf(argument);
        if (patternNullable is not null) {
            if (argumentNullable is not null)
                return Unify(system, typeParameters, bounds, patternNullable, argumentNullable, out error);
            return Unify(system, typeParameters, bounds, patternNullable, argument, out error);
        }
        // Same generic declaration: unify each type argument position.
        if (GenericShape(system, pattern) is { } patternGeneric
            && GenericShape(system, argument) is { } argumentGeneric
            && patternGeneric.Key == argumentGeneric.Key
            && patternGeneric.Arguments.Count == argumentGeneric.Arguments.Count) {
            for (var i = 0; i < patternGeneric.Arguments.Count; i++) {
                if (!Unify(system, typeParameters, bounds, patternGeneric.Arguments[i], argumentGeneric.Arguments[i], out error))
                    return false;
            }
            return true;
        }
        // A collection or sequence pattern recurses through the element type (arrays, List<T>, IEnumerable<T>, ...).
        if (system.ElementType(pattern) is { } patternElement
            && system.ElementType(argument) is { } argumentElement) {
            return Unify(system, typeParameters, bounds, patternElement, argumentElement, out error);
        }
        // A CLR generic sequence pattern whose generic definition differs from the argument's (IEnumerable<T> from
        // List<int>) unifies its single type argument with the argument's element type.
        if (pattern is ClrGenericTypePattern { TypeArguments.Count: 1 } sequencePattern
            && IsSequenceShape(sequencePattern.OpenDefinition)
            && system.ElementType(argument) is { } sequenceArgumentElement) {
            return Unify(system, typeParameters, bounds, sequencePattern.TypeArguments[0], sequenceArgumentElement, out error);
        }
        // A parameter type that mentions no type parameter imposes no inference constraint; applicability decides it.
        return true;
    }

    private static int FindMarker(
        ITypeSystem system, IReadOnlyList<ITypeDefinition> typeParameters, ITypeDefinition pattern) {
        for (var i = 0; i < typeParameters.Count; i++) {
            if (ReferenceEquals(pattern, typeParameters[i]) || system.IsSame(pattern, typeParameters[i]))
                return i;
            if (SameGenericParameter(pattern.GetRuntimeType(), typeParameters[i].GetRuntimeType()))
                return i;
        }
        return -1;
    }

    private static bool SameGenericParameter(Type? left, Type? right) {
        if (left is null || right is null || !left.IsGenericParameter || !right.IsGenericParameter)
            return false;
        if (ReferenceEquals(left, right))
            return true;
        if (left.GenericParameterPosition != right.GenericParameterPosition)
            return false;
        var leftMethod = left.DeclaringMethod;
        var rightMethod = right.DeclaringMethod;
        return leftMethod is not null && rightMethod is not null
            ? leftMethod == rightMethod
            : left.DeclaringType == right.DeclaringType;
    }

    private static bool IsSequenceShape(ITypeDefinition definition) =>
        definition is ClrTypeDefinition { RuntimeType: var runtime }
        && runtime.IsGenericType
        && runtime.GetGenericTypeDefinition().FullName is
            "System.Collections.Generic.IEnumerable`1"
            or "System.Collections.Generic.ICollection`1"
            or "System.Collections.Generic.IList`1"
            or "System.Collections.Generic.IReadOnlyCollection`1"
            or "System.Collections.Generic.IReadOnlyList`1"
            or "System.Collections.Generic.IAsyncEnumerable`1";

    private static (string Key, IReadOnlyList<ITypeDefinition> Arguments)? GenericShape(
        ITypeSystem system, ITypeDefinition definition) {
        if (definition is ClrGenericTypePattern pattern) {
            var patternRuntime = pattern.OpenDefinition.GetRuntimeType();
            return patternRuntime is null ? null : ("clr:" + patternRuntime.FullName, pattern.TypeArguments);
        }
        if (definition is AstTypeDefinition ast
            && ast.IsClosedGeneric
            && ast.GenericParameters.Any()
            && ast.ClosedTypeArguments is { Count: > 0 } astArguments) {
            var key = "ast:" + ast.Syntax.FullName + "`" + astArguments.Count;
            return (key, astArguments);
        }
        if (definition.GetRuntimeType() is { IsGenericType: true } runtime) {
            var arguments = runtime.GetGenericArguments();
            if (arguments.Length == 0)
                return null;
            var generic = runtime.IsGenericTypeDefinition ? runtime : runtime.GetGenericTypeDefinition();
            var parts = new ITypeDefinition[arguments.Length];
            for (var i = 0; i < arguments.Length; i++) {
                parts[i] = system.ClrDefinitionOf(arguments[i])
                    ?? throw new InvalidOperationException(
                        $"generic argument '{arguments[i]}' has no CLR definition in the analysis type system.");
            }
            return ("clr:" + generic.FullName, parts);
        }
        return null;
    }

    private static ITypeDefinition? SelectBestBound(ITypeSystem system, List<ITypeDefinition> bounds) {
        var unique = new List<ITypeDefinition>();
        foreach (var bound in bounds) {
            if (!unique.Any(existing => system.IsSame(existing, bound)))
                unique.Add(bound);
        }
        if (unique.Count == 1)
            return unique[0];
        var candidates = unique
            .Where(candidate => unique.All(other => Implicit(system, other, candidate)))
            .ToList();
        if (candidates.Count == 0)
            return null;
        if (candidates.Count == 1)
            return candidates[0];
        // Prefer the most specific candidate: one that is not implicitly convertible to another candidate it does not
        // identify with.
        var mostSpecific = candidates
            .Where(candidate => !candidates.Any(other =>
                !system.IsSame(candidate, other)
                && Implicit(system, candidate, other)
                && !Implicit(system, other, candidate)))
            .ToList();
        return mostSpecific.Count == 1 ? mostSpecific[0] : null;
    }

    private static bool Implicit(ITypeSystem system, ITypeDefinition source, ITypeDefinition destination) =>
        system.IsSame(source, destination)
        || system.IsAssignableWithoutConversion(destination, source)
        || system.Conversion(source, destination) is { Kind: ConversionOperatorKind.Implicit };
}
