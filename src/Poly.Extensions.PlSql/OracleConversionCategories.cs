namespace Poly.Extensions.PlSql;

/// <summary>The categories <see cref="OracleConversionCategoryRule"/> gives a conversion.</summary>
public static class OracleConversionCategories {
    public const string Identity = "plsql.identity";
    public const string CharWidening = "plsql.char.widening";
    public const string CharNarrowing = "plsql.char.narrowing";
    /// <summary>A text whose length is not known, into a sized type.</summary>
    public const string CharNarrowingUnproven = "plsql.char.narrowing-unproven";
    public const string CharCharset = "plsql.char.charset";
    public const string CharToClob = "plsql.char-to-clob";
    public const string ClobToChar = "plsql.clob-to-char";
    public const string ClobCharset = "plsql.clob.charset";
    public const string CharToLong = "plsql.char-to-long";
    public const string LongToChar = "plsql.long-to-char";
    public const string LongToClob = "plsql.long-to-clob";
    public const string ClobToLong = "plsql.clob-to-long";
    public const string CharToNumber = "plsql.char-to-number";
    public const string NumberToChar = "plsql.number-to-char";
    public const string CharToDate = "plsql.char-to-date";
    public const string DateToChar = "plsql.date-to-char";
    public const string CharToTimestamp = "plsql.char-to-timestamp";
    public const string TimestampToChar = "plsql.timestamp-to-char";
    public const string CharToInterval = "plsql.char-to-interval";
    public const string IntervalToChar = "plsql.interval-to-char";
    public const string CharToRaw = "plsql.char-to-raw";
    public const string RawToChar = "plsql.raw-to-char";
    public const string RawWidening = "plsql.raw.widening";
    public const string RawNarrowing = "plsql.raw.narrowing";
    /// <summary>A RAW whose length is not known, into a sized one.</summary>
    public const string RawNarrowingUnproven = "plsql.raw.narrowing-unproven";
    public const string RawToBlob = "plsql.raw-to-blob";
    public const string BlobToRaw = "plsql.blob-to-raw";
    public const string CharToRowid = "plsql.char-to-rowid";
    public const string RowidToChar = "plsql.rowid-to-char";
    public const string RowidWidening = "plsql.rowid.widening";
    public const string RowidNarrowing = "plsql.rowid.narrowing";
    public const string DateToTimestamp = "plsql.date-to-timestamp";
    public const string TimestampToDate = "plsql.timestamp-to-date";
    public const string TimestampWidening = "plsql.timestamp.widening";
    public const string TimestampNarrowing = "plsql.timestamp.narrowing";
    public const string TimestampZone = "plsql.timestamp.zone";
    public const string IntervalWidening = "plsql.interval.widening";
    public const string IntervalNarrowing = "plsql.interval.narrowing";
    public const string NumericWidening = "plsql.numeric.widening";
    public const string NumericNarrowing = "plsql.numeric.narrowing";
    /// <summary>An unconstrained NUMBER into NUMBER(p,s).</summary>
    public const string NumericNarrowingUnproven = "plsql.numeric.narrowing-unproven";
    public const string NumericLossy = "plsql.numeric.lossy";
    /// <summary>A value that may be NULL into a NOT NULL type that holds every other source value. Between numeric types
    /// this is <see cref="NumericNarrowing"/>.</summary>
    public const string NotNull = "plsql.not-null";
}
