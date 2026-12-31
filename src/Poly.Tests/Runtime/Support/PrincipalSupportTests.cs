using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Runtime;
using Poly.DomainModeling.Runtime.Support;
using Poly.Interpretation;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Runtime.Support;

/// <summary>
/// #1504 slice 2: the generated <c>Poly.Runtime.Principal</c> support type is BCL-only,
/// copies roles and claims on construction, and agrees between printed C# and the VM.
/// </summary>
public sealed class PrincipalSupportTests {
    private static object NewPrinted(string id, IReadOnlyList<string>? roles = null,
        IReadOnlyDictionary<string, string>? claims = null) =>
        PrintedSupport.New(SupportSides.SupportAssembly, "Principal", id,
            roles ?? (IReadOnlyList<string>)Array.Empty<string>(),
            claims ?? (IReadOnlyDictionary<string, string>)new Dictionary<string, string>());

    private static Exception? PrintedThrows(Func<object> action) {
        try {
            action();
            return null;
        }
        catch (Exception ex) {
            return ex;
        }
    }

    [Test]
    public async Task Principal_PrintedType_HasIdRolesClaimsAndCopiesInputs() {
        var roles = new List<string> { "approver", "reader" };
        var claims = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Department"] = "ops" };
        var principal = NewPrinted("alice", roles, claims);
        var type = principal.GetType();

        roles.Add("mutated");
        claims["Department"] = "changed";
        claims["Extra"] = "x";

        await Assert.That((string)type.GetProperty("Id")!.GetValue(principal)!).IsEqualTo("alice");
        await Assert.That(((IReadOnlyList<string>)type.GetProperty("Roles")!.GetValue(principal)!))
            .IsEquivalentTo(new[] { "approver", "reader" });
        var actualClaims = (IReadOnlyDictionary<string, string>)type.GetProperty("Claims")!.GetValue(principal)!;
        await Assert.That(actualClaims["Department"]).IsEqualTo("ops");
        await Assert.That(actualClaims.ContainsKey("Extra")).IsFalse();
        await Assert.That(actualClaims.ContainsKey("department")).IsFalse();
        await Assert.That(actualClaims.GetType().Name).IsEqualTo("Dictionary`2");
    }

    [Test]
    public async Task Principal_PrintedType_RejectsBlankIdNullRoleAndNullClaimValue() {
        await Assert.That(PrintedThrows(() => NewPrinted(""))).IsTypeOf<ArgumentException>();
        await Assert.That(PrintedThrows(() => NewPrinted("  "))).IsTypeOf<ArgumentException>();
        await Assert.That(PrintedThrows(() => NewPrinted("alice", ["reader", null!]))).IsTypeOf<ArgumentException>();
        await Assert.That(PrintedThrows(() => NewPrinted("alice", null,
            new Dictionary<string, string> { ["Role"] = null! }))).IsTypeOf<ArgumentException>();
    }

    [Test]
    public async Task Principal_ClrType_MatchesGeneratedShape() {
        var roles = new List<string> { "approver" };
        var claims = new Dictionary<string, string> { ["Department"] = "ops" };
        var principal = new Principal("alice", roles, claims);
        roles.Add("mutated");
        claims["Department"] = "changed";

        await Assert.That(principal.Id).IsEqualTo("alice");
        await Assert.That(principal.Roles).IsEquivalentTo(new[] { "approver" });
        await Assert.That(principal.Claims["Department"]).IsEqualTo("ops");
        await Assert.That(() => new Principal(" ")).Throws<ArgumentException>();
        await Assert.That(() => new Principal("alice", ["reader", null!])).Throws<ArgumentException>();
        await Assert.That(() => new Principal("alice", null, new Dictionary<string, string> { ["Role"] = null! }))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Principal_VmConstruction_CopiesAndValidates() {
        var principalType = new NamedTypeReference("Principal", "Poly.Runtime");
        var roles = new Variable("roles");
        var claims = new Variable("claims");
        var principal = new Variable("principal");
        var program = new Block([
            new Assignment(roles, new New(new NamedTypeReference("System.Collections.Generic.List", TypeArguments: [TypeReference.To(typeof(string))]))),
            new Invoke(new Member(roles, "Add"), new Constant("approver")),
            new Assignment(claims, new New(new NamedTypeReference("System.Collections.Generic.Dictionary",
                TypeArguments: [TypeReference.To(typeof(string)), TypeReference.To(typeof(string))]))),
            new Invoke(new Member(claims, "Add"), new Constant("Department"), new Constant("ops")),
            new Assignment(principal, new New(principalType, new Constant("alice"), roles, claims)),
            new Invoke(new Member(roles, "Add"), new Constant("mutated")),
            new Invoke(new Member(claims, "Add"), new Constant("Extra"), new Constant("x")),
            new Conditional(
                new And(
                    new Equal(new Member(principal, "Id"), new Constant("alice")),
                    new And(
                        new Equal(new Member(new Member(principal, "Roles"), "Count"), new Constant(1L)),
                        new Invoke(
                            new Member(new Member(principal, "Claims"), "ContainsKey"),
                            new Constant("Department")))),
                new Constant("ok"),
                new Constant("wrong")),
        ], [roles, claims, principal]);
        var unit = new CompilationUnitNode(
            ["System.Collections.Generic"], "Poly.Runtime", RuntimeSupport.Types, [program]);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .Select(static d => d.Message)
            .ToArray();
        await Assert.That(string.Join("\n", errors)).IsEmpty();
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(unit.TopLevelStatements![0], analysis));
        await Assert.That(exec.Result.Value).IsEqualTo("ok");
    }
}
