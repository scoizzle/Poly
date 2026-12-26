using System.Reflection;

namespace Poly.Tests.Runtime.Support;

/// <summary>
/// Ports the behavioural assertions of <c>Poly.Tests.Runtime.ActionScopeTests</c> onto the
/// two-sided harness, minus the journal/<c>SpyJournal</c> cases (decision 3: IStorageJournal
/// dropped) and the dictionary-bag branch (the VM runs lowered __Snapshot/__Restore).
/// </summary>
[NotInParallel]
public class ActionScopeSupportTests {
    static async Task<T> Expect<T>(SupportOutcome<T> outcome, string label) {
        await Assert.That(outcome.Threw).IsFalse().Because(label + ": " + (outcome.ExceptionType ?? "") + ": " + (outcome.Message ?? ""));
        return outcome.Value!;
    }

    static async Task<Exception> ExpectThrow<T>(SupportOutcome<T> outcome, string label) {
        await Assert.That(outcome.Threw).IsTrue().Because(label + " unexpectedly succeeded");
        return outcome.Exception!;
    }

    static async Task<T> InFreshFlow<T>(Func<T> body) {
        Task<T> task;
        using (ExecutionContext.SuppressFlow())
            task = Task.Run(body);
        return await task;
    }

    // Approved 16c/16d design: the printed support ActionScope restores through IActionScoped only, and
    // Touch on anything else is refused (fail closed); there is no simulation bag branch in shipped code.
    [Test]
    public async Task PrintedActionScope_Touch_PlainDictionary_IsRefused() {
        var scope = SupportSides.SupportAssembly.GetType("Poly.Runtime.ActionScope")!;
        object Call(string name, params object?[] args) {
            try { return scope.GetMethod(name, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, args)!; }
            catch (TargetInvocationException e) when (e.InnerException is { } inner) { throw inner; }
        }
        var token = Call("Begin");
        Exception? caught = null;
        try { Call("Touch", new Dictionary<string, object?> { ["a"] = 1L }); }
        catch (Exception e) { caught = e; }
        finally { Call("Rollback", token); }
        await Assert.That(caught).IsTypeOf<ArgumentException>();
    }

