using System.Reflection;
using System.Text;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.IntegrationTests.Hosting;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// #1807 slice 2 end-to-end: named constrained value objects round-trip through EF Core SQLite
/// with HasConversion while read DTOs keep the scalar JSON shape; inherited parameter validation
/// answers typed Length failures at the parameter path (never Policy); cross-domain references
/// resolve from the exported contract and build cleanly.
/// </summary>
public sealed class NamedConstrainedTypeIntegrationTests {
    private const string ValueObjectFixture = """
        domain NamedValue
        uses sqlite
        uses http

        ProjectName: public Text length(1, 256)
        PublicCode: public Text length(2, 12)

        Project: public entity key(Id) {
          Id: Text unique
          Name: ProjectName
          Copy: Project.Name
          Code: PublicCode
          Note: ProjectName optional
          Rename: public action (nameText: Project.Name)
            require Length(nameText) <= 256
          {
            assign Name to nameText
          }
        }
        """;

    private const string HttpFixture = """
        domain NamedHttp
        uses sqlite
        uses http

        ProjectName: public Text length(1, 20)

        Project: public entity key(Id) {
          Id: Text unique length(1, 40)
          Name: ProjectName
          Copy: Project.Name
          Short: Project.Name length(1, 5)
          Note: ProjectName optional
          Rename: public action (nameText: Project.Name)
            require Length(nameText) <= 20
          {
            assign Name to nameText
          }
          SetNote: public action (noteText: ProjectName) {
            assign Note to noteText
          }
          SetMemoGuarded: public action (memo: Project.Name optional)
            require memo != null
          {
            assign Note to memo
          }
          SetMemoPlain: public action (memo: Project.Name optional) {
            assign Note to memo
          }
        }
        """;

    private static object? Prop(object entity, string name) =>
        GeneratedEntity.Property(entity, name);

    private static object? NestedValue(object value, string property) =>
        value.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .GetValue(value);

    [Test]
    public async Task NamedValueObject_RoundTripsThroughEfSqlite_AsRecordStructWithConversionAndSharedLengths() {
        using var model = EfModel.Create(ValueObjectFixture, "NamedValueEf").EnsureSchema();
        var entityType = model.Entity("Project");

        // The generated entity property is the readonly record struct value object, not a string.
        var projectClr = GeneratedEntity.Type(model, "Project");
        var nameClr = projectClr.GetProperty("Name")!.PropertyType;
        await Assert.That(nameClr.Name).IsEqualTo("ProjectName");
        await Assert.That(nameClr.IsValueType).IsTrue();
        await Assert.That(nameClr.GetProperty("Value")!.PropertyType).IsEqualTo(typeof(string));
        await Assert.That(nameClr.GetCustomAttributesData().Any(a => a.AttributeType.Name == "IsReadOnlyAttribute")).IsTrue();
        await Assert.That(projectClr.GetProperty("Copy")!.PropertyType).IsEqualTo(typeof(string));

        // EF maps the struct with a base-scalar converter; both named and coupled columns keep the shared max length.
        var nameProperty = entityType.FindProperty("Name")!;
        await Assert.That(nameProperty.GetValueConverter()).IsNotNull();
        await Assert.That(nameProperty.GetMaxLength()).IsEqualTo(256);
        await Assert.That(entityType.FindProperty("Copy")!.GetValueConverter()).IsNull();
        await Assert.That(entityType.FindProperty("Copy")!.GetMaxLength()).IsEqualTo(256);
        await Assert.That(entityType.FindProperty("Code")!.GetMaxLength()).IsEqualTo(12);

        var created = GeneratedEntity.Create(model, "Project",
            ("Id", "p1"), ("Name", "Alpha"), ("Copy", "Beta"), ("Code", "AB"));
        await Assert.That(NestedValue(Prop(created, "Name")!, "Value")).IsEqualTo("Alpha");
        model.Db.Add(created);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var reloaded = GeneratedEntity.LoadSingle(model, model.Db, "Project");
        await Assert.That(reloaded.GetType().GetProperty("Name")!.PropertyType.Name).IsEqualTo("ProjectName");
        await Assert.That(NestedValue(Prop(reloaded, "Name")!, "Value")).IsEqualTo("Alpha");
        await Assert.That(Prop(reloaded, "Copy")).IsEqualTo("Beta");
        await Assert.That(Prop(reloaded, "Code")!.GetType().Name).IsEqualTo("PublicCode");
        await Assert.That(Prop(reloaded, "Note")).IsNull();

        // Read DTO projection path: EF query filtered on the converted property then projected scalar.
        var fromSql = GeneratedEntity.LoadAll(model, model.Db, "Project");
        await Assert.That(NestedValue(Prop(fromSql.Single(), "Name")!, "Value")).IsEqualTo("Alpha");
    }

