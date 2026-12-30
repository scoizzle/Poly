using Poly.Extensions.Storage;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

using Poly.Extensions.CSharp;

using Poly.Interpretation;
namespace Poly.Extensions.Product;

// DbContextGenerator (Constraints) — column fluent chain (type, required, length, default) and CHECK SQL.
public sealed partial class DbContextGenerator {
    /// <summary>Builds Syntax IR for a column's fluent configuration chain.</summary>
    private Node BuildColumnConfigNode(Parameter bParam, StorageColumn col) {
        var colName = col.ColumnName;
        var propName = col.Name;
        var needsHasColumnName = !string.Equals(colName, propName, StringComparison.Ordinal);

        // b.Property(x => x.PropName)
        var xParam = new Parameter("x");
        Node chain = new Invoke(
            new Member(bParam, "Property"),
            new Lambda([xParam], new Member(xParam, propName))
        );

        // .HasColumnName("name")
        if (needsHasColumnName) {
            chain = new Invoke(
                new Member(chain, "HasColumnName"),
                new Constant(colName)
            );
        }

        // Enum columns store the int backing value from the storage type map; the CLR type name is not a SQL type.
        // A declared length is expressed by HasMaxLength. An explicit HasColumnType would carry the
        // provider's unbounded type (nvarchar(max)) and stay on the column, so the unique index EF builds
        // for it is invalid (SQL Server error 1919); a length-bounded Text therefore leaves the type to EF,
        // which derives nvarchar(n) from the max length (#590). An unbounded Text keeps its mapped type.
        // Provider-neutral persistence (#1551) leaves primitive column types to EF and the host provider;
        // only an author-declared column("name", "TYPE") pins a SQL type there.
        var columnType = col.ColumnType;
        var emitsColumnType = !_dialect.IsProviderNeutral || col.IsColumnTypeDeclared;
        var derivesTypeFromLength = !col.IsColumnTypeDeclared
            && col.MaxLength is not null
            && col.DomainType is "Text" or "String";
        if (emitsColumnType && !derivesTypeFromLength) {
            chain = new Invoke(
                new Member(chain, "HasColumnType"),
                new Constant(columnType)
            );
        }
        if (_dialect.IsProviderNeutral && string.Equals(col.ClrTypeName, "decimal", StringComparison.Ordinal)) {
            // #1551: EF's default SQL Server precision is decimal(18,2), which truncates domain
            // Decimal values; pin the wide precision/settings EF's relational providers understand.
            chain = new Invoke(new Member(chain, "HasPrecision"), new Constant(38), new Constant(28));
        }
        var isLocalNamed = ConstraintRules.IsNamedStructMember(_domain, col.Source);
        // No value-object conversion/ComplexProperty is emitted for domain value-type records:
        // structural analysis refuses every stored domain value-type property as DMSTR006. A
        // named constrained scalar is a readonly record struct with an explicit base-scalar
        // conversion; enums, DateTime and Duration carry their own conversions.
        if (isLocalNamed) {
            var named = new NamedTypeReference(col.Source.Type.NamedType!);
            var v = new Parameter("v");
            if (col.IsRequired) {
                var toProvider = new Lambda([v], new Member(v, "Value"));
                var fromProvider = new Lambda([v], new New(named, [v]));
                chain = new Invoke(new Member(chain, "HasConversion"), toProvider, fromProvider);
            }
            else {
                var providerType = new OptionalTypeReference(ProviderTypeNode(col.ClrTypeName));
                var toProvider = new Lambda([v], new Conditional(
                    new Equal(v, new Constant(null)),
                    new TypeCast(new Constant(null), providerType),
                    new Member(new Member(v, "Value"), "Value")));
                var optionalNamed = new OptionalTypeReference(named);
                var fromProvider = new Lambda([v], new Conditional(
                    new Equal(v, new Constant(null)),
                    new TypeCast(new Constant(null), optionalNamed),
                    new New(named, [v])));
                chain = new Invoke(new Member(chain, "HasConversion"), toProvider, fromProvider);
            }
        }
        else if (col.IsEnum) {
            chain = new Invoke(new Member(chain, "HasConversion")) {
                TypeArguments = [TypeReference.To(typeof(int))]
            };
        }
        else if (string.Equals(col.ClrTypeName, "DateTime", StringComparison.Ordinal)) {
            var converter = new Variable(UtcConverterFieldName(col.IsRequired));
            chain = new Invoke(new Member(chain, "HasConversion"), converter, converter);
        }
        else if (_dialect.UsesTicksForDuration(col)
            || (_dialect.IsProviderNeutral && string.Equals(col.ClrTypeName, "TimeSpan", StringComparison.Ordinal))) {
            // Provider-neutral Duration stores ticks as long so no provider maps TimeSpan to a
            // 24-hour time column (#1551); vendor dialects select this through their type maps.
            chain = new Invoke(new Member(chain, "HasConversion"),
                TicksToStore(col.IsRequired), TicksFromStore(col.IsRequired));
        }

        // .IsRequired()
        if (col.IsRequired && !isLocalNamed && !TypeMappingRegistry.IsNonNullableClrValueType(col.ClrTypeName)) {
            chain = new Invoke(new Member(chain, "IsRequired"));
        }

        // .HasMaxLength(n) — a named/reference column reads its shared rules const.
        if (col.MaxLength is not null) {
            var ruleType = ConstraintRules.RuleTypeName(_domain, col.Source.Type, col.Source.Constraints);
            var lengthArg = ruleType is null
                ? (Node)new Constant((int)col.MaxLength.Value)
                : new Member(new NamedTypeReference(ruleType), ConstraintRules.MaxLengthField);
            chain = new Invoke(
                new Member(chain, "HasMaxLength"),
                lengthArg
            );
        }

        // .HasDefaultValue(...) — a literal or enum-member default the database can hold, so a row inserted outside
        // the domain takes the value Create would have written (#563). A runtime default (now/today/guid) is the
        // host's to compute and stays off the schema. EF omits a property from INSERT when its value equals the
        // property's sentinel (the CLR default: 0 / false / null), so a declared default other than the CLR default
        // made a real CLR-default value reload as the store default (#1577). The sentinel is the declared default
        // itself: omitting that exact value is what the database default reproduces, while every other value is
        // written explicitly.
        if (DefaultValueNode(col) is { } defaultValue) {
            chain = new Invoke(new Member(chain, "HasDefaultValue"), defaultValue);
            if (NeedsSentinel(col))
                chain = new Invoke(new Member(chain, "HasSentinel"), DefaultValueNode(col)!);
        }

        return chain;
    }

