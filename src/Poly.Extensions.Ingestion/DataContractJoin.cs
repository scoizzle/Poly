using System.Globalization;

using Poly.Interpretation.Contracts;

namespace Poly.Extensions.Ingestion;

public sealed record DataContractJoinRequest(
    IngestResult Consumer,
    IReadOnlyList<IngestResult> Providers,
    DataContractMap Map,
    IReadOnlyList<ContractFieldFact>? SchemaFields = null,
    bool SchemaProvided = false);

/// <summary>A consumer contract member the join searched: its document and qualified member identity.</summary>
public sealed record DataContractSearchedMember(string Document, string Member) {
    public string Document { get; } = PackagePath.Normalize(Required(Document, nameof(Document)));
    public string Member { get; } = Required(Member, nameof(Member));

    private static string Required(string? value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}

public sealed record DataContractJoinResult(
    IReadOnlyList<DataContractFact> Facts,
    IReadOnlyList<AnalysisFinding> Findings,
    IReadOnlyList<CoverageLedgerEntry> Coverage,
    IReadOnlyList<DataContractSearchedMember> SearchedMembers);

/// <summary>
/// Joins explicit data-contract map edges to C# property fields, Oracle schema columns and PL/SQL
/// <c>%TYPE</c> declarations. Comparisons are neutral; unresolved map targets, unknown facts and
/// unmapped declarations stay in the coverage ledger instead of becoming guessed claims.
/// </summary>
public static class DataContractJoin {
    private const string CSharpLanguage = "csharp";
    private const string PlSqlLanguage = "plsql";

    public static DataContractJoinResult Join(DataContractJoinRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Consumer);
        ArgumentNullException.ThrowIfNull(request.Providers);
        ArgumentNullException.ThrowIfNull(request.Map);

        var consumer = request.Consumer;
        var owned = CollectFields(request);
        var ownedByField = new Dictionary<ContractField, OwnedField>();
        foreach (var item in owned)
            ownedByField.TryAdd(item.Fact.Field, item);
        var localOwned = owned
            .Where(item => item.Fact.Language == CSharpLanguage
                && item.Fact.Field.Origin.Role == ContractFieldRole.Property
                && ReferenceEquals(item.Owner, consumer))
            .ToList();
        var remoteOwned = owned
            .Where(static item => !(item.Fact.Language == CSharpLanguage
                && item.Fact.Field.Origin.Role == ContractFieldRole.Property))
            .ToList();

        var coverage = new List<CoverageLedgerEntry>();
        var coverageKeys = new HashSet<string>(StringComparer.Ordinal);
        void AddCoverage(string construct, string code, SourceSpan? span = null, string? member = null) {
            var key = $"{CoverageEntryKind.ConstructNotWalked}\u001f{construct}\u001f{code}\u001f{span?.Document}\u001f{span?.Line}\u001f{span?.Column}\u001f{span?.EndLine}\u001f{span?.EndColumn}\u001f{member}";
            if (coverageKeys.Add(key))
                coverage.Add(new CoverageLedgerEntry(
                    CoverageEntryKind.ConstructNotWalked, construct, code, span?.Document, span, member));
        }

        void AddFieldCoverage(
            OwnedField field, string construct, string code, SourceSpan? fallbackSpan = null, string? fallbackMember = null) {
            if (field.Owner is { } owner && !ReferenceEquals(owner, consumer)) {
                // A provider package's own gap is not a consumer document; label it like BoundaryJoin's provider entries.
                AddCoverage($"contract-provider:{owner.Package.Id}:{construct}", code);
                return;
            }
            var span = fallbackSpan ?? field.Fact.Span;
            var member = fallbackMember ?? field.Fact.Field.Origin.Member ?? field.Fact.Field.Name;
            AddCoverage(construct, code, span, member);
        }

