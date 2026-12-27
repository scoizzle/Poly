using System.Reflection;

using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.CSharp;
using Poly.Tests.DomainModeling.Compile;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1625 F2: a declared <c>key(...)</c> is lowered into the module and enforced through
/// <c>IStoragePort</c> on create (and key-property assign), so the simulator, printed C# and
/// generated handlers agree on the duplicate-key <c>Unique</c> failure before the DB race backstop.
/// </summary>
public sealed class DeclaredKeyEnforcementTests {
    private const string Fixture = """
        domain DeclaredKey
        uses persistence

        Ledger: entity key(Id) {
          Id: Text length(1, 64)
          refs: many Ref
          Record: action (callerText: Text, calleeText: Text) -> Ref {
            create in refs {
              caller: callerText
              callee: calleeText
            }
          }
        }

        Ref: entity key(caller, callee) {
          caller: Text length(1, 64)
          callee: Text length(1, 64)
        }
        """;

    private const string SingleKeyFixture = """
        domain DeclaredKeySingle
        uses persistence

        Tag: entity key(code) {
          code: Text length(1, 20)
        }
        """;

    [Test]
    public async Task CompositeKey_DuplicateRecord_SimulateAndPrintedAgreeAsUnique() {
        var outcomes = await ParityScenario.FromDsl(Fixture, "ParityDeclaredKey")
            .AssertAgree(side => {
                side.Create("Ledger", ("Id", "led_1"));
                side.Invoke("Record", ("callerText", "a"), ("calleeText", "b"));
                side.Invoke("Record", ("callerText", "a"), ("calleeText", "b"));
                side.Invoke("Record", ("callerText", "a"), ("calleeText", "c"));
            });

        await Assert.That(outcomes[0].Success).IsTrue();
        await Assert.That(outcomes[1].Success).IsTrue();
        await Assert.That(outcomes[2].Success).IsFalse();
        await Assert.That(outcomes[2].FailureKind).IsEqualTo("Unique");
        await Assert.That(outcomes[2].FailurePath).IsEqualTo("Ledger.Record.Ref");
        await Assert.That(outcomes[2].Message)
            .IsEqualTo("Unique constraint violated: 'caller, callee' value is already used on another 'Ref'.");
        await Assert.That(outcomes[3].Success).IsTrue();
    }

    [Test]
    public async Task SingleDeclaredKey_DuplicateCreate_SimulateAndPrintedAgreeAsUnique() {
        var outcomes = await ParityScenario.FromDsl(SingleKeyFixture, "ParityDeclaredKeySingle")
            .AssertAgree(side => {
                side.Create("Tag", ("code", "same"));
                side.Create("Tag", ("code", "same"));
                side.Create("Tag", ("code", "other"));
            });

        await Assert.That(outcomes[0].Success).IsTrue();
        await Assert.That(outcomes[1].Success).IsFalse();
        await Assert.That(outcomes[1].FailureKind).IsEqualTo("Unique");
        await Assert.That(outcomes[1].FailurePath).IsEqualTo("Tag.code");
        await Assert.That(outcomes[1].Message)
            .IsEqualTo("Unique constraint violated: 'code' value is already used on another 'Tag'.");
        await Assert.That(outcomes[2].Success).IsTrue();
    }

    [Test]
    public async Task DirectGeneratedCreateAndAction_RefuseDuplicateDeclaredKey() {
        var generated = PrintedModule(Fixture);
        var assembly = WhenAnySimulatePrintAgreeTests.CompileGenerated(generated, "DeclaredKeyDirect");
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var port = PrintedSupport.NewPort(
            assembly,
            (entity, property, value) => taken.Contains("P|" + entity + "|" + property + "|" + value),
            (entity, properties, values) => taken.Contains(KeyTuple(entity, properties, values)));

        // Direct generated action call: first key succeeds, a later duplicate fails Unique.
        var ledger = WhenAnySimulatePrintAgreeTests.CreateEntity(assembly, "Ledger", ("Id", "led_1"), ("db", port));
        var first = InvokePrinted(ledger, "Record", port,
            ("callerText", "a"), ("calleeText", "b"));
        await Assert.That(Success(first)).IsTrue();
        taken.Add(KeyTuple("DeclaredKey.Ref", ["caller", "callee"], ["a", "b"]));

        var duplicateAction = InvokePrinted(ledger, "Record", port,
            ("callerText", "a"), ("calleeText", "b"));
        await Assert.That(Success(duplicateAction)).IsFalse();
        await Assert.That(Failure(duplicateAction, "Kind")).IsEqualTo("Unique");
        await Assert.That(Failure(duplicateAction, "ElementPath")).IsEqualTo("Ledger.Record.Ref");
        await Assert.That(Failure(duplicateAction, "Message"))
            .IsEqualTo("Unique constraint violated: 'caller, callee' value is already used on another 'Ref'.");

        var distinctAction = InvokePrinted(ledger, "Record", port,
            ("callerText", "a"), ("calleeText", "c"));
        await Assert.That(Success(distinctAction)).IsTrue();

        // Direct generated entity Create call refuses the duplicate too.
        var duplicateCreate = InvokePrintedStatic(assembly, "Ref", "Create", port,
            ("caller", "a"), ("callee", "b"));
        await Assert.That(Success(duplicateCreate)).IsFalse();
        await Assert.That(Failure(duplicateCreate, "Kind")).IsEqualTo("Unique");
        await Assert.That(Failure(duplicateCreate, "ElementPath")).IsEqualTo("Ref");
        await Assert.That(Failure(duplicateCreate, "Message"))
            .IsEqualTo("Unique constraint violated: 'caller, callee' value is already used on another 'Ref'.");

        var distinctCreate = InvokePrintedStatic(assembly, "Ref", "Create", port,
            ("caller", "x"), ("callee", "y"));
        await Assert.That(Success(distinctCreate)).IsTrue();
    }


