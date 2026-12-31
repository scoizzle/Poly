namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// #1511 end to end: <c>poly check</c> over a document whose action parameters carry matching inline
/// <c>Length</c> guards reports no <c>DMCS003</c> for constrained assign, create and create-in writes, and still
/// reports <c>DMCS003</c> when the guard bound is wider than the property constraint.
/// </summary>
public sealed class InlineActionGuardCheckTests {
    private const string Clean = """
        domain Repro

        Item: public entity {
          Name: Text length(1, 1024)

          Rename(name: Text): action
            require Length(name) > 0
            require Length(name) <= 1024
          {
            assign Name to name
          }
        }

        Child: public entity {
          Label: Text length(1, 1024)
        }

        Batch: public entity {
          items: many Child

          Make(label: Text): action
            require Length(label) > 0
            require Length(label) <= 1024
          {
            create Child { Label: label }
          }

          Add(label: Text): action
            require Length(label) > 0
            require Length(label) <= 1024
          {
            create in items { Label: label }
          }
        }
        """;

    private const string WiderUpperBound = """
        domain Repro

        Item: public entity {
          Name: Text length(1, 1024)

          Rename(name: Text): action
            require Length(name) > 0
            require Length(name) <= 2048
          {
            assign Name to name
          }
        }
        """;

    [Test]
    public async Task Check_InlineLengthGuards_ClearAssignCreateAndCreateInDmcs003() {
        var result = await PolyProcess.CheckTextAsync(Clean);

        await Assert.That(result.IsAborted).IsFalse();
        await Assert.That(result.ExitCode).IsEqualTo(0);
        await Assert.That(result.Stdout).DoesNotContain("DMCS003");
        await Assert.That(result.Stderr).IsEmpty();
    }

    [Test]
    public async Task Check_InlineLengthGuardWiderThanTarget_StillReportsDmcs003() {
        var result = await PolyProcess.CheckTextAsync(WiderUpperBound);

        await Assert.That(result.IsAborted).IsFalse();
        await Assert.That(result.ExitCode).IsEqualTo(0);
        await Assert.That(result.Stdout).Contains("DMCS003");
        await Assert.That(result.Stdout).Contains("length(1, 1024)");
    }
}