        var locals = localOwned.Select(static item => item.Fact.Field).ToList();
        var columnJoin = ContractFieldJoin.Join(
            request.Map.ColumnFieldMaps,
            locals,
            [.. remoteOwned
                .Where(static item => item.Fact.Field.Origin.Role == ContractFieldRole.Column)
                .Select(static item => item.Fact.Field)]);
        var plsqlJoin = ContractFieldJoin.Join(
            request.Map.PlSqlFieldMaps,
            locals,
            [.. remoteOwned.Where(IsPlSqlDeclaration).Select(static item => item.Fact.Field)]);
        var errors = columnJoin.Errors.Concat(plsqlJoin.Errors).ToList();
        foreach (var error in errors) {
            if (error.Kind is ContractFieldJoinErrorKind.UnknownLocal or ContractFieldJoinErrorKind.AmbiguousLocal) {
                var reason = error.Kind == ContractFieldJoinErrorKind.UnknownLocal ? "unknown" : "ambiguous";
                throw new DataContractMapException(
                    $"the data-contract map names {reason} C# property '{error.Map.LocalFieldName}' for target '{error.Map.RemoteFieldName}'.");
            }
        }

        foreach (var error in errors) {
            var local = localOwned.FirstOrDefault(item =>
                string.Equals(item.Fact.Field.Origin.Identity, error.Map.LocalFieldName, StringComparison.Ordinal));
            SourceSpan? span = local?.Fact.Span;
            var member = local is not null
                ? local.Fact.Field.Origin.Member ?? local.Fact.Field.Name
                : error.Map.LocalFieldName;
            var isColumnTarget = request.Map.ColumnFieldMaps.Any(map => ReferenceEquals(map, error.Map));
            var code = error.Kind switch {
                ContractFieldJoinErrorKind.UnknownRemote => isColumnTarget
                    ? request.SchemaProvided ? "unknown-target" : "schema-not-provided"
                    : "unknown-plsql-endpoint",
                ContractFieldJoinErrorKind.AmbiguousRemote => "ambiguous-endpoint",
                ContractFieldJoinErrorKind.DuplicateMap => "duplicate-map",
                ContractFieldJoinErrorKind.UnknownLocal or ContractFieldJoinErrorKind.AmbiguousLocal =>
                    throw new InvalidOperationException("Local map errors are refused before coverage is written."),
                var other => throw new InvalidOperationException($"Unknown join error kind '{other}'."),
            };
            AddCoverage("contract-map", code, span, member);
        }

        var facts = new List<DataContractFact>();
        var factKeys = new HashSet<string>(StringComparer.Ordinal);
        void AddFact(DataContractFact fact) {
            if (factKeys.Add(fact.Id))
                facts.Add(fact);
        }

        DataContractReference? ReferenceTo(OwnedField? item) {
            if (item?.Owner is null || item.Fact.Span is not { } span)
                return null;
            var owner = item.Owner;
            var field = item.Fact.Field;
            return new DataContractReference(
                owner.Package.Language, owner.Package.Id, owner.Package.Root, field.Origin.Role,
                field.Origin.Identity, field.Origin.Member ?? field.Name, span.Document, span);
        }

        DataContractReference? ProviderOf(OwnedField item) =>
            item.Owner is { } owner && !ReferenceEquals(owner, consumer) ? ReferenceTo(item) : null;

        var pairs = columnJoin.Pairs.Concat(plsqlJoin.Pairs).ToList();
        var localIdentitiesWithColumnPair = pairs
            .Where(static pair => pair.Remote.Origin.Role == ContractFieldRole.Column)
            .Select(static pair => pair.Local.Origin.Identity)
            .ToHashSet(StringComparer.Ordinal);

