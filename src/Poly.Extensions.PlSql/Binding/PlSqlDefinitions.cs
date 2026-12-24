using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>A type that is no scalar: nothing converts to or from it, and each declaration is a type of its own.</summary>
internal closed class PlSqlDefinition(string name) : ITypeDefinition {
    public string Name { get; } = name;
    public ITypeSystem System => OracleTypeSystem.Shared;
    public string? Namespace => null;
    public ITypeDefinition? BaseType => null;
    public IEnumerable<ITypeDefinition> Interfaces => [];
    public IEnumerable<IParameter> GenericParameters => [];
    public IEnumerable<ITypeMember> Members => [];
    public IEnumerable<ITypeOperator> Operators => [];
    public IEnumerable<ITypeConversion> Conversions => [];
}

/// <summary>What an expression or declaration has when its type is not known and a ledger entry says why.</summary>
internal sealed class PlSqlUnresolved : PlSqlDefinition {
    private PlSqlUnresolved() : base("UNRESOLVED") { }
    public static PlSqlUnresolved Type { get; } = new();
}

/// <summary>A field. <paramref name="Name"/> is null when no source can name it: a cursor's column that is an expression without an alias.</summary>
internal sealed record PlSqlRecordField(string? Name, ITypeDefinition Type);

/// <summary>A RECORD type, or the %ROWTYPE of a table or cursor when <paramref name="isRowType"/>.</summary>
internal sealed class PlSqlRecord(string name, IReadOnlyList<PlSqlRecordField> fields, bool isRowType = false) : PlSqlDefinition(name) {
    public IReadOnlyList<PlSqlRecordField> Fields { get; } = fields;
    public bool IsRowType { get; } = isRowType;

    public PlSqlRecordField? Find(string name) => Fields.FirstOrDefault(field => field.Name == name);
}

/// <summary>A nested table, varray or associative array.</summary>
internal sealed class PlSqlCollection(string name, ITypeDefinition element, ITypeDefinition index) : PlSqlDefinition(name) {
    public ITypeDefinition Element { get; } = element;
    public ITypeDefinition Index { get; } = index;
    /// <summary>It has an INDEX BY, and so no constructor that takes elements alone.</summary>
    public bool IsAssociative { get; init; }
    public PlSqlElement Item => new(this);
}

/// <summary>A cursor's type; <paramref name="row"/> is null for a weak one, which any query opens.</summary>
internal sealed class PlSqlCursorType(string name, ITypeDefinition? row) : PlSqlDefinition(name) {
    public static PlSqlCursorType SysRefCursor { get; } = new("SYS_REFCURSOR", row: null);
    public ITypeDefinition? Row { get; } = row;
}

/// <summary>What <c>collection(index)</c> reads or writes.</summary>
internal sealed record PlSqlElement(PlSqlCollection Collection) : ITypeProperty {
    public MemberKind Kind => MemberKind.Indexer;
    public string Name => "Item";
    public ITypeDefinition MemberTypeDefinition => Collection.Element;
    public ITypeDefinition DeclaringTypeDefinition => Collection;
    public IEnumerable<IParameter> Parameters => [new OracleParameter(0, "index", Collection.Index)];
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Instance;
    public Mutability Mutability => Mutability.Mutable;
}

/// <summary>A PL/SQL exception named by a handler or declaration. Identity is the declaring symbol (or the folded
/// name when no declaration resolves), scoped to one lowering session, so references to one declaration share a
/// definition and distinct declarations never do.</summary>
internal sealed class PlSqlExceptionDefinition(string foldedName) : ITypeDefinition {
    public string FoldedName { get; } = foldedName;
    public string Name { get; } = foldedName;
    public ITypeSystem System => OracleTypeSystem.Shared;
    public string? Namespace => null;
    public ITypeDefinition? BaseType => null;
    public IEnumerable<ITypeDefinition> Interfaces => [];
    public IEnumerable<IParameter> GenericParameters => [];
    public IEnumerable<ITypeMember> Members => [];
    public IEnumerable<ITypeOperator> Operators => [];
    public IEnumerable<ITypeConversion> Conversions => [];
}

/// <summary>The action a PL/SQL transaction control statement performs.</summary>
internal enum OracleTransactionAction {
    Commit,
    Rollback,
    RollbackToSavepoint,
    Savepoint,
}

/// <summary>A resolved PL/SQL transaction control statement, carried as the member an Invoke names so the analysis
/// can classify the action without a language-private pass.</summary>
internal sealed record OracleTransactionMember(OracleTransactionAction Action) : ITypeMember {
    public MemberKind Kind => MemberKind.Method;
    public string Name => Action switch {
        OracleTransactionAction.Commit => "COMMIT",
        OracleTransactionAction.Rollback => "ROLLBACK",
        OracleTransactionAction.RollbackToSavepoint => "ROLLBACK TO SAVEPOINT",
        OracleTransactionAction.Savepoint => "SAVEPOINT",
        _ => throw new UnreachableException(),
    };
    public ITypeDefinition MemberTypeDefinition => OracleDefinition.NoValue;
    public ITypeDefinition DeclaringTypeDefinition => OracleDefinition.Source;
    public IEnumerable<IParameter> Parameters => [];
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Static;
    public Mutability Mutability => Mutability.Mutable;
}
