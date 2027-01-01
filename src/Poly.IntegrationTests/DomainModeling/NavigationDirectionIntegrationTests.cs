using System.Data.Common;
using System.Reflection;
using System.Text;
using System.Text.Json;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Navigation direction cleanup at the generated SQLite boundary: a dropped public navigation adds no
/// query, create-in still links through the kept collection, the read DTO keeps its serialized shape in
/// one no-tracking SELECT, and aggregate-parent version bumping still works from the model annotation.
/// </summary>
public sealed class NavigationDirectionIntegrationTests {
    private static string HostSource(HostCompilation.CompileResult result) =>
        string.Join("\n", result.Files!
            .Where(file => file.FileName == "Program.cs"
                || file.FileName.EndsWith("Dtos.cs", StringComparison.Ordinal)
                || file.FileName.EndsWith("Projections.cs", StringComparison.Ordinal))
            .Select(file => file.Source));

    private const string Fixture = """
        domain NavInteg
        uses sqlite
        uses http

        Parent: public entity key(Id) {
          Id: Text unique prefixed("par_")
          Label: Text default("")
          children: many Child
          HasChildren: policy { count children >= 0 }
          AddChild: public action (name: Text) { create in children { Name: name } }
        }
        Child: public entity key(Id) {
          Id: Text unique prefixed("chi_")
          Name: Text default("")
          parent: Parent
        }
        """;

    private sealed class SelectCounter : DbCommandInterceptor {
        public int Selects { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                Selects++;
            return ValueTask.FromResult(result);
        }
    }

