using System.Collections.Immutable;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Schema;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>What the lowering of a source set gives the analysis: nodes, the facts to stamp on them, and what each
/// conversion on them is called.</summary>
internal sealed record PlSqlLowered(
    CompilationUnitNode Root,
    IReadOnlyList<(Node Node, ITypeDefinition Type)> Types,
    IReadOnlyList<(Node Node, ITypeMember Member)> Members,
    IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> Sites,
    IReadOnlyDictionary<NodeId, ConversionSite> FailureSites,
    IReadOnlyList<(Node Node, IAnalysisMetadata Metadata)> Facts,
    IReadOnlySet<(SourceSpan Span, string Code)> Reported,
    IReadOnlyList<CoverageLedgerEntry> Entries,
    IReadOnlyList<PlSqlDeferredReport> Deferred);

/// <summary>A lowering report that follows a conversion site on the same value, so the conversion check decides first.</summary>
internal sealed record PlSqlDeferredReport(SourceSpan Span, string? Member, PlSqlReason Reason);

/// <summary>
/// Lowers a source set to Poly's nodes and resolves its names while it does: named arguments and overloads decide what a
/// call's nodes are. It decides no conversion. It checks every place where a value meets a type, so that a pair Oracle does
/// not convert is a ledger entry; the shared pass, which reads the stamped types, records the pairs it does convert.
/// </summary>
internal sealed partial class PlSqlLowering {
    /// <summary>Deeper expressions continue in a node of their own, because the passes over the nodes recurse.</summary>
    private const int MaxDepth = 64;

    private static OracleType Boolean { get; } = new OracleSimpleType(OracleSimpleKind.Boolean);
    private static OracleType Integer => OracleNumerics.OfRank(OracleNumerics.Integer);
    private static OracleType Number => OracleNumerics.Number;

    private readonly PlSqlSourceSet _set;
    private readonly SchemaCatalog _schema;
    private readonly OracleLengthSemantics _session;
    /// <summary>One record type for each table, so that all records of a table have the same type.</summary>
    private readonly Dictionary<SchemaTable, PlSqlRecord> _rowTypes = new(ReferenceEqualityComparer.Instance);
    private readonly List<PlSqlPackageScopes> _packages = [];
    private readonly List<PlSqlRoutineSymbol> _standalone = [];
    private readonly Dictionary<PlSqlSyntax, PlSqlSymbol> _declared = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<PlSqlSymbol, PlSqlExceptionDefinition> _exceptionSymbols = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, PlSqlExceptionDefinition> _exceptionNames = new(StringComparer.Ordinal);

    private readonly Dictionary<PlSqlSubprogram, FailureCallable?> _callableOfSubprogram = new(ReferenceEqualityComparer.Instance);
    private readonly List<PlSqlOperand> _operands = [];
    private readonly List<(Node, ITypeDefinition)> _types = [];
    private readonly List<(Node, ITypeMember)> _members = [];
    private readonly List<PlSqlContractFieldNode> _contractNodes = [];
    private readonly Dictionary<(NodeId, bool), ConversionSite> _sites = [];
    private readonly Dictionary<NodeId, ConversionSite> _failureSites = [];
    private readonly List<CoverageLedgerEntry> _entries = [];
    private readonly List<PlSqlDeferredReport> _deferred = [];
    private readonly HashSet<(PlSqlDocument Document, TokenRange Range, string Code)> _reported = [];
    /// <summary>The expressions that are lowered, or that a type or literal took as its own.</summary>
    private readonly HashSet<PlSqlSyntax> _visited = new(ReferenceEqualityComparer.Instance);

    /// <summary>The methods of the unit that is lowered; a nested subprogram is one of them.</summary>
    private List<MethodDefinitionNode> _methods = [];
    /// <summary>Nodes that belong to the statement being lowered and follow it: copies of OUT parameters, and the inner
    /// part of an expression that is too deep.</summary>
    private List<Node> _following = [];
    /// <summary>The tables of the statement being lowered that have their entry.</summary>
    private HashSet<string> _unresolvedTables = [];
    /// <summary>What RETURN converts to; null where no value can be returned.</summary>
    private ITypeDefinition? _returned;
    /// <summary>Inside an old-style outer-join operand <c>col(+)</c>, whose column holds its stored value in the condition.</summary>
    private bool _inOuterJoinOperand;

    private PlSqlLowering(PlSqlSourceSet set, SchemaCatalog schema, OracleLengthSemantics session) => (_set, _schema, _session) = (set, schema, session);

    /// <summary>Call it on the parse stack: expressions and blocks recurse up to the reader's nesting limit.</summary>
    public static PlSqlLowered Lower(PlSqlSourceSet set, SchemaCatalog schema, OracleLengthSemantics session, CancellationToken cancellationToken) =>
        new PlSqlLowering(set, schema, session).Lower(cancellationToken);