        void EmitComparison(OwnedField local, OwnedField remote, bool includeNullability) {
            if (local.Fact.Span is not { } localSpan)
                throw new InvalidOperationException("A C# property contract field requires a source span.");
            var localField = local.Fact.Field;
            var remoteField = remote.Fact.Field;
            var localMember = localField.Origin.Member ?? localField.Name;
            var remoteConstruct = remoteField.Origin.Role == ContractFieldRole.Column
                ? "contract-column" : "contract-plsql";
            var site = remoteField.Origin.Role == ContractFieldRole.Column ? "csharp.oracle" : "csharp.plsql";
            if (!local.Fact.Supported) {
                AddFieldCoverage(local, "contract-property", local.Fact.GapCode ?? "unsupported-type",
                    localSpan, localMember);
                return;
            }
            if (!remote.Fact.Supported) {
                AddFieldCoverage(remote, remoteConstruct, remote.Fact.GapCode ?? "unsupported-type",
                    localSpan, localMember);
                return;
            }
            var compatibility = CSharpOracleTypeCompatibility.Instance;
            var verdict = compatibility.Compare(
                localField.Type, remoteField.Type, localField.Bounds, remoteField.Bounds);
            if (verdict == ContractTypeVerdict.Unknown) {
                if (LocalCausesTypeUnknown(localField))
                    AddFieldCoverage(local, "contract-property", "type-unknown", localSpan, localMember);
                else
                    AddFieldCoverage(remote, remoteConstruct, "type-unknown", localSpan, localMember);
                return;
            }
            var differences = ContractFieldComparer.Compare(
                localField, remoteField, compatibility, includeNullability);
            var provider = ProviderOf(local);
            var counterpart = remote.Owner is not null ? ReferenceTo(remote) : null;
            foreach (var difference in differences) {
                var category = $"{site}.{DimensionCategory(difference.Dimension)}";
                var message = DifferenceMessage(localField, remoteField, difference.Dimension, difference.Kind);
                AddFact(new DataContractFact(
                    local.Fact.Language, localSpan, localMember, difference.Dimension, difference.Kind, site, category,
                    SeverityOf(difference.Kind), CodeOf(difference.Dimension), message, localField, remoteField,
                    Counterpart: counterpart, Provider: provider, Occurrence: 0));
            }

            if (verdict is ContractTypeVerdict.Same or ContractTypeVerdict.Widening
                    or ContractTypeVerdict.Narrowing or ContractTypeVerdict.Lossy
                && !differences.Any(static difference =>
                    difference.Dimension == ContractFieldDimension.LengthPrecisionScale)) {
                var localFamily = localField.Type.Family;
                var remoteFamily = remoteField.Type.Family;
                if (localFamily == ContractScalarFamily.Text && remoteFamily == ContractScalarFamily.Text
                    || localFamily == ContractScalarFamily.Binary && remoteFamily == ContractScalarFamily.Binary) {
                    if (localField.Bounds.Length is null && remoteField.Bounds.Length is not null)
                        AddFieldCoverage(local, "contract-property", "length-unknown", localSpan, localMember);
                }
                else if (IsNumeric(localFamily) && IsNumeric(remoteFamily)) {
                    if (localField.Bounds.Precision is null && remoteField.Bounds.Precision is not null)
                        AddFieldCoverage(local, "contract-property", "length-unknown", localSpan, localMember);
                    else if (localField.Bounds.Precision is not null && remoteField.Bounds.Precision is not null
                        && (localField.Bounds.Scale is null) != (remoteField.Bounds.Scale is null)) {
                        if (localField.Bounds.Scale is null)
                            AddFieldCoverage(local, "contract-property", "length-unknown", localSpan, localMember);
                        else
                            AddFieldCoverage(remote, remoteConstruct, "length-unknown", localSpan, localMember);
                    }
                }
            }

            if (includeNullability) {
                if (localField.Nullability == ContractNullability.Unknown)
                    AddFieldCoverage(local, "contract-property", "nullability-unknown", localSpan, localMember);
                else if (remoteField.Nullability == ContractNullability.Unknown)
                    AddFieldCoverage(remote, remoteConstruct, "nullability-unknown", localSpan, localMember);
            }
        }

        var plsqlDeclarations = owned.Where(IsPlSqlDeclaration).ToList();
        var anchoredUsed = new HashSet<OwnedField>();

        foreach (var pair in pairs) {
            if (!ownedByField.TryGetValue(pair.Local, out var local)
                || !ownedByField.TryGetValue(pair.Remote, out var remote))
                throw new InvalidOperationException("A joined field pair names no collected contract field.");
            var includeNullability = remote.Fact.Field.Origin.Role == ContractFieldRole.Column
                || !localIdentitiesWithColumnPair.Contains(local.Fact.Field.Origin.Identity);
            EmitComparison(local, remote, includeNullability);
        }

        var localColumns = new Dictionary<string, OwnedField>(StringComparer.Ordinal);
        foreach (var pair in pairs) {
            if (pair.Remote.Origin.Role != ContractFieldRole.Column)
                continue;
            if (!ownedByField.TryGetValue(pair.Remote, out var column))
                throw new InvalidOperationException("A joined field pair names no collected contract field.");
            localColumns[pair.Local.Origin.Identity] = column;
        }

