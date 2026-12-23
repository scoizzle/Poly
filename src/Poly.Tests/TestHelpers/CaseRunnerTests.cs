namespace Poly.Tests.TestHelpers;

public class CaseRunnerTests {
    private static string TempJournalDir() {
        var directory = Path.Combine(Path.GetTempPath(), "poly-case-runner-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    [Test]
    public async Task RunAsync_AllCasesPass_RunsEveryCaseAndWritesJournal() {
        var directory = TempJournalDir();
        var ran = new List<string>();
        TestCase[] cases = [
            new("case/a", "input a", "expected a", () => {
                ran.Add("a");
                return CaseObservation.Pass("actual a");
            }),
            new("case/b", "input b", "expected b", () => {
                ran.Add("b");
                return CaseObservation.Pass("actual b");
            }),
        ];

        await CaseRunner.RunAsync("pass-suite", cases, expectedCount: 2, journalDirectory: directory);

        await Assert.That(ran).IsEquivalentTo(["a", "b"]);
        var journal = await File.ReadAllTextAsync(CaseRunner.JournalPath("pass-suite", directory));
        await Assert.That(journal).Contains("START suite=pass-suite expected=2 cases=2");
        await Assert.That(journal).Contains("START case/a input=input a");
        await Assert.That(journal).Contains("DONE case/a PASS");
        await Assert.That(journal).Contains("DONE case/b PASS");
        await Assert.That(journal).Contains("END suite=pass-suite executed=2 failed=0 expected=2");
    }

    [Test]
    public async Task RunAsync_FailureAndException_ContinuesAndReportsAllFiveFields() {
        var directory = TempJournalDir();
        var afterRan = false;
        TestCase[] cases = [
            new("case/pass", "input pass", "expected pass", () => CaseObservation.Pass("actual pass")),
            new("case/fail", "domain X\nA: entity", "expected kind=Range", () =>
                CaseObservation.Fail("actual kind=Required", ["DMCS001 at X/A", "line 2"])),
            new("case/throw", "input throw", "expected no throw", () =>
                throw new InvalidOperationException("boom")),
            new("case/after", "input after", "expected after", () => {
                afterRan = true;
                return CaseObservation.Pass("actual after");
            }),
        ];

        var exception = Assert.ThrowsAsync<CaseRunFailureException>(() =>
            CaseRunner.RunAsync("fail-suite", cases, expectedCount: 4, journalDirectory: directory));
        var failure = (await exception)!;
        var report = failure.Report;

        await Assert.That(afterRan).IsTrue();
        await Assert.That(report).Contains("FAIL case/fail");
        await Assert.That(report).Contains("input: domain X\\nA: entity");
        await Assert.That(report).Contains("expected: expected kind=Range");
        await Assert.That(report).Contains("actual: actual kind=Required");
        await Assert.That(report).Contains("DMCS001 at X/A");
        await Assert.That(report).Contains("FAIL case/throw");
        await Assert.That(report).Contains("InvalidOperationException: boom");
        await Assert.That(report).Contains("2 failed, 2 passed, 4 executed");

        var journal = await File.ReadAllTextAsync(CaseRunner.JournalPath("fail-suite", directory));
        await Assert.That(journal).Contains("DONE case/fail FAIL");
        await Assert.That(journal).Contains("DONE case/throw FAIL");
        await Assert.That(journal).Contains("DONE case/after PASS");
        await Assert.That(journal).Contains("END suite=fail-suite executed=4 failed=2 expected=4");
    }

    [Test]
    public async Task RunAsync_ExecutedCountMismatch_FailsWithCountFailure() {
        var directory = TempJournalDir();
        TestCase[] cases = [
            new("only", "input", "expected", () => CaseObservation.Pass("actual")),
        ];

        var exception = await Assert.ThrowsAsync<CaseRunFailureException>(() =>
            CaseRunner.RunAsync("count-suite", cases, expectedCount: 2, journalDirectory: directory));

        var report = exception!.Report;
        await Assert.That(report).Contains("FAIL <executed-count>");
        await Assert.That(report).Contains("expected: executed == 2");
        await Assert.That(report).Contains("actual: executed == 1");
        await Assert.That(report).Contains("case count mismatch: expected 2, executed 1");
        var journal = await File.ReadAllTextAsync(CaseRunner.JournalPath("count-suite", directory));
        await Assert.That(journal).Contains("END suite=count-suite executed=1 failed=1 expected=2");
    }

    [Test]
    public async Task RunAsync_StartIsFlushedBeforeCaseBody_SoACrashNamesTheCurrentCase() {
        var directory = TempJournalDir();
        var journalPath = CaseRunner.JournalPath("crash-suite", directory);
        string? duringBody = null;
        TestCase[] cases = [
            new("crash/case", "the input", "the expectation", () => {
                duringBody = File.ReadAllText(journalPath);
                return CaseObservation.Pass("actual");
            }),
        ];

        await CaseRunner.RunAsync("crash-suite", cases, expectedCount: 1, journalDirectory: directory);

        await Assert.That(duringBody).IsNotNull();
        await Assert.That(duringBody!).Contains("START crash/case input=the input");
        await Assert.That(duringBody!).DoesNotContain("DONE crash/case");
    }
}
