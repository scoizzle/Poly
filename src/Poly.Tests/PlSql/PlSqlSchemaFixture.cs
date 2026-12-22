using System.Text.Json;

using Poly.Extensions.Ingestion;

namespace Poly.Tests.PlSql;

/// <summary>PL/SQL read with schema files, and one schema in each of their formats.</summary>
internal static class PlSqlSchemaFixture {
    public const string Ddl = """
        CREATE TABLE customers (
          cust_id    NUMBER(10)     NOT NULL,
          code       VARCHAR2(10)   NOT NULL,
          nick       NVARCHAR2(20),
          balance    NUMBER(10,2),
          created_on DATE
        );
        """;

    public const string Csv = """
        OWNER,TABLE_NAME,COLUMN_NAME,DATA_TYPE,DATA_LENGTH,DATA_PRECISION,DATA_SCALE,CHAR_LENGTH,CHAR_USED,NULLABLE,COLUMN_ID
        HR,CUSTOMERS,CUST_ID,NUMBER,22,10,0,0,,N,1
        HR,CUSTOMERS,CODE,VARCHAR2,10,,,10,B,N,2
        HR,CUSTOMERS,NICK,NVARCHAR2,40,,,20,C,Y,3
        HR,CUSTOMERS,BALANCE,NUMBER,22,10,2,0,,Y,4
        HR,CUSTOMERS,CREATED_ON,DATE,7,,,0,,Y,5
        """;

    public const string CsvHeader = "OWNER,TABLE_NAME,COLUMN_NAME,DATA_TYPE,DATA_LENGTH,DATA_PRECISION,DATA_SCALE,CHAR_LENGTH,CHAR_USED,NULLABLE,COLUMN_ID\n";

    /// <summary>The same export as an array of objects, its numbers as numbers and its missing values as null.</summary>
    public static string Json { get; } = ToJson(Csv);

    /// <summary>The same export as SQLcl writes it: lower case names, and texts without a value where one is missing.</summary>
    public static string JsonExport { get; } = "{\"results\":[{\"columns\":[{\"name\":\"OWNER\"}],\"items\":" + ToJson(Csv, name => name.ToLowerInvariant(), "\"\"") + "}]}";

    private static string ToJson(string csv, Func<string, string>? spell = null, string missing = "null") {
        var lines = csv.ReplaceLineEndings("\n").Split('\n');
        var header = lines[0].Split(',');
        return "[\n" + string.Join(",\n", lines[1..].Select(line => "{" + string.Join(",", header.Zip(line.Split(','), (name, value) =>
            JsonSerializer.Serialize(spell?.Invoke(name) ?? name) + ":" + (value.Length == 0 ? missing : value.All(char.IsAsciiDigit) ? value : JsonSerializer.Serialize(value)))) + "}")) + "\n]";
    }

    /// <summary>Reads a document with schema files of the given names and texts, in order.</summary>
    public static IngestResult ReadWith(string source, (string Name, string Text)[] schema, params (string Name, string Value)[] options) {
        using var package = new PlSqlSourcePackage(("a.pkb", source));
        return package.Ingest(references: Write(package, schema), options: options);
    }

    /// <summary>Writes schema files beside a package's documents and returns their paths.</summary>
    public static string[] Write(PlSqlSourcePackage package, params (string Name, string Text)[] schema) => [.. schema.Select(file => {
        var path = Path.Combine(package.Root, file.Name);
        File.WriteAllText(path, file.Text);
        return path;
    })];

    /// <summary>The types of anchors such as <c>t.c%TYPE</c>, separated by a blank, as the conversion of each to a text says them;
    /// an entry's code where one is unresolved.</summary>
    public static string TypesOf(string anchors, (string Name, string Text)[] schema, params (string Name, string Value)[] options) {
        var names = anchors.Split(' ');
        var result = ReadWith("CREATE PROCEDURE p IS s VARCHAR2(1);\n" + string.Join("\n", names.Select((name, i) => $"v{i} {name};")) + "\nBEGIN\n"
            + string.Join("\n", names.Select((_, i) => $"s := v{i};")) + "\nEND;\n/\n", schema, options);
        return string.Join("; ", names.Select((_, i) =>
            result.Conversions.SingleOrDefault(fact => fact.Span.Line == i + names.Length + 3)?.SourceType
            ?? result.Coverage.Entries.Single(entry => entry.Span!.Line == i + 2).Code!));
    }
}