        void ComparePercentType(OwnedField local, OwnedField anchored, OwnedField column) {
            var localField = local.Fact.Field;
            if (local.Fact.Span is not { } localSpan)
                throw new InvalidOperationException("A C# property contract field requires a source span.");
            var localMember = localField.Origin.Member ?? localField.Name;
            var anchoredField = anchored.Fact.Field;
            var columnField = column.Fact.Field;
            if (!anchored.Fact.Supported) {
                AddFieldCoverage(anchored, "contract-plsql", anchored.Fact.GapCode ?? "unsupported-type");
                return;
            }
            if (!column.Fact.Supported) {
                AddFieldCoverage(column, "contract-column", column.Fact.GapCode ?? "unsupported-type",
                    localSpan, localMember);
                return;
            }
            if (anchoredField.Type.Family == ContractScalarFamily.Unknown) {
                AddFieldCoverage(anchored, "contract-plsql", "type-unknown");
                return;
            }
            if (columnField.Type.Family == ContractScalarFamily.Unknown) {
                AddFieldCoverage(column, "contract-column", "type-unknown", localSpan, localMember);
                return;
            }
            var difference = ContractFieldComparer.ComparePercentType(anchoredField, columnField);
            if (difference is null)
                return;
            AddFact(new DataContractFact(
                local.Fact.Language, localSpan, localMember, difference.Dimension, difference.Kind,
                "plsql.oracle", "plsql.oracle.percent-type", DataContractSeverity.Information, "DCT0004",
                PercentTypeMessage(anchoredField, columnField), anchoredField, columnField,
                Counterpart: ReferenceTo(anchored), Provider: ProviderOf(anchored), Occurrence: 0));
        }

        // Explicit map pairs: compare a mapped PL/SQL declaration with the mapped column for the same local property.
        foreach (var pair in pairs) {
            if (!IsPlSqlRole(pair.Remote.Origin.Role))
                continue;
            if (!ownedByField.TryGetValue(pair.Local, out var local)
                || !ownedByField.TryGetValue(pair.Remote, out var declaration))
                throw new InvalidOperationException("A joined field pair names no collected contract field.");
            if (localColumns.TryGetValue(pair.Local.Origin.Identity, out var column))
                ComparePercentType(local, declaration, column);
        }

        foreach (var pair in pairs) {
            if (pair.Remote.Origin.Role != ContractFieldRole.Column
                || pair.Remote.Origin.Column is not { } columnRef)
                continue;
            if (!ownedByField.TryGetValue(pair.Local, out var local)
                || !ownedByField.TryGetValue(pair.Remote, out var column))
                throw new InvalidOperationException("A joined field pair names no collected contract field.");
            foreach (var anchored in plsqlDeclarations) {
                if (anchored.Fact.Field.Origin.Column is not { } anchoredColumn
                    || !SameColumn(anchoredColumn, columnRef))
                    continue;
                anchoredUsed.Add(anchored);
                EmitComparison(local, anchored, includeNullability: false);
                ComparePercentType(local, anchored, column);
            }
        }

        var mapLocalNames = request.Map.ToFieldMaps()
            .Select(static map => map.LocalFieldName).ToHashSet(StringComparer.Ordinal);
        foreach (var local in localOwned) {
            var localField = local.Fact.Field;
            if (mapLocalNames.Contains(localField.Origin.Identity))
                continue;
            if (local.Fact.Span is not { } localSpan)
                throw new InvalidOperationException("A C# property contract field requires a source span.");
            if (!local.Fact.Supported) {
                AddFieldCoverage(local, "contract-property", local.Fact.GapCode ?? "unsupported-type",
                    localSpan, localField.Origin.Member ?? localField.Name);
                continue;
            }
            AddCoverage("contract-property", "unmapped-property", localSpan,
                localField.Origin.Member ?? localField.Name);
        }