    private static Node ProviderTypeNode(string clrType) => clrType switch {
        "bool" => TypeReference.To(typeof(bool)),
        "byte" => TypeReference.To(typeof(byte)),
        "decimal" => TypeReference.To(typeof(decimal)),
        "double" => TypeReference.To(typeof(double)),
        "float" => TypeReference.To(typeof(float)),
        "int" => TypeReference.To(typeof(int)),
        "long" => TypeReference.To(typeof(long)),
        "short" => TypeReference.To(typeof(short)),
        "string" => TypeReference.To(typeof(string)),
        "DateTime" => TypeReference.To(typeof(DateTime)),
        "DateOnly" => TypeReference.To(typeof(DateOnly)),
        "TimeOnly" => TypeReference.To(typeof(TimeOnly)),
        "TimeSpan" => TypeReference.To(typeof(TimeSpan)),
        "Guid" => TypeReference.To(typeof(Guid)),
        _ => new TypeReference(clrType),
    };

    private const string RequiredUtcConverterField = "_utcDateTimeConverter";
    private const string OptionalUtcConverterField = "_nullableUtcDateTimeConverter";

    private static string UtcConverterFieldName(bool nonNullable) =>
        nonNullable ? RequiredUtcConverterField : OptionalUtcConverterField;

    private static Node UtcConverterFieldType(bool nonNullable) {
        var dateTime = nonNullable
            ? (Node)new TypeReference("DateTime")
            : new OptionalTypeReference(new TypeReference("DateTime"));
        return new NamedTypeReference("System.Linq.Expressions.Expression",
            TypeArguments: [new NamedTypeReference("System.Func", TypeArguments: [dateTime, dateTime])]);
    }

