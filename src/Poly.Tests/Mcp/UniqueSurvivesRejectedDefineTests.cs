using Poly.Extensions.Storage;
namespace Poly.Tests.Mcp;

/// <summary>
/// #387: a <b>rejected</b> change is still an analysis of the live domain.
/// <para>
/// <c>poly_define</c> analyzing the live session binds it into
/// <see cref="Poly.DomainModeling.Analysis.RuntimeAnalysisCache"/>. Binding a different session
/// evicts the module the executor is running, so a rejected change must leave the next create
/// lowering with <c>UniqueConstraintCompiler</c> — the same failure as
/// <see cref="UniqueSurvivesExportTests"/>, reached through the write path instead of the read one.
/// </para>
/// </summary>
public class UniqueSurvivesRejectedDefineTests {
    private const string Dsl = """
        domain DefineUnique
        Agent: entity {
          Handle: Text unique
        }
        """;

    [Test]
    public async Task Create_DuplicateUnique_AfterRejectedDefine_StillFails() {
        var (sessionId, _) = McpTestTools.Store.Create("DefineUnique");
        await Assert.That(McpTestTools.Surface.Define(sessionId, Dsl).Success).IsTrue();

        await Assert.That(McpTestTools.Surface.Create(sessionId, "Agent", """{"Handle":"sam"}""").Ok).IsTrue();

        var rejected = McpTestTools.Surface.Define(sessionId, """
            domain DefineUnique
            Agent: entity {
              Handle: Text unique
              Bad: Ghost
            }
            """);
        await Assert.That(rejected.Success).IsFalse().Because("the property references an unknown type");

        var duplicate = McpTestTools.Surface.Create(sessionId, "Agent", """{"Handle":"sam"}""");
        await Assert.That(duplicate.Ok).IsFalse()
            .Because("a rejected define must leave the running module exactly as it was");
        await Assert.That(duplicate.Summary).Contains("Unique constraint");
    }
}