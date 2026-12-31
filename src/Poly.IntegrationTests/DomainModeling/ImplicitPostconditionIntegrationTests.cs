using System.Reflection;

using Poly.Compilation;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Wave 4 at the generated SQLite boundary: the post-conditions an action's effects imply are enforced by the
/// generated handlers. <c>MarkComplete</c>'s vacuous <c>require CompleteHasNoUnaccounted</c> (made always true at
/// entry by <c>require not isComplete</c>) is checked against the post-state, hoisted before the assign, so a
/// report with an Unmapped entry is refused and nothing is saved; a transition's destination stage require is
/// re-checked after the effects and a violating transition rolls back.
/// </summary>
public sealed class ImplicitPostconditionIntegrationTests {
    private const string Fixture = """
        domain Coverage
        uses sqlite

        CoverageTraceState: public enum { Mapped, Unmapped }

        CoverageReport: public entity key(Id) {
          Id: Text unique prefixed("crep_")
          isComplete: Boolean default(false)
          entries: many CoverageEntry
          problems: many CoverageProblem

          CompleteHasNoProblems: policy { not isComplete or count problems == 0 }
          CompleteHasNoUnaccounted: policy { not isComplete or count entries where state is Unmapped == 0 }

          AddEntry: public action (pathText: Text, stateValue: CoverageTraceState) -> CoverageEntry
            require not isComplete
            require Length(pathText) > 0
          {
            create in entries {
              path: pathText
              state: stateValue
            }
          }

          MarkComplete: public action ()
            require not isComplete
            require count problems == 0
            require CompleteHasNoProblems
            require CompleteHasNoUnaccounted
          {
            assign isComplete to true
          }
        }

        CoverageEntry: public entity {
          path: Text length(1, 4096)
          state: CoverageTraceState default(Unmapped)
          report: CoverageReport
        }

        CoverageProblem: public entity {
          detail: Text
          report: CoverageReport
        }

        Ticket: public entity key(Id) {
          Id: Text unique prefixed("tkt_")
          closed: Boolean default(false)
          IsClosed: policy { closed }
          Open: stage {
            Resolve: public action (done: Boolean) {
              assign closed to done
              transition to Resolved
            }
          }
          Resolved: stage require IsClosed { }
        }
        """;

    private static readonly Lazy<(IReadOnlyDictionary<string, string> Files, IReadOnlyList<string> Codes)> Compiled = new(() => {
        var result = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(Fixture, "Coverage.poly");
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        return (result.Files.ToDictionary(file => file.FileName, file => file.Source, StringComparer.Ordinal),
            [.. result.Diagnostics.Select(d => d.Code ?? "")]);
    });