    /// <summary>
    /// Writes a <c>DateTime</c> column as the instant it names and reads it back as <c>Utc</c>. The store keeps a
    /// clock time and no kind, so a value read back was <c>Unspecified</c> and the GET text lost its <c>Z</c> (#937).
    /// <c>Local</c> is written as its UTC instant; <c>Utc</c> and <c>Unspecified</c> keep their clock time — the DSL's
    /// <c>Now</c> is one UTC clock, so an absent marker means that same clock.
    /// </summary>
    private static Node UtcToStore(bool nonNullable) {
        var v = new Parameter("v");
        var value = nonNullable ? (Node)v : new Member(v, "Value");
        return new Lambda([v], nonNullable ? ToUtc(value) : WhenPresent(v, ToUtc(value)));
    }

    /// <summary>The one UTC normalizer (#1550/#937): Local becomes its UTC instant; Unspecified is the UTC
    /// clock (Kind fixed without shifting ticks); Utc is unchanged.</summary>
    private static Node ToUtc(Node value) =>
        new Invoke(new Member(new TypeReference("Poly.Runtime.DateTimeInstant"), "ToUtc"), value);

    /// <summary><c>v == null ? (DateTime?)null : <paramref name="whenPresent"/></c> — an optional column's converter.
    /// The cast is what types the converter's provider side as <c>DateTime?</c>; an untyped <c>null</c> arm leaves the
    /// conversion inferable only as an identity, which finds no <c>HasConversion</c> overload that takes two lambdas.</summary>
    private static Node WhenPresent(Node v, Node whenPresent) =>
        new Conditional(new Equal(v, new Constant(null!)),
            new Default(new OptionalTypeReference(new TypeReference("DateTime"))),
            whenPresent);

    /// <summary>A <c>bigint</c> Duration column stores <see cref="TimeSpan"/> ticks: the full signed range,
    /// including values outside a 24-hour SQL <c>time</c>.</summary>
    private static Node TicksToStore(bool nonNullable) {
        var v = new Parameter("v");
        Node ticks = nonNullable
            ? new Member(v, "Ticks")
            : new Member(new Member(v, "Value"), "Ticks");
        if (nonNullable)
            return new Lambda([v], ticks);
        return new Lambda([v], new Conditional(
            new Equal(v, new Constant(null!)),
            new TypeCast(new Constant(null!), new OptionalTypeReference(TypeReference.To(typeof(long)))),
            ticks));
    }

    /// <summary>The other half of <see cref="TicksToStore"/>: a stored tick count reads back as <c>TimeSpan</c>.</summary>
    private static Node TicksFromStore(bool nonNullable) {
        var v = new Parameter("v");
        Node value = nonNullable ? v : new Member(v, "Value");
        Node span = new New(TypeReference.To(typeof(TimeSpan)), value);
        if (nonNullable)
            return new Lambda([v], span);
        return new Lambda([v], new Conditional(
            new Equal(v, new Constant(null!)),
            new TypeCast(new Constant(null!), new OptionalTypeReference(TypeReference.To(typeof(TimeSpan)))),
            span));
    }

