using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Interpretation.Contracts;

namespace Poly.IntegrationTests.Ingestion;

/// <summary>The shared post-lowering seam is exercised end to end by both front-end entry shapes:
/// C# lowers each document to its own tree and calls <c>IngestPackage</c>; PL/SQL lowers one package tree
/// and calls <c>Ingest</c>. Contract fields and failure paths must flow from both without an unsited entry.</summary>
public class PostLoweringSeamIntegrationTests {
    private static IReadOnlyList<string> CoreReferences() {
        var directory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return [.. new[] { "System.Private.CoreLib", "System.Runtime" }
            .Select(name => Path.Combine(directory, name + ".dll"))];
    }

    [Test]
    public async Task CSharpPackageAndPlSqlSingleTree_PublishContractFieldsAndFailures_ThroughOneSeam() {
        var root = Directory.CreateTempSubdirectory("poly-seam-integration-").FullName;
        try {
            await File.WriteAllTextAsync(Path.Combine(root, "A.cs"), """
                namespace Demo {
                    public class Rec {
                        public string Name { get; set; } = "";
                        public float F(long x) => x;
                        public void M() { try { } catch (System.Exception) { } }
                    }
                }
                """);
            var csharp = new RoslynCSharpFrontEnd().Ingest(new SourcePackageRequest(
                "CSharp", root, ["A.cs"], references: CoreReferences()));
            await Assert.That(csharp.ContractFields.Single(static fact => fact.Field.Origin.Identity == "Demo.Rec.Name").Span).IsNotNull();
            await Assert.That(csharp.Failures.Single().Site).IsEqualTo("csharp.catch.empty");
            await Assert.That(csharp.Conversions.Single(static fact => fact.SourceType == "long" && fact.TargetType == "float").Category)
                .IsEqualTo("csharp.numeric.lossy");
            await Assert.That(csharp.Coverage.Entries.Any(static entry =>
                entry.Code == PostLoweringIngestion.TreeUnsitedCode || entry.Construct.StartsWith("contract-field", StringComparison.Ordinal))).IsFalse();

            await File.WriteAllTextAsync(Path.Combine(root, "schema.sql"), "CREATE TABLE t (code VARCHAR2(10));");
            await File.WriteAllTextAsync(Path.Combine(root, "pkg.sql"), """
                CREATE PROCEDURE p IS
                  v t.code%TYPE;
                BEGIN
                  NULL;
                EXCEPTION
                  WHEN OTHERS THEN NULL;
                END;
                /
                """);
            var plsql = new PlSqlPackageFrontEnd().Ingest(new SourcePackageRequest(
                "PlSql", root, ["pkg.sql"], schemaReferences: [Path.Combine(root, "schema.sql")]));
            var variable = plsql.ContractFields.Single(static fact => fact.Field.Origin.Identity == "P.V");
            await Assert.That((variable.Field.Origin.Role, variable.Span!.Line)).IsEqualTo((ContractFieldRole.Variable, 2));
            await Assert.That(plsql.ContractFields.Any(static fact =>
                fact.Field.Origin.Role == ContractFieldRole.Column && fact.Field.Origin.Identity == "T.CODE")).IsTrue();
            await Assert.That(plsql.Failures.Single().Site).IsEqualTo("plsql.handler.others-null");
            await Assert.That(plsql.Coverage.Entries.Any(static entry =>
                entry.Code is "tree-unsited" or "plsql-unsited")).IsFalse();
        }
        finally {
            Directory.Delete(root, recursive: true);
        }
    }
}
