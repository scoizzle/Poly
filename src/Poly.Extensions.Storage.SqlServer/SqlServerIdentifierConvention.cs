using Poly.Extensions.Storage;

namespace Poly.Extensions.Storage.SqlServer;

/// <summary>
/// Storage convention that validates SQL Server identifier length limits.
///
/// SQL Server limits regular identifiers to 128 characters.
/// This convention rejects final column names and table names that exceed that
/// limit with a clear <see cref="InvalidOperationException"/> (fail-closed).
/// </summary>
public sealed class SqlServerIdentifierConvention : IStorageConvention {
    /// <summary>SQL Server maximum identifier length (regular identifiers).</summary>
    public const int MaxIdentifierLength = 128;

    /// <summary>Projection is identity; limits are checked on final names by <see cref="Validate"/>.</summary>
    public StorageEntity? ProjectEntity(Entity entity, StorageEntity baseline) => null;

    /// <summary>Projection is identity; limits are checked on final names by <see cref="Validate"/>.</summary>
    public StorageColumn? ProjectColumn(Property property, StorageColumn baseline) => null;

    /// <summary>
    /// SQL Server cannot index <c>nvarchar(max)</c> or <c>varbinary(max)</c> as a unique key (error 1919).
    /// A length-bounded Text column is emitted as length-bearing (EF derives <c>nvarchar(n)</c>), and a
    /// declared bounded type is the author's own choice; every other unique column is indexable.
    /// </summary>
    public bool IsUniqueKeyIndexable(StorageColumn column) {
        ArgumentNullException.ThrowIfNull(column);
        if (!column.IsUnique)
            return true;
        if (column.IsColumnTypeDeclared)
            return !IsUnbounded(column.ColumnType);
        if (column.DomainType is "Text" or "String")
            return column.MaxLength is not null;
        return !IsUnbounded(column.ColumnType);
    }

    private static bool IsUnbounded(string columnType) =>
        string.Equals(columnType, "nvarchar(max)", StringComparison.OrdinalIgnoreCase)
        || string.Equals(columnType, "varbinary(max)", StringComparison.OrdinalIgnoreCase);

    /// <summary>Rejects final table and column names exceeding 128 characters.</summary>
    public void Validate(StorageEntity entity) {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity.TableName.Length > MaxIdentifierLength) {
            throw new InvalidOperationException(
                $"Entity '{entity.Name}': table name '{entity.TableName}' " +
                $"({entity.TableName.Length} chars) exceeds SQL Server maximum " +
                $"identifier length of {MaxIdentifierLength}.");
        }
        foreach (var column in entity.Columns) {
            if (column.ColumnName.Length > MaxIdentifierLength) {
                throw new InvalidOperationException(
                    $"Property '{column.Name}': column name '{column.ColumnName}' " +
                    $"({column.ColumnName.Length} chars) exceeds SQL Server maximum " +
                    $"identifier length of {MaxIdentifierLength}.");
            }
        }
    }
}
