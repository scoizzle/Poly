using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;

namespace Poly.Tests.Compilation;

/// <summary>
/// Wave 5B #1600 idiom residuals: required navigations are non-nullable, a shareable length(0, N)
/// bound emits no tautological guard, owned collections are readonly and restore in place with
/// AddRange, and a public-enum-only domain (Kernel) owns no empty project.
/// </summary>
public sealed class WorkspaceCodegenWave5Tests {
    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = HostCompilation.CreateWorkspaceCompiler(
            ProductCatalog.Catalog, ProductCatalog.ImplicitIds).Compile(
            [.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static string FileOf(WorkspaceCompileResult compiled, string domain, string fileName) =>
        compiled.Documents.Single(unit => unit.DomainName == domain)
            .Files.Single(file => file.FileName == fileName).Source;

    [Test]
    public async Task RequiredNavigation_IsNonNullable_AndGuardDoesNotNullCheckIt() {
        const string source = """
            domain Mcp

            Tenant: entity key(Id) {
              Id: Text unique length(1, 128)
            }

            Principal: entity key(Id) {
              Id: Text unique prefixed("prin_")
              tenant: Tenant
              roles: many RoleEntry
              SameTenant: policy { tenant Id == "t1" }
              Check: action () require SameTenant { }
            }

            RoleEntry: entity key(Id) {
              Id: Text unique prefixed("role_")
              label: Text
              principal: Principal
            }
            """;
        var compiled = Compile(("mcp.poly", source));
        var principal = FileOf(compiled, "Mcp", "Principal.cs");
        await Assert.That(principal).Contains("public Mcp.Tenant Tenant { get; private set; } = null!;");
        await Assert.That(principal).Contains("ActionScope.RequireVersion(this.Tenant);");
        await Assert.That(principal).Contains("return this.Tenant.Id == \"t1\";");
        await Assert.That(principal).DoesNotContain("this.Tenant != null");
        var role = FileOf(compiled, "Mcp", "RoleEntry.cs");
        await Assert.That(role).Contains("public Mcp.Principal Principal { get; private set; } = null!;");
    }

    [Test]
    public async Task LengthZeroLowerBound_EmitsNoTautologicalGuard_AndCollectionFieldsAreReadonlyWithAddRange() {
        const string source = """
            domain Audit

            AuditLog: entity key(Id) {
              Id: Text unique prefixed("alog_")
              entries: many Entry
              Record: action (documentRef: Text) require Length(documentRef) >= 0 {
                create in entries { documentId: documentRef }
              }
            }

            Entry: entity key(Id) {
              Id: Text unique prefixed("ent_")
              documentId: Text
              log: AuditLog
            }
            """;
        var compiled = Compile(("audit.poly", source));
        var log = FileOf(compiled, "Audit", "AuditLog.cs");
        await Assert.That(log).DoesNotContain("documentRef.Length >= 0");
        await Assert.That(log).DoesNotContain("Length(documentRef) >= 0");
        await Assert.That(log).Contains("private readonly List<Entry> _entries = new List<Entry>();");
        await Assert.That(log).Contains("this._entries.Clear();");
        await Assert.That(log).Contains("this._entries.AddRange((List<Entry>)__saved[");
        await Assert.That(log).DoesNotContain("foreach (var __item");
    }

    [Test]
    public async Task QuantifierReadingChildPolicy_TracksChildPropertyMutationOnOwner() {
        const string source = """
            domain Watch
            uses persistence

            Parent: entity key(Id) {
              Id: Text unique prefixed("par_")
              children: many Child
              Clean: policy { none children where IsBad }
            }

            Child: entity key(Id) {
              Id: Text unique prefixed("chi_")
              bad: Boolean default(false)
              parent: Parent
              IsBad: policy { bad }
              Break: action require not IsBad { assign bad to true }
            }
            """;
        var compiled = Compile(("watch.poly", source));
        var child = FileOf(compiled, "Watch", "Child.cs");
        await Assert.That(child).Contains("public DomainResult Break()");
        await Assert.That(child).Contains("ActionScope.RequireVersion(this.Parent);");
        await Assert.That(child).Contains("this.Bad = true;");
        var parent = FileOf(compiled, "Watch", "Parent.cs");
        await Assert.That(parent).Contains("internal DomainResult AttachChildren(Child child)");
        await Assert.That(parent).Contains("ActionScope.RequireVersion(this);");
    }

    [Test]
    public async Task PublicEnumOnlyDomain_OwnsNoEmptyProject_AndIsNotReferenced() {
        const string kernel = """
            domain Kernel

            public enum Role { Owner, Editor, Viewer }
            """;
        const string app = """
            domain App
            uses persistence

            Item: entity key(Id) {
              Id: Text unique prefixed("item_")
              Name: Text
            }
            """;
        var compiled = Compile(("kernel.poly", kernel), ("app.poly", app));
        var projectDomains = WorkspaceCSharpGenerator.ProjectDomainNames(compiled.Documents);
        await Assert.That(projectDomains).Contains("App");
        await Assert.That(projectDomains).DoesNotContain("Kernel");

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        await Assert.That(plan.Files.Select(file => file.RelativePath)).DoesNotContain("Kernel/Kernel.csproj");
        await Assert.That(plan.Files.Single(file => file.RelativePath == "PolyWorkspace.slnx").Text)
            .DoesNotContain("Kernel/Kernel.csproj");
        await Assert.That(plan.Files.Single(file => file.RelativePath == "Host/Host.csproj").Text)
            .DoesNotContain("../Kernel/Kernel.csproj");
        await Assert.That(plan.Files.Single(file => file.RelativePath == "Contracts/Kernel.cs").Text)
            .Contains("public enum Role");
    }

    [Test]
    public async Task RuntimeSource_UsesDecimalPlatformOperations_WithoutDeadRangeChecks() {
        var compiled = Compile(("orders.poly", "domain Orders\nOrder: entity { Name: Text }\n"));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var runtime = plan.Files.Single(file => file.RelativePath == "Poly.Runtime/Poly.Runtime.cs").Text;
        await Assert.That(runtime).Contains("decimal.Multiply(left, right);");
        await Assert.That(runtime).Contains("decimal.Divide(left, right);");
        await Assert.That(runtime).DoesNotContain("__product");
        await Assert.That(runtime).DoesNotContain("__quotient");
        await Assert.That(runtime).Contains("internal enum FrameState");
        await Assert.That(runtime).DoesNotContain("sealed public bool IsSuccess");
    }
}
