using System.Collections;
using System.Data;
using System.Data.Common;
using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Poly.Tests.TestHelpers;

/// <summary>One SELECT a <see cref="QueryCostOracle"/> observed, with the rows consumed and columns per row.</summary>
public sealed record QueryStatementCost(string CommandText, int RowsRead, int Columns);

/// <summary>
/// The measured cost of one operation: how many SELECT statements ran, how many rows and column
/// values they read, and how many entities the context still tracked when measured. A split query
/// reports each SELECT separately in <see cref="Statements"/>; <see cref="ColumnsPerRow"/> is the
/// widest SELECT's column count.
/// </summary>
public sealed record QueryCostResult(
    int SelectCount,
    int RowsRead,
    int ColumnsPerRow,
    int ColumnValues,
    int TrackedEntities,
    IReadOnlyList<QueryStatementCost> Statements);

/// <summary>
/// A reusable query-cost oracle: an EF <see cref="DbCommandInterceptor"/> that records every SELECT the
/// context executes, counts the rows actually read through a delegating <see cref="DbDataReader"/>,
/// and snapshots the tracked entity count. It is the single measurement used by query-cost tests
/// instead of each test growing its own SELECT-only interceptor.
/// </summary>
public sealed class QueryCostOracle : DbCommandInterceptor {
    private readonly List<StatementState> _statements = [];

    private sealed class StatementState(string commandText, int columns) {
        public string CommandText { get; } = commandText;
        public int Columns { get; } = columns;
        public int RowsRead { get; set; }
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default) {
        if (!IsSelect(command.CommandText))
            return ValueTask.FromResult(result);
        return ExecuteAndWrapAsync(command, cancellationToken);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result) {
        if (!IsSelect(command.CommandText))
            return result;
        return InterceptionResult<DbDataReader>.SuppressWithResult(Wrap(command.ExecuteReader(), command.CommandText));
    }

    private async ValueTask<InterceptionResult<DbDataReader>> ExecuteAndWrapAsync(
        DbCommand command, CancellationToken cancellationToken) {
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return InterceptionResult<DbDataReader>.SuppressWithResult(Wrap(reader, command.CommandText));
    }

    private DbDataReader Wrap(DbDataReader reader, string commandText) {
        var state = new StatementState(commandText, reader.FieldCount);
        _statements.Add(state);
        return new CountingReader(reader, state);
    }

    private static bool IsSelect(string commandText) =>
        commandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);

    /// <summary>The measured cost as of now, including the context's currently tracked entities.</summary>
    public QueryCostResult Capture(DbContext context) {
        ArgumentNullException.ThrowIfNull(context);
        var statements = _statements
            .Select(state => new QueryStatementCost(state.CommandText, state.RowsRead, state.Columns))
            .ToList();
        var rows = statements.Sum(statement => statement.RowsRead);
        var columns = statements.Count == 0 ? 0 : statements.Max(statement => statement.Columns);
        var values = statements.Sum(statement => statement.RowsRead * statement.Columns);
        return new QueryCostResult(
            statements.Count,
            rows,
            columns,
            values,
            context.ChangeTracker.Entries().Count(),
            statements);
    }

    /// <summary>Creates a generated context over <paramref name="model"/> with this oracle attached.</summary>
    public DbContext NewContext(EfModel model) {
        ArgumentNullException.ThrowIfNull(model);
        var contextType = model.Db.GetType();
        var builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType);
        var builder = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
        builder.UseSqlite(model.Connection);
        builder.AddInterceptors(this);
        return (DbContext)Activator.CreateInstance(contextType, builder.Options)!;
    }

    private sealed class CountingReader(DbDataReader inner, StatementState state) : DbDataReader {
        public override int Depth => inner.Depth;
        public override int FieldCount => inner.FieldCount;
        public override bool HasRows => inner.HasRows;
        public override bool IsClosed => inner.IsClosed;
        public override int RecordsAffected => inner.RecordsAffected;
        public override object this[int ordinal] => inner[ordinal];
        public override object this[string name] => inner[name];

        public override bool Read() {
            var read = inner.Read();
            if (read)
                state.RowsRead++;
            return read;
        }

        public override async Task<bool> ReadAsync(CancellationToken cancellationToken) {
            var read = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (read)
                state.RowsRead++;
            return read;
        }

        public override bool NextResult() => inner.NextResult();
        public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => inner.NextResultAsync(cancellationToken);
        public override void Close() => inner.Close();
        public override Task CloseAsync() => inner.CloseAsync();
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
        public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);
        public override byte GetByte(int ordinal) => inner.GetByte(ordinal);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
            inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
        public override char GetChar(int ordinal) => inner.GetChar(ordinal);
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
            inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
        public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);
        public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);
        public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);
        public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);
        public override IEnumerator GetEnumerator() => inner.GetEnumerator();
        public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);
        public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);
        public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);
        public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);
        public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);
        public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);
        public override string GetName(int ordinal) => inner.GetName(ordinal);
        public override int GetOrdinal(string name) => inner.GetOrdinal(name);
        public override string GetString(int ordinal) => inner.GetString(ordinal);
        public override object GetValue(int ordinal) => inner.GetValue(ordinal);
        public override int GetValues(object[] values) => inner.GetValues(values);
        public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);
        public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) =>
            inner.IsDBNullAsync(ordinal, cancellationToken);
        public override T GetFieldValue<T>(int ordinal) => inner.GetFieldValue<T>(ordinal);
        public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) =>
            inner.GetFieldValueAsync<T>(ordinal, cancellationToken);
        public override Stream GetStream(int ordinal) => inner.GetStream(ordinal);
        public override TextReader GetTextReader(int ordinal) => inner.GetTextReader(ordinal);
        public override DataTable? GetSchemaTable() => inner.GetSchemaTable();
    }
}
