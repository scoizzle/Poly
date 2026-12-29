using System.Data.Common;
using System.Reflection;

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
    private const string Fixture = """
        domain NavInteg
        uses sqlite
        uses http

        Parent: entity key(Id) {
          Id: Text unique prefixed("par_")
          Label: Text default("")
          children: many Child
          HasChildren: policy { count children >= 0 }
          AddChild: action (name: Text) { create in children { Name: name } }
        }
        Child: entity key(Id) {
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

    [Test]
    public async Task ReadDto_KeepsDroppedNavigationShapeInOneNoTrackingProjection() {
        const string dsl = """
            domain NavDtoInteg
            uses sqlite
            uses http

            Parent: entity key(Id) {
              Id: Text unique prefixed("par_")
              children: many Child
              HasChildren: policy { count children >= 0 }
            }
            Child: entity key(Id) {
              Id: Text unique prefixed("chi_")
              parent: Parent
            }
            """;
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var program = result.Files!.Single(file => file.FileName == "Program.cs").Source;
        await Assert.That(program).Contains("IReadOnlyList<ChildReadDto> Children");
        await Assert.That(program).Contains("ParentReadDto Parent");
        await Assert.That(program).Contains("db.Parents.AsNoTracking().Select(__row => new ParentReadDto(");
        await Assert.That(program).DoesNotContain("Include(");
        await Assert.That(program).DoesNotContain("db.Parents.ToListAsync()");

        using var model = EfModel.Create(dsl, "NavDtoInteg").EnsureSchema();
        await Assert.That(model.Entity("Child").GetForeignKeys()
            .Count(fk => fk.PrincipalEntityType.ClrType.Name == "Parent")).IsEqualTo(1);
    }
}
