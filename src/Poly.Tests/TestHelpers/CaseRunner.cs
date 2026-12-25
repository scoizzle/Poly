using System.Text;

namespace Poly.Tests.TestHelpers;

/// <summary>What one case produced. A case fails by returning <see cref="Passed"/> false or by throwing.</summary>
public sealed record CaseObservation(string Actual, bool Passed = true, IReadOnlyList<string>? Diagnostics = null) {
    public static CaseObservation Pass(string actual, IReadOnlyList<string>? diagnostics = null) =>
        new(actual, true, diagnostics);

    public static CaseObservation Fail(string actual, IReadOnlyList<string>? diagnostics = null) =>
        new(actual, false, diagnostics);
}

/// <summary>One row of a combined test: a stable id, its input, its expected answer, and the body that observes it.</summary>
public sealed record TestCase(
    string Id,
    string Input,
    string Expected,
    Func<CancellationToken, Task<CaseObservation>> Run) {
    public TestCase(string id, string input, string expected, Func<CaseObservation> run)
        : this(id, input, expected, _ => Task.FromResult(run())) {
    }
}

/// <summary>The combined suite failed. <see cref="Report"/> carries every failing case and the executed count.</summary>
public sealed class CaseRunFailureException(string report) : Exception(report) {
    public string Report { get; } = report;
}

/// <summary>
/// Runs a table of cases as one test. Every case runs even after a failure; each failure prints the
/// case id, input, expected, actual and diagnostics; the executed count is asserted; and a flushed
/// progress journal records START before each case so a host crash still names the case that died.
/// </summary>
public static class CaseRunner {
    public static string DefaultJournalDirectory =>
        Environment.GetEnvironmentVariable("POLY_CASE_JOURNAL_DIR") is { Length: > 0 } directory
            ? directory
            : Path.Combine(AppContext.BaseDirectory, "TestResults", "case-journal");

    public static string JournalPath(string suite, string? journalDirectory = null) {
        var safe = new string([.. suite.Select(static c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')]);
        return Path.Combine(journalDirectory ?? DefaultJournalDirectory, safe + ".journal");
    }

    public static async Task RunAsync(
        string suite,
        IReadOnlyList<TestCase> cases,
        int expectedCount,
        string? journalDirectory = null,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(suite);
        ArgumentNullException.ThrowIfNull(cases);
        if (expectedCount < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedCount), "expected count cannot be negative.");

        var journalPath = JournalPath(suite, journalDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
        var executed = 0;
        var failures = new List<Failure>();
        await using (var journal = new StreamWriter(journalPath, append: false, new UTF8Encoding(false)) { AutoFlush = true }) {
            await journal.WriteLineAsync($"START suite={suite} expected={expectedCount} cases={cases.Count}");
            foreach (var testCase in cases) {
                cancellationToken.ThrowIfCancellationRequested();
                await journal.WriteLineAsync($"START {testCase.Id} input={Escape(testCase.Input)}");

                CaseObservation observation;
                try {
                    observation = await testCase.Run(cancellationToken);
                }
                catch (Exception exception) {
                    observation = new CaseObservation(
                        $"{exception.GetType().Name}: {exception.Message}",
                        false,
                        [$"exception: {exception.GetType().FullName}", exception.ToString()]);
                }

                executed++;
                var diagnostics = observation.Diagnostics ?? [];
                if (observation.Passed) {
                    await journal.WriteLineAsync($"DONE {testCase.Id} PASS");
                    continue;
                }

                failures.Add(new Failure(testCase.Id, testCase.Input, testCase.Expected, observation.Actual, diagnostics));
                await journal.WriteLineAsync(
                    $"DONE {testCase.Id} FAIL expected={Escape(testCase.Expected)} actual={Escape(observation.Actual)}");
            }

            if (executed != expectedCount) {
                failures.Add(new Failure(
                    "<executed-count>",
                    $"cases={cases.Count}",
                    $"executed == {expectedCount}",
                    $"executed == {executed}",
                    [$"case count mismatch: expected {expectedCount}, executed {executed}"]));
            }

            await journal.WriteLineAsync($"END suite={suite} executed={executed} failed={failures.Count} expected={expectedCount}");
        }

        if (failures.Count > 0)
            throw new CaseRunFailureException(BuildReport(suite, executed, expectedCount, cases.Count, failures));
    }

    private static string BuildReport(
        string suite, int executed, int expectedCount, int declared, IReadOnlyList<Failure> failures) {
        var failed = failures.Count(f => f.Id != "<executed-count>");
        var passed = executed - failed;
        var report = new StringBuilder();
        report.AppendLine(
            $"case suite '{suite}' FAILED: {failed} failed, {passed} passed, {executed} executed " +
            $"(expected {expectedCount}, declared {declared})");
        foreach (var failure in failures) {
            report.AppendLine();
            report.AppendLine($"FAIL {failure.Id}");
            report.AppendLine($"  input: {Escape(failure.Input)}");
            report.AppendLine($"  expected: {Escape(failure.Expected)}");
            report.AppendLine($"  actual: {Escape(failure.Actual)}");
            if (failure.Diagnostics.Count == 0) {
                report.AppendLine("  diagnostics: (none)");
            }
            else {
                report.AppendLine("  diagnostics:");
                foreach (var line in failure.Diagnostics.SelectMany(static d => d.ReplaceLineEndings("\n").Split('\n')))
                    report.AppendLine($"    {line}");
            }
        }
        return report.ToString();
    }

    private static string Escape(string text) =>
        text.Replace("\r", "\\r").Replace("\n", "\\n");

    private sealed record Failure(
        string Id, string Input, string Expected, string Actual, IReadOnlyList<string> Diagnostics);
}
