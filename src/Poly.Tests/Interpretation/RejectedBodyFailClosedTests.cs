using Poly.Interpretation;
using Poly.Extensions.CSharp;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>
/// A rejected AST method body must not become a name-dispatched host call. Three rules:
/// the reject is carried into the runtime failure so it names its cause; type inference
/// never reflects over an AST type's storage type; and a body that failed on an instance
/// the VM built itself, or on `this` in a module body (the same dictionary), is a compile reject,
/// because no host method can exist there.
/// </summary>
public class RejectedBodyFailClosedTests {
    private static long Run(string source) {
        var unit = CSharpLanguage.Read(source);
        using var exec = CSharpInterpreter.Execute(
            CSharpInterpreter.Compile(unit.TopLevelStatements![0], CSharpInterpreter.Analyze(unit), CompilationMode.NoDebug));
        return exec.RawValue;
    }

    private static Exception CompileOrRun(string source) {
        try {
            Run(source);
        }
        catch (Exception ex) {
            return ex;
        }
        throw new InvalidOperationException("expected the program to fail");
    }

    /// <summary>A VM-constructed receiver is the VM's own dictionary, so there is nothing
    /// to dispatch to. The reject belongs at compile time, naming the real cause — the
    /// old behaviour ran to a <c>Type 'Dictionary`2'</c> failure under a different name.</summary>
    [Test, Timeout(10_000)]
    public async Task RejectedBody_OnVmConstructedInstance_IsACompileReject(CancellationToken ct) {
        _ = ct;
        // A lambda inside an AST method body is a form the frame compiler rejects.
        var ex = CompileOrRun("""
            class P {
                P() { }
                long Run() {
                    var step = (long x) => x + 1;
                    return step(1);
                }
            }
            new P().Run();
            """);

        await Assert.That(ex).IsTypeOf<VmCompileRejectedException>()
            .Because($"the failure should be a compile reject, was: {ex.Message}");
        await Assert.That(ex.Message).Contains("has no compilable body")
            .Because($"the reject should name the method that failed, was: {ex.Message}");
        await Assert.That(ex.Message).DoesNotContain("does not define method")
            .Because($"it must not be reported as a missing method on the storage type, was: {ex.Message}");
    }

    /// <summary>A wrong-arity call used to reach the backing dictionary: <c>this.Add(1, 2)</c>
    /// against <c>Add(long)</c> silently became <c>Dictionary.Add</c>. It must not.</summary>
    [Test, Timeout(10_000)]
    public async Task WrongArity_OnVmConstructedInstance_DoesNotReachTheBackingStore(CancellationToken ct) {
        _ = ct;
        var ex = CompileOrRun("""
            class P {
                P() { }
                long Add(long a) { return a; }
                long Run() { return this.Add(1, 2); }
            }
            new P().Run();
            """);

        await Assert.That(ex.Message).DoesNotContain("does not define method")
            .Because($"a wrong-arity call must not fall through to a host lookup, was: {ex.Message}");
        await Assert.That(ex is VmCompileRejectedException || ex.Message.Contains("parameter(s)"))
            .IsTrue()
            .Because($"the reject should name the arity problem, was: {ex.Message}");
    }

    /// <summary>Where the receiver is not the VM's own instance — a parameter, which a
    /// host may fill with an object that really does implement the method — the fallback
    /// reaches name dispatch and surfaces the lazy body refusal as a positioned
    /// VmCompileRejectedException carrying the original refusal as InnerException.</summary>
    [Test, Timeout(10_000)]
    public async Task RejectedBody_OnTypedParameterReceiver_CarriesTheReason(CancellationToken ct) {
        _ = ct;
        var ex = CompileOrRun("""
            class Repo {
                Repo() { }
                long Bump(long by) {
                    var step = (long x) => x + 1;
                    return step(by);
                }
            }
            class Use {
                Use() { }
                long Run(Repo r) { return r.Bump(1); }
            }
            new Use().Run(new Repo());
            """);

        await Assert.That(ex).IsTypeOf<VmCompileRejectedException>()
            .Because($"a lazy rejected body must surface as a typed positioned refusal, was: {ex.Message}");
        var rejected = (VmCompileRejectedException)ex;
        await Assert.That(rejected.At).IsNotNull();
        await Assert.That(rejected.InnerException).IsTypeOf<VmCompileRejectedException>()
            .Because($"the original refusal must be preserved as InnerException, was: {rejected.Message}");
        await Assert.That(ex.Message).DoesNotContain("does not define method");
    }

    /// <summary>Nothing changes for a receiver that resolves to a CLR type: its runtime
    /// type is its API, so the reflection fallback stays available.</summary>
    [Test, Timeout(10_000)]
    public async Task ClrReceiver_StillResolvesThroughTheFallback(CancellationToken ct) {
        _ = ct;
        var result = Run("""
            class P {
                P() { }
                long Run() { return "hello".IndexOf('l'); }
            }
            new P().Run();
            """);

        await Assert.That(result).IsEqualTo(2L);
    }

    /// <summary>A stored typed lambda inside an AST method cannot capture the receiver.</summary>
    [Test, Timeout(10_000)]
    public async Task StoredLambdaCapturingReceiver_InAstMethod_IsCompileReject(CancellationToken ct) {
        _ = ct;
        var ex = CompileOrRun("""
            class Lt {
                int X = 7;
                Lt() { }
                int Run() {
                    System.Func<int> f = () => this.X;
                    return f();
                }
            }
            new Lt().Run();
            """);
        await Assert.That(ex).IsTypeOf<VmCompileRejectedException>();
        await Assert.That(((VmCompileRejectedException)ex).At).IsNotNull();
    }

    /// <summary>An uncalled method with a capturing stored lambda must not fail the program.</summary>
    [Test, Timeout(10_000)]
    public async Task UncalledMethod_WithCapturingNestedStoredLambda_StillRuns(CancellationToken ct) {
        _ = ct;
        var result = Run("""
            class Ld {
                Ld() { }
                int M() {
                    System.Func<int> f = () => { int k = 3; System.Func<int> g = () => k; return g(); };
                    return f();
                }
                int K() { return 2; }
            }
            new Ld().K();
            """);
        await Assert.That(result).IsEqualTo(2L);
    }

    /// <summary>An uncalled method with a stored lambda reading <c>this</c> must not fail the program.</summary>
    [Test, Timeout(10_000)]
    public async Task UncalledMethod_WithReceiverCapturingNestedStoredLambda_StillRuns(CancellationToken ct) {
        _ = ct;
        var result = Run("""
            class Ld {
                int X = 6;
                Ld() { }
                int M() {
                    System.Func<int> f = () => { System.Func<int> g = () => X; return g(); };
                    return f();
                }
                int K() { return 2; }
            }
            new Ld().K();
            """);
        await Assert.That(result).IsEqualTo(2L);
    }

    /// <summary>Validating a called method must not renumber program-wide lambda slots.</summary>
    [Test, Timeout(10_000)]
    public async Task CalledMethod_WithStoredLambda_KeepsProgramLambdaIndex(CancellationToken ct) {
        _ = ct;
        var result = Run("""
            class A { A() { } int M() { System.Func<int> f = () => 1; return f(); } }
            class B { B() { } int M() { System.Func<int> f = () => 2; return f(); } }
            new B().M();
            """);
        await Assert.That(result).IsEqualTo(2L);
    }
}