    [Test]
    [ParallelLimiter<ChildProcessTestLimit>]
    [Timeout(300_000)]
    public async Task HttpHost_ReturnsScalarJson_AndInheritedParameterLengthIsTypedLengthAtParameterPath(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var fixture = new PackOracleDomain("NamedHttp", HttpFixture, "/api/projects");
        await using var oracle = await PackOracle.BootAsync(fixture);

        using (var created = await oracle.Client.PostAsync("/api/projects",
            new StringContent("""{"Id":"p1","Name":"Alpha","Copy":"Beta","Short":"short"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)created.StatusCode).IsEqualTo(201).Because(await created.Content.ReadAsStringAsync());
            // POST response uses the scalar ReadDto shape, never the value-object wrapper.
            using var createdJson = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            await Assert.That(createdJson.RootElement.GetProperty("name").ValueKind).IsEqualTo(JsonValueKind.String);
            await Assert.That(createdJson.RootElement.GetProperty("name").GetString()).IsEqualTo("Alpha");
            await Assert.That(createdJson.RootElement.GetProperty("copy").GetString()).IsEqualTo("Beta");
            await Assert.That(createdJson.RootElement.GetProperty("short").GetString()).IsEqualTo("short");
        }

        // Narrowing Project.Name with a local length(1, 5) intersects to length(1, 5) and is enforced.
        using (var narrowed = await oracle.Client.PostAsync("/api/projects",
            new StringContent("""{"Id":"p2","Name":"Alpha","Copy":"Beta","Short":"toolong"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)narrowed.StatusCode).IsEqualTo(400).Because(await narrowed.Content.ReadAsStringAsync());
            using var problem = JsonDocument.Parse(await narrowed.Content.ReadAsStringAsync());
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Length");
            await Assert.That(problem.RootElement.GetProperty("elementPath").GetString()).IsEqualTo("Project.Short");
        }

        // GET returns scalar JSON for both the value object and the property reference.
        using (var list = await oracle.Client.GetAsync("/api/projects"))
        using (var json = JsonDocument.Parse(await list.Content.ReadAsStringAsync())) {
            var row = json.RootElement.EnumerateArray().Single(r => r.GetProperty("id").GetString() == "p1");
            await Assert.That(row.GetProperty("name").GetString()).IsEqualTo("Alpha");
            await Assert.That(row.GetProperty("copy").GetString()).IsEqualTo("Beta");
            await Assert.That(row.GetProperty("note").ValueKind).IsEqualTo(JsonValueKind.Null);
        }

        // Too-long value on the inherited property-reference parameter -> 400 Length at Entity.Action.param, not Policy.
        using (var tooLong = await oracle.Client.PostAsync("/api/projects/p1/rename",
            new StringContent($$"""{"NameText":"{{new string('x', 21)}}"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)tooLong.StatusCode).IsEqualTo(400).Because(await tooLong.Content.ReadAsStringAsync());
            using var problem = JsonDocument.Parse(await tooLong.Content.ReadAsStringAsync());
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Length");
            await Assert.That(problem.RootElement.GetProperty("elementPath").GetString()).IsEqualTo("Project.Rename.nameText");
            if (problem.RootElement.TryGetProperty("guard", out var guardValue))
                await Assert.That(guardValue.ValueKind).IsEqualTo(JsonValueKind.Null);
        }

        // Valid rename succeeds and reads back through the converted column.
        using (var renamed = await oracle.Client.PostAsync("/api/projects/p1/rename",
            new StringContent("""{"NameText":"Renamed"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)renamed.StatusCode).IsEqualTo(204).Because(await renamed.Content.ReadAsStringAsync());
        using (var detail = await oracle.Client.GetAsync("/api/projects/p1"))
        using (var json = JsonDocument.Parse(await detail.Content.ReadAsStringAsync()))
            await Assert.That(json.RootElement.GetProperty("name").GetString()).IsEqualTo("Renamed");

        // Named-type action parameter validates the inherited bound as Length at its own path.
        using (var tooLong = await oracle.Client.PostAsync("/api/projects/p1/setnote",
            new StringContent($$"""{"NoteText":"{{new string('y', 21)}}"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)tooLong.StatusCode).IsEqualTo(400).Because(await tooLong.Content.ReadAsStringAsync());
            using var problem = JsonDocument.Parse(await tooLong.Content.ReadAsStringAsync());
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Length");
            await Assert.That(problem.RootElement.GetProperty("elementPath").GetString()).IsEqualTo("Project.SetNote.noteText");
        }
        using (var set = await oracle.Client.PostAsync("/api/projects/p1/setnote",
            new StringContent("""{"NoteText":"Hello"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)set.StatusCode).IsEqualTo(204).Because(await set.Content.ReadAsStringAsync());

        // Optional named/reference parameter with the author's null guard: null/omitted is Policy at entry,
        // never silently accepted, and the DTO has no [Required] binder rejection.
        foreach (var body in new[] { "{}", """{"Memo":null}""" }) {
            using var guardedNull = await oracle.Client.PostAsync("/api/projects/p1/setmemoguarded",
                new StringContent(body, Encoding.UTF8, "application/json"));
            await Assert.That((int)guardedNull.StatusCode).IsEqualTo(422).Because(body + ": " + await guardedNull.Content.ReadAsStringAsync());
            using var problem = JsonDocument.Parse(await guardedNull.Content.ReadAsStringAsync());
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Policy");
            await Assert.That(problem.RootElement.GetProperty("elementPath").GetString()).IsEqualTo("Project.SetMemoGuarded");
        }
        using (var tooLongGuard = await oracle.Client.PostAsync("/api/projects/p1/setmemoguarded",
            new StringContent($$"""{"Memo":"{{new string('x', 21)}}"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)tooLongGuard.StatusCode).IsEqualTo(400).Because(await tooLongGuard.Content.ReadAsStringAsync());
            using var problem = JsonDocument.Parse(await tooLongGuard.Content.ReadAsStringAsync());
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Length");
            await Assert.That(problem.RootElement.GetProperty("elementPath").GetString()).IsEqualTo("Project.SetMemoGuarded.memo");
        }
        using (var validGuard = await oracle.Client.PostAsync("/api/projects/p1/setmemoguarded",
            new StringContent("""{"Memo":"Guarded"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)validGuard.StatusCode).IsEqualTo(204).Because(await validGuard.Content.ReadAsStringAsync());

        // Without the guard, an optional parameter accepts null and clears the optional target,
        // while a present invalid value still fails its value constraints.
        using (var tooLongPlain = await oracle.Client.PostAsync("/api/projects/p1/setmemoplain",
            new StringContent($$"""{"Memo":"{{new string('x', 21)}}"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)tooLongPlain.StatusCode).IsEqualTo(400).Because(await tooLongPlain.Content.ReadAsStringAsync());
            using var problem = JsonDocument.Parse(await tooLongPlain.Content.ReadAsStringAsync());
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Length");
            await Assert.That(problem.RootElement.GetProperty("elementPath").GetString()).IsEqualTo("Project.SetMemoPlain.memo");
        }
        // Without the guard, an optional parameter accepts null and clears the optional target.
        foreach (var body in new[] { "{}", """{"Memo":null}""" }) {
            using var plain = await oracle.Client.PostAsync("/api/projects/p1/setmemoplain",
                new StringContent(body, Encoding.UTF8, "application/json"));
            await Assert.That((int)plain.StatusCode).IsEqualTo(204).Because(body + ": " + await plain.Content.ReadAsStringAsync());
            using var detail = await oracle.Client.GetAsync("/api/projects/p1");
            using var json = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            await Assert.That(json.RootElement.GetProperty("note").ValueKind).IsEqualTo(JsonValueKind.Null);
        }
    }

    [Test]
    [ParallelLimiter<ChildProcessTestLimit>]
    [Timeout(300_000)]
    public async Task CrossDomain_PropertyReferenceAndPublicNamedType_BuildWorkspaceCleanAndCarryEffectiveRules(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string billing = """
            domain Billing

            ProjectCode: public Text length(2, 12)

            Project: public entity {
              Name: Text length(1, 256)
              Post: public action (project: ProjectCode) { }
            }
            """;
        const string mcp = """
            domain Mcp
            uses billing

            Order: public entity {
              nameText: Project.Name
              code: ProjectCode
            }
            """;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), billing);
        await File.WriteAllTextAsync(Path.Combine(directory, "mcp.poly"), mcp);
        var output = Path.Combine(directory, "out");

        var build = await PolyProcess.RunAsync(new ChildSpec(
            PolyProcess.HostFiles("Poly").Dll, ["build", directory, "--out", output]));
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        await EmittedProjectTests.SdkBuild(Path.Combine(output, "Mcp"));

        var order = await File.ReadAllTextAsync(Path.Combine(output, "Mcp", "Order.cs"));
        var types = await File.ReadAllTextAsync(Path.Combine(output, "Mcp", "Poly.Types.cs"));
        var contract = await File.ReadAllTextAsync(Path.Combine(output, "Contracts", "Billing.cs"));
        await Assert.That(contract).Contains("public readonly record struct ProjectCode(string Value);");
        await Assert.That(types).Contains("internal static class Project_NameRules");
        await Assert.That(types).Contains("internal static class ProjectCodeRules");
        await Assert.That(types).Contains("public const int MaxLength = 256;");
        await Assert.That(types).Contains("public const int MaxLength = 12;");
        await Assert.That(order).Contains("public string NameText { get; private set; }");
        await Assert.That(order).Contains("public string Code { get; private set; }");
        await Assert.That(order).Contains("Project_NameRules.MaxLength");
        await Assert.That(order).Contains("ProjectCodeRules.MaxLength");
        await Assert.That(order).DoesNotContain("public ProjectName");
    }

    [Test]
    [ParallelLimiter<ChildProcessTestLimit>]
    [Timeout(300_000)]
    public async Task NamedTypeKey_BootsAndServesDetailAndActionRoutes_ForStringAndNumberKeys(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string fixtureDsl = """
            domain NamedKey
            uses sqlite
            uses http

            ProjectCode: public Text length(1, 20)
            CountNum: public Number range(1, 999)

            Project: public entity key(Code) {
              Code: ProjectCode unique
              Name: Text
              Rename: public action (name: Text) { assign Name to name }
            }

            Counter: public entity key(Num) {
              Num: CountNum unique
              Label: Text
              Relabel: public action (label: Text) { assign Label to label }
            }
            """;
        var fixture = new PackOracleDomain("NamedKey", fixtureDsl, "/api/projects");
        await using var oracle = await PackOracle.BootAsync(fixture);

        using (var created = await oracle.Client.PostAsync("/api/projects",
            new StringContent("""{"Code":"p1","Name":"One"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)created.StatusCode).IsEqualTo(201).Because(await created.Content.ReadAsStringAsync());
            using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            await Assert.That(json.RootElement.GetProperty("code").ValueKind).IsEqualTo(JsonValueKind.String);
            await Assert.That(json.RootElement.GetProperty("code").GetString()).IsEqualTo("p1");
        }
        using (var detail = await oracle.Client.GetAsync("/api/projects/p1"))
            await Assert.That((int)detail.StatusCode).IsEqualTo(200).Because(await detail.Content.ReadAsStringAsync());
        using (var renamed = await oracle.Client.PostAsync("/api/projects/p1/rename",
            new StringContent("""{"Name":"Two"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)renamed.StatusCode).IsEqualTo(204).Because(await renamed.Content.ReadAsStringAsync());
        using (var detail = await oracle.Client.GetAsync("/api/projects/p1"))
        using (var json = JsonDocument.Parse(await detail.Content.ReadAsStringAsync()))
            await Assert.That(json.RootElement.GetProperty("name").GetString()).IsEqualTo("Two");

        using (var created = await oracle.Client.PostAsync("/api/counters",
            new StringContent("""{"Num":5,"Label":"Five"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)created.StatusCode).IsEqualTo(201).Because(await created.Content.ReadAsStringAsync());
            using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            await Assert.That(json.RootElement.GetProperty("num").ValueKind).IsEqualTo(JsonValueKind.Number);
            await Assert.That(json.RootElement.GetProperty("num").GetInt64()).IsEqualTo(5L);
        }
        using (var detail = await oracle.Client.GetAsync("/api/counters/5"))
            await Assert.That((int)detail.StatusCode).IsEqualTo(200).Because(await detail.Content.ReadAsStringAsync());
        using (var relabeled = await oracle.Client.PostAsync("/api/counters/5/relabel",
            new StringContent("""{"Label":"Six"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)relabeled.StatusCode).IsEqualTo(204).Because(await relabeled.Content.ReadAsStringAsync());
    }

    [Test]
    [ParallelLimiter<ChildProcessTestLimit>]
    [Timeout(300_000)]
    public async Task DefaultOnNamedColumns_BootsAndServesGet_AndEfDefaultsUseValueObject(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string fixtureDsl = """
            domain NamedDefaults
            uses sqlite
            uses http

            ScoreValue: public Number range(0, 100)
            StatusKind: public enum { Open, Closed }
            StatusValue: public StatusKind

            Ticket: public entity key(Id) {
              Id: Text unique length(1, 40)
              Score: ScoreValue default(5)
              Status: StatusValue default(Closed)
            }
            """;
        var compiled = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
            .Compile(fixtureDsl, "NamedDefaults.poly");
        await Assert.That(compiled.Succeeded).IsTrue()
            .Because(string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
        using (var model = EfModel.CreateFromFiles(compiled.Files!).EnsureSchema()) {
            await Assert.That(NestedValue(
                model.Entity("Ticket").FindProperty("Score")!.GetDefaultValue()!, "Value")).IsEqualTo(5L);
            await Assert.That(NestedValue(
                model.Entity("Ticket").FindProperty("Status")!.GetDefaultValue()!, "Value")!.ToString())
                .IsEqualTo("Closed");
            var created = GeneratedEntity.Create(model, "Ticket", ("Id", "t1"));
            model.Db.Add(created);
            await model.Db.SaveChangesAsync();
            model.Db.ChangeTracker.Clear();
            var loaded = GeneratedEntity.LoadSingle(model, model.Db, "Ticket");
            await Assert.That(NestedValue(Prop(loaded, "Score")!, "Value")).IsEqualTo(5L);
            await Assert.That(NestedValue(Prop(loaded, "Status")!, "Value")!.ToString()).IsEqualTo("Closed");
        }

        var fixture = new PackOracleDomain("NamedDefaults", fixtureDsl, "/api/tickets");
        await using var oracle = await PackOracle.BootAsync(fixture);
        using (var created = await oracle.Client.PostAsync("/api/tickets",
            new StringContent("""{"Id":"t1"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)created.StatusCode).IsEqualTo(201).Because(await created.Content.ReadAsStringAsync());
        using (var list = await oracle.Client.GetAsync("/api/tickets"))
            await Assert.That((int)list.StatusCode).IsEqualTo(200).Because(list.StatusCode.ToString());
        using (var detail = await oracle.Client.GetAsync("/api/tickets/t1"))
            await Assert.That((int)detail.StatusCode).IsEqualTo(200).Because(detail.StatusCode.ToString());
    }

    [Test]
    public async Task CycleAndUnknownTypeReferences_AreDiagnosedAtCompile() {
        const string cycle = """
            domain Cycle
            A: public entity {
              x: B.y
            }
            B: public entity {
              y: A.x
            }
            """;
        const string unknown = """
            domain Unknown
            A: public entity {
              x: Missing.y
            }
            """;
        var compiler = new PolyCompiler(ProductCatalog.Catalog,
            new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds));

        var cyclic = compiler.Compile(cycle, "Cycle.poly");
        await Assert.That(cyclic.Succeeded).IsFalse();
        await Assert.That(cyclic.Diagnostics.Any(d => d.Code == "DMTYPE002")).IsTrue()
            .Because(string.Join("; ", cyclic.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var missing = compiler.Compile(unknown, "Unknown.poly");
        await Assert.That(missing.Succeeded).IsFalse();
        await Assert.That(missing.Diagnostics.Any(d => d.Code == "DMTYPE001")).IsTrue()
            .Because(string.Join("; ", missing.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}