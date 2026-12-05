using System.Diagnostics.CodeAnalysis;

namespace Poly.Introspection.CommonLanguageRuntime;

/// <summary>
/// The CLR delegate type a lambda with a given parameter list and return type is: <c>Action</c> or <c>Func</c>. An
/// execution-shape fact, so it lives with the host, not in the analysis that states the lambda's meaning.
/// </summary>
internal static class ClrDelegateTypes {
    /// <summary>The CLR delegate type for <paramref name="parameters"/> and <paramref name="returnType"/>, or false
    /// when the CLR has no <c>Action</c>/<c>Func</c> with that many parameters.</summary>
    public static bool TryOf(Type[] parameters, Type? returnType, [NotNullWhen(true)] out Type? delegateType) {
        ArgumentNullException.ThrowIfNull(parameters);
        try {
            delegateType = OfCore(parameters, returnType);
            return true;
        }
        // BOUNDARY: Expression.GetFuncType/GetActionType report an unusable arity only by throwing.
        catch (ArgumentException) {
            delegateType = null;
            return false;
        }
    }

    private static Type OfCore(Type[] parameters, Type? returnType) {
        if (returnType is null || returnType == typeof(void)) {
            return parameters.Length == 0
                ? typeof(Action)
                : System.Linq.Expressions.Expression.GetActionType(parameters);
        }
        var funcArgs = new Type[parameters.Length + 1];
        parameters.CopyTo(funcArgs, 0);
        funcArgs[^1] = returnType;
        return System.Linq.Expressions.Expression.GetFuncType(funcArgs);
    }
}