    /// <summary>
    /// The C# node a column's <see cref="DefaultValueConstraint"/> states, or null when the database cannot hold it.
    /// Mirrors <c>DomainModuleLowering.LowerDefaultConstantNode</c> so the column's default and Create's agree: a
    /// literal (bool, string, integral — decimal when the column maps to <c>decimal</c>) or an enum member; a runtime
    /// default (<c>now</c>, <c>today</c>, <c>guid</c>) is computed by the host and gets no column default.
    /// </summary>
    private Node? DefaultValueNode(StorageColumn col) {
        if (col.Constraints.OfType<DefaultValueConstraint>().FirstOrDefault()?.Expression is not { } expression)
            return null;

        Node? baseDefault = null;
        if (expression is Literal { Value: var literal }) {
            baseDefault = literal switch {
                bool or string => new Constant(literal),
                // The column's own CLR type decides the constant, as TargetTypeAdapter.IsDecimal does in lowering.
                long integral => new Constant(ColumnConstant(col, integral)),
                int narrow => new Constant(ColumnConstant(col, narrow)),
                _ => null,
            };
        }
        else if (expression is PropertyAccess access && col.IsEnum
            && DomainEnums.ByName(_domain).TryGetValue(col.DomainType, out var enumType)
            && enumType.MemberNames.Contains(access.Name, StringComparer.Ordinal)) {
            baseDefault = new Member(new NamedTypeReference(col.DomainType), access.Name);
        }

        if (baseDefault is null)
            return null;
        // A named constrained column's model type is its record struct: the EF default and
        // sentinel carry that value object, not a bare base scalar.
        if (ConstraintRules.IsNamedStructMember(_domain, col.Source))
            return new New(new NamedTypeReference(col.Source.Type.NamedType!), [baseDefault]);
        return baseDefault;
    }

    /// <summary>True when the column's declared default differs from the CLR default EF uses as its unset sentinel,
    /// so the model needs <c>HasSentinel(declaredDefault)</c> to keep explicit CLR-default values (#1577).</summary>
    private bool NeedsSentinel(StorageColumn col) {
        if (col.Constraints.OfType<DefaultValueConstraint>().FirstOrDefault()?.Expression is not { } expression)
            return false;
        // A nullable column's EF sentinel is null, so every non-null declared default needs a sentinel to keep an
        // explicit null from being replaced by the database default.
        if (!col.IsRequired)
            return true;
        return expression switch {
            Literal { Value: bool value } => value,
            // A string literal is never null, and EF's string sentinel is null.
            Literal { Value: string } => true,
            Literal { Value: long integral } => integral != 0,
            Literal { Value: int narrow } => narrow != 0,
            PropertyAccess access when col.IsEnum
                && DomainEnums.ByName(_domain).TryGetValue(col.DomainType, out var enumType)
                && enumType.MemberNames.Count > 0 =>
                !string.Equals(enumType.MemberNames[0], access.Name, StringComparison.Ordinal),
            _ => false,
        };
    }

    /// <summary>An integral default in the column's CLR type: <c>decimal</c> for a decimal column, <c>int</c> for an
    /// int column, otherwise the <c>long</c> the DSL parses. Each arm converts to <c>object</c> explicitly: arms
    /// unify on the best common type otherwise, which would box every arm as <c>decimal</c>.</summary>
    private static object ColumnConstant(StorageColumn col, long value) => col.ClrTypeName switch {
        "decimal" => (decimal)value,
        "int" => (object)(int)value,
        _ => value,
    };

    /// <summary>Builds the SQL predicate for a verified column's CHECK constraint from the pack's dialect.</summary>
    private string CheckSql(StorageColumn column) => _dialect.RangeCheckSql(column, column.VerifiedRange!);

    /// <summary>
    /// The SQL predicate a text column's declared <see cref="LengthConstraint"/> states, or null when it states
    /// nothing. Built from the constraint, not <see cref="StorageColumn.MaxLength"/> (Email's 256 is an unrelated
    /// mapping fallback). The pack's dialect owns the length expressions and quoting.
    /// </summary>
    private string? LengthCheckSql(StorageColumn col) {
        if (col.Constraints.OfType<LengthConstraint>().FirstOrDefault() is not { } length)
            return null;
        return _dialect.LengthCheckSql(col, length);
    }
}