    private static object NewHandler(EfModel model, object db, string name) {
        var type = model.Assembly.GetTypes().Single(t => t.Name == name);
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [db], null)!;
    }

    private static async Task<object> InvokeHandler(object handler, string methodName, params object?[] args) {
        var method = handler.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"No handler method {methodName}.");
        var parameters = method.GetParameters();
        var call = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++) {
            if (i < args.Length)
                call[i] = args[i] is string text && parameters[i].ParameterType.IsEnum
                    ? Enum.Parse(parameters[i].ParameterType, text)
                    : args[i];
            else if (parameters[i].HasDefaultValue)
                call[i] = parameters[i].DefaultValue;
            else if (parameters[i].ParameterType == typeof(CancellationToken))
                call[i] = CancellationToken.None;
            else
                throw new InvalidOperationException($"Missing argument {parameters[i].Name} for {methodName}.");
        }
        var task = (Task)method.Invoke(handler, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static bool Succeeded(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static object? ResultValue(object result) =>
        result.GetType().GetProperty("Value")!.GetValue(result);

    private static string? FailureField(object result, string field) {
        var error = result.GetType().GetProperty("Error")!.GetValue(result);
        return error?.GetType().GetProperty(field)!.GetValue(error)?.ToString();
    }

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private static async Task<string> NewReport(EfModel model) {
        var report = GeneratedEntity.Create(model, "CoverageReport");
        var id = (string)GeneratedEntity.Property(report, "Id")!;
        model.Db.Add(report);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        return id;
    }

    private static async Task AddEntry(EfModel model, string id, string path, string state) {
        using var context = model.NewContext();
        var added = await InvokeHandler(NewHandler(model, context, "CoverageReportActions"), "AddEntryAsync", id, path, state);
        await Assert.That(Succeeded(added)).IsTrue();
    }

    [Test]
    public async Task Analysis_MarkCompleteVacuousRequires_AreWarnedAndTheModelCompiles() {
        var codes = Compiled.Value.Codes;
        await Assert.That(codes.Count(code => code == "DMEFF022")).IsEqualTo(2);
        // Resolve copies an argument into what Resolved requires: its implicit post-condition, not a warning.
        await Assert.That(codes.Contains("DMEFF024")).IsFalse();
        await Assert.That(codes.Contains("DMEFF023")).IsFalse();
    }

    [Test]
    public async Task MarkComplete_WithUnmappedEntry_IsRefusedAndNothingIsSaved() {
        using var model = EfModel.Create(Fixture, "ImplicitPostconditionUnmapped").EnsureSchema();
        var id = await NewReport(model);
        await AddEntry(model, id, "a.cs", "Mapped");
        await AddEntry(model, id, "b.cs", "Unmapped");

        using (var context = model.NewContext()) {
            var refused = await InvokeHandler(NewHandler(model, context, "CoverageReportActions"), "MarkCompleteAsync", id);
            await Assert.That(Succeeded(refused)).IsFalse();
            await Assert.That(FailureField(refused, "Kind")).IsEqualTo("Policy");
            await Assert.That(FailureField(refused, "Guard")).IsEqualTo("CompleteHasNoUnaccounted");
            await Assert.That(FailureField(refused, "ElementPath")).IsEqualTo("CoverageReport.MarkComplete");
        }

        await Assert.That(Scalar(model, "SELECT isComplete FROM CoverageReports")).IsEqualTo("0");
        using (var context = model.NewContext()) {
            var policy = await InvokeHandler(NewHandler(model, context, "CoverageReportQueries"), "CompleteHasNoUnaccountedAsync", id);
            await Assert.That(Succeeded(policy)).IsTrue();
            await Assert.That((bool)ResultValue(policy)!).IsTrue();
        }
    }

    [Test]
    public async Task MarkComplete_WithOnlyMappedEntries_SucceedsAndCompleteHasNoUnaccountedHolds() {
        using var model = EfModel.Create(Fixture, "ImplicitPostconditionMapped").EnsureSchema();
        var id = await NewReport(model);
        await AddEntry(model, id, "a.cs", "Mapped");
        await AddEntry(model, id, "b.cs", "Mapped");

        using (var context = model.NewContext()) {
            var completed = await InvokeHandler(NewHandler(model, context, "CoverageReportActions"), "MarkCompleteAsync", id);
            await Assert.That(Succeeded(completed)).IsTrue();
        }

        await Assert.That(Scalar(model, "SELECT isComplete FROM CoverageReports")).IsEqualTo("1");
        using (var context = model.NewContext()) {
            var policy = await InvokeHandler(NewHandler(model, context, "CoverageReportQueries"), "CompleteHasNoUnaccountedAsync", id);
            await Assert.That(Succeeded(policy)).IsTrue();
            await Assert.That((bool)ResultValue(policy)!).IsTrue();
        }
    }

    [Test]
    public async Task MarkComplete_HoistedCheck_PrecedesTheAssign() {
        var entity = Compiled.Value.Files["CoverageReport.cs"];
        var check = entity.IndexOf("blocked by policy 'CompleteHasNoUnaccounted'. Its effects would leave it false.", StringComparison.Ordinal);
        var assign = entity.IndexOf("this.IsComplete = true", StringComparison.Ordinal);
        await Assert.That(check).IsGreaterThan(0);
        await Assert.That(assign).IsGreaterThan(check);
    }

    [Test]
    public async Task Resolve_DestinationStageRequire_IsCheckedAfterEffectsAndRollsBack() {
        using var model = EfModel.Create(Fixture, "ImplicitPostconditionTicket").EnsureSchema();
        var ticket = GeneratedEntity.Create(model, "Ticket");
        var id = (string)GeneratedEntity.Property(ticket, "Id")!;
        model.Db.Add(ticket);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var refused = await InvokeHandler(NewHandler(model, context, "TicketActions"), "ResolveAsync", id, false);
            await Assert.That(Succeeded(refused)).IsFalse();
            await Assert.That(FailureField(refused, "Kind")).IsEqualTo("Policy");
            await Assert.That(FailureField(refused, "Guard")).IsEqualTo("IsClosed");
        }
        await Assert.That(Scalar(model, "SELECT closed FROM Tickets")).IsEqualTo("0");
        var openStage = Scalar(model, "SELECT CurrentStage FROM Tickets");

        using (var context = model.NewContext()) {
            var resolved = await InvokeHandler(NewHandler(model, context, "TicketActions"), "ResolveAsync", id, true);
            await Assert.That(Succeeded(resolved)).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT closed FROM Tickets")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT CurrentStage FROM Tickets")).IsNotEqualTo(openStage);
    }
}
