using System.Reflection;

using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Action rollback emission: generated entity actions are all-or-nothing on failure. A failed action
/// restores scalar fields, collections, stage, subscription version and related entities it mutated,
/// matching the simulator. Snapshots are typed, emitted only for post-mutation fallible actions, taken
/// after validation, and related targets are captured only when the action actually mutates them.
/// </summary>
public sealed class ActionRollbackEmissionTests {
    private const string Rollback = """
        domain Rollback

        Kid: entity key(Id) {
          Id: Text unique prefixed("kid_")
          Value: Number default(0)

          Set: action (next: Number) { assign Value to next }
        }

        Bag: entity key(Id) {
          Id: Text unique prefixed("bag_")
          Flag: Boolean default(false)
          SafeCount: Number default(0)
          kids: many Kid
          NegativeCount: policy { SafeCount < 0 }

          Safe: action {
            assign Flag to true
            assign SafeCount to 1
          }
          Risky: action {
            assign Flag to true
            assign SafeCount to SafeCount + 1
          }
          GuardedWrite: action (limit: Number) require limit > 0 {
            assign Flag to true
            assign SafeCount to SafeCount + limit
          }
          Fail: action require NegativeCount {
            assign Flag to false
          }
          MutateKids: action (next: Number) {
            for kids as k invoke k.Set(next: next)
            assign Flag to true
            invoke Fail
          }
          Add: action () -> Kid {
            create in kids { }
          }
          AddThenFail: action {
            create in kids { }
            invoke Fail
          }
        }
        """;

    private const string ReadOnlyParameter = """
        domain Params

        Peer: entity key(Id) {
          Id: Text unique prefixed("peer_")
          Active: Boolean default(true)
          Label: Text default("")
          kids: many Child
          KidCount: policy { count kids >= 0 }
        }

        Child: entity key(Id) {
          Id: Text unique prefixed("child_")
          peer: Peer
        }

        Holder: entity key(Id) {
          Id: Text unique prefixed("holder_")
          Flag: Boolean default(false)
          Count: Number default(0)

          ReadOnlyParam: action (peer: Peer) {
            assign Flag to true
            assign Count to Count + 1
          }
          LinkPeer: action (peer: Peer) {
            create Child { peer: peer }
            assign Count to Count + 1
          }
        }
        """;

    private const string ParameterizedNested = """
        domain ParamNested

        Shop: entity key(Id) {
          Id: Text unique prefixed("shop_")
          Total: Number default(0)
          carts: many Cart
          Blocked: policy { Total < 0 }

          Open: action { create in carts { Tag: "a" } }
          Fail: action require Blocked { }
          Submit: action (item: Product) {
            assign Total to Total + 1
            for carts as c invoke c.AddItem(product: item)
            assign Total to Total + 1
            invoke Fail
          }
        }

        Cart: entity key(Id) {
          Id: Text unique prefixed("cart_")
          Tag: Text
          Count: Number default(0)
          shop: Shop
          lines: many Line

          AddItem: action (product: Product) {
            assign Count to Count + 1
            create in lines { Qty: 1  product: product }
          }
        }

        Product: entity key(Id) {
          Id: Text unique prefixed("prod_")
          sold: many Line
        }

        Line: entity key(Id) {
          Id: Text unique prefixed("line_")
          Qty: Number range(1, 100)
          cart: Cart
          product: Product
        }
        """;

    private const string WhereNested = """
        domain WhereNested

        Top: entity key(Id) {
          Id: Text unique prefixed("top_")
          N: Number default(0)
          mids: many Mid
          Blocked: policy { N < 0 }

          Open: action { create in mids { Tag: "a" } }
          Fail: action require Blocked { }
          Go: action (limit: Number) {
            assign N to limit
            for m in mids { invoke m.Sweep(floor: limit) }
            assign N to limit
            invoke Fail
          }
        }

        Mid: entity key(Id) {
          Id: Text unique prefixed("mid_")
          Tag: Text
          M: Number default(0)
          top: Top
          leaves: many Leaf

          Seed: action { create in leaves { Qty: 10 } }
          Sweep: action (floor: Number) {
            assign M to floor
            for leaf in leaves where leaf Qty > floor {
              invoke leaf.Mark(v: floor)
            }
          }
        }

        Leaf: entity key(Id) {
          Id: Text unique prefixed("leaf_")
          Qty: Number range(1, 100) default(1)
          mid: Mid

          Mark: action (v: Number) { assign Qty to v }
        }
        """;

    private const string RollbackSelection = """
        domain RollbackSelection

        Phase: enum {
          Open,
          Closed
        }

        Child: entity key(Id) {
          Id: Text unique prefixed("child_")
          parent: Parent
          Value: Number default(0)
        }

        Parent: entity key(Id) {
          Id: Text unique prefixed("parent_")
          phase: Phase default(Open)
          flag: Boolean default(false)
          count: Number default(0)
          bounded: Number range(0, 100) default(0)
          label: Text length(0, 16) default("")
          updatedAt: DateTime optional
          children: many Child

          AddChild: action () -> Child { create in children { } }
          FailChild: action {
            create in children { }
            invoke Fail
          }
          Close: action {
            assign flag to true
            assign phase to Closed
          }
          Renew: action (next: DateTime) {
            assign flag to true
            assign updatedAt to next
          }
          SetLabel: action (textValue: Text)
            require Length(textValue) <= 16
          {
            assign flag to true
            assign label to textValue
          }
          RiskyArithmetic: action {
            assign flag to true
            assign count to count + 1
          }
          RiskyUnproven: action (amount: Number) {
            assign flag to true
            assign bounded to amount
          }
          RiskyEnumParam: action (value: Phase) {
            assign flag to true
            assign phase to value
          }
          Fail: action require flag { }
        }
        """;

