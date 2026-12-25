namespace Poly.Interpretation.Contracts;

/// <summary>The closed verdict of comparing two contract scalars.</summary>
public enum ContractTypeVerdict {
    Unknown,
    Same,
    Widening,
    Narrowing,
    Lossy,
    CrossFamily,
}

/// <summary>Language-neutral scalar compatibility rule used by the field comparer.</summary>
public interface IContractTypeCompatibility {
    ContractTypeVerdict Compare(ContractScalar local, ContractScalar remote);

    /// <summary>
    /// Compares two contract scalars together with their declared bounds. The default ignores bounds so
    /// implementations that only classify scalar pairs keep their existing verdicts; an implementation must
    /// not call this four-argument overload back from its two-argument overload.
    /// </summary>
    ContractTypeVerdict Compare(
        ContractScalar local, ContractScalar remote, ContractBounds localBounds, ContractBounds remoteBounds) =>
        Compare(local, remote);
}

/// <summary>One disagreement between two contract fields on a single dimension.</summary>
public sealed record ContractFieldDifference(
    ContractFieldDimension Dimension,
    ContractFieldDifferenceKind Kind) {
    public ContractFieldDimension Dimension { get; } =
        ContractValidation.Defined(Dimension, nameof(Dimension));
    public ContractFieldDifferenceKind Kind { get; } =
        ContractValidation.Defined(Kind, nameof(Kind));
}

/// <summary>Shared field-level comparison over the unified contract model.</summary>
public static class ContractFieldComparer {
    /// <summary>
    /// Compares <paramref name="local"/> against <paramref name="remote"/> using
    /// <paramref name="compatibility"/> for the type verdict. At most one difference per
    /// dimension is returned, ordered Type, LengthPrecisionScale, Nullability.
    /// </summary>
    public static IReadOnlyList<ContractFieldDifference> Compare(
        ContractField local,
        ContractField remote,
        IContractTypeCompatibility compatibility,
        bool compareNullability = true) {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(compatibility);

        var differences = new List<ContractFieldDifference>(3);
        var verdict = compatibility.Compare(local.Type, remote.Type, local.Bounds, remote.Bounds);
        ContractFieldDifference? typeDifference = verdict switch {
            ContractTypeVerdict.Unknown => null,
            ContractTypeVerdict.Same => null,
            ContractTypeVerdict.Widening => new(
                ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeWidening),
            ContractTypeVerdict.Narrowing => new(
                ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeNarrowing),
            ContractTypeVerdict.Lossy => new(
                ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeLossy),
            ContractTypeVerdict.CrossFamily => new(
                ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeCrossFamily),
        };
        if (typeDifference is not null)
            differences.Add(typeDifference);

        if (verdict is ContractTypeVerdict.Same
            or ContractTypeVerdict.Widening
            or ContractTypeVerdict.Narrowing
            or ContractTypeVerdict.Lossy) {
            var lengthDifference = CompareBounds(
                local.Type.Family, remote.Type.Family, local.Bounds, remote.Bounds);
            if (lengthDifference is not null)
                differences.Add(lengthDifference);
        }

        if (compareNullability
            && local.Nullability != ContractNullability.Unknown
            && remote.Nullability != ContractNullability.Unknown) {
            if (local.Nullability == ContractNullability.Nullable
                && remote.Nullability == ContractNullability.NotNull) {
                differences.Add(new(
                    ContractFieldDimension.Nullability,
                    ContractFieldDifferenceKind.NullabilityContradiction));
            }
            else if (local.Nullability == ContractNullability.NotNull
                     && remote.Nullability == ContractNullability.Nullable) {
                differences.Add(new(
                    ContractFieldDimension.Nullability,
                    ContractFieldDifferenceKind.NullabilityAnnotationOnly));
            }
        }

        return differences;
    }

    /// <summary>
    /// Compares a <c>%TYPE</c> anchored declaration against the schema column it targets.
    /// Type and bounds are compared; nullability is never compared here.
    /// </summary>
    public static ContractFieldDifference? ComparePercentType(ContractField anchored, ContractField column) {
        ArgumentNullException.ThrowIfNull(anchored);
        ArgumentNullException.ThrowIfNull(column);
        if (anchored.Type != column.Type || anchored.Bounds != column.Bounds) {
            return new(
                ContractFieldDimension.PercentType,
                ContractFieldDifferenceKind.PercentTypeMismatch);
        }
        return null;
    }

    private static ContractFieldDifference? CompareBounds(
        ContractScalarFamily localFamily,
        ContractScalarFamily remoteFamily,
        ContractBounds local,
        ContractBounds remote) {
        if (localFamily == ContractScalarFamily.Text && remoteFamily == ContractScalarFamily.Text)
            return CompareLength(local, remote);
        if (IsNumeric(localFamily) && IsNumeric(remoteFamily))
            return CompareNumeric(local, remote);
        if (localFamily == ContractScalarFamily.Binary && remoteFamily == ContractScalarFamily.Binary)
            return CompareLength(local, remote);
        return null;
    }

    private static bool IsNumeric(ContractScalarFamily family) =>
        family is ContractScalarFamily.Integer
            or ContractScalarFamily.Decimal
            or ContractScalarFamily.Float;

    private static ContractFieldDifference? CompareLength(ContractBounds local, ContractBounds remote) {
        if (local.Length is not { } localLength)
            return null;
        if (remote.Length is null) {
            return new(
                ContractFieldDimension.LengthPrecisionScale,
                ContractFieldDifferenceKind.LengthWidening);
        }
        if (local.Unit != remote.Unit) {
            return new(
                ContractFieldDimension.LengthPrecisionScale,
                ContractFieldDifferenceKind.LengthUnitMismatch);
        }
        if (localLength > remote.Length)
            return new(
                ContractFieldDimension.LengthPrecisionScale,
                ContractFieldDifferenceKind.LengthNarrowing);
        if (localLength < remote.Length)
            return new(
                ContractFieldDimension.LengthPrecisionScale,
                ContractFieldDifferenceKind.LengthWidening);
        return null;
    }

    private static ContractFieldDifference? CompareNumeric(ContractBounds local, ContractBounds remote) {
        if (local.Precision is not { } localPrecision)
            return null;
        if (remote.Precision is not { } remotePrecision) {
            return new(
                ContractFieldDimension.LengthPrecisionScale,
                ContractFieldDifferenceKind.LengthWidening);
        }

        var narrowing = false;
        var widening = false;
        if (localPrecision > remotePrecision)
            narrowing = true;
        else if (localPrecision < remotePrecision)
            widening = true;

        if (local.Scale is { } localScale && remote.Scale is { } remoteScale) {
            if (localScale > remoteScale)
                narrowing = true;
            else if (localScale < remoteScale)
                widening = true;
        }

        if (narrowing)
            return new(
                ContractFieldDimension.LengthPrecisionScale,
                ContractFieldDifferenceKind.LengthNarrowing);
        if (widening)
            return new(
                ContractFieldDimension.LengthPrecisionScale,
                ContractFieldDifferenceKind.LengthWidening);
        return null;
    }
}
