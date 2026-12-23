namespace Poly.Introspection;

public static class TypeMemberQueryExtensions {
    extension<T>(IEnumerable<T> members) where T : ITypeMember {
        /// <summary>
        /// Filters the given members to those with the specified name.
        /// </summary>
        /// <typeparam name="T">The type of the type member.</typeparam>
        /// <param name="members">The members to filter.</param>
        /// <param name="name">The name to filter by.</param>
        /// <returns>The members with the specified name.</returns>
        public IEnumerable<T> WithName(string name) {
            ArgumentNullException.ThrowIfNull(members);
            ArgumentNullException.ThrowIfNull(name);

            return members.Where(m => m.Name == name);
        }

        /// <summary>
        /// Filters the given members to the best parameter matches for the specified argument types, using
        /// <paramref name="system"/>'s implicit conversions and better-conversion-target ordering (#998 T4b, T9, #847).
        /// </summary>
        public IEnumerable<T> WithParameterTypes(ITypeSystem system, IEnumerable<ITypeDefinition> parameterTypes) {
            ArgumentNullException.ThrowIfNull(members);
            ArgumentNullException.ThrowIfNull(parameterTypes);

            var arguments = parameterTypes.ToList();
            var applicable = new List<(T Member, ITypeDefinition[] ParameterTypes, bool UsesDefaultArguments)>();
            foreach (var member in members) {
                if (!TryMatchParameters(member, arguments, system, out var parameterTypeDefinitions, out var usesDefaultArguments))
                    continue;
                if (applicable.Any(existing => SameDeclaredSignature(system, existing.Member, member)))
                    continue;
                applicable.Add((member, parameterTypeDefinitions, usesDefaultArguments));
            }

            var best = new List<T>();
            foreach (var (member, parameterTypeDefinitions, usesDefaultArguments) in applicable) {
                var beaten = false;
                foreach (var (otherMember, otherParameterTypes, otherUsesDefaultArguments) in applicable) {
                    if (EqualityComparer<T>.Default.Equals(otherMember, member))
                        continue;
                    if (IsBetterMember(system, arguments, otherParameterTypes, parameterTypeDefinitions,
                            otherUsesDefaultArguments, usesDefaultArguments)) {
                        beaten = true;
                        break;
                    }
                }
                if (!beaten)
                    best.Add(member);
            }

            return best;
        }
    }

    /// <summary>A declaration cannot carry two members with the same parameter types; a reflected set that lists
    /// the same signature twice (a non-public and a public constructor, say) behaves as one declaration and the
    /// first stays, as before.</summary>
    private static bool SameDeclaredSignature<T>(ITypeSystem system, T first, T second) where T : ITypeMember {
        var firstParameters = first.Parameters?.ToArray() ?? [];
        var secondParameters = second.Parameters?.ToArray() ?? [];
        if (firstParameters.Length != secondParameters.Length)
            return false;
        for (var i = 0; i < firstParameters.Length; i++) {
            if (!TypeDefinitionExtensions.IsSameType(
                    firstParameters[i].ParameterTypeDefinition,
                    secondParameters[i].ParameterTypeDefinition))
                return false;
        }
        return true;
    }

    /// <summary>
    /// True when every supplied argument converts implicitly to its parameter and every remaining required
    /// parameter is supplied; returns the parameter type matched to each argument.
    /// </summary>
    private static bool TryMatchParameters<T>(
        T member, IReadOnlyList<ITypeDefinition> arguments, ITypeSystem system,
        out ITypeDefinition[] parameterTypeDefinitions, out bool usesDefaultArguments) where T : ITypeMember {
        parameterTypeDefinitions = new ITypeDefinition[arguments.Count];
        var parameters = member.Parameters?.ToArray() ?? [];
        usesDefaultArguments = arguments.Count < parameters.Length;
        if (arguments.Count > parameters.Length)
            return false;
        for (var i = 0; i < parameters.Length; i++) {
            var parameter = parameters[i];
            if (i >= arguments.Count) {
                if (parameter is null || !parameter.IsOptional)
                    return false;
                continue;
            }
            var parameterType = parameter.ParameterTypeDefinition;
            var argument = arguments[i];
            if (TypeDefinitionExtensions.IsSameType(parameterType, argument)
                || parameterType.IsAssignableFrom(argument, system)
                || TypeDefinitionExtensions.ConversionInto(parameterType, argument, system)
                    is { Kind: ConversionOperatorKind.Implicit }) {
                parameterTypeDefinitions[i] = parameterType;
                continue;
            }
            return false;
        }
        return true;
    }

    /// <summary>C#'s better function member over argument conversions (§12.6.4): better per argument,
    /// never worse on any.</summary>
    private static bool IsBetterMember(
        ITypeSystem system, IReadOnlyList<ITypeDefinition> arguments,
        ITypeDefinition[] firstParameterTypes, ITypeDefinition[] secondParameterTypes,
        bool firstUsesDefaultArguments, bool secondUsesDefaultArguments) {
        var firstBetter = false;
        var secondBetter = false;
        for (var i = 0; i < arguments.Count; i++) {
            var comparison = CompareArgumentConversion(
                system, arguments[i], firstParameterTypes[i], secondParameterTypes[i]);
            if (comparison > 0)
                firstBetter = true;
            else if (comparison < 0)
                secondBetter = true;
        }
        if (firstBetter && !secondBetter)
            return true;
        if (secondBetter && !firstBetter)
            return false;
        if (firstBetter && secondBetter)
            return false;
        if (firstUsesDefaultArguments != secondUsesDefaultArguments)
            return !firstUsesDefaultArguments;
        return false;
    }

    /// <summary>Compares converting <paramref name="argument"/> to two parameter types: an exact match beats a
    /// conversion, otherwise the better conversion target (§12.6.4.7) wins.</summary>
    private static int CompareArgumentConversion(
        ITypeSystem system, ITypeDefinition argument, ITypeDefinition first, ITypeDefinition second) {
        if (TypeDefinitionExtensions.IsSameType(first, second))
            return 0;
        var exactFirst = TypeDefinitionExtensions.IsSameType(first, argument);
        var exactSecond = TypeDefinitionExtensions.IsSameType(second, argument);
        if (exactFirst != exactSecond)
            return exactFirst ? 1 : -1;
        return CompareConversionTarget(system, first, second);
    }

    /// <summary>T1 is a better conversion target than T2 when T1 converts implicitly to T2 and not back
    /// (§12.6.4.7).</summary>
    private static int CompareConversionTarget(ITypeSystem system, ITypeDefinition first, ITypeDefinition second) {
        if (TypeDefinitionExtensions.IsSameType(first, second))
            return 0;
        var firstToSecond = HasImplicitConversion(system, first, second);
        var secondToFirst = HasImplicitConversion(system, second, first);
        if (firstToSecond && !secondToFirst)
            return 1;
        if (secondToFirst && !firstToSecond)
            return -1;
        return 0;
    }

    private static bool HasImplicitConversion(ITypeSystem system, ITypeDefinition source, ITypeDefinition destination) =>
        TypeDefinitionExtensions.IsSameType(source, destination)
        || system.IsAssignableWithoutConversion(destination, source)
        || TypeDefinitionExtensions.ConversionInto(destination, source, system)
            is { Kind: ConversionOperatorKind.Implicit };
}