    [Test]
    public async Task CompositeNumberKey_DuplicateCreate_SimulateAndPrintedAgreeAsUnique() {
        const string fixture = """
            domain DeclaredKeyNumbers
            uses persistence

            Pair: entity key(kind, seq) {
              kind: Text length(1, 10)
              seq: Number range(1, 10)
            }
            """;
        var outcomes = await ParityScenario.FromDsl(fixture, "ParityDeclaredKeyNumbers")
            .AssertAgree(side => {
                side.Create("Pair", ("kind", "a"), ("seq", 1L));
                side.Create("Pair", ("kind", "a"), ("seq", 1L));
                side.Create("Pair", ("kind", "a"), ("seq", 2L));
            });

        await Assert.That(outcomes[0].Success).IsTrue();
        await Assert.That(outcomes[1].Success).IsFalse();
        await Assert.That(outcomes[1].FailureKind).IsEqualTo("Unique");
        await Assert.That(outcomes[1].FailurePath).IsEqualTo("Pair");
        await Assert.That(outcomes[1].Message)
            .IsEqualTo("Unique constraint violated: 'kind, seq' value is already used on another 'Pair'.");
        await Assert.That(outcomes[2].Success).IsTrue();
    }

    private static string KeyTuple(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) =>
        "K|" + entity + "|" + string.Join("|", properties.Select((property, index) => property + "=" + values[index]));

    private static string PrintedModule(string poly) {
        var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, [.. ProductCatalog.AuthoringSeed, "persistence"], TestCatalogs.Core);
        var changes = new PolyDslParser(poly, session).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes, session: session);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                result.Analysis.Diagnostics
                    .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
                    .Select(d => d.Message)));
        return new CSharpGenerator().Generate(session.Lower(result.Root!, result.Analysis.RequireClean()));
    }

    private static object? InvokePrinted(
        object instance, string methodName, object port, params (string Name, string Value)[] arguments) =>
        InvokeMethod(instance.GetType(), instance, methodName, port, arguments);

    private static object? InvokePrintedStatic(
        Assembly assembly, string typeName, string methodName, object port,
        params (string Name, string Value)[] arguments) =>
        InvokeMethod(assembly.GetType(typeName) ?? throw new InvalidOperationException($"Missing type {typeName}."),
            null, methodName, port, arguments);

    private static object? InvokeMethod(
        Type type, object? instance, string methodName, object port,
        (string Name, string Value)[] arguments) {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
            (BindingFlags.Static | BindingFlags.Instance);
        var method = type.GetMethods(flags)
            .Where(method => method.Name == methodName)
            .Where(method => method.GetParameters().Count(parameter =>
                !string.Equals(parameter.ParameterType.FullName, "Poly.Runtime.IStoragePort", StringComparison.Ordinal)) == arguments.Length)
            .OrderByDescending(method => method.GetParameters().Length)
            .First();
        var parameters = method.GetParameters();
        var call = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++) {
            var parameter = parameters[i];
            if (string.Equals(parameter.ParameterType.FullName, "Poly.Runtime.IStoragePort", StringComparison.Ordinal)) {
                call[i] = PortArgument(parameter.ParameterType, port);
                continue;
            }
            var argument = arguments.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (argument.Name is null)
                throw new InvalidOperationException($"Missing argument '{parameter.Name}' for '{methodName}'.");
            call[i] = argument.Value;
        }
        try {
            return method.Invoke(instance, call);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner) {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }
    }

    private static object? PortArgument(Type target, object port) =>
        target.IsInstanceOfType(port) ? port : PrintedSupport.AdaptArgument(target, port);

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static bool Success(object? result) =>
        (bool)result!.GetType().GetProperty("IsSuccess", Any)!.GetValue(result)!;

    private static string? Failure(object? result, string member) {
        var error = result!.GetType().GetProperty("Error", Any)!.GetValue(result);
        return error?.GetType().GetProperty(member, Any)?.GetValue(error)?.ToString();
    }
}
