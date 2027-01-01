using Poly.Extensions.Storage;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Extensions.Product;

using Poly.Interpretation;
using Poly.Tests.TestHelpers;
namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// Compiling <c>unique</c> produces ExistsWithCode and injects <c>db</c> into
/// Widget.Create. A second compiler, for range, matches nothing on this domain
/// and injects nothing. Core threads <c>db</c> through create-in to Issue.
/// Touch never calls them, so it keeps its own parameter. The interpreter runs
/// that same body.
/// </summary>
public class ContributedMethodTests {
    private const string Poly = """
        domain Lab
        Widget: entity { Code: Text unique }
        Lot: entity {
          widgets: many Widget
          Note: Text optional
          Issue: action (code: Text) {
            create in widgets { Code: code }
          }
          Touch: action (label: Text) {
            assign Note to label
          }
        }
        """;

    private const string PolyWithDefaults = """
        domain Lab
        Widget: entity {
          Code: Text unique
          Label: Text optional
          tags: many Tag
        }
        Tag: entity {
          Label: Text
        }
        Lot: entity {
          widgets: many Widget
          Note: Text
          Issue: action (code: Text) { create in widgets { Code: code } }
        }
        """;

    private const string PolyTwoUnique = """
        domain Lab
        Widget: entity {
          Code: Text unique
          Sku: Text optional unique
        }
        Lot: entity {
          widgets: many Widget
          Note: Text
          Issue: action (code: Text) { create in widgets { Code: code } }
        }
        """;

    private const string PolyZedAlpha = """
        domain Lab
        Widget: entity {
          Zed: Text unique
          Alpha: Text unique
        }
        """;

    private const string PolyAlphaZed = """
        domain Lab
        Widget: entity {
          Alpha: Text unique
          Zed: Text unique
        }
        """;

    private const string PolyZebraApple = """
        domain Lab
        Zebra: entity { Code: Text unique }
        Apple: entity { Code: Text unique }
        """;

    private const string PolyRootUnique = """
        domain Lab
        Widget: entity {
          Code: Text unique
        }
        """;

    private const string PolyRootUniqueWithNav = """
        domain Lab
        Widget: entity {
          Code: Text unique
          tags: many Tag
        }
        Tag: entity { Label: Text }
        """;