    private static DbContext NewContextWith(EfModel model, params IInterceptor[] interceptors) {
        var contextType = model.Db.GetType();
        var builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType);
        var builder = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
        builder.UseSqlite(model.Connection);
        builder.AddInterceptors(interceptors);
        return (DbContext)Activator.CreateInstance(contextType, builder.Options)!;
    }

    private static async Task<object> InvokeAction(EfModel model, DbContext context, string handlerName,
        string methodName, params object?[] args) {
        var type = model.Assembly.GetTypes().Single(t => t.Name == handlerName);
        var handler = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [context], null)!;
        var method = type.GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"No handler method {methodName}.");
        var parameters = method.GetParameters();
        var call = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
            call[i] = i < args.Length ? args[i] : parameters[i].HasDefaultValue ? parameters[i].DefaultValue : CancellationToken.None;
        var task = (Task)method.Invoke(handler, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static bool Succeeded(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;


    private static List<int> QueryDroppedCollection<TParent, TChild>(DbContext db, string foreignKey, string principalKey)
        where TParent : class
        where TChild : class {
        return db.Set<TParent>().AsNoTracking()
            .Select(parent => new {
                Key = EF.Property<int>(parent, principalKey),
                Children = db.Set<TChild>()
                    .Where(child => EF.Property<int>(child, foreignKey) == EF.Property<int>(parent, principalKey))
                    .Select(child => EF.Property<int>(child, principalKey))
                    .ToList(),
            })
            .ToList()
            .SelectMany(row => row.Children)
            .ToList();
    }

    private sealed record ReferenceParentDto(int Key);
    private sealed record ReferenceChildDto(int Key, ReferenceParentDto? Parent);
    private sealed record TwoReferenceChildDto(int Key, ReferenceParentDto First, ReferenceParentDto Second);

    private static int QueryDroppedReference<TParent, TChild>(DbContext db, string foreignKey, string principalKey)
        where TParent : class
        where TChild : class {
        var scalar = db.Set<TChild>().AsNoTracking()
            .Select(child => db.Set<TParent>()
                .Where(parent => EF.Property<int>(parent, principalKey) == EF.Property<int>(child, foreignKey))
                .Select(parent => EF.Property<int>(parent, principalKey))
                .FirstOrDefault());
        NavigationDirectionIntegrationTests.LastDroppedReferenceSql = scalar.ToQueryString();

        var joined = db.Set<TChild>().AsNoTracking()
            .Join(db.Set<TParent>(),
                child => EF.Property<int>(child, foreignKey),
                parent => EF.Property<int>(parent, principalKey),
                (child, parent) => new System.ValueTuple<TChild, TParent>(child, parent))
            .Select(pair => new ReferenceChildDto(
                EF.Property<int>(pair.Item1, principalKey),
                new ReferenceParentDto(EF.Property<int>(pair.Item2, principalKey))))
            .ToList();
        NavigationDirectionIntegrationTests.LastDroppedReferenceJoinSql = db.Set<TChild>().AsNoTracking()
            .Join(db.Set<TParent>(),
                child => EF.Property<int>(child, foreignKey),
                parent => EF.Property<int>(parent, principalKey),
                (child, parent) => new System.ValueTuple<TChild, TParent>(child, parent))
            .Select(pair => new ReferenceChildDto(
                EF.Property<int>(pair.Item1, principalKey),
                new ReferenceParentDto(EF.Property<int>(pair.Item2, principalKey))))
            .ToQueryString();

        var joinedTwo = db.Set<TChild>().AsNoTracking()
            .Join(db.Set<TParent>(),
                child => EF.Property<int>(child, foreignKey),
                first => EF.Property<int>(first, principalKey),
                (child, first) => new System.ValueTuple<TChild, TParent>(child, first))
            .Join(db.Set<TParent>(),
                pair => EF.Property<int>(pair.Item1, foreignKey),
                second => EF.Property<int>(second, principalKey),
                (pair, second) => new System.ValueTuple<System.ValueTuple<TChild, TParent>, TParent>(pair, second))
            .Select(pair => new TwoReferenceChildDto(
                EF.Property<int>(pair.Item1.Item1, principalKey),
                new ReferenceParentDto(EF.Property<int>(pair.Item1.Item2, principalKey)),
                new ReferenceParentDto(EF.Property<int>(pair.Item2, principalKey))))
            .ToList();
        NavigationDirectionIntegrationTests.LastDroppedReferenceJoinSql += "\n---\n" + db.Set<TChild>().AsNoTracking()
            .Join(db.Set<TParent>(),
                child => EF.Property<int>(child, foreignKey),
                first => EF.Property<int>(first, principalKey),
                (child, first) => new System.ValueTuple<TChild, TParent>(child, first))
            .Join(db.Set<TParent>(),
                pair => EF.Property<int>(pair.Item1, foreignKey),
                second => EF.Property<int>(second, principalKey),
                (pair, second) => new System.ValueTuple<System.ValueTuple<TChild, TParent>, TParent>(pair, second))
            .Select(pair => new TwoReferenceChildDto(
                EF.Property<int>(pair.Item1.Item1, principalKey),
                new ReferenceParentDto(EF.Property<int>(pair.Item1.Item2, principalKey)),
                new ReferenceParentDto(EF.Property<int>(pair.Item2, principalKey))))
            .ToQueryString();

        var optional = db.Set<TChild>().AsNoTracking()
            .GroupJoin(db.Set<TParent>(),
                child => EF.Property<int>(child, foreignKey),
                parent => EF.Property<int>(parent, principalKey),
                (child, parents) => new System.ValueTuple<TChild, System.Collections.Generic.IEnumerable<TParent>>(child, parents))
            .SelectMany(
                pair => pair.Item2.DefaultIfEmpty(),
                (pair, parent) => new ReferenceChildDto(
                    EF.Property<int>(pair.Item1, principalKey),
                    parent == null ? null : new ReferenceParentDto(EF.Property<int>(parent, principalKey))))
            .ToList();
        NavigationDirectionIntegrationTests.LastDroppedReferenceOptionalJoinSql = db.Set<TChild>().AsNoTracking()
            .GroupJoin(db.Set<TParent>(),
                child => EF.Property<int>(child, foreignKey),
                parent => EF.Property<int>(parent, principalKey),
                (child, parents) => new System.ValueTuple<TChild, System.Collections.Generic.IEnumerable<TParent>>(child, parents))
            .SelectMany(
                pair => pair.Item2.DefaultIfEmpty(),
                (pair, parent) => new ReferenceChildDto(
                    EF.Property<int>(pair.Item1, principalKey),
                    parent == null ? null : new ReferenceParentDto(EF.Property<int>(parent, principalKey))))
            .ToQueryString();
        if (joined.Count != 1 || joinedTwo.Count != 1 || optional.Count != 1)
            throw new InvalidOperationException("Expected one DTO with its projected reference.");
        return scalar.FirstOrDefault();
    }

    internal static string? LastDroppedReferenceSql { get; set; }
    internal static string? LastDroppedReferenceJoinSql { get; set; }
    internal static string? LastDroppedReferenceOptionalJoinSql { get; set; }

    [Test]
    public async Task DroppedReference_ReadDtoShape_OneCorrelatedSqlQueryTranslates() {
        using var model = EfModel.Create("""
            domain NavRefDroppedInteg
            uses sqlite

            Parent: public entity key(Id) {
              Id: Text unique prefixed("par_")
              children: many Child
            }
            Child: public entity key(Id) {
              Id: Text unique prefixed("chi_")
              parent: Parent
            }
            """, "NavRefDroppedInteg").EnsureSchema();
        var parent = GeneratedEntity.Create(model, "Parent", ("Id", "par_1"));
        var child = GeneratedEntity.Create(model, "Child", ("Id", "chi_1"), ("parent", parent));
        model.Db.AddRange(parent, child);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        var method = typeof(NavigationDirectionIntegrationTests)
            .GetMethod(nameof(QueryDroppedReference), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(model.Entity("Parent").ClrType, model.Entity("Child").ClrType);
        var value = (int)method.Invoke(null, [model.Db, "ParentPolyId", "PolyId"])!;
        await Assert.That(value).IsEqualTo(1);
        await Assert.That(LastDroppedReferenceSql).DoesNotContain("ROW_NUMBER");
        await Assert.That(LastDroppedReferenceJoinSql).DoesNotContain("ROW_NUMBER");
        await Assert.That(LastDroppedReferenceOptionalJoinSql).DoesNotContain("ROW_NUMBER");
    }

    private static bool QueryDroppedPrincipalReference<TPrincipal, TChild>(DbContext db, string foreignKey, string principalKey)
        where TPrincipal : class
        where TChild : class {
        return db.Set<TPrincipal>().AsNoTracking()
            .Select(parent => db.Set<TChild>().AsNoTracking()
                .Any(child => EF.Property<int>(child, foreignKey) == EF.Property<int>(parent, principalKey)))
            .ToList()
            .All(found => found);
    }

    [Test]
    public async Task DroppedPrincipalOneToOne_CorrelatedReferenceQueryTranslates() {
        const string dsl = """
            domain NavOneToOneInteg
            uses sqlite

            Owner: public entity key(Id) {
              Id: Text unique prefixed("ow_")
              Name: Text default("")
              profile: owned Profile optional
            }
            Profile: public entity key(Id) {
              Id: Text unique prefixed("pr_")
              Bio: Text default("")
              owner: Owner
              OwnerNamed: policy { owner Name != "" }
            }
            """;
        using var model = EfModel.Create(dsl, "NavOneToOneInteg").EnsureSchema();
        var owner = GeneratedEntity.Create(model, "Owner", ("Id", "ow_1"), ("Name", "n"));
        var profile = GeneratedEntity.Create(model, "Profile", ("Id", "pr_1"), ("Bio", "b"), ("owner", owner));
        model.Db.AddRange(owner, profile);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        var fk = model.Fk("Profile", "Owner");
        var method = typeof(NavigationDirectionIntegrationTests)
            .GetMethod(nameof(QueryDroppedPrincipalReference), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(model.Entity("Owner").ClrType, model.Entity("Profile").ClrType);
        var value = (bool)method.Invoke(null, [
            model.Db,
            fk.Properties.Single().Name,
            fk.PrincipalKey.Properties.Single().Name,
        ])!;
        await Assert.That(value).IsTrue();
    }

    [Test]
    public async Task DroppedCollection_ReadDtoShape_OneCorrelatedSqlQueryTranslates() {
        const string dsl = """
            domain NavDroppedInteg
            uses sqlite
            uses http

            Parent: public entity key(Id) {
              Id: Text unique prefixed("par_")
              Label: Text default("")
              children: many Child
            }
            Child: public entity key(Id) {
              Id: Text unique prefixed("chi_")
              Name: Text default("")
              parent: Parent
            }
            """;
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var program = HostSource(result);
        await Assert.That(program).Contains("IReadOnlyList<ChildReadDto> Children");
        await Assert.That(program).Contains("Microsoft.EntityFrameworkCore.EF.Property<int>");
        await Assert.That(program).DoesNotContain("row.Children");
        await Assert.That(program).DoesNotContain("Include(");
        var diagnostics = CSharpCompilation.Create(
            "NavDroppedIntegHost",
            result.Files!.Where(f => f.FileName.EndsWith(".cs", StringComparison.Ordinal))
                .Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.FileName)),
            RoslynReferences.Host,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication)).GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error
                && !string.Equals(d.Id, "CS0436", StringComparison.Ordinal)).ToList();
        await Assert.That(diagnostics).IsEmpty().Because(string.Join("\n", diagnostics));

        using var model = EfModel.Create(dsl, "NavDroppedInteg").EnsureSchema();
        await Assert.That(model.Entity("Parent").ClrType.GetProperty("Children",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)).IsNull();
        await Assert.That(model.Entity("Child").ClrType.GetMethod("AttachParent",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)).IsNull();
        var parent = GeneratedEntity.Create(model, "Parent", ("Id", "par_1"), ("Label", "p"));
        var child = GeneratedEntity.Create(model, "Child", ("Id", "chi_1"), ("Name", "c"), ("parent", parent));
        model.Db.AddRange(parent, child);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var method = typeof(NavigationDirectionIntegrationTests)
            .GetMethod(nameof(QueryDroppedCollection), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(model.Entity("Parent").ClrType, model.Entity("Child").ClrType);
        var value = (List<int>)method.Invoke(null, [model.Db, "ParentPolyId", "PolyId"])!;
        await Assert.That(value.Count).IsEqualTo(1);
    }

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    [Test]
    public async Task ParentOnly_CreateInAction_OneSelect_LinksAndBumpsParentVersion() {
        using var model = EfModel.Create(Fixture, "NavInteg").EnsureSchema();
        var parent = GeneratedEntity.Create(model, "Parent", ("Id", "par_1"), ("Label", "p"));
        model.Db.Add(parent);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var counter = new SelectCounter();
        using var context = NewContextWith(model, counter);
        var result = await InvokeAction(model, context, "ParentActions", "AddChildAsync", "par_1", "c");
        await Assert.That(Succeeded(result)).IsTrue();
        await Assert.That(counter.Selects).IsEqualTo(1);
        await Assert.That(context.ChangeTracker.Entries().Count(entry => entry.Entity.GetType().Name == "Child")).IsEqualTo(1);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Children WHERE ParentPolyId IS NOT NULL")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT Version FROM Parents WHERE PolyId = 1")).IsEqualTo("1");
        await Assert.That(model.Entity("Parent").ClrType.GetProperty("Children", BindingFlags.Instance | BindingFlags.Public)).IsNotNull();
        await Assert.That(model.Entity("Child").ClrType.GetProperty("Parent", BindingFlags.Instance | BindingFlags.Public)).IsNull();
    }

    private const string NestedActionFixture = """
        domain NestedRoute
        uses sqlite
        uses http

        Manager: public entity key(Id) {
          Id: Text unique prefixed("mgr_")
        }
        Owner: public entity key(Id) {
          Id: Text unique prefixed("own_")
        }
        Parent: public entity key(Code) {
          Code: Text unique
          Title: Text default("")
          manager: Manager optional
          owner: Owner optional
          children: many Child
          CheckManager: public action require manager Id != "" { }
          AddChild: public action (code: Text, title: Text) {
            create in children { Code: code Title: title }
          }
        }
        Child: public entity key(Code) {
          Code: Text unique
          Title: Text default("")
          Done: Boolean default(false)
          parent: Parent
          Finish: public action { assign Done to true }
        }
        """;

    [Test]
    [ParallelLimiter<ChildProcessTestLimit>]
    public async Task NestedChildAction_UsesForeignKeyMembership_AndRejectsNonMemberChild() {
        var fixture = new PackOracleDomain("NestedRoute", NestedActionFixture, "/api/parents");
        await using var oracle = await PackOracle.BootAsync(fixture);

        foreach (var code in new[] { "p1", "p2" }) {
            using var created = await oracle.Client.PostAsync("/api/parents",
                new StringContent($$"""{"Code":"{{code}}"}""", Encoding.UTF8, "application/json"));
            await Assert.That((int)created.StatusCode).IsEqualTo(201)
                .Because(await created.Content.ReadAsStringAsync());
        }
        foreach (var (parent, child) in new[] { ("p1", "c1"), ("p2", "c2") }) {
            using var added = await oracle.Client.PostAsync($"/api/parents/{parent}/addchild",
                new StringContent($$"""{"Code":"{{child}}","Title":"t"}""", Encoding.UTF8, "application/json"));
            await Assert.That((int)added.StatusCode).IsEqualTo(204)
                .Because(await added.Content.ReadAsStringAsync());
        }

        using (var wrong = await oracle.Client.PostAsync("/api/parents/p1/children/c2/finish",
            new StringContent("{}", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)wrong.StatusCode).IsEqualTo(404)
                .Because(await wrong.Content.ReadAsStringAsync());
        }
        using (var right = await oracle.Client.PostAsync("/api/parents/p1/children/c1/finish",
            new StringContent("{}", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)right.StatusCode).IsEqualTo(204)
                .Because(await right.Content.ReadAsStringAsync());
        }
        var databasePath = oracle.DatabasePath
            ?? throw new InvalidOperationException("the nested-route host created no database file");
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath};Mode=ReadOnly");
        connection.Open();
        string Done(string code) {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Done FROM Children WHERE Code = $code";
            command.Parameters.AddWithValue("$code", code);
            return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
        }
        await Assert.That(Done("c2")).IsEqualTo("0");
        await Assert.That(Done("c1")).IsEqualTo("1");
    }

    [Test]
    public async Task CycleCollectionReadDto_UsesPresenceSubqueryWithoutWindow() {
        const string dsl = """
            domain NavCycleDto
            uses sqlite
            uses http
            Parent: public entity key(Id) {
              Id: Text unique prefixed("par_")
              Name: Text default("")
              children: many Child
              CountChildren: public action require count children < 10 { }
            }
            Child: public entity key(Id) {
              Id: Text unique prefixed("chi_")
              Name: Text default("")
              parent: Parent
              CheckParent: public action require parent Name != "" { }
            }
            """;
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var program = HostSource(result);
        await Assert.That(program).Contains("public ParentReadDto(string id, string name, bool hasChildren)");
        await Assert.That(program).Contains("this.Children = (hasChildren ? [(ChildReadDto)null!] : []);");
        await Assert.That(program).Contains("new ParentReadDto(row.Parent.Id, row.Parent.Name, row.Parent.Children.Any())");
        await Assert.That(program).DoesNotContain("Take(1)");
        var diagnostics = CSharpCompilation.Create(
            "NavCycleDtoHost",
            result.Files!.Where(f => f.FileName.EndsWith(".cs", StringComparison.Ordinal))
                .Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.FileName)),
            RoslynReferences.Host,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication)).GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error
                && !string.Equals(d.Id, "CS0436", StringComparison.Ordinal)).ToList();
        await Assert.That(diagnostics).IsEmpty().Because(string.Join("\n", diagnostics));

        var fixture = new PackOracleDomain("NavCycleDto", dsl, "/api/parents");
        await using var oracle = await PackOracle.BootAsync(fixture, options: new PackOracleBootOptions { LogSql = true });
        using var created = await oracle.Client.PostAsync("/api/parents",
            new StringContent("""{"Name":"p"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201)
            .Because(await created.Content.ReadAsStringAsync());
        var location = created.Headers.Location
            ?? throw new InvalidOperationException("the created parent response has no Location header");
        var parentId = location.OriginalString.Split('/')[^1];
        using var response = await oracle.Client.GetAsync($"/api/parents/{parentId}/children");
        await Assert.That((int)response.StatusCode).IsEqualTo(200)
            .Because(await response.Content.ReadAsStringAsync());
        var sql = string.Empty;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline) {
            var output = oracle.StandardOutput;
            if (output.Contains("EXISTS", StringComparison.Ordinal)) {
                var start = output.LastIndexOf("Executed DbCommand", StringComparison.Ordinal);
                if (start >= 0) {
                    sql = output[start..];
                    break;
                }
            }
            await Task.Delay(50);
        }
        await Assert.That(sql).Contains("EXISTS");
        await Assert.That(sql).DoesNotContain("ROW_NUMBER");
    }

    [Test]
    public async Task ReadDto_KeepsDroppedNavigationShapeInOneNoTrackingProjection() {
        const string dsl = """
            domain NavDtoInteg
            uses sqlite
            uses http

            Parent: public entity key(Id) {
              Id: Text unique prefixed("par_")
              children: many Child
              HasChildren: policy { count children >= 0 }
            }
            Child: public entity key(Id) {
              Id: Text unique prefixed("chi_")
              parent: Parent
            }
            """;
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var program = HostSource(result);
        await Assert.That(program).Contains("IReadOnlyList<ChildReadDto> Children");
        await Assert.That(program).Contains("ParentReadDto? Parent");
        await Assert.That(program).Contains("db.Parents.AsNoTracking().SelectParentReadDto()");
        await Assert.That(program).DoesNotContain("Include(");
        await Assert.That(program).DoesNotContain("db.Parents.ToListAsync()");

        using var model = EfModel.Create(dsl, "NavDtoInteg").EnsureSchema();
        await Assert.That(model.Entity("Child").GetForeignKeys()
            .Count(fk => fk.PrincipalEntityType.ClrType.Name == "Parent")).IsEqualTo(1);
    }

    [Test]
    public async Task ReadDto_NestedRequiredNavigation_SerializesNullOnHostResponse() {
        var fixture = new PackOracleDomain("NestedRoute", NestedActionFixture, "/api/parents");
        await using var oracle = await PackOracle.BootAsync(fixture);
        using (var created = await oracle.Client.PostAsync("/api/parents",
            new StringContent("""{"Code":"np1"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)created.StatusCode).IsEqualTo(201)
                .Because(await created.Content.ReadAsStringAsync());
        }
        using (var added = await oracle.Client.PostAsync("/api/parents/np1/addchild",
            new StringContent("""{"Code":"nc1","Title":"t"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)added.StatusCode).IsEqualTo(204)
                .Because(await added.Content.ReadAsStringAsync());
        }
        using var response = await oracle.Client.GetAsync("/api/parents");
        await Assert.That((int)response.StatusCode).IsEqualTo(200)
            .Because(await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var parent = document.RootElement.EnumerateArray()
            .Single(element => element.GetProperty("code").GetString() == "np1");
        var child = parent.GetProperty("children").EnumerateArray().Single();
        await Assert.That(child.TryGetProperty("parent", out var nestedParent)).IsTrue();
        await Assert.That(nestedParent.ValueKind).IsEqualTo(JsonValueKind.Null);
    }
}