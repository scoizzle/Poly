namespace Poly.Introspection.CommonLanguageRuntime;

/// <summary>
/// The CLR delegate type a lambda with a given parameter list and return type is: <c>Action</c> or <c>Func</c>. An
/// execution-shape fact, so it lives with the host, not in the analysis that states the lambda's meaning.
/// </summary>
internal static class ClrDelegateTypes {
    /// <summary>The CLR delegate type for <paramref name="parameters"/> and <paramref name="returnType"/>, or a
    /// case saying the CLR has no <c>Action</c>/<c>Func</c> with that many parameters.</summary>
    public static ClrDelegateTypeResult TryOf(Type[] parameters, Type? returnType) {
        ArgumentNullException.ThrowIfNull(parameters);
        if (returnType is null || returnType == typeof(void)) {
            if (parameters.Length == 0)
                return new ClrDelegateType(typeof(Action));
            return System.Linq.Expressions.Expression.TryGetActionType(parameters, out var actionType)
                ? new ClrDelegateType(actionType!)
                : new ClrDelegateTypeUnavailable();
        }
        var funcArgs = new Type[parameters.Length + 1];
        parameters.CopyTo(funcArgs, 0);
        funcArgs[^1] = returnType;
        return System.Linq.Expressions.Expression.TryGetFuncType(funcArgs, out var funcType)
            ? new ClrDelegateType(funcType!)
            : new ClrDelegateTypeUnavailable();
    }
}

/// <summary>The delegate type the CLR supplies, or the fact that it supplies none for this shape.</summary>
internal union ClrDelegateTypeResult(ClrDelegateType, ClrDelegateTypeUnavailable);

/// <summary>The CLR <c>Action</c>/<c>Func</c> type for the lambda's shape.</summary>
internal sealed record ClrDelegateType(Type Value);

/// <summary>The CLR has no <c>Action</c>/<c>Func</c> with that many parameters.</summary>
internal sealed record ClrDelegateTypeUnavailable;