    private PlSqlLowered Lower(CancellationToken cancellationToken) {
        // Every package's declarations come first, so neither the order of the documents nor that of the packages matters.
        foreach (var units in _set.Packages)
            _packages.Add(Declare(units));
        foreach (var document in _set.Documents) {
            foreach (var unit in document.Units) {
                if (unit is PlSqlStandaloneSubprogram { Subprogram: { Header.Name: not null } subprogram }) {
                    var outside = new PlSqlScope(document, unit.Range, name: null, member: null, parent: null);
                    Populate(outside, [subprogram]);
                    _standalone.AddRange(outside.Find(subprogram.Header.Name.Parts[^1].Folded, outside, unit.Range.End).OfType<PlSqlRoutineSymbol>());
                }
            }
        }

        var types = new List<TypeDefinitionNode>();
        for (var i = 0; i < _set.Packages.Length; i++) {
            cancellationToken.ThrowIfCancellationRequested();
            types.Add(LowerPackage(_set.Packages[i], _packages[i]));
        }
        _methods = [];
        var statements = new List<Node>();
        foreach (var document in _set.Documents) {
            foreach (var unit in document.Units) {
                cancellationToken.ThrowIfCancellationRequested();
                statements.AddRange(Following(() => LowerUnit(unit, document)));
            }
        }
        statements.AddRange(_methods);
        statements.AddRange(_contractNodes);

        foreach (var operand in _operands) {
            if (operand.Type is { } type and not PlSqlUnresolved)
                _types.Add((operand.Node, type));
        }
        PublishNullabilityFacts();
        var root = new CompilationUnitNode([], null, types, statements);
        _entries.AddRange(PlSqlSafetyNet.Check(root, _operands, [.. _set.Coverage.Entries, .. _entries]));
        _entries.AddRange(PlSqlSafetyNet.CheckVisited(_set.Documents, _visited, [.. _set.Coverage.Entries, .. _entries]));
        var reported = _reported.Select(static reported => (reported.Document.SpanOf(reported.Range), reported.Code))
            .ToHashSet();
        return new(root, _types, _members, _sites, _failureSites, _facts, reported, _entries, _deferred);
    }

    /// <summary>A unit outside any package.</summary>
    private Node? LowerUnit(PlSqlUnit unit, PlSqlDocument document) {
        var outside = new PlSqlScope(document, unit.Range, name: null, member: null, parent: null);
        return unit switch {
            PlSqlStandaloneSubprogram { Subprogram: var subprogram } =>
                LowerSubprogram(subprogram, _declared.TryGetValue(subprogram, out var symbol) ? symbol.Scope : outside),
            PlSqlAnonymousBlock { Block: var block, Labels: var labels } => LowerBlock(block, outside, [.. labels.Select(static label => label.Name.Folded)]),
            PlSqlPackage or PlSqlUnreadUnit => null,
        };
    }

    private PlSqlPackageScopes Declare(PlSqlPackageUnits units) {
        var specification = Declare(units.SpecificationDocument, units.Specification, parent: null);
        var body = Declare(units.BodyDocument, units.Body, specification);
        var name = units.Specification?.Name ?? units.Body?.Name;
        var stated = units.Specification?.Name is { Parts.Length: > 1 } ? units.Specification.Name : units.Body?.Name;
        return new(stated is { Parts.Length: > 1 } ? stated.Parts[0].Folded : null, name?.Parts[^1].Folded ?? "", specification, body);
    }

    private PlSqlScope? Declare(PlSqlDocument? document, PlSqlPackage? package, PlSqlScope? parent) {
        if (document is null || package is null)
            return null;
        var scope = new PlSqlScope(document, package.Range, package.Name?.Parts[^1].Folded, package.Name?.Folded, parent) {
            ExtendsParent = parent is not null, LacksSpecification = package.IsBody && parent is null,
        };
        Populate(scope, package.Body.Declarations);
        return scope;
    }