    [Test]
    public async Task Touch_UnsupportedObject_Throws() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var token = await Expect(side.Begin(), side.Name + " begin");
            var touched = await ExpectThrow(side.TouchObject(), side.Name + " touch object");
            token.Rollback();
            await Assert.That(touched).IsTypeOf<ArgumentException>().Because(side.Name);
            var argument = (ArgumentException)touched;
            await Assert.That(argument.ParamName).IsEqualTo("instance").Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task Touch_Twice_SnapshotsOnce_AndRestoresValue() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A"), side.Name + " scoped");
            var token = await Expect(side.Begin(), side.Name + " begin");
            await Expect(side.Touch(scoped), side.Name + " touch1");
            await Expect(side.Touch(scoped), side.Name + " touch2");
            await Assert.That((scoped.SnapshotCount).Value).IsEqualTo(1).Because(side.Name);
            await Expect(scoped.SetValue("b"), side.Name + " set");
            await Expect(token.Rollback(), side.Name + " rollback");
            await Assert.That((scoped.RestoreCount).Value).IsEqualTo(1).Because(side.Name);
            await Assert.That((scoped.Value).Value).IsEqualTo("a").Because(side.Name);
        }
    }

    [Test]
    public async Task Rollback_RestoresTouchedObjects_InReverseTouchOrder() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            await Expect(side.ResetLogs(), side.Name + " reset");
            var a = await Expect(side.NewScoped("A"), side.Name + " A");
            var b = await Expect(side.NewScoped("B"), side.Name + " B");
            var c = await Expect(side.NewScoped("C"), side.Name + " C");
            var token = await Expect(side.Begin(), side.Name + " begin");
            await Expect(side.Touch(a), side.Name + " touch A");
            await Expect(side.Touch(b), side.Name + " touch B");
            await Expect(side.Touch(c), side.Name + " touch C");
            await Expect(token.Rollback(), side.Name + " rollback");
            await Assert.That((side.RestoreLog()).Value).IsEqualTo("C,B,A,").Because(side.Name);
        }
    }

    [Test]
    public async Task Touch_WithoutAnOpenScope_IsANoOp() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A"), side.Name + " scoped");
            await Expect(side.Touch(scoped), side.Name + " touch");
            await Assert.That((scoped.SnapshotCount).Value).IsEqualTo(0).Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
            await Assert.That((side.CreatedCount()).Value).IsEqualTo(0).Because(side.Name);
        }
    }

    [Test]
    public async Task Rollback_Nested_ThenOuterRollback_IsIdempotent() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A"), side.Name + " scoped");
            var root = await Expect(side.Begin(), side.Name + " root");
            await Expect(side.Touch(scoped), side.Name + " touch");
            await Expect(scoped.SetValue("b"), side.Name + " set b");
            var nested = await Expect(side.Begin(), side.Name + " nested");
            await Expect(nested.Rollback(), side.Name + " nested rollback");
            await Assert.That((scoped.RestoreCount).Value).IsEqualTo(0).Because(side.Name);
            await Assert.That((scoped.Value).Value).IsEqualTo("b").Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsTrue().Because(side.Name);
            await Expect(root.Rollback(), side.Name + " outer rollback");
            await Assert.That((scoped.RestoreCount).Value).IsEqualTo(1).Because(side.Name);
            await Assert.That((scoped.Value).Value).IsEqualTo("a").Because(side.Name);
        }
    }

    [Test]
    public async Task Commit_Twice_Throws() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var root = await Expect(side.Begin(), side.Name + " root");
            await Expect(root.Commit(), side.Name + " commit");
            await Assert.That((await ExpectThrow(root.Commit(), side.Name + " commit again")).GetType().Name)
                .IsEqualTo("InvalidOperationException").Because(side.Name);
            var next = await Expect(side.Begin(), side.Name + " next");
            var nested = await Expect(side.Begin(), side.Name + " nested");
            await Expect(nested.Commit(), side.Name + " commit nested");
            await Assert.That((await ExpectThrow(nested.Commit(), side.Name + " commit nested again")).GetType().Name)
                .IsEqualTo("InvalidOperationException").Because(side.Name);
            await Expect(next.Commit(), side.Name + " commit next");
        }
    }

    [Test]
    public async Task Commit_Root_WithNestedStillOpen_Throws() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var root = await Expect(side.Begin(), side.Name + " root");
            var nested = await Expect(side.Begin(), side.Name + " nested");
            await Assert.That((await ExpectThrow(root.Commit(), side.Name + " root commit")).GetType().Name)
                .IsEqualTo("InvalidOperationException").Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsTrue().Because(side.Name);
            await Expect(nested.Commit(), side.Name + " nested commit");
            await Expect(root.Commit(), side.Name + " root commit after");
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task Begin_Nested_JoinsTheInnermostScope() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var root = await Expect(side.Begin(), side.Name + " root");
            var nested = await Expect(side.Begin(), side.Name + " nested");
            await Assert.That((root.IsRoot).Value).IsTrue().Because(side.Name);
            await Assert.That((nested.IsRoot).Value).IsFalse().Because(side.Name);
            await Expect(nested.Commit(), side.Name + " commit nested");
            await Assert.That((side.HasOpenScope()).Value).IsTrue().Because(side.Name);
            await Expect(root.Commit(), side.Name + " commit root");
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task Rollback_Nested_RestoresOnlyItsOwnMutations_AndOuterCommitSucceeds() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A"), side.Name + " scoped");
            var root = await Expect(side.Begin(), side.Name + " root");
            await Expect(side.Touch(scoped), side.Name + " touch outer");
            await Expect(scoped.SetValue("b"), side.Name + " set b");
            var nested = await Expect(side.Begin(), side.Name + " nested");
            await Expect(side.Touch(scoped), side.Name + " touch nested");
            await Expect(scoped.SetValue("c"), side.Name + " set c");
            await Expect(nested.Rollback(), side.Name + " nested rollback");
            await Assert.That((scoped.Value).Value).IsEqualTo("b").Because(side.Name);
            await Assert.That((scoped.RestoreCount).Value).IsEqualTo(1).Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsTrue().Because(side.Name);
            await Expect(root.Commit(), side.Name + " root commit");
            await Assert.That((scoped.Value).Value).IsEqualTo("b").Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task Touch_AfterRollback_Throws() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A"), side.Name + " scoped");
            var root = await Expect(side.Begin(), side.Name + " root");
            await InFreshFlow(() => root.Rollback());
            var touch = side.Touch(scoped);
            var create = side.Create(scoped, "Patron");
            await Assert.That(touch.ExceptionType).IsEqualTo("InvalidOperationException").Because(side.Name);
            await Assert.That(create.ExceptionType).IsEqualTo("InvalidOperationException").Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task Rollback_AfterRootCommit_Throws() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var root = await Expect(side.Begin(), side.Name + " root");
            await Expect(root.Commit(), side.Name + " commit");
            var rollback = await ExpectThrow(root.Rollback(), side.Name + " rollback");
            await Assert.That(rollback.GetType().Name).IsEqualTo("InvalidOperationException").Because(side.Name);
        }
    }

    [Test]
    public async Task Rollback_WithCompletedNestedToken_OnLiveFrame_ThrowsAndOuterRollsBack() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A"), side.Name + " scoped");
            var root = await Expect(side.Begin(), side.Name + " root");
            var nested = await Expect(side.Begin(), side.Name + " nested");
            await Expect(nested.Commit(), side.Name + " commit nested");
            await Expect(side.Touch(scoped), side.Name + " touch");
            await Expect(scoped.SetValue("b"), side.Name + " set b");
            await Assert.That((await ExpectThrow(nested.Rollback(), side.Name + " rollback nested")).GetType().Name)
                .IsEqualTo("InvalidOperationException").Because(side.Name);
            await Assert.That((scoped.Value).Value).IsEqualTo("b").Because(side.Name);
            await Expect(root.Rollback(), side.Name + " rollback root");
            await Assert.That((scoped.Value).Value).IsEqualTo("a").Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task Touch_AfterRootCommit_InCommittingFlow_IsNoOp() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A"), side.Name + " scoped");
            var root = await Expect(side.Begin(), side.Name + " root");
            await Expect(side.Touch(scoped), side.Name + " touch");
            await Expect(root.Commit(), side.Name + " commit");
            await Expect(side.Touch(scoped), side.Name + " touch after commit");
            await Assert.That((scoped.SnapshotCount).Value).IsEqualTo(1).Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task Create_RecordsInstanceAndEntity_InOrder() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var order = await Expect(side.NewScoped("Order"), side.Name + " Order");
            var line = await Expect(side.NewScoped("Line"), side.Name + " Line");
            var root = await Expect(side.Begin(), side.Name + " root");
            await Expect(side.Create(order, "Order"), side.Name + " create Order");
            await Expect(side.Create(line, "Line"), side.Name + " create Line");
            await Assert.That((side.CreatedCount()).Value).IsEqualTo(2).Because(side.Name);
            await Assert.That((side.CreatedEntityAt(0)).Value).IsEqualTo("Order").Because(side.Name);
            await Assert.That((side.CreatedEntityAt(1)).Value).IsEqualTo("Line").Because(side.Name);
            await Assert.That((side.CreatedInstanceNameAt(0)).Value).IsEqualTo("Order").Because(side.Name);
            await Assert.That((side.CreatedInstanceNameAt(1)).Value).IsEqualTo("Line").Because(side.Name);
            await Expect(root.Commit(), side.Name + " commit root");
        }
    }

    [Test]
    public async Task Rollback_ClearsCreatedInstances() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var root = await Expect(side.Begin(), side.Name + " root");
            await Expect(side.Create(await Expect(side.NewScoped("A"), side.Name), "Patron"), side.Name + " create");
            await Assert.That((side.CreatedCount()).Value).IsEqualTo(1).Because(side.Name);
            await Expect(root.Rollback(), side.Name + " rollback");
            await Assert.That((side.CreatedCount()).Value).IsEqualTo(0).Because(side.Name);
            var next = await Expect(side.Begin(), side.Name + " next");
            await Expect(side.Create(await Expect(side.NewScoped("B"), side.Name), "Patron"), side.Name + " create B");
            await Expect(next.Commit(), side.Name + " commit next");
            await Assert.That((side.CreatedCount()).Value).IsEqualTo(0).Because(side.Name);
        }
    }

    [Test]
    public async Task Create_WithoutAScope_IsANoOp_AndNullArgumentsThrow() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A"), side.Name + " scoped");
            await Expect(side.Create(scoped, "Patron"), side.Name + " create");
            await Assert.That((side.CreatedCount()).Value).IsEqualTo(0).Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
            var nullInstance = await ExpectThrow(side.Create(null, "Patron"), side.Name + " null instance");
            var nullEntity = await ExpectThrow(side.Create(scoped, null), side.Name + " null entity");
            await Assert.That(nullInstance).IsTypeOf<ArgumentNullException>().Because(side.Name);
            await Assert.That(((ArgumentNullException)nullInstance).ParamName).IsEqualTo("instance").Because(side.Name);
            await Assert.That(nullEntity).IsTypeOf<ArgumentNullException>().Because(side.Name);
            await Assert.That(((ArgumentNullException)nullEntity).ParamName).IsEqualTo("entity").Because(side.Name);
        }
    }

    [Test]
    public async Task Begin_AfterAClosedFrame_StartsFreshRoot() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var committed = await Expect(side.Begin(), side.Name + " committed");
            await Expect(committed.Commit(), side.Name + " commit");
            var afterCommit = await Expect(side.Begin(), side.Name + " after commit");
            await Assert.That((afterCommit.IsRoot).Value).IsTrue().Because(side.Name);
            await Expect(afterCommit.Commit(), side.Name + " commit after");
            var rolledBack = await Expect(side.Begin(), side.Name + " rolled back");
            await Expect(rolledBack.Rollback(), side.Name + " rollback");
            var afterRollback = await Expect(side.Begin(), side.Name + " after rollback");
            await Assert.That((afterRollback.IsRoot).Value).IsTrue().Because(side.Name);
            await Expect(afterRollback.Rollback(), side.Name + " rollback after");
        }
    }

    [Test]
    public async Task FanOut_ConcurrentTouches_AllRestoredInTouchOrder() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            await Expect(side.ResetLogs(), side.Name + " reset");
            var doubles = new List<IScopedHandle>();
            for (var index = 0; index < 8; index++)
                doubles.Add(await Expect(side.NewScoped($"T{index}"), side.Name + " double"));
            var shared = await Expect(side.NewScoped("shared"), side.Name + " shared");
            var root = await Expect(side.Begin(), side.Name + " root");
            await Task.WhenAll(doubles.Select(doubled => Task.Run(async () => {
                for (var i = 0; i < 4; i++)
                    await Expect(side.Touch(doubled), side.Name + " touch double");
                await Expect(side.Touch(shared), side.Name + " touch shared");
            })));
            await Expect(root.Rollback(), side.Name + " rollback");
            foreach (var doubled in doubles)
                await Assert.That((doubled.SnapshotCount).Value).IsEqualTo(1).Because(side.Name);
            foreach (var doubled in doubles)
                await Assert.That((doubled.RestoreCount).Value).IsEqualTo(1).Because(side.Name);
            await Assert.That((shared.SnapshotCount).Value).IsEqualTo(1).Because(side.Name);
            await Assert.That((shared.RestoreCount).Value).IsEqualTo(1).Because(side.Name);
            var snapshots = (side.SnapshotLog()).Value!.TrimEnd(',');
            var restores = (side.RestoreLog()).Value!.TrimEnd(',');
            var reversed = string.Join(",", snapshots.Split(',').Reverse());
            await Assert.That(restores).IsEqualTo(reversed).Because(side.Name);
        }
    }

    [Test]
    public async Task Touch_InSiblingFlow_AfterRootClosed_Throws() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A"), side.Name + " scoped");
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var root = await Expect(side.Begin(), side.Name + " root");
            var writer = Task.Run(async () => {
                await gate.Task;
                return side.Touch(scoped);
            });
            await Expect(root.Rollback(), side.Name + " rollback");
            gate.SetResult();
            var outcome = await writer;
            await Assert.That(outcome.ExceptionType).IsEqualTo("InvalidOperationException").Because(side.Name);
            await Assert.That((scoped.SnapshotCount).Value).IsEqualTo(0).Because(side.Name);
        }
    }

    [Test]
    public async Task Thread_DoesNotInheritAnAmbientFrame() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var outer = await Expect(side.Begin(), side.Name + " outer");
            var innerIsRoot = await InFreshFlow(async () => {
                var inner = await Expect(side.Begin(), side.Name + " inner");
                var isRoot = (inner.IsRoot).Value;
                await Expect(inner.Commit(), side.Name + " inner commit");
                return isRoot;
            });
            await Assert.That(innerIsRoot).IsTrue().Because(side.Name);
            await Expect(outer.Commit(), side.Name + " outer commit");
        }
    }

    [Test]
    public async Task Rollback_WhenRestoreThrows_StillClosesFrame_AndThrowsAggregate() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var root = await Expect(side.Begin(), side.Name + " root");
            var a = await Expect(side.NewScoped("A", throwOnRestore: true), side.Name + " A");
            var b = await Expect(side.NewScoped("B", throwOnRestore: true), side.Name + " B");
            await Expect(side.Touch(a), side.Name + " touch A");
            await Expect(side.Touch(b), side.Name + " touch B");
            var rollback = await ExpectThrow(root.Rollback(), side.Name + " rollback");
            await Assert.That(rollback).IsTypeOf<AggregateException>().Because(side.Name);
            await Assert.That(((AggregateException)rollback).InnerExceptions.Count).IsEqualTo(2).Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task Begin_AfterRestoreFailure_StartsFreshRoot() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var root = await Expect(side.Begin(), side.Name + " root");
            await Expect(side.Touch(await Expect(side.NewScoped("A", throwOnRestore: true), side.Name)), side.Name + " touch");
            await ExpectThrow(root.Rollback(), side.Name + " rollback");
            var next = await Expect(side.Begin(), side.Name + " next");
            await Assert.That((next.IsRoot).Value).IsTrue().Because(side.Name);
            await Expect(next.Rollback(), side.Name + " rollback next");
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    // Nested scopes are savepoints: a failed nested action restores only its own mutations and leaves the
    // outer frame open and usable.
    [Test]
    public async Task NestedRollback_KeepsOuterFrameOpen_AndOuterCommitSucceeds() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var root = await Expect(side.Begin(), side.Name + " root");
            var nested = await Expect(side.Begin(), side.Name + " nested");
            await Expect(nested.Rollback(), side.Name + " nested rollback");
            await Assert.That((side.HasOpenScope()).Value).IsTrue().Because(side.Name);
            var again = await Expect(side.Begin(), side.Name + " begin after nested rollback");
            await Assert.That((again.IsRoot).Value).IsFalse().Because(side.Name);
            await Expect(again.Commit(), side.Name + " commit again");
            await Expect(root.Commit(), side.Name + " root commit");
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task NestedRollback_OuterFrameStillTouchesAndCreates() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A"), side.Name + " scoped");
            var root = await Expect(side.Begin(), side.Name + " root");
            var nested = await Expect(side.Begin(), side.Name + " nested");
            await Expect(nested.Rollback(), side.Name + " nested rollback");
            await Expect(side.Touch(scoped), side.Name + " touch after nested rollback");
            await Expect(side.Create(scoped, "Patron"), side.Name + " create after nested rollback");
            await Assert.That((scoped.SnapshotCount).Value).IsEqualTo(1).Because(side.Name);
            await Assert.That((side.CreatedCount()).Value).IsEqualTo(1).Because(side.Name);
            await Expect(root.Rollback(), side.Name + " root rollback");
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task NestedRollback_OuterFrameCommits() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A"), side.Name + " scoped");
            var root = await Expect(side.Begin(), side.Name + " root");
            await Expect(side.Touch(scoped), side.Name + " touch");
            await Expect(scoped.SetValue("b"), side.Name + " set b");
            var nested = await Expect(side.Begin(), side.Name + " nested");
            await Expect(side.Touch(scoped), side.Name + " touch nested");
            await Expect(scoped.SetValue("c"), side.Name + " set c");
            await Expect(nested.Rollback(), side.Name + " nested rollback");
            await ApplyOuterCommit(side, root);
            await Assert.That((scoped.Value).Value).IsEqualTo("b").Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    private static async Task ApplyOuterCommit(ISupportSide side, ITokenHandle root) =>
        await Expect(root.Commit(), side.Name + " root commit");

    [Test]
    public async Task NestedRollback_OuterRollbackRestoresOuterMutations_AndNextBeginIsFreshRoot() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A"), side.Name + " scoped");
            var root = await Expect(side.Begin(), side.Name + " root");
            await Expect(side.Touch(scoped), side.Name + " touch");
            await Expect(scoped.SetValue("b"), side.Name + " set b");
            var nested = await Expect(side.Begin(), side.Name + " nested");
            await Expect(side.Touch(scoped), side.Name + " touch nested");
            await Expect(scoped.SetValue("c"), side.Name + " set c");
            await Expect(nested.Rollback(), side.Name + " nested rollback");
            await Assert.That((scoped.Value).Value).IsEqualTo("b").Because(side.Name);
            await Assert.That((scoped.RestoreCount).Value).IsEqualTo(1).Because(side.Name);

            await Expect(nested.Rollback(), side.Name + " nested rollback again");
            await Assert.That((scoped.RestoreCount).Value).IsEqualTo(1).Because(side.Name);

            await Expect(root.Rollback(), side.Name + " root rollback");
            await Assert.That((scoped.Value).Value).IsEqualTo("a").Because(side.Name);
            await Assert.That((scoped.RestoreCount).Value).IsEqualTo(2).Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);

            var fresh = await Expect(side.NewScoped("B"), side.Name + " fresh");
            var next = await Expect(side.Begin(), side.Name + " begin after root rollback");
            await Assert.That((next.IsRoot).Value).IsTrue().Because(side.Name);
            await Expect(side.Touch(fresh), side.Name + " fresh touch");
            await Expect(fresh.SetValue("z"), side.Name + " fresh set");
            await Expect(next.Commit(), side.Name + " fresh commit");
            await Assert.That((fresh.Value).Value).IsEqualTo("z").Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);
        }
    }

    [Test]
    public async Task NestedRollback_RestoreFailure_ClosesNestedAndKeepsOuterOpen() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var scoped = await Expect(side.NewScoped("A", throwOnRestore: true), side.Name + " scoped");
            var root = await Expect(side.Begin(), side.Name + " root");
            await Expect(side.Touch(scoped), side.Name + " touch");
            var nested = await Expect(side.Begin(), side.Name + " nested");
            await Expect(side.Touch(scoped), side.Name + " touch nested");
            var rollback = await ExpectThrow(nested.Rollback(), side.Name + " nested rollback");
            await Assert.That(rollback).IsTypeOf<AggregateException>().Because(side.Name);
            await Assert.That(((AggregateException)rollback).InnerExceptions.Count).IsEqualTo(1).Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsTrue().Because(side.Name);

            await Expect(nested.Rollback(), side.Name + " nested rollback again");
            await Expect(scoped.SetThrowOnRestore(false), side.Name + " allow restore");
            await Expect(root.Rollback(), side.Name + " root rollback");
            await Assert.That((scoped.RestoreCount).Value).IsEqualTo(2).Because(side.Name);
            await Assert.That((side.HasOpenScope()).Value).IsFalse().Because(side.Name);

            var next = await Expect(side.Begin(), side.Name + " fresh begin");
            await Assert.That((next.IsRoot).Value).IsTrue().Because(side.Name);
            await Expect(next.Rollback(), side.Name + " fresh rollback");
        }
    }

}