    private const string DetachedCreate = """
        domain Detached

        Tool: entity key(Id) {
          Id: Text unique prefixed("tool_")
          name: Text
        }

        Catalog: entity key(Id) {
          Id: Text unique prefixed("cat_")
          Define: action (name: Text) -> Tool {
            create Tool { name: name }
          }
        }
        """;

    private const string WideSnapshot = """
        domain Wide

        Thing: entity key(Id) {
          Id: Text unique prefixed("thing_")
          a: Number default(0)
          b: Number default(0)
          c: Number default(0)
          d: Number default(0)
          e: Number default(0)
          f: Number default(0)
          g: Number default(0)
          h: Number default(0)
          i: Number default(0)

          Risky: action {
            assign a to 1
            assign b to 2
            assign c to 3
            assign d to 4
            assign e to 5
            assign f to 6
            assign g to 7
            assign h to 8
            assign i to i + 1
            invoke Fail
          }
          Fail: action require i > 100 { }
        }
        """;

    private static WorkspaceCompiler Workspace() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = Workspace().Compile(
            [.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static (Assembly Assembly, Dictionary<string, string> Files) CompileWorkspaceAssembly(
        WorkspaceCompileResult compiled, string probeSource) {
        var directory = HostingTestSupport.TempDir();
        var aliasesByDomain = WorkspaceCSharpGenerator.ContractAliasesByDomain(compiled.Documents);
        var mergedAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new List<(string FileName, string Source)>();
        foreach (var unit in compiled.Documents) {
            var domainName = unit.DomainName!;
            var aliases = aliasesByDomain[domainName];
            foreach (var (name, target) in aliases)
                mergedAliases.TryAdd(name, target);
            var plan = ProjectOutput.Plan(
                unit,
                directory,
                projectReferences: null,
                workspace: new WorkspaceDomainProjection(
                    ["../Poly.Runtime/Poly.Runtime.csproj", "../Contracts/Contracts.csproj"],
                    aliases.Keys.ToHashSet(StringComparer.Ordinal),
                    aliases));
            var output = plan switch {
                ProjectOutput planned => planned,
                ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
                _ => throw new InvalidOperationException("Unexpected output plan."),
            };
            output.Write();
            foreach (var path in output.WrittenFiles.Where(path =>
                path.EndsWith(".cs", StringComparison.Ordinal)
                && !string.Equals(Path.GetFileName(path), "GlobalUsings.cs", StringComparison.Ordinal)))
                files.Add(($"{domainName}/{Path.GetFileName(path)}", File.ReadAllText(path)));
        }
        if (mergedAliases.Count > 0)
            files.Add(("GlobalUsings.cs", WorkspaceCSharpGenerator.ContractAliasSource(mergedAliases)));
        var workspace = WorkspaceOutput.Plan(compiled.Documents, directory) switch {
            WorkspaceOutput planned => planned,
            WorkspaceOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
            _ => throw new InvalidOperationException("Unexpected workspace plan."),
        };
        workspace.Write();
        foreach (var path in workspace.WrittenFiles.Where(path => path.EndsWith(".cs", StringComparison.Ordinal)))
            files.Add((Path.GetRelativePath(directory, path), File.ReadAllText(path)));
        files.Add(("RollbackProbe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static string RunProbe(Assembly assembly) =>
        assembly.GetType("RollbackProbe.Probe")!.GetMethod("Run")!.Invoke(null, null) as string ?? "";

    private static string MethodSlice(string source, string methodMarker) {
        var start = source.IndexOf(methodMarker, StringComparison.Ordinal);
        if (start < 0)
            return "";
        var next = source.IndexOf("\n    public ", start + methodMarker.Length, StringComparison.Ordinal);
        return next < 0 ? source[start..] : source[start..next];
    }

    [Test]
    public async Task InPlaceChildMutationRollback_RestoresChildren_AndSimulatorAgrees() {
        var compiled = Compile(("rollback.poly", Rollback));
        const string probe = """
            using System;
            using System.Linq;
            using Rollback;
            using Poly.Runtime;

            namespace RollbackProbe;
            public static class Probe {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var bag = Must(Bag.Create());
                    Must(bag.Add());
                    Must(bag.Add());
                    var failed = bag.MutateKids(next: 42);
                    if (failed.IsSuccess)
                        return "mutate succeeded";
                    if (bag.Flag)
                        return "failed mutate left Flag";
                    if (bag.Kids.Count != 2)
                        return "failed mutate changed kids count=" + bag.Kids.Count;
                    if (bag.Kids.Any(kid => kid.Value != 0))
                        return "failed mutate left child value dirty: " + string.Join(",", bag.Kids.Select(kid => kid.Value));
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        // The snapshot is typed: no object-slot array, no boxing, and no full collection copy.
        var bag = files["Rollback/Bag.cs"];
        await Assert.That(bag).Contains("CaptureActionState_");
        await Assert.That(bag).DoesNotContain("object?[]");
        await Assert.That(bag).DoesNotContain("new object");
        await Assert.That(bag).DoesNotContain("ToArray");
        await Assert.That(bag).Contains("this._kids.Count");
        // MutateKids mutates only the derived Flag and the kids' Value slots.
        var mutateKids = MethodSlice(bag, "public DomainResult MutateKids(");
        await Assert.That(mutateKids).Contains("this.CaptureActionState()");
        await Assert.That(bag).Contains("CaptureActionState() => new __BagActionState(this.Flag)");
        var kid = files["Rollback/Kid.cs"];
        await Assert.That(kid).Contains("CaptureActionState() => new __KidActionState(this.Value)");

        var simulator = new WorkspaceSimulator(compiled);
        var created = simulator.Create("rollback", "Bag");
        await Assert.That(created.Succeeded).IsTrue().Because(created.Message ?? "");
        var first = simulator.Invoke("rollback", created.InstanceId!, "Add", new Dictionary<string, object?>());
        var second = simulator.Invoke("rollback", created.InstanceId!, "Add", new Dictionary<string, object?>());
        await Assert.That(first.Succeeded && second.Succeeded).IsTrue().Because($"{first.Message} {second.Message}");
        var failedStep = simulator.Invoke("rollback", created.InstanceId!, "MutateKids",
            new Dictionary<string, object?> { ["next"] = 42L });
        await Assert.That(failedStep.Succeeded).IsFalse();
        var bagAfter = simulator.FindInstance("rollback", created.InstanceId!)!;
        static object? Property(IReadOnlyDictionary<string, object?> properties, string name) =>
            properties.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        await Assert.That(Convert.ToBoolean(Property(bagAfter.Properties, "flag"))).IsFalse();
        var kids = simulator.Instances("rollback").Where(instance => instance.EntityName == "Kid").ToList();
        await Assert.That(kids.Count).IsEqualTo(2);
        await Assert.That(kids.All(kid => Convert.ToInt64(Property(kid.Properties, "value")) == 0L)).IsTrue();
    }

    [Test]
    public async Task AppendOnlyCollectionSnapshot_RestoresAppendedMembership_PreservingListIdentity() {
        var compiled = Compile(("rollback.poly", Rollback));
        const string probe = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Reflection;
            using Rollback;
            using Poly.Runtime;

            namespace RollbackProbe;
            public static class Probe {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var bag = Must(Bag.Create());
                    Must(bag.Add());
                    Must(bag.Add());
                    Must(bag.Add());
                    var field = typeof(Bag).GetField("_kids", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var list = (List<Kid>)field.GetValue(bag)!;
                    var originalIds = bag.Kids.Select(kid => kid.Id).ToList();
                    var failed = bag.AddThenFail();
                    if (failed.IsSuccess)
                        return "append-and-fail succeeded";
                    if (!ReferenceEquals(list, field.GetValue(bag)))
                        return "collection identity changed";
                    var restoredIds = bag.Kids.Select(kid => kid.Id).ToList();
                    if (!restoredIds.SequenceEqual(originalIds))
                        return "membership not restored: " + string.Join(",", restoredIds) + " vs " + string.Join(",", originalIds);
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        var bag = files["Rollback/Bag.cs"];
        await Assert.That(bag).DoesNotContain("ToArray");
        await Assert.That(bag).Contains("this._kids.Count");
        await Assert.That(bag).Contains("this._kids.Clear()");
        await Assert.That(bag).Contains("this._kids.RemoveAt(this._kids.Count - 1)");
    }

    [Test]
    public async Task SelectiveSnapshot_SkipsUnmutatedSelfAndFiltersUntouchedChildren() {
        const string selective = """
            domain Selective

            Task: entity {
              Name: Text
              Open: stage {
                Done: action { transition to Done }
              }
              Done: stage { }
            }

            Project: entity {
              Name: Text
              Count: Number default(0)
              tasks: many Task

              FinishOpen: action {
                for tasks as t where t in Open invoke t.Done
              }
            }
            """;
        var compiled = Compile(("selective.poly", selective));
        const string probe = """
            namespace RollbackProbe;
            public static class Probe { public static string Run() => "ok"; }
            """;
        var (_, files) = CompileWorkspaceAssembly(compiled, probe);
        var project = files["Selective/Project.cs"];
        var finishOpen = MethodSlice(project, "public DomainResult FinishOpen(");
        await Assert.That(finishOpen).DoesNotContain("this.CaptureActionState");
        await Assert.That(finishOpen).Contains("TaskStage.Open");
        var task = files["Selective/Task.cs"];
        await Assert.That(task).Contains("CaptureActionState() => new __TaskActionState(this.CurrentStage)");
        await Assert.That(task).DoesNotContain("ToArray");
        await Assert.That(project).DoesNotContain("ToArray");
    }

    [Test]
    public async Task ReadOnlyParameterTarget_IsNotCaptured_AndLinkedPeerIs() {
        var compiled = Compile(("params.poly", ReadOnlyParameter));
        const string probe = """
            using Params;
            namespace RollbackProbe;
            public static class Probe { public static string Run() => "ok"; }
            """;
        var (_, files) = CompileWorkspaceAssembly(compiled, probe);
        var holder = files["Params/Holder.cs"];
        await Assert.That(holder).Contains("CaptureActionState_");
        // ReadOnlyParam never mutates peer: only this entity's state is captured (no related target locals).
        var readOnly = MethodSlice(holder, "public DomainResult ReadOnlyParam(");
        await Assert.That(readOnly).Contains("this.CaptureActionState_");
        await Assert.That(readOnly).DoesNotContain("__savedTarget");
        // LinkPeer wires peer into a created child, so the peer inverse collection is a real mutation target.
        var linker = MethodSlice(holder, "public DomainResult LinkPeer(");
        await Assert.That(linker).Contains("__savedTargetState0");
        // LinkPeer writes only Count on this and appends to the peer's kids collection.
        await Assert.That(linker).Contains("this.CaptureActionState()");
        await Assert.That(holder).Contains("CaptureActionState() => new __HolderActionState(this.Count)");
        await Assert.That(holder).DoesNotContain("object?[]");
        await Assert.That(holder).DoesNotContain("new object");
        await Assert.That(holder).DoesNotContain("ToArray");
    }

    [Test]
    public async Task NoWrapperForInfallibleAssigns_GuardRunsBeforeCapture() {
        var compiled = Compile(("rollback.poly", Rollback));
        const string probe = """
            using System;
            using Rollback;
            using Poly.Runtime;

            namespace RollbackProbe;
            public static class Probe {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var bag = Must(Bag.Create());
                    var rejected = bag.GuardedWrite(0);
                    if (rejected.IsSuccess)
                        return "guard accepted zero";
                    if (rejected.Error?.Kind != DomainFailureKind.Policy)
                        return $"wrong failure kind: {rejected.Error?.Kind}";
                    if (bag.Flag || bag.SafeCount != 0)
                        return $"guard-rejected call mutated state: flag={bag.Flag} count={bag.SafeCount}";
                    var ok = bag.GuardedWrite(2);
                    if (!ok.IsSuccess || !bag.Flag || bag.SafeCount != 2)
                        return "valid guarded write did not apply";
                    return "ok";
                }
            }
            """;
        var (probeAssembly, rollbackFiles) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(probeAssembly)).IsEqualTo("ok");
        var bag = rollbackFiles["Rollback/Bag.cs"];
        var safe = MethodSlice(bag, "public DomainResult Safe(");
        await Assert.That(safe).DoesNotContain("CaptureActionState");
        await Assert.That(safe).DoesNotContain("__BodyOfSafe");
        var risky = MethodSlice(bag, "public DomainResult Risky(");
        await Assert.That(risky).Contains("CaptureActionState_");
        var guardedWrite = MethodSlice(bag, "public DomainResult GuardedWrite(");
        var guardPos = guardedWrite.IndexOf("__ValidateGuardedWrite", StringComparison.Ordinal);
        var capturePos = guardedWrite.IndexOf("this.CaptureActionState_", StringComparison.Ordinal);
        await Assert.That(guardPos).IsGreaterThanOrEqualTo(0);
        await Assert.That(capturePos).IsGreaterThan(guardPos)
            .Because("validation runs before the rollback snapshot is captured");

    }

    [Test]
    public async Task UnsupportedCollectionMutation_LinkAndUnlink_FailClosedAtAnalysis() {
        var compiled = Workspace().Compile([
            new WorkspaceDocument("link.poly", """
                domain Board
                Task: entity { Name: Text }
                Board: entity {
                  Note: Text optional
                  Backlog: many Task
                  Active: many Task
                  Move: action { for t in Backlog { link Active to t } }
                }
                """),
        ]);
        await Assert.That(compiled.Succeeded).IsFalse();
        var diagnostic = compiled.Diagnostics.First(d => d.Code == "DMEFF020");
        await Assert.That(diagnostic.Message).Contains("link Active to t");
    }

    [Test]
    public async Task LoweringUnrestorableCollectionMutation_FailsClosed() {
        var (domain, analysis) = Poly.Tests.TestHelpers.EvolvedDomain.FromDsl("""
            domain Board
            Task: entity { Name: Text }
            Board: entity {
              Name: Text
              tasks: many Task
              Move: action { assign Name to "moved" }
            }
            """);
        var board = domain.Types.OfType<Entity>().Single(entity => entity.Name == "Board");
        var move = board.Actions.Single(action => action.Name == "Move");
        Effect[] effects = [new LinkEffect("tasks", new PropertyAccess("t"))];
        var modifiedBoard = board with {
            Actions = [move with { Effects = effects }],
        };
        var modified = domain with {
            Types = [.. domain.Types.Select(type => ReferenceEquals(type, board) ? modifiedBoard : type)],
        };
        await Assert.That(() => DomainProgramProjection.ToSyntax(modified, analysis.RequireClean()))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task NestedRollbackParameterTarget_RebindsToCallerArgument_AndRestoresChildAndPeer() {
        var compiled = Compile(("paramnested.poly", ParameterizedNested));
        const string probe = """
            using System;
            using System.Linq;
            using ParamNested;
            using Poly.Runtime;

            namespace RollbackProbe;
            public static class Probe {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var shop = Must(Shop.Create());
                    if (!shop.Open().IsSuccess)
                        return "first open failed";
                    if (!shop.Open().IsSuccess)
                        return "second open failed";
                    var product = Must(Product.Create());
                    var failed = shop.Submit(product);
                    if (failed.IsSuccess)
                        return "submit succeeded";
                    if (shop.Total != 0)
                        return $"failed submit left Total={shop.Total}";
                    if (shop.Carts.Count != 2)
                        return $"failed submit changed cart count={shop.Carts.Count}";
                    foreach (var cart in shop.Carts) {
                        if (cart.Count != 0)
                            return $"failed submit left cart count={cart.Count}";
                        if (cart.Lines.Count != 0)
                            return $"failed submit left {cart.Lines.Count} lines";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["ParamNested/Shop.cs"]).Contains("CaptureActionState");
        await Assert.That(files["ParamNested/Shop.cs"]).Contains("__ShopActionState");
        await Assert.That(files["ParamNested/Cart.cs"]).Contains("CaptureActionState");
        await Assert.That(files["ParamNested/Cart.cs"]).Contains("__CartActionState");
        await Assert.That(files["ParamNested/Poly.Types.cs"]).DoesNotContain("ActionState");

        static object? Property(IReadOnlyDictionary<string, object?> properties, string name) =>
            properties.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        var simulator = new WorkspaceSimulator(compiled);
        var shopStep = simulator.Create("paramnested", "Shop");
        await Assert.That(shopStep.Succeeded).IsTrue().Because(shopStep.Message ?? "");
        var openFirst = simulator.Invoke("paramnested", shopStep.InstanceId!, "Open", new Dictionary<string, object?>());
        var openSecond = simulator.Invoke("paramnested", shopStep.InstanceId!, "Open", new Dictionary<string, object?>());
        await Assert.That(openFirst.Succeeded && openSecond.Succeeded).IsTrue()
            .Because($"{openFirst.Message} {openSecond.Message}");
        var productStep = simulator.Create("paramnested", "Product");
        await Assert.That(productStep.Succeeded).IsTrue().Because(productStep.Message ?? "");
        var submit = simulator.Invoke("paramnested", shopStep.InstanceId!, "Submit",
            new Dictionary<string, object?> { ["item"] = productStep.InstanceId! });
        await Assert.That(submit.Succeeded).IsFalse();
        var shopAfter = simulator.FindInstance("paramnested", shopStep.InstanceId!)!;
        await Assert.That(Convert.ToInt64(Property(shopAfter.Properties, "Total"))).IsEqualTo(0L);
        var carts = simulator.Instances("paramnested").Where(instance => instance.EntityName == "Cart").ToList();
        await Assert.That(carts.Count).IsEqualTo(2);
        await Assert.That(carts.All(cart => Convert.ToInt64(Property(cart.Properties, "Count")) == 0L)).IsTrue();
        await Assert.That(simulator.Instances("paramnested").Count(instance => instance.EntityName == "Line")).IsEqualTo(0);
    }

    [Test]
    public async Task NestedRollbackWhereFilter_RebindsToCallerArgument_AndRestoresChildAndLeaf() {
        var compiled = Compile(("wherenested.poly", WhereNested));
        const string probe = """
            using System;
            using System.Linq;
            using WhereNested;
            using Poly.Runtime;

            namespace RollbackProbe;
            public static class Probe {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var top = Must(Top.Create());
                    if (!top.Open().IsSuccess)
                        return "open failed";
                    var mid = top.Mids.Single();
                    if (!mid.Seed().IsSuccess)
                        return "seed failed";
                    var leaf = mid.Leaves.Single();
                    if (leaf.Qty != 10)
                        return $"seed left Qty={leaf.Qty}";
                    var failed = top.Go(5);
                    if (failed.IsSuccess)
                        return "go succeeded";
                    if (top.N != 0)
                        return $"failed go left N={top.N}";
                    if (mid.M != 0)
                        return $"failed go left M={mid.M}";
                    if (leaf.Qty != 10)
                        return $"failed go left Qty={leaf.Qty}";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["WhereNested/Top.cs"]).Contains("CaptureActionState");
        await Assert.That(files["WhereNested/Top.cs"]).Contains("__TopActionState");
        await Assert.That(files["WhereNested/Mid.cs"]).Contains("CaptureActionState");
        await Assert.That(files["WhereNested/Mid.cs"]).Contains("__MidActionState");
        await Assert.That(files["WhereNested/Leaf.cs"]).Contains("CaptureActionState");
        await Assert.That(files["WhereNested/Leaf.cs"]).Contains("__LeafActionState");
        await Assert.That(files["WhereNested/Poly.Types.cs"]).DoesNotContain("ActionState");

        static object? Property(IReadOnlyDictionary<string, object?> properties, string name) =>
            properties.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        var simulator = new WorkspaceSimulator(compiled);
        var topStep = simulator.Create("wherenested", "Top");
        await Assert.That(topStep.Succeeded).IsTrue().Because(topStep.Message ?? "");
        var open = simulator.Invoke("wherenested", topStep.InstanceId!, "Open", new Dictionary<string, object?>());
        await Assert.That(open.Succeeded).IsTrue().Because(open.Message ?? "");
        var midInstance = simulator.Instances("wherenested").Single(instance => instance.EntityName == "Mid");
        var seed = simulator.Invoke("wherenested", midInstance.Id, "Seed", new Dictionary<string, object?>());
        await Assert.That(seed.Succeeded).IsTrue().Because(seed.Message ?? "");
        var go = simulator.Invoke("wherenested", topStep.InstanceId!, "Go",
            new Dictionary<string, object?> { ["limit"] = 5L });
        await Assert.That(go.Succeeded).IsFalse();
        var topAfter = simulator.FindInstance("wherenested", topStep.InstanceId!)!;
        var midAfter = simulator.FindInstance("wherenested", midInstance.Id)!;
        var leafAfter = simulator.Instances("wherenested").Single(instance => instance.EntityName == "Leaf");
        await Assert.That(Convert.ToInt64(Property(topAfter.Properties, "N"))).IsEqualTo(0L);
        await Assert.That(Convert.ToInt64(Property(midAfter.Properties, "M"))).IsEqualTo(0L);
        await Assert.That(Convert.ToInt64(Property(leafAfter.Properties, "Qty"))).IsEqualTo(10L);
    }

    [Test]
    public async Task FallibleActions_RollBackOnFailure_AndSelectionEmitsRollbackWrappers() {
        var compiled = Compile(("selection.poly", RollbackSelection));
        const string probe = """
            using System;
            using System.Linq;
            using RollbackSelection;
            using Poly.Runtime;

            namespace RollbackProbe;
            public static class Probe {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var parent = Must(Parent.Create());
                    if (!parent.AddChild().IsSuccess)
                        return "add child failed";
                    if (parent.Children.Count != 1)
                        return "child not attached";
                    var failed = parent.FailChild();
                    if (failed.IsSuccess)
                        return "fail child succeeded";
                    if (failed.Error?.Kind != DomainFailureKind.Policy)
                        return $"wrong failure kind: {failed.Error?.Kind}";
                    if (parent.Children.Count != 1)
                        return $"failed create-in was not rolled back: {parent.Children.Count}";
                    var closed = parent.Close();
                    if (!closed.IsSuccess || parent.Phase != Phase.Closed || !parent.Flag)
                        return "close did not apply";
                    var renewed = parent.Renew(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
                    if (!renewed.IsSuccess || parent.UpdatedAt != new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc))
                        return "renew did not normalize the instant";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var parent = files["RollbackSelection/Parent.cs"];
        foreach (var method in new[] {
            "public DomainResult<Child> AddChild(",
            "public DomainResult Renew(",
            "public DomainResult SetLabel(",
            "public DomainResult FailChild(",
            "public DomainResult RiskyArithmetic(",
            "public DomainResult RiskyUnproven(",
            "public DomainResult RiskyEnumParam(",
        }) {
            var slice = MethodSlice(parent, method);
            await Assert.That(slice).Contains("CaptureActionState");
            await Assert.That(slice).Contains("RestoreActionState");
            await Assert.That(slice).Contains("__BodyOf");
            await Assert.That(slice).Contains("__succeeded");
        }
        await Assert.That(parent).Contains("ActionState");
        await Assert.That(parent).Contains("__ParentActionState");
        var types = files["RollbackSelection/Poly.Types.cs"];
        await Assert.That(types).DoesNotContain("ActionState");

        var detachedCompiled = Compile(("detached.poly", DetachedCreate));
        const string detachedProbe = """
            namespace RollbackProbe;
            public static class Probe { public static string Run() => "ok"; }
            """;
        var (_, detachedFiles) = CompileWorkspaceAssembly(detachedCompiled, detachedProbe);
        var catalog = detachedFiles["Detached/Catalog.cs"];
        var define = MethodSlice(catalog, "public DomainResult<Tool> Define(");
        await Assert.That(define).DoesNotContain("CaptureActionState");
        await Assert.That(define).DoesNotContain("RestoreActionState");
        await Assert.That(define).DoesNotContain("__succeeded");
        await Assert.That(define).DoesNotContain("finally");
        await Assert.That(define).DoesNotContain("__BodyOf");
        await Assert.That(catalog).DoesNotContain("ActionState");
        await Assert.That(detachedFiles["Detached/Poly.Types.cs"]).DoesNotContain("ActionState");
    }
    [Test]
    public async Task WideRollbackAction_RestoresEveryScalarFromTypedSnapshot() {
        var compiled = Compile(("wide.poly", WideSnapshot));
        const string probe = """
            using System;
            using Wide;
            using Poly.Runtime;

            namespace RollbackProbe;
            public static class Probe {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var thing = Must(Thing.Create());
                    var failed = thing.Risky();
                    if (failed.IsSuccess)
                        return "risky succeeded";
                    if (failed.Error?.Kind != DomainFailureKind.Policy)
                        return $"wrong failure kind: {failed.Error?.Kind}";
                    if (thing.A != 0 || thing.H != 0 || thing.I != 0)
                        return $"failed action left a={thing.A} h={thing.H} i={thing.I}";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["Wide/Thing.cs"]).Contains("CaptureActionState");
        await Assert.That(files["Wide/Thing.cs"]).Contains("RestoreActionState");
        await Assert.That(files["Wide/Thing.cs"]).Contains("ActionState");
        await Assert.That(files["Wide/Thing.cs"]).Contains("ThingActionState");
        var types = files["Wide/Poly.Types.cs"];
        await Assert.That(types).DoesNotContain("ActionState");
    }
    private const string FilterReadsChangedState = """
        domain FilterState

        Line: entity key(Id) {
          Id: Text unique prefixed("line_")
          Qty: Number default(0)
          Marks: Number default(0)
          invoice: Invoice
          Mark: action { assign Marks to Marks + 1 }
        }

        Invoice: entity key(Id) {
          Id: Text unique prefixed("invoice_")
          Threshold: Number default(10)
          Cap: Number range(0, 5) default(0)
          lines: many Line

          Add: action (qty: Number) -> Line {
            create in lines { Qty: qty }
          }
          Touch: action (cap: Number) {
            assign Threshold to 0
            for line in lines where line Qty > Threshold { invoke line.Mark }
            assign Cap to cap
          }
        }
        """;

    private const string LoopDependentInvoke = """
        domain LoopArg

        Line: entity key(Id) {
          Id: Text unique prefixed("line_")
          Qty: Number default(0)
          Marks: Number default(0)
          invoice: Invoice
          Mark: action { assign Marks to Marks + 1 }
        }

        Invoice: entity key(Id) {
          Id: Text unique prefixed("invoice_")
          Total: Number default(0)
          Cap: Number range(0, 5) default(0)
          lines: many Line

          Add: action (qty: Number) -> Line {
            create in lines { Qty: qty }
          }
          Bump: action (min: Number) {
            for line in lines where line Qty > min { invoke line.Mark }
            assign Total to Total + 1
          }
          Touch: action {
            for line in lines { invoke Bump(min: line Qty) }
          }
          TouchFail: action (cap: Number) {
            for line in lines { invoke Bump(min: line Qty) }
            assign Cap to cap
          }
        }
        """;

    private static object? SimulatorProperty(IReadOnlyDictionary<string, object?> properties, string name) =>
        properties.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    [Test]
    public async Task WhereFilterReadingStateChangedEarlier_CapturesEveryMutatedRecord_AndSimulatorAgrees() {
        var compiled = Compile(("filterstate.poly", FilterReadsChangedState));
        const string probe = """
            using System;
            using System.Linq;
            using FilterState;
            using Poly.Runtime;

            namespace RollbackProbe;
            public static class Probe {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var invoice = Must(Invoice.Create());
                    if (!invoice.Add(5).IsSuccess)
                        return "add failed";
                    var failed = invoice.Touch(99);
                    if (failed.IsSuccess)
                        return "touch succeeded";
                    if (invoice.Threshold != 10)
                        return $"Threshold={invoice.Threshold}";
                    if (invoice.Cap != 0)
                        return $"Cap={invoice.Cap}";
                    var marks = invoice.Lines.Single().Marks;
                    if (marks != 0)
                        return $"Marks={marks}";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["FilterState/Invoice.cs"]).Contains("CaptureActionState");

        var simulator = new WorkspaceSimulator(compiled);
        var invoiceStep = simulator.Create("filterstate", "Invoice");
        await Assert.That(invoiceStep.Succeeded).IsTrue().Because(invoiceStep.Message ?? "");
        var add = simulator.Invoke("filterstate", invoiceStep.InstanceId!, "Add",
            new Dictionary<string, object?> { ["qty"] = 5L });
        await Assert.That(add.Succeeded).IsTrue().Because(add.Message ?? "");
        var touch = simulator.Invoke("filterstate", invoiceStep.InstanceId!, "Touch",
            new Dictionary<string, object?> { ["cap"] = 99L });
        await Assert.That(touch.Succeeded).IsFalse();
        var invoiceAfter = simulator.FindInstance("filterstate", invoiceStep.InstanceId!)!;
        var lineAfter = simulator.Instances("filterstate").Single(instance => instance.EntityName == "Line");
        await Assert.That(Convert.ToInt64(SimulatorProperty(invoiceAfter.Properties, "Threshold"))).IsEqualTo(10L);
        await Assert.That(Convert.ToInt64(SimulatorProperty(invoiceAfter.Properties, "Cap"))).IsEqualTo(0L);
        await Assert.That(Convert.ToInt64(SimulatorProperty(lineAfter.Properties, "Marks"))).IsEqualTo(0L);
    }

    [Test]
    public async Task SelfInvokeInsideLoopWithLoopDependentArgument_RunsAndRollsBack_AndSimulatorAgrees() {
        var compiled = Compile(("looparg.poly", LoopDependentInvoke));
        const string probe = """
            using System;
            using System.Linq;
            using LoopArg;
            using Poly.Runtime;

            namespace RollbackProbe;
            public static class Probe {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var ok = Must(Invoice.Create());
                    if (!ok.Add(1).IsSuccess || !ok.Add(2).IsSuccess)
                        return "add failed";
                    var touch = ok.Touch();
                    if (!touch.IsSuccess)
                        return "touch failed: " + touch.ErrorMessage;
                    if (ok.Total != 2)
                        return $"Total={ok.Total}";
                    var marks = ok.Lines.Single(line => line.Qty == 2).Marks;
                    if (marks != 1)
                        return $"Marks={marks}";
                    if (ok.Lines.Single(line => line.Qty == 1).Marks != 0)
                        return "unexpected mark on line 1";

                    var failedInvoice = Must(Invoice.Create());
                    if (!failedInvoice.Add(1).IsSuccess || !failedInvoice.Add(2).IsSuccess)
                        return "add failed (rollback)";
                    var failed = failedInvoice.TouchFail(99);
                    if (failed.IsSuccess)
                        return "touchfail succeeded";
                    if (failedInvoice.Total != 0)
                        return $"failed Total={failedInvoice.Total}";
                    if (failedInvoice.Cap != 0)
                        return $"failed Cap={failedInvoice.Cap}";
                    if (failedInvoice.Lines.Any(line => line.Marks != 0))
                        return "failed TouchFail left marks";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["LoopArg/Invoice.cs"]).Contains("CaptureActionState");

        var simulator = new WorkspaceSimulator(compiled);
        var okStep = simulator.Create("looparg", "Invoice");
        await Assert.That(okStep.Succeeded).IsTrue().Because(okStep.Message ?? "");
        var add1 = simulator.Invoke("looparg", okStep.InstanceId!, "Add",
            new Dictionary<string, object?> { ["qty"] = 1L });
        var add2 = simulator.Invoke("looparg", okStep.InstanceId!, "Add",
            new Dictionary<string, object?> { ["qty"] = 2L });
        await Assert.That(add1.Succeeded && add2.Succeeded).IsTrue().Because($"{add1.Message} {add2.Message}");
        var touch = simulator.Invoke("looparg", okStep.InstanceId!, "Touch", new Dictionary<string, object?>());
        await Assert.That(touch.Succeeded).IsTrue().Because(touch.Message ?? "");
        var okAfter = simulator.FindInstance("looparg", okStep.InstanceId!)!;
        await Assert.That(Convert.ToInt64(SimulatorProperty(okAfter.Properties, "Total"))).IsEqualTo(2L);
        var lines = simulator.Instances("looparg").Where(instance => instance.EntityName == "Line").ToList();
        await Assert.That(lines.Count).IsEqualTo(2);
        await Assert.That(lines.Count(line => Convert.ToInt64(SimulatorProperty(line.Properties, "Marks")) == 1L)).IsEqualTo(1);

        var okLineIds = simulator.Instances("looparg")
            .Where(instance => instance.EntityName == "Line")
            .Select(instance => instance.Id)
            .ToHashSet(StringComparer.Ordinal);
        var failStep = simulator.Create("looparg", "Invoice");
        await Assert.That(failStep.Succeeded).IsTrue().Because(failStep.Message ?? "");
        await Assert.That(simulator.Invoke("looparg", failStep.InstanceId!, "Add",
            new Dictionary<string, object?> { ["qty"] = 1L }).Succeeded).IsTrue();
        await Assert.That(simulator.Invoke("looparg", failStep.InstanceId!, "Add",
            new Dictionary<string, object?> { ["qty"] = 2L }).Succeeded).IsTrue();
        var failedTouch = simulator.Invoke("looparg", failStep.InstanceId!, "TouchFail",
            new Dictionary<string, object?> { ["cap"] = 99L });
        await Assert.That(failedTouch.Succeeded).IsFalse();
        var failAfter = simulator.FindInstance("looparg", failStep.InstanceId!)!;
        await Assert.That(Convert.ToInt64(SimulatorProperty(failAfter.Properties, "Total"))).IsEqualTo(0L);
        await Assert.That(Convert.ToInt64(SimulatorProperty(failAfter.Properties, "Cap"))).IsEqualTo(0L);
        var failLines = simulator.Instances("looparg")
            .Where(instance => instance.EntityName == "Line" && !okLineIds.Contains(instance.Id))
            .ToList();
        await Assert.That(failLines.Count).IsEqualTo(2);
        await Assert.That(failLines.All(line => Convert.ToInt64(SimulatorProperty(line.Properties, "Marks")) == 0L)).IsTrue();
    }

    [Test]
    public async Task LoopDependentEntityArgument_CapturesLoopCollection_AndRollsBack_AndSimulatorAgrees() {
        const string dsl = """
            domain PeerLoop
            Peer: entity key(Id) {
              Id: Text unique prefixed("peer_")
              kids: many Child
              KidCount: policy { count kids >= 0 }
            }
            Child: entity key(Id) {
              Id: Text unique prefixed("child_")
              peer: Peer
            }
            Holder: entity key(Id) {
              Id: Text unique prefixed("holder_")
              Cap: Number range(0, 5) default(0)
              peers: many Peer
              AddPeer: action () -> Peer { create in peers { } }
              AddChild: action (peer: Peer) {
                create Child { peer: peer }
              }
              Touch: action (cap: Number) {
                for p in peers { invoke AddChild(peer: p) }
                assign Cap to cap
              }
            }
            """;
        var compiled = Compile(("peerloop.poly", dsl));
        const string probe = """
            using System;
            using System.Linq;
            using PeerLoop;
            using Poly.Runtime;
            namespace RollbackProbe;
            public static class Probe {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var holder = Must(Holder.Create());
                    if (!holder.AddPeer().IsSuccess)
                        return "add peer failed";
                    var failed = holder.Touch(99);
                    if (failed.IsSuccess)
                        return "touch succeeded";
                    var peer = holder.Peers.Single();
                    if (peer.Kids.Count != 0)
                        return $"failed touch left Kids={peer.Kids.Count}";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["PeerLoop/Holder.cs"]).Contains("CaptureActionState");

        var simulator = new WorkspaceSimulator(compiled);
        var holderStep = simulator.Create("peerloop", "Holder");
        await Assert.That(holderStep.Succeeded).IsTrue().Because(holderStep.Message ?? "");
        var addPeer = simulator.Invoke("peerloop", holderStep.InstanceId!, "AddPeer", new Dictionary<string, object?>());
        await Assert.That(addPeer.Succeeded).IsTrue().Because(addPeer.Message ?? "");
        var touch = simulator.Invoke("peerloop", holderStep.InstanceId!, "Touch",
            new Dictionary<string, object?> { ["cap"] = 99L });
        await Assert.That(touch.Succeeded).IsFalse();
        await Assert.That(simulator.Instances("peerloop").Count(instance => instance.EntityName == "Child")).IsEqualTo(0);
    }
}