    /// <summary>Adds a scope's declarations to it. Types are resolved when something first needs them.</summary>
    private void Populate(PlSqlScope scope, ImmutableArray<PlSqlDeclaration> declarations) {
        foreach (var declaration in declarations) {
            PlSqlSymbol? symbol = declaration switch {
                PlSqlVariable variable => new PlSqlVariableSymbol(variable.Name.Folded, scope, variable.Range.End, variable.Type) {
                    IsNotNull = variable.IsNotNull, IsConstant = variable.IsConstant, Initializer = variable.Initializer,
                    DeclarationRange = variable.Range,
                },
                PlSqlSubtype { Name: var name } => new PlSqlTypeSymbol(name.Folded, scope, declaration),
                PlSqlRecordType { Name: var name } => new PlSqlTypeSymbol(name.Folded, scope, declaration),
                PlSqlCollectionType { Name: var name } => new PlSqlTypeSymbol(name.Folded, scope, declaration),
                PlSqlRefCursorType { Name: var name } => new PlSqlTypeSymbol(name.Folded, scope, declaration),
                PlSqlException { Name: var name } => new PlSqlExceptionSymbol(name.Folded, scope, declaration.Range.End),
                PlSqlCursor cursor => new PlSqlCursorSymbol(cursor.Name.Folded, scope, cursor, FormalsOf(cursor.Parameters, scope)),
                PlSqlSubprogram { Header.Name: { } name } subprogram =>
                    new PlSqlRoutineSymbol(name.Parts[^1].Folded, scope, subprogram, FormalsOf(subprogram.Header.Parameters, scope)),
                PlSqlUnreadDeclaration { Name: { } name } => new PlSqlUnreadSymbol(name.Folded, scope, declaration.Range.End),
                PlSqlPragma or PlSqlSubprogram or PlSqlUnreadDeclaration => null,
            };
            if (declaration is PlSqlUnreadDeclaration or PlSqlSubprogram { Header.Name: null })
                scope.AddUnread(declaration is PlSqlSubprogram { Header: var header } ? header.Range : declaration.Range);
            if (symbol is not null) {
                scope.Add(symbol);
                _declared.Add(declaration, symbol);
            }
        }
    }

    private static PlSqlFormal[] FormalsOf(ImmutableArray<PlSqlParameter> parameters, PlSqlScope scope) => [
        .. parameters.Select(parameter => new PlSqlFormal(parameter.Mode, new PlSqlVariableSymbol(parameter.Name.Folded, scope, parameter.Range.End, parameter.Type) {
            IsFormal = true, IsConstant = parameter.Mode is PlSqlParameterMode.In, Initializer = parameter.Default,
            DeclarationRange = parameter.Range,
        })),
    ];

    /// <summary>Says that a form's expressions are not lowered because the form as a whole is what they mean.</summary>
    private void MarkVisited(PlSqlSyntax form) {
        var pending = new Stack<PlSqlSyntax>([form]);
        while (pending.TryPop(out var next)) {
            _visited.Add(next);
            foreach (var child in PlSqlTokenAccount.ChildrenOf(next))
                pending.Push(child);
        }
    }

    // What the nodes carry.

    /// <summary>Adds an expression. One that is too deep becomes a node after the statement, and a variable stands for it.</summary>
    private PlSqlOperand Add(PlSqlOperand operand) {
        _operands.Add(operand);
        if (operand.Depth < MaxDepth)
            return operand;
        _following.Add(operand.Node);
        var standIn = new PlSqlOperand(new Variable("expression"), operand.Type, operand.Scope, operand.Range) {
            IsNull = operand.IsNull, IsNeverNull = operand.IsNeverNull, IsExplainedElsewhere = operand.IsExplainedElsewhere, Joins = [operand],
        };
        _operands.Add(standIn);
        return standIn;
    }

    private static int DepthOver(params ReadOnlySpan<PlSqlOperand> parts) {
        var depth = 0;
        foreach (var part in parts)
            depth = Math.Max(depth, part.Depth);
        return depth + 1;
    }

    /// <summary>Whether one of the parts is untyped because of an entry that is not at this expression.</summary>
    private static bool IsExplainedBy(params ReadOnlySpan<PlSqlOperand> parts) {
        foreach (var part in parts) {
            if (part is { IsUnresolved: true, IsExplainedElsewhere: true })
                return true;
        }
        return false;
    }

    private void SetSite(Node node, PlSqlOperand source, string site) =>
        _sites[(node.Id, true)] = new(site, source.Scope.Document.SpanOf(source.Range), source.Scope.Member);

    private Node TypeNode(ITypeDefinition type) {
        var node = new TypeDefinitionReference(type);
        if (type is not PlSqlUnresolved)
            _types.Add((node, type));
        return node;
    }

    private void Defer(PlSqlScope scope, TokenRange range, PlSqlReason reason) =>
        _deferred.Add(new(scope.Document.SpanOf(range), scope.Member, reason));

    private void Report(PlSqlScope scope, TokenRange range, PlSqlReason reason) {
        if (_reported.Add((scope.Document, range, reason.Code)))
            _entries.Add(new(reason.Kind, reason.Construct, reason.Code, scope.Document.Path, scope.Document.SpanOf(range), scope.Member));
    }

    /// <summary>The nodes of one statement or declaration, and the ones that follow it.</summary>
    private List<Node> Following(Func<Node?> lower) {
        var (following, unresolved) = (_following, _unresolvedTables);
        (_following, _unresolvedTables) = ([], new(StringComparer.Ordinal));
        var node = lower();
        List<Node> nodes = node is null ? _following : [node, .. _following];
        (_following, _unresolvedTables) = (following, unresolved);
        return nodes;
    }
}