        var explicitRemoteNames = request.Map.PlSqlFieldMaps
            .Select(static map => map.RemoteFieldName).ToHashSet(StringComparer.Ordinal);
        var columnTargets = request.Map.Edges
            .Where(static edge => edge.Column is not null)
            .Select(static edge => edge.Column!)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var declaration in plsqlDeclarations) {
            var field = declaration.Fact.Field;
            if (explicitRemoteNames.Contains(field.Origin.Identity) || anchoredUsed.Contains(declaration))
                continue;
            if (field.Origin.Column is { } column && MatchesAnyColumnTarget(column, columnTargets))
                continue;
            if (declaration.Fact.Span is not { } span)
                throw new InvalidOperationException("A PL/SQL declaration contract field requires a source span.");
            AddFieldCoverage(declaration, "contract-plsql", "unmapped-percent-type", span, field.Origin.Member ?? field.Name);
        }

        facts.Sort(CompareFacts);
        var orderedFacts = facts;
        var findings = orderedFacts.Select(AnalysisFinding.ForDataContract).ToList();
        var orderedCoverage = coverage
            .OrderBy(static entry => entry.Document, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Span, Comparer<SourceSpan?>.Create(static (left, right) =>
                left is null ? right is null ? 0 : -1 : right is null ? 1 : SourceSpan.Compare(left, right)))
            .ThenBy(static entry => entry.Kind)
            .ThenBy(static entry => entry.Construct, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Code, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Member, StringComparer.Ordinal)
            .ToList();
        var consumerDocuments = consumer.Package.Documents.Select(static document => document.Path)
            .ToHashSet(StringComparer.Ordinal);
        var searchedMembers = localOwned
            .Select(static item => item.Fact)
            .Where(fact => fact.Span is not null && consumerDocuments.Contains(fact.Span.Document))
            .Select(static fact => new DataContractSearchedMember(
                fact.Span!.Document, fact.Field.Origin.Member ?? fact.Field.Name))
            .Distinct()
            .OrderBy(static member => member.Document, StringComparer.Ordinal)
            .ThenBy(static member => member.Member, StringComparer.Ordinal)
            .ToList();
        return new DataContractJoinResult(orderedFacts, findings, orderedCoverage, searchedMembers);
    }

    private static List<OwnedField> CollectFields(DataContractJoinRequest request) {
        var collected = new List<OwnedField>();
        var keys = new HashSet<(string, ContractField, bool, string?)>();
        void Add(OwnedField item) {
            var fact = item.Fact;
            if (keys.Add((fact.Language, fact.Field, fact.Supported, fact.GapCode)))
                collected.Add(item);
        }
        foreach (var fact in request.Consumer.ContractFields)
            Add(new OwnedField(fact, request.Consumer));
        foreach (var provider in request.Providers
                     .OrderBy(static provider => provider.Package.Id, StringComparer.Ordinal)
                     .ThenBy(static provider => provider.Package.Root, StringComparer.Ordinal)) {
            foreach (var fact in provider.ContractFields)
                Add(new OwnedField(fact, provider));
        }
        if (request.SchemaFields is not null) {
            foreach (var fact in request.SchemaFields)
                Add(new OwnedField(fact, Owner: null));
        }
        return collected;
    }

    private static bool IsPlSqlDeclaration(OwnedField item) =>
        item.Fact.Language == PlSqlLanguage && IsPlSqlRole(item.Fact.Field.Origin.Role);

    private static bool IsPlSqlRole(ContractFieldRole role) =>
        role is ContractFieldRole.Variable or ContractFieldRole.Parameter
            or ContractFieldRole.RecordField or ContractFieldRole.Return;

    private static bool SameColumn(ContractColumnRef left, ContractColumnRef right) =>
        string.Equals(left.Owner, right.Owner, StringComparison.Ordinal)
        && string.Equals(left.Table, right.Table, StringComparison.Ordinal)
        && string.Equals(left.Column, right.Column, StringComparison.Ordinal);

    private static bool MatchesAnyColumnTarget(ContractColumnRef column, HashSet<string> targets) {
        var qualified = column.Owner is null
            ? $"{column.Table}.{column.Column}"
            : $"{column.Owner}.{column.Table}.{column.Column}";
        return targets.Contains(qualified)
            || targets.Contains($"{column.Table}.{column.Column}");
    }

    private static bool IsNumeric(ContractScalarFamily family) =>
        family is ContractScalarFamily.Integer or ContractScalarFamily.Decimal or ContractScalarFamily.Float;

    private static bool LocalCausesTypeUnknown(ContractField local) {
        if (local.Type.TypeSystem != "csharp")
            return true;
        if (!ScalarNameParser.TryParseCSharp(local.Type.Name, out var parsed))
            return true;
        return parsed is CSharpScalarType.Object or CSharpScalarType.Other or CSharpScalarType.Unknown;
    }

    private static DataContractSeverity SeverityOf(ContractFieldDifferenceKind kind) => kind switch {
        ContractFieldDifferenceKind.TypeWidening
            or ContractFieldDifferenceKind.LengthWidening
            or ContractFieldDifferenceKind.NullabilityAnnotationOnly => DataContractSeverity.Hint,
        ContractFieldDifferenceKind.TypeNarrowing
            or ContractFieldDifferenceKind.TypeLossy
            or ContractFieldDifferenceKind.TypeCrossFamily
            or ContractFieldDifferenceKind.LengthNarrowing
            or ContractFieldDifferenceKind.LengthUnitMismatch
            or ContractFieldDifferenceKind.NullabilityContradiction
            or ContractFieldDifferenceKind.PercentTypeMismatch => DataContractSeverity.Information,
        var other => throw new ArgumentOutOfRangeException(nameof(kind), other, "Unknown contract difference kind."),
    };

    private static string CodeOf(ContractFieldDimension dimension) => dimension switch {
        ContractFieldDimension.Type => "DCT0001",
        ContractFieldDimension.LengthPrecisionScale => "DCT0002",
        ContractFieldDimension.Nullability => "DCT0003",
        ContractFieldDimension.PercentType => "DCT0004",
        var other => throw new ArgumentOutOfRangeException(nameof(dimension), other, "Unknown contract dimension."),
    };

    private static string DimensionCategory(ContractFieldDimension dimension) => dimension switch {
        ContractFieldDimension.Type => "type",
        ContractFieldDimension.LengthPrecisionScale => "length",
        ContractFieldDimension.Nullability => "nullability",
        ContractFieldDimension.PercentType => "percent-type",
        var other => throw new ArgumentOutOfRangeException(nameof(dimension), other, "Unknown contract dimension."),
    };

    private static string DifferenceMessage(
        ContractField local, ContractField remote, ContractFieldDimension dimension, ContractFieldDifferenceKind kind) =>
        FormattableString.Invariant(
            $"'{local.Origin.Identity}' ({Describe(local)}) disagrees with '{remote.Origin.Identity}' ({Describe(remote)}) on {dimension} ({kind}).");

    private static string PercentTypeMessage(ContractField anchored, ContractField column) =>
        FormattableString.Invariant(
            $"PL/SQL declaration '{anchored.Origin.Identity}' ({Describe(anchored)}) does not match resolved column '{column.Origin.Identity}' ({Describe(column)}) on PercentType (PercentTypeMismatch).");

    private static string Describe(ContractField field) =>
        $"type={field.Type.TypeSystem}.{field.Type.Name} family={field.Type.Family} " +
        $"bounds(length={Format(field.Bounds.Length)},unit={field.Bounds.Unit}," +
        $"precision={Format(field.Bounds.Precision)},scale={Format(field.Bounds.Scale)}) " +
        $"nullability={field.Nullability}";

    private static string Format(int? value) =>
        value is { } number ? number.ToString(CultureInfo.InvariantCulture) : "unknown";

    private static int CompareFacts(DataContractFact left, DataContractFact right) {
        var order = SourceSpan.Compare(left.Span, right.Span);
        if (order != 0)
            return order;
        order = left.Dimension.CompareTo(right.Dimension);
        if (order != 0)
            return order;
        order = left.Kind.CompareTo(right.Kind);
        if (order != 0)
            return order;
        order = string.CompareOrdinal(left.Site, right.Site);
        if (order != 0)
            return order;
        order = string.CompareOrdinal(left.Member, right.Member);
        if (order != 0)
            return order;
        order = string.CompareOrdinal(left.Local.Origin.Identity, right.Local.Origin.Identity);
        if (order != 0)
            return order;
        order = string.CompareOrdinal(left.Remote.Origin.Identity, right.Remote.Origin.Identity);
        return order != 0 ? order : string.CompareOrdinal(left.Id, right.Id);
    }

    private sealed record OwnedField(ContractFieldFact Fact, IngestResult? Owner);
}
