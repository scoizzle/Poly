using Poly.Tests.DomainModeling.Compile;
using Poly.Tests.DomainModeling.Lowering;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// The standing traced parity sweep: the shared DomainModeling scenario data sources and the
/// decision-table rows run again inside <see cref="VmTraceCapture"/>, so a traced/untraced
/// divergence (the round-5 create-in frame-slot overwrite class) fails here by name.
/// </summary>
public class TracedParitySweepTests {
    [Test]
    public async Task NamedParityCases_RunUnderVmTraceCapture_AgreeOnBothHosts() {
        var failures = new List<string>();
        foreach (var parityCase in DomainModelingParityCases.All) {
            try {
                var (simulate, printed) = parityCase.Scenario().RunTraced(parityCase.Steps);
                var differences = ParityScenario.Differences(simulate, printed);
                if (differences.Count > 0)
                    failures.Add($"{parityCase.Name}: {string.Join(" | ", differences)}");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) {
                failures.Add($"{parityCase.Name}: {exception.GetType().Name}: {exception.Message}");
            }
        }

        await Assert.That(string.Join("\n", failures)).IsEmpty()
            .Because("traced parity cases diverged:\n" + string.Join("\n", failures));
    }

    [Test]
    public async Task SeededParityCorpus_RunUnderVmTraceCapture_MatchesTheLedger() {
        var failures = new List<string>();
        foreach (var seed in DomainParityScenarios.All) {
            var normal = DomainParityScenarios.Run(seed.Name);
            if (normal.Fault is not null) {
                failures.Add($"{seed.Name}: untraced seed faulted: {normal.Fault}");
                continue;
            }
            try {
                var traced = DomainParityScenarios.RunTraced(seed.Name);
                if (!string.Equals(traced.Describe(), normal.Describe(), StringComparison.Ordinal))
                    failures.Add($"{seed.Name}: untraced '{normal.Describe()}' traced '{traced.Describe()}'");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) {
                failures.Add($"{seed.Name}: {exception.GetType().Name}: {exception.Message}");
            }
        }

        await Assert.That(string.Join("\n", failures)).IsEmpty()
            .Because("traced seeded corpus diverged from the ledger:\n" + string.Join("\n", failures));
    }

    [Test]
    public async Task DecisionTable_Rows_RunUnderVmTraceCapture_AgreeOnBothHosts() {
        var failures = new List<string>();
        foreach (var domainName in DecisionTableAgreementTests.DomainNames()) {
            try {
                var results = DecisionTableAgreementTests.RunRowsTraced(domainName);
                var problems = results.SelectMany(DecisionTable.DivergenceProblems).ToList();
                if (problems.Count > 0)
                    failures.Add($"{domainName}: {string.Join(" | ", problems)}");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) {
                failures.Add($"{domainName}: {exception.GetType().Name}: {exception.Message}");
            }
        }

        await Assert.That(string.Join("\n", failures)).IsEmpty()
            .Because("traced decision-table rows diverged:\n" + string.Join("\n", failures));
    }

    [Test]
    public async Task MutationMatrix_Rows_RunUnderVmTraceCapture_AgreeOnBothHosts() {
        var failures = new List<string>();
        foreach (var row in MutationInvariantMatrixTests.Rows()) {
            var assemblyName = "TracedMatrix" + char.ToUpperInvariant(row.Invariant[0]) + row.Invariant[1..];
            try {
                var (simulate, printed) = ParityScenario.FromDsl(row.DeclaredDsl, assemblyName + "Declared")
                    .RunTraced(row.Mutation);
                var differences = ParityScenario.Differences(simulate, printed);
                if (row.PrintedFailure is null) {
                    if (differences.Count > 0)
                        failures.Add($"{row.Invariant}/declared: {string.Join(" | ", differences)}");
                }
                else if (differences.Count != 1 || !differences[0].Contains("failure message differs", StringComparison.Ordinal)) {
                    failures.Add($"{row.Invariant}/declared: expected only the pinned message difference, got {string.Join(" | ", differences)}");
                }

                var loosened = ParityScenario.FromDsl(row.LoosenedDsl, assemblyName + "Loosened");
                var (looseSimulate, loosePrinted) = loosened.RunTraced(row.Mutation);
                var looseDifferences = ParityScenario.Differences(looseSimulate, loosePrinted);
                if (looseDifferences.Count > 0 || !looseSimulate.All(outcome => outcome.Success))
                    failures.Add($"{row.Invariant}/loosened: differences [{string.Join(" | ", looseDifferences)}]");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) {
                failures.Add($"{row.Invariant}: {exception.GetType().Name}: {exception.Message}");
            }
        }

        await Assert.That(string.Join("\n", failures)).IsEmpty()
            .Because("traced mutation-matrix rows diverged:\n" + string.Join("\n", failures));
    }

    [Test]
    public async Task ScenarioFuzz_DefaultScripts_RunUnderVmTraceCapture_AgreeOnBothHosts() {
        var scenario = ParityScenario.FromDsl(ScenarioFuzzTests.DeskDsl, "ScenarioFuzzClean");
        var failures = new List<string>();
        foreach (var script in ScenarioFuzzTests.DefaultSet()) {
            try {
                var (simulate, printed) = scenario.RunTraced(side => ScenarioGenerator.Apply(side, script));
                var differences = ParityScenario.Differences(simulate, printed);
                if (differences.Count > 0)
                    failures.Add($"{script.Text}\n  {string.Join("\n  ", differences)}");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) {
                failures.Add($"{script.Text}: {exception.GetType().Name}: {exception.Message}");
            }
        }

        await Assert.That(string.Join("\n", failures)).IsEmpty()
            .Because("traced fuzz scripts diverged:\n" + string.Join("\n", failures.Take(3)));
    }
}
