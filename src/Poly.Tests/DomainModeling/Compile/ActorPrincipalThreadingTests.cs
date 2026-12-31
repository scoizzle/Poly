using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Runtime.Support;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// #1504 slice 2: a contributed <c>principal</c> parameter is inserted before the first
/// optional parameter and threaded through callers without ambient state; the printed C# and
/// the VM run the same threaded call with the same principal.
/// </summary>
public sealed class ActorPrincipalThreadingTests {
    private static Node PrincipalType => new OptionalTypeReference(new NamedTypeReference("Principal", "Poly.Runtime"));

    private static TypeDefinitionNode HostModule() {
        var note = new Parameter("note", TypeReference.To(typeof(string)));
        var suffix = new Parameter("suffix", TypeReference.To(typeof(string)), new Constant("?"));
        var principalUse = new Parameter("principal");
        Node principalId() => new Conditional(
            new Equal(principalUse, new Constant(null)),
            new Constant("none"),
            new Member(principalUse, "Id"));
        var need = new MethodDefinitionNode(
            "Need",
            TypeReference.To(typeof(string)),
            [note, suffix],
            new Return(new Add(new Add(new Add(note, suffix), new Constant(":")), principalId())),
            IsStatic: true);
        var call = new Invoke(
            new Member(new NamedTypeReference("Host"), "Need"),
            new Constant("x"),
            new Constant("!"));
        var caller = new MethodDefinitionNode(
            "Caller",
            TypeReference.To(typeof(string)),
            Body: new Return(call),
            IsStatic: true);
        return new TypeDefinitionNode("Host", Methods: [need, caller]) { IsStatic = true };
    }

    [Test]
    public async Task ContributedPrincipal_IsInsertedBeforeFirstOptional_AndThreadedToCallers() {
        var module = new[] { HostModule() };
        var contribution = new MethodContribution(
            "core.actor",
            "Host",
            "Need",
            ContributionPlacement.Start,
            [new ContributedParameter("principal", PrincipalType, ThreadToCallers: true)]);

        var applied = ContributedMethods.Apply(module, [contribution]);
        var host = applied.Module.Single();
        var need = host.Methods!.Single(m => m.Name == "Need");
        var caller = host.Methods!.Single(m => m.Name == "Caller");

        await Assert.That(need.Parameters!.Select(p => p.Name).ToArray()).IsEqualTo(new[] { "note", "principal", "suffix" });
        await Assert.That(caller.Parameters!.Select(p => p.Name).ToArray()).IsEqualTo(new[] { "principal" });
        var callArgs = (Invoke)((Return)caller.Body!).Value!;
        await Assert.That(callArgs.Arguments.Length).IsEqualTo(3);
        await Assert.That(callArgs.Arguments[0]).IsTypeOf<Constant>();
        await Assert.That(((Parameter)callArgs.Arguments[1]).Name).IsEqualTo("principal");
        await Assert.That(((Constant)callArgs.Arguments[2]).Value).IsEqualTo("!");

        var cs = new CSharpWriter().Write(new CompilationUnitNode(["System"], null, [host], null));
        await Assert.That(cs).Contains("string Need(string note, Poly.Runtime.Principal? principal, string suffix = \"?\")");
        await Assert.That(cs).Contains("string Caller(Poly.Runtime.Principal? principal)");
        await Assert.That(cs).Contains("Host.Need(\"x\", principal, \"!\")");
        await Assert.That(cs).Contains("principal == null ? \"none\" : principal.Id");
    }

    [Test]
    public async Task ContributedPrincipal_PrintedAndVm_AgreeOnThreadedCall() {
        var module = new[] { HostModule() };
        var contribution = new MethodContribution(
            "core.actor",
            "Host",
            "Need",
            ContributionPlacement.Start,
            [new ContributedParameter("principal", PrincipalType, ThreadToCallers: true)]);
        var applied = ContributedMethods.Apply(module, [contribution]);
        var host = applied.Module.Single();
        var cs = new CSharpWriter().Write(new CompilationUnitNode(["System"], null, [host], null));

        var assembly = ExportedCSharp.CompileAndLoad(cs);
        var principal = PrintedSupport.New(assembly, "Principal", "alice",
            (IReadOnlyList<string>)Array.Empty<string>(), (IReadOnlyDictionary<string, string>)new Dictionary<string, string>());
        var printed = (string)assembly.GetType("Host")!.GetMethod("Caller", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [principal])!;
        await Assert.That(printed).IsEqualTo("x!:alice");

        var principalVar = new Variable("principal");
        var program = new Block([
            new Assignment(principalVar, new New(new NamedTypeReference("Principal", "Poly.Runtime"), new Constant("alice"))),
            new Invoke(new Member(new NamedTypeReference("Host"), "Caller"), principalVar),
        ], [principalVar]);
        var unit = new CompilationUnitNode(
            ["System"], null, [.. RuntimeSupport.Types, host], [program]);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .Select(static d => d.Message)
            .ToArray();
        await Assert.That(string.Join("\n", errors)).IsEmpty();
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(unit.TopLevelStatements![0], analysis));
        await Assert.That(exec.Result.Value).IsEqualTo("x!:alice");
    }

    [Test]
    public async Task ContributedPrincipal_NullPrincipalReachesThreadedCaller() {
        var module = new[] { HostModule() };
        var contribution = new MethodContribution(
            "core.actor",
            "Host",
            "Need",
            ContributionPlacement.Start,
            [new ContributedParameter("principal", PrincipalType, ThreadToCallers: true)]);
        var applied = ContributedMethods.Apply(module, [contribution]);
        var host = applied.Module.Single();

        var program = new Invoke(
            new Member(new NamedTypeReference("Host"), "Caller"),
            new TypeCast(new Constant(null), PrincipalType));
        var unit = new CompilationUnitNode(["System"], null, [.. RuntimeSupport.Types, host], [program]);
        var analysis = CSharpInterpreter.Analyze(unit);
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, analysis));
        await Assert.That(exec.Result.Value).IsEqualTo("x!:none");
    }
}