    [Test]
    public async Task CreateIn_ContributedParameter_ThreadsThroughCallersOnly() {
        var (domain, analysis, session) = Compile(Poly, new ProbeUniqueLibrary());
        var module = session.Lower(domain, analysis.RequireClean());

        var widget = Method(module, "Widget", "ExistsWithCode");
        await Assert.That(widget.IsStatic).IsTrue();
        await Assert.That(Names(widget)).IsEqualTo("db,code");

        var create = Method(module, "Widget", "Create");
        await Assert.That(Names(create)).IsEqualTo("code,db");
        await Assert.That(Calls(create, "ExistsWithCode")).IsTrue();
        var requiredAt = TopIndex(create, n => n is IfStatement { Condition: Equal { LeftHandValue: Parameter { Name: "code" }, RightHandValue: Constant { Value: null } } });
        await Assert.That(requiredAt).IsGreaterThanOrEqualTo(0);
        var uniqueAt = TopIndex(create, n => n is Invoke invoke && invoke.Delegate is Member { MemberName: "ExistsWithCode" });
        var newAt = TopIndex(create, n => n is New);
        await Assert.That(requiredAt).IsLessThan(uniqueAt);
        await Assert.That(uniqueAt).IsLessThan(newAt);

        var createWidgets = Method(module, "Lot", "CreateWidgets");
        await Assert.That(Names(createWidgets)).IsEqualTo("code,db");
        // Required slots precede optional ones, so the created-in factory passes its own required code first
        // and the threaded port after it (before any defaulted slot).
        await Assert.That(FirstArgument(createWidgets, "Create")).IsEqualTo("code");

        var issue = Method(module, "Lot", "Issue");
        await Assert.That(Names(issue)).IsEqualTo("code,db");
        // The action wrapper delegates to its lowered body, which threads the contributed port into the child factory.
        var issueBody = module.First(t => t.Name == "Lot").Methods!.BodyMethod("Issue");
        await Assert.That(LastArgument(issueBody, "CreateWidgets")).IsEqualTo("db");

        var touch = Method(module, "Lot", "Touch");
        await Assert.That(Names(touch)).IsEqualTo("label");

        var ensure = module.First(t => t.Name == "Widget").Methods?
            .FirstOrDefault(m => m.Name == "EnsureUnique");
        if (ensure is not null)
            await Assert.That(Names(ensure).Contains("db", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task Issue_DuplicateCode_FailsInsideTheContributedBody() {
        var (domain, _, _) = Compile(Poly, new ProbeLibrary());
        var exec = ModuleExec.For(domain);
        var lotEntity = domain.Types.OfType<Entity>().First(e => e.Name == "Lot");
        var lot = exec.Create((lotEntity).Name, new Dictionary<string, object?>()).Instance!;
        var first = exec.Invoke(lot, "Issue", new Dictionary<string, object?> {
            ["code"] = "A",
        });
        await Assert.That(first.Succeeded).IsTrue();
        await Assert.That(first.CreatedChildren.Count).IsEqualTo(1);

        var duplicate = exec.Invoke(lot, "Issue", new Dictionary<string, object?> {
            ["code"] = "A",
        });
        await Assert.That(duplicate.Succeeded).IsFalse();
        await Assert.That(duplicate.Error ?? "").Contains("Unique constraint violated: 'Code'");
        await Assert.That(exec.LinkedTargets("widgets", lot).Count).IsEqualTo(1);

        var second = exec.Invoke(lot, "Issue", new Dictionary<string, object?> {
            ["code"] = "B",
        });
        await Assert.That(second.Succeeded).IsTrue();
        await Assert.That(exec.LinkedTargets("widgets", lot).Count).IsEqualTo(2);

        var touch = exec.Invoke(lot, "Touch", new Dictionary<string, object?> { ["label"] = "floor" });
        await Assert.That(touch.Succeeded).IsTrue();
        await Assert.That((string)lot.Bag["Note"]!).IsEqualTo("floor");
    }

    private const string SingularInverseNotifyFixture = """
        domain S
        uses persistence
        Document: entity {
          Code: Text unique default("c")
          proposals: many Proposal
          Propose: action (note: Text) -> Proposal { create in proposals { Note: note } }
          when proposals Accepted as p { assign Code to "x" }
        }
        Proposal: entity {
          Note: Text optional
          document: Document
          Open: stage { Accept: action { transition to Accepted } }
          Accepted: stage { }
        }
        """;

    private const string CollectionInverseNotifyFixture = """
        domain C
        uses persistence
        Document: entity {
          Code: Text unique default("d")
          proposals: many Proposal
          Add: action (note: Text) -> Proposal { create in proposals { Note: note } }
          Open: stage { Close: action { transition to Closed } }
          Closed: stage { }
        }
        Proposal: entity {
          Code: Text unique default("p")
          Note: Text optional
          document: Document via proposals
          when document Closed { assign Code to "x" }
        }
        """;

    [Test]
    public async Task SingularInverseNotify_IsPatternBinding_ThreadsContributedParameter() {
        // #1572: the notify dispatcher binds the subscriber with `this.Document is { } subscriber`; the pattern
        // variable's type comes from the navigation property so the handler's db parameter can thread through.
        var (domain, analysis, session) = Compile(SingularInverseNotifyFixture, new ProbeLibrary());
        var module = session.Lower(domain, analysis.RequireClean());

        var notify = Method(module, "Proposal", "NotifyAcceptedSubscribers");
        await Assert.That(Names(notify)).Contains("db");
        await Assert.That(Matches(notify.Body!, node => node is IsPattern)).IsTrue();

        var call = Invokes(notify.Body!).Single(invoke =>
            invoke.Delegate is Member { MemberName: var name } && name.StartsWith("When", StringComparison.Ordinal));
        await Assert.That(call.Arguments.OfType<Parameter>().Any(parameter => parameter.Name == "db")).IsTrue();

        var handler = module.First(type => type.Name == "Document").Methods!
            .Single(method => method.Name.StartsWith("When", StringComparison.Ordinal));
        await Assert.That(Names(handler)).Contains("db");
    }

    [Test]
    public async Task InverseCollectionNotify_ForEachOverNavigationProperty_ThreadsContributedParameter() {
        // #1572 sibling: the inverse collection is an IReadOnlyList<T> navigation property, not a List<T> field.
        var (domain, analysis, session) = Compile(CollectionInverseNotifyFixture, new ProbeLibrary());
        var module = session.Lower(domain, analysis.RequireClean());

        var notify = Method(module, "Document", "NotifyClosedSubscribers");
        await Assert.That(Names(notify)).Contains("db");
        await Assert.That(Matches(notify.Body!, node => node is ForEachLoop { Collection: Member })).IsTrue();

        var call = Invokes(notify.Body!).Single(invoke =>
            invoke.Delegate is Member { MemberName: var name } && name.StartsWith("When", StringComparison.Ordinal));
        await Assert.That(call.Arguments.OfType<Parameter>().Any(parameter => parameter.Name == "db")).IsTrue();

        var handler = module.First(type => type.Name == "Proposal").Methods!
            .Single(method => method.Name.StartsWith("When", StringComparison.Ordinal));
        await Assert.That(Names(handler)).Contains("db");
    }

    private const string TwoInverseCollectionSubscribersFixture = """
        domain M
        uses persistence
        Target: entity {
          Revision: Number default(1)
          firsts: many FirstSub
          seconds: many SecondSub
          Open: stage { Close: action { transition to Closed } }
          Closed: stage { }
        }
        FirstSub: entity {
          receipts: many ReceiptA
          AddReceipt: action { create in receipts { Code: "a" } }
          target: Target via firsts
          when target Closed { invoke AddReceipt }
        }
        SecondSub: entity {
          receipts: many ReceiptB
          AddReceipt: action { create in receipts { Code: "b" } }
          target: Target via seconds
          when target Closed { invoke AddReceipt }
        }
        ReceiptA: entity { Code: Text unique default("a") }
        ReceiptB: entity { Code: Text unique default("b") }
        """;

    [Test]
    public async Task MultipleInverseCollectionSubscribers_SameTargetStage_UseDistinctLoopVariables() {
        // Each inverse-collection loop binds its own variable; a shared `__sub` name made the second loop's
        // handler resolve the first loop's element type, silently dropping its contributed parameter.
        var (domain, analysis, session) = Compile(TwoInverseCollectionSubscribersFixture, new ProbeUniqueLibrary());
        var module = session.Lower(domain, analysis.RequireClean());

        var notify = Method(module, "Target", "NotifyClosedSubscribers");
        await Assert.That(Names(notify)).Contains("db");
        List<ForEachLoop> loops = [];
        void Walk(Node node) {
            if (node is ForEachLoop loop)
                loops.Add(loop);
            foreach (var child in node.Children)
                Walk(child);
        }
        Walk(notify.Body!);
        await Assert.That(loops.Count).IsEqualTo(2);
        var names = loops.Select(loop => loop.LoopVariable.Name).ToList();
        await Assert.That(names.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(2);
        foreach (var loop in loops) {
            var call = Invokes(loop.Body).Single(invoke =>
                invoke.Delegate is Member { MemberName: var name } && name.StartsWith("When", StringComparison.Ordinal));
            await Assert.That(call.Arguments.OfType<Parameter>().Any(parameter => parameter.Name == "db")).IsTrue();
        }
    }

    [Test]
    public async Task Route_ContributedParameter_IsPassedOnTheActionThatUsesIt() {
        var (domain, analysis, session) = Compile(Poly, new ProbeUniqueLibrary());
        var storage = analysis.GetMetadata<StorageMappingMetadata>(domain)!.Storage;
        var behavior = BehaviorMetadata.From(domain, analysis);
        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)!.Aggregate;
        session.Lower(domain, analysis.RequireClean());
        var generator = new MinimalApiGenerator(domain, analysis, storage, behavior, aggregate,
            catalog: new CatalogIndex(session.ArtifactCatalog));
        var source = string.Join("\n", generator.GenerateHostFiles("LabDbContext"));
        var handlers = generator.RenderHandlers("LabDbContext");

        await Assert.That(source.Contains("actions.HttpRouteIssueAsync(id, dto.Code)", StringComparison.Ordinal)).IsTrue();
        await Assert.That(handlers.Contains("Issue(code, _db)", StringComparison.Ordinal)).IsTrue();
        await Assert.That(source.Contains("entity.Touch(dto.Label, db)", StringComparison.Ordinal)).IsFalse();
        // The action route takes the port, so the host must register it.
        await Assert.That(source.Contains(
            "AddScoped<IStoragePort", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task CreateAndSeed_PassTheSameSuffixAsActionRoutes() {
        var (domain, analysis, session) = Compile(PolyRootUnique, new ProbeUniqueLibrary());
        var storage = analysis.GetMetadata<StorageMappingMetadata>(domain)!.Storage;
        var behavior = BehaviorMetadata.From(domain, analysis);
        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)!.Aggregate;
        session.Lower(domain, analysis.RequireClean());
        var generator = new MinimalApiGenerator(domain, analysis, storage, behavior, aggregate,
            catalog: new CatalogIndex(session.ArtifactCatalog));
        var source = string.Join("\n", generator.GenerateHostFiles("LabDbContext"));
        var handlers = generator.RenderHandlers("LabDbContext");

        await Assert.That(source.Contains("await actions.CreateAsync(dto.Code!)", StringComparison.Ordinal)).IsTrue();
        await Assert.That(handlers.Contains("Widget.Create(code!, _db)", StringComparison.Ordinal)).IsTrue();
        await Assert.That(source.Contains("Widget.Create(\"Sample\", db)", StringComparison.Ordinal)).IsTrue();
    }

    private const string PolyActionNamedAdd = """
        domain Lab
        Item: entity { Code: Text unique }
        Cart: entity {
          Code: Text unique
          items: many Item
          Add: action -> Item { create in items { Code: "i1" } }
        }
        """;

    [Test]
    public async Task Threading_AnActionNamedAdd_BesideACollection_Lowers() {
        // #934: __Restore calls `this._items.Add(item)` on the List field; the field's declared type is not a module
        // type, so the list's Add is not the threaded action Add.
        var (domain, analysis, session) = Compile(PolyActionNamedAdd, new ProbeUniqueLibrary());
        var module = session.Lower(domain, analysis.RequireClean());

        await Assert.That(Names(Method(module, "Cart", "Add"))).Contains("db");
    }

    [Test]
    public async Task Threading_AnActionNamedClear_BesideACollection_Lowers() {
        // #934's sibling: __Restore clears the list as `((IList)this._items).Clear()`; the cast names the receiver's
        // type, and IList is not a module type.
        var (domain, analysis, session) = Compile(PolyActionNamedAdd.Replace("Add: action", "Clear: action", StringComparison.Ordinal), new ProbeUniqueLibrary());
        var module = session.Lower(domain, analysis.RequireClean());

        await Assert.That(Names(Method(module, "Cart", "Clear"))).Contains("db");
    }

    [Test]
    public async Task Threading_ACallOnAFieldOfThis_WithAnUnknownMember_IsRefused() {
        // The receiver resolves through the enclosing type's declared member; a member it does not declare has no
        // type to look up, so a threaded name called on it stays refused.
        var missing = typeof(ContributedMethods).GetMethod("Missing", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var parameters = missing.GetParameters();
        TypeDefinitionNode[] module = [new("Host")];
        var call = new Invoke(new Member(new Member(new ThisReference(), "_nowhere"), "Add"));
        object?[] arguments = [
            call, 0, "Run", module, new List<List<MethodDefinitionNode>> { new() },
            Activator.CreateInstance(parameters[5].ParameterType), new HashSet<string>(StringComparer.Ordinal) { "Add" }
        ];

        var thrown = Assert.Throws<System.Reflection.TargetInvocationException>(() => missing.Invoke(null, arguments));

        await Assert.That(thrown!.InnerException!.Message).Contains("Cannot thread 'Add'");
    }

    [Test]
    public async Task CreateWithOptionalParameters_HostPassesDbBeforeTheFirstDefault() {
        var (domain, analysis, session) = Compile(PolyRootUniqueWithNav, new ProbeUniqueLibrary());
        var storage = analysis.GetMetadata<StorageMappingMetadata>(domain)!.Storage;
        var behavior = BehaviorMetadata.From(domain, analysis);
        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)!.Aggregate;
        session.Lower(domain, analysis.RequireClean());
        var generator = new MinimalApiGenerator(domain, analysis, storage, behavior, aggregate,
            catalog: new CatalogIndex(session.ArtifactCatalog));
        var source = string.Join("\n", generator.GenerateHostFiles("LabDbContext"));
        var handlers = generator.RenderHandlers("LabDbContext");

        // The port sits after the required slots and before the first `= default`; collection slots are not
        // public create parameters (#526), so no trailing null collection argument is emitted.
        await Assert.That(source.Contains(
            "await actions.CreateAsync(dto.Code!)", StringComparison.Ordinal)).IsTrue();
        await Assert.That(handlers.Contains(
            "Widget.Create(code!, _db)", StringComparison.Ordinal)).IsTrue();
        await Assert.That(source.Contains(
            "Lab.Widget.Create(\"Sample\", db)", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task EntityWithoutStorageMapping_ThrowsNamedError() {
        var (domain, analysis, session) = Compile(Poly, new StorageRequiringLibrary(), withPersistence: false);
        await Assert.That(() => session.Lower(domain, analysis.RequireClean()))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("has no storage mapping");
    }

    [Test]
    public async Task Simulate_SuppliesStoragePort_WhenActionDoesNotNameIt() {
        var (domain, _, _) = Compile(Poly, new ProbeLibrary());
        var exec = ModuleExec.For(domain);
        var lotEntity = domain.Types.OfType<Entity>().First(e => e.Name == "Lot");
        var lot = exec.Create((lotEntity).Name, new Dictionary<string, object?>()).Instance!;
        var first = exec.Invoke(lot, "Issue", new Dictionary<string, object?> { ["code"] = "A" });
        await Assert.That(first.Succeeded).IsTrue();
        await Assert.That(first.CreatedChildren.Count).IsEqualTo(1);

        var duplicate = exec.Invoke(lot, "Issue", new Dictionary<string, object?> { ["code"] = "A" });
        await Assert.That(duplicate.Succeeded).IsFalse();
        await Assert.That(duplicate.Error ?? "").Contains("Unique constraint violated: 'Code'");
        await Assert.That(exec.LinkedTargets("widgets", lot).Count).IsEqualTo(1);
    }

    [Test]
    public async Task GeneratedDbContext_ImplementsTheStoragePort() {
        var (domain, analysis, _) = Compile(PolyRootUnique, new ProbeLibrary());
        var storage = analysis.GetMetadata<StorageMappingMetadata>(domain)!.Storage;
        var unit = new DbContextGenerator(domain, storage, implementsStoragePort: true)
            .GenerateCompilationUnit();
        var context = unit.FindType("LabDbContext")!;
        var contract = context.Interfaces!.Single();
        var portContract = (NamedTypeReference)contract;
        await Assert.That(portContract.TypeName).IsEqualTo("IStoragePort");
        await Assert.That(portContract.Namespace).IsEqualTo("Poly.Runtime");
        await Assert.That(portContract.TypeArguments).IsNull();

        var exists = context.FindMethod("Exists")!;
        await Assert.That(exists.Body).IsNotNull();
        await Assert.That(Invokes(exists.Body!).Any(i =>
            i.Delegate is Member { MemberName: "Any" })).IsTrue();
        await Assert.That(context.FindMethod("Record")).IsNull();
        await Assert.That(context.FindMethod("Release")).IsNull();
        await Assert.That(context.FindMethod("TryReserve")).IsNull();

        var source = new Poly.Extensions.CSharp.CSharpWriter().Write(unit);
        CompileGenerated(source + "\npublic class Widget { public int Id { get; set; } public string Code { get; set; } = \"\"; }\n");
    }

    [Test]
    public async Task PersistenceLibrary_LeavesUniqueEnforcementToSaveWithoutCreateProbe() {
        var (domain, analysis, session) = Compile(Poly, new NoOpLibrary(), withPersistence: true);
        var module = session.Lower(domain, analysis.RequireClean());

        var create = Method(module, "Widget", "Create");
        await Assert.That(Names(create)).DoesNotContain("db");
        await Assert.That(Calls(create, "ExistsWithCode")).IsFalse();
        await Assert.That(module.First(t => t.Name == "Widget").Methods!
            .Any(m => m.Name.StartsWith("ExistsWith", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task CreateWithOptionalParameters_InsertsDependencyBeforeTheFirstDefault() {
        var (domain, analysis, session) = Compile(PolyWithDefaults, new ProbeUniqueLibrary());
        var module = session.Lower(domain, analysis.RequireClean());

        var create = Wrapper(module, "Widget", "Create");
        var parameters = (create.Parameters ?? []).ToList();
        var dbIndex = parameters.FindIndex(p => p.Name == "db");
        var firstOptional = parameters.FindIndex(p => p.DefaultValue is not null);
        await Assert.That(dbIndex).IsGreaterThanOrEqualTo(0);
        await Assert.That(firstOptional).IsGreaterThan(dbIndex);
        await Assert.That(parameters[dbIndex].DefaultValue).IsNull();

        var body = Method(module, "Widget", "Create");
        await Assert.That(Invokes(body.Body!).Any(i =>
            i.Delegate is Member { MemberName: "TrackKey" or "UntrackKey" })).IsFalse();
        await Assert.That(Invokes(body.Body!).Any(i =>
            i.Delegate is Member { MemberName: "ExistsWithCode" })).IsTrue();

        var createWidgets = Method(module, "Lot", "CreateWidgets");
        var invoke = Invokes(createWidgets.Body!).First(i => i.Delegate is Member { MemberName: "Create" });
        await Assert.That(invoke.Arguments.Any(argument =>
            argument is Parameter { Name: "db" })).IsTrue();
    }

    [Test]
    public async Task NamedAnchor_ResolvesTheMethod() {
        var (domain, analysis, session) = Compile(Poly, new NamedCreateLibrary(), withPersistence: false);
        var module = session.Lower(domain, analysis.RequireClean());
        var create = Method(module, "Widget", "Create");
        await Assert.That(Names(create)).IsEqualTo("code,db");
    }

    [Test]
    public async Task AnchorWithNoMatchingMethod_Throws() {
        var (domain, analysis, session) = Compile(Poly, new BadAnchorLibrary(), withPersistence: false);
        await Assert.That(() => session.Lower(domain, analysis.RequireClean())).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task TwoTypesForOneDependency_Throws() {
        var (domain, analysis, session) = Compile(PolyTwoUnique, new SplitDbLibrary(), withPersistence: false);
        await Assert.That(() => session.Lower(domain, analysis.RequireClean()))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("Widget.Sku (UniqueConstraint)");
    }

    [Test]
    public async Task DuplicateSupportingMethod_Throws() {
        var (domain, analysis, session) = Compile(Poly, new DuplicateSupportLibrary(), withPersistence: false);
        await Assert.That(() => session.Lower(domain, analysis.RequireClean())).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Constraints_FollowDeclarationOrder_NotNameOrder() {
        var (domain, analysis, session) = Compile(PolyZedAlpha, new ProbeUniqueLibrary(), withPersistence: false);
        var module = session.Lower(domain, analysis.RequireClean());

        await Assert.That(ExistsGuards(Method(module, "Widget", "Create")))
            .IsEqualTo("ExistsWithZed,ExistsWithAlpha");
        await Assert.That(ExistsHelpers(module, "Widget"))
            .IsEqualTo("ExistsWithZed,ExistsWithAlpha");
    }

    [Test]
    public async Task PrintedConstraints_FollowDeclarationOrder_ThroughStorageCompiler() {
        var (domain, analysis, session) = Compile(PolyZedAlpha, new ProbeUniqueLibrary());
        var widget = session.Emit(domain, analysis.RequireClean()).Single(f => f.FileName == "Widget.cs").Source;

        var zedAt = widget.IndexOf("ExistsWithZed", StringComparison.Ordinal);
        var alphaAt = widget.IndexOf("ExistsWithAlpha", StringComparison.Ordinal);
        await Assert.That(zedAt).IsGreaterThanOrEqualTo(0);
        await Assert.That(alphaAt).IsGreaterThanOrEqualTo(0);
        await Assert.That(zedAt).IsLessThan(alphaAt);
    }

    [Test]
    public async Task EntityOrder_FirstFailureNamesFirstDeclaredEntity() {
        var (domain, analysis, session) = Compile(PolyZebraApple, new StorageRequiringLibrary(), withPersistence: false);
        await Assert.That(() => session.Lower(domain, analysis.RequireClean()))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("Zebra.Code");
    }

    [Test]
    public async Task Constraints_ReadThroughTheDeclarationOrderSeam_NotListOrder() {
        var (domain, analysis, session) = Compile(PolyAlphaZed, new ProbeUniqueLibrary(),
            withPersistence: false,
            new SetEntityMemberOrderChange("Widget", [
                new EntityMemberRef(EntityMemberKind.Property, "Zed"),
                new EntityMemberRef(EntityMemberKind.Property, "Alpha"),
            ]));
        var module = session.Lower(domain, analysis.RequireClean());

        await Assert.That(ExistsGuards(Method(module, "Widget", "Create")))
            .IsEqualTo("ExistsWithZed,ExistsWithAlpha");
    }

    private static string ExistsGuards(MethodDefinitionNode create) =>
        string.Join(",", Invokes(create.Body!)
            .Where(i => i.Delegate is Member { MemberName: var called } && called.StartsWith("ExistsWith", StringComparison.Ordinal))
            .Select(i => ((Member)i.Delegate!).MemberName));

    private static string ExistsHelpers(IReadOnlyList<TypeDefinitionNode> module, string type) =>
        string.Join(",", module.First(t => t.Name == type).Methods!
            .Where(m => m.Name.StartsWith("ExistsWith", StringComparison.Ordinal))
            .Select(m => m.Name));

    private static void CompileGenerated(string source) {
        var references = RoslynReferences.PlatformAndTestOutput;
        var trees = new[] {
            Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("#nullable enable\n" + source),
            Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(SupportSides.SupportUnitText()),
            Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                "#nullable enable\nusing System.Threading;\nusing System.Threading.Tasks;\nnamespace Poly.Runtime;\n"
                + CSharpEmit.DbContextSource()),
        };
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "GeneratedDbContextPort",
            trees,
            references,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        using var pe = new MemoryStream();
        TestTimingCounters.RecordRoslynEmit();
        var emit = compilation.Emit(pe);
        if (!emit.Success)
            throw new InvalidOperationException(string.Join("\n", emit.Diagnostics
                .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error))
                + "\n" + source);
    }

    /// <summary>
    /// A method by name. The real exporter prints <c>Create</c> and <c>Create{Nav}</c> as root-scope wrappers around a private
    /// <c>__BodyOf…</c> partner (L-04b), and the library's guard and record sit in that body: asking for one of them reads it.
    /// <see cref="Wrapper"/> reads the public signature.
    /// </summary>
    private static MethodDefinitionNode Method(
        IReadOnlyList<TypeDefinitionNode> module, string type, string name) {
        var methods = module.First(t => t.Name == type).Methods!;
        return (name.StartsWith("Create", StringComparison.Ordinal)
                ? methods.FirstOrDefault(m => m.Name == "__BodyOf" + name) : null)
            ?? methods.First(m => m.Name == name);
    }

    private static MethodDefinitionNode Wrapper(
        IReadOnlyList<TypeDefinitionNode> module, string type, string name) =>
        module.First(t => t.Name == type).Methods!.First(m => m.Name == name);

    private static int TopIndex(MethodDefinitionNode method, Func<Node, bool> match) {
        var block = (Block)method.Body!;
        for (var i = 0; i < block.Nodes.Count; i++) {
            if (Matches(block.Nodes[i], match))
                return i;
        }
        return -1;
    }

    private static bool Matches(Node node, Func<Node, bool> match) {
        if (match(node))
            return true;
        foreach (var child in node.Children) {
            if (child is not null && Matches(child, match))
                return true;
        }
        return false;
    }

    private static string Names(MethodDefinitionNode method) =>
        string.Join(",", (method.Parameters ?? []).Select(p => p.Name));

    private static bool Calls(MethodDefinitionNode method, string name) =>
        method.Body is not null && Invokes(method.Body).Any(i =>
            i.Delegate is Member { MemberName: var called } && called == name);

    private static string FirstArgument(MethodDefinitionNode method, string name) {
        var invoke = Invokes(method.Body!).First(i =>
            i.Delegate is Member { MemberName: var called } && called == name);
        return invoke.Arguments[0] is Parameter parameter ? parameter.Name : invoke.Arguments[0].GetType().Name;
    }

    private static string LastArgument(MethodDefinitionNode method, string name) {
        var invoke = Invokes(method.Body!).First(i =>
            i.Delegate is Member { MemberName: var called } && called == name);
        return invoke.Arguments[^1] is Parameter parameter ? parameter.Name : invoke.Arguments[^1].GetType().Name;
    }

    private static IEnumerable<Invoke> Invokes(Node node) {
        if (node is Invoke invoke)
            yield return invoke;
        foreach (var child in node.Children) {
            if (child is null)
                continue;
            foreach (var nested in Invokes(child))
                yield return nested;
        }
    }

    private static (Domain Domain, AnalysisResult Analysis, DomainSession Session) Compile(
        string poly, IDomainLibrary library, bool withPersistence = true, params DomainChange[] afterParse) {
        var builder = SessionBuilder.CreateEmpty().WithHostTargetTypeSystem(CSharpTypeSystem.Shared);
        builder.LoadCore();
        foreach (var id in ProductCatalog.AuthoringSeed)
            builder.Load(TestCatalogs.Core.Resolve(id));
        // The storage request facts need the persistence pass. A proof that the
        // fail-closed error works opts out explicitly. The probe unique library replaces
        // the persistence constraint compiler so the two do not both claim UniqueConstraint.
        if (withPersistence)
            builder.Load(library is ProbeUniqueLibrary
                ? new StorageOnlyPersistenceLibrary()
                : new PersistenceEmitLibrary());
        builder.Load(library);
        var session = builder.Build();
        var changes = new PolyDslParser(poly, session).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze([.. changes, .. afterParse], session: session);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                result.Analysis.Diagnostics
                    .Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.Message)));
        return (result.Root!, result.Analysis, session);
    }

    private sealed class ProbeLibrary : IDomainLibrary {
        public string Id => "probe-store";

        public void Register(SessionBuilder builder) {
            // Unique is owned by the persistence library; this probe supplies
            // only a second constraint kind so the contribution list is exercised.
            builder.AddConstraintCompiler(new RangeCompiler(Id));
        }
    }

    /// <summary>
    /// Compiles <c>unique</c> into <c>ExistsWith{Property}</c> and the guard
    /// Create runs before <c>new</c>. The storage context is an implied parameter.
    /// </summary>
    private sealed class UniqueCompiler : IConstraintCompiler {
        private readonly ConstraintAnchor _anchor;
        private readonly bool _requireStorage;

        public UniqueCompiler(string libraryId, ConstraintAnchor? anchor = null, bool requireStorage = true) {
            LibraryId = libraryId;
            _anchor = anchor ?? new ConstraintAnchor.Create();
            _requireStorage = requireStorage;
        }

        public string LibraryId { get; }

        public bool Applies(Constraint constraint) => constraint is UniqueConstraint;

        public ConstraintContribution Compile(ConstraintCompileRequest request) {
            var storage = _requireStorage ? request.RequireStorage() : null;
            var dbType = new NamedTypeReference("Poly.Runtime.IStoragePort");
            var text = TypeReference.To(typeof(string));
            var existsDb = new Parameter("db", dbType);
            var existsCode = new Parameter("code", text);
            var methodName = "ExistsWith" + request.Property.Name;
            var entityName = storage?.Name ?? request.Entity.Name;
            var propertyName = request.Property.Name;
            var exists = new MethodDefinitionNode(
                methodName,
                TypeReference.To(typeof(bool)),
                Parameters: [existsDb, existsCode],
                Body: new Block([
                    new Return(new Invoke(
                        new Member(existsDb, "Exists"),
                        new Constant(entityName),
                        new Constant(propertyName),
                        existsCode))
                ]),
                IsStatic: true);

            var code = request.ParameterOn("Create") ?? new Parameter("code", text);
            var db = new Parameter("db", dbType);
            var failureType = new NamedTypeReference(
                "DomainResult", TypeArguments: [new NamedTypeReference(request.Entity.Name)]);
            Node[] statements = [
                new IfStatement(
                    new Invoke(
                        new Member(new NamedTypeReference(request.Entity.Name), methodName),
                        db,
                        code),
                    new Block([
                        new Return(new Invoke(
                            new Member(failureType, "Failure"),
                            new Constant(
                                $"Unique constraint violated: '{request.Property.Name}' value is already used on another '{request.Entity.Name}'.")))
                    ])),
                new Invoke(
                    new Member(db, "Record"),
                    new Constant(entityName),
                    new Constant(propertyName),
                    code)
            ];
            return new ConstraintContribution(
                LibraryId,
                request.Entity.Name,
                _anchor,
                [statements[0]],
                [],
                [new ImpliedParameter("db", dbType, ThreadToCallers: true)],
                [exists]);
        }
    }

    private sealed class StorageOnlyPersistenceLibrary : IDomainLibrary {
        public string Id => PersistenceEmitLibrary.LibraryId;

        public void Register(SessionBuilder builder) {
            _ = builder.StorageTypeMaps;
            builder.AddAnalyzer(new StoragePass());
            builder.AddAnalyzer(new PersistenceSurfacePass());
            builder.AddAnalyzer(new GuardSqlPass());
            builder.AddAnalyzer(new QueryLoadPlanPass());
        }
    }

    private sealed class ProbeUniqueLibrary : IDomainLibrary {
        public string Id => "probe-unique";

        public void Register(SessionBuilder builder) =>
            builder.AddConstraintCompiler(new UniqueCompiler(Id, requireStorage: false));
    }

    /// <summary>
    /// A different constraint implies a different parameter. Nothing in the
    /// proof domain carries <c>range</c>, so this compiler contributes no AST.
    /// </summary>
    private sealed class RangeCompiler : IConstraintCompiler {
        public RangeCompiler(string libraryId) => LibraryId = libraryId;

        public string LibraryId { get; }

        public bool Applies(Constraint constraint) => constraint is RangeConstraint;

        public ConstraintContribution Compile(ConstraintCompileRequest request) {
            var scale = TypeReference.To(typeof(int));
            var parameter = new Parameter("scale", scale);
            return new ConstraintContribution(
                LibraryId,
                request.Entity.Name,
                new ConstraintAnchor.Create(),
                [new Invoke(new Member(parameter, "GetHashCode"))],
                [],
                [new ImpliedParameter("scale", scale, ThreadToCallers: true)]);
        }
    }

    private sealed class NamedCreateLibrary : IDomainLibrary {
        public string Id => "probe-named-create";

        public void Register(SessionBuilder builder) =>
            builder.AddConstraintCompiler(new UniqueCompiler(Id, new ConstraintAnchor.Named("Create"), requireStorage: false));
    }

    private sealed class StorageRequiringLibrary : IDomainLibrary {
        public string Id => "probe-storage-required";

        public void Register(SessionBuilder builder) =>
            builder.AddConstraintCompiler(new UniqueCompiler(Id));
    }

    private sealed class NoOpLibrary : IDomainLibrary {
        public string Id => "probe-none";

        public void Register(SessionBuilder builder) { }
    }

    private sealed class BadAnchorLibrary : IDomainLibrary {
        public string Id => "probe-bad-anchor";

        public void Register(SessionBuilder builder) => builder.AddConstraintCompiler(new BadAnchorCompiler(Id));
    }

    private sealed class BadAnchorCompiler : IConstraintCompiler {
        public BadAnchorCompiler(string libraryId) => LibraryId = libraryId;

        public string LibraryId { get; }

        public bool Applies(Constraint constraint) => constraint is UniqueConstraint;

        public ConstraintContribution Compile(ConstraintCompileRequest request) =>
            new(
                LibraryId,
                request.Entity.Name,
                new ConstraintAnchor.Named("NoSuchMethod"),
                [new Invoke(new Member(new NamedTypeReference(request.Entity.Name), "NoSuchMethod"))],
                [],
                []);
    }

    private sealed class SplitDbLibrary : IDomainLibrary {
        public string Id => "probe-split-db";

        public void Register(SessionBuilder builder) => builder.AddConstraintCompiler(new SplitDbCompiler(Id));
    }

    private sealed class SplitDbCompiler : IConstraintCompiler {
        public SplitDbCompiler(string libraryId) => LibraryId = libraryId;

        public string LibraryId { get; }

        public bool Applies(Constraint constraint) => constraint is UniqueConstraint;

        public ConstraintContribution Compile(ConstraintCompileRequest request) {
            var type = request.Property.Name == "Code"
                ? new NamedTypeReference("Poly.Runtime.IStoragePort")
                : TypeReference.To(typeof(string));
            var db = new Parameter("db", type);
            var value = request.ParameterOn("Create")
                ?? new Parameter("value", TypeReference.To(typeof(string)));
            return new ConstraintContribution(
                LibraryId,
                request.Entity.Name,
                new ConstraintAnchor.Create(),
                [new Invoke(
                    new Member(db, "Exists"),
                    new Constant(request.Entity.Name),
                    new Constant(request.Property.Name),
                    value)],
                [],
                [new ImpliedParameter("db", type, ThreadToCallers: true)]);
        }
    }

    private sealed class DuplicateSupportLibrary : IDomainLibrary {
        public string Id => "probe-duplicate-support";

        public void Register(SessionBuilder builder) => builder.AddConstraintCompiler(new DuplicateSupportCompiler(Id));
    }

    private sealed class DuplicateSupportCompiler : IConstraintCompiler {
        public DuplicateSupportCompiler(string libraryId) => LibraryId = libraryId;

        public string LibraryId { get; }

        public bool Applies(Constraint constraint) => constraint is UniqueConstraint;

        public ConstraintContribution Compile(ConstraintCompileRequest request) {
            var method = new MethodDefinitionNode(
                "ExistsWithAnything",
                TypeReference.To(typeof(bool)),
                Parameters: [],
                Body: new Block([new Return(new Constant(true))]),
                IsStatic: true);
            return new ConstraintContribution(
                LibraryId,
                request.Entity.Name,
                new ConstraintAnchor.Create(),
                [new Invoke(new Member(new NamedTypeReference(request.Entity.Name), method.Name))],
                [],
                [],
                [method, method]);
        }
    }

    [Test]
    [Arguments(typeof(string))]
    [Arguments(typeof(int))]
    [Arguments(typeof(object))]
    public async Task Threading_ACallOnAGroundType_NamedLikeAThreadedMethod_IsRefused(Type ground) {
        // A ground type (`string`, `int`, `object`) is never a module type, so a threaded method's name called on one
        // cannot be threaded through it: refused, not silently left without its slot.
        var missing = typeof(ContributedMethods).GetMethod("Missing", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var parameters = missing.GetParameters();
        TypeDefinitionNode[] module = [new("Host")];
        var call = new Invoke(new Member(TypeReference.To(ground), "Concat"));
        object?[] arguments = [
            call, 0, "Run", module, new List<List<MethodDefinitionNode>> { new() },
            Activator.CreateInstance(parameters[5].ParameterType), new HashSet<string>(StringComparer.Ordinal) { "Concat" }
        ];

        var thrown = Assert.Throws<System.Reflection.TargetInvocationException>(() => missing.Invoke(null, arguments));

        await Assert.That(thrown!.InnerException).IsTypeOf<InvalidOperationException>();
        await Assert.That(thrown.InnerException!.Message).Contains("Cannot thread 'Concat'");
    }

    [Test]
    public async Task Threading_ACallOnANonPrimitiveClrType_NamedLikeAThreadedMethod_LooksUpTheModuleByName() {
        // A CLR type that is not one of the host's primitives is looked up as a module type by its name (#998 T8 pin):
        // the module declares no such type, so nothing is threaded and nothing is refused.
        var missing = typeof(ContributedMethods).GetMethod("Missing", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var parameters = missing.GetParameters();
        TypeDefinitionNode[] module = [new("Host")];
        var call = new Invoke(new Member(TypeReference.To(typeof(Uri)), "Concat"));
        object?[] arguments = [
            call, 0, "Run", module, new List<List<MethodDefinitionNode>> { new() },
            Activator.CreateInstance(parameters[5].ParameterType), new HashSet<string>(StringComparer.Ordinal) { "Concat" }
        ];

        var result = (System.Collections.ICollection)missing.Invoke(null, arguments)!;

        await Assert.That(result.Count).IsEqualTo(0);
    }
}