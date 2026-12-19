using Poly.AbstractSyntax;
using Poly.Interpretation;
using Poly.AbstractSyntax.Nodes;

using static Poly.DomainModeling.Runtime.Support.SupportSyntax;

namespace Poly.DomainModeling.Runtime.Support;

/// <summary>
/// Builds the <c>Poly.Runtime.ActionScope</c> family as Syntax trees: the scope, its token,
/// the snapshot interface, the ambient frame and the created-instance carrier. The journal
/// parameter and the simulation dictionary bag branch are removed (slice 16c).
/// </summary>
internal static class ActionScopeSupport {
    internal static IEnumerable<TypeDefinitionNode> Build() {
        yield return ActionScope();
        yield return ActionScopeToken();
        yield return IActionScoped();
        yield return CreatedInstance();
        yield return Frame();
    }

    private static Node AmbientValue => Prop(Prop(N("ActionScope"), "Ambient"), "Value");
    private static Node Gate => Prop(N("ActionScope"), "Gate");

    private static TypeDefinitionNode ActionScope() {
        var ambientType = Clr("System.Threading.AsyncLocal", Optional(N("Frame")));
        var gate = Field("Gate", ObjType, new New(ObjType), isStatic: true, isReadOnly: true, access: AccessModifier.Private);
        var ambient = Field("Ambient", ambientType, new New(ambientType), isStatic: true, isReadOnly: true, access: AccessModifier.Private);

        var begin = Method("Begin", N("ActionScopeToken"),
            body: Locked(Gate, BeginBody()),
            isStatic: true);
        var touch = Method("Touch", VoidType,
            [Param("instance", ObjType)],
            Locked(Gate, TouchBody()),
            isStatic: true);
        var create = Method("Create", VoidType,
            [Param("instance", ObjType), Param("entity", StrType)],
            Locked(Gate, CreateBody()),
            isStatic: true);
        var createdInstances = GetterProperty("CreatedInstances", IReadOnlyListOf(N("CreatedInstance")),
            Call(N("ActionScope"), "CreatedInstancesCore"),
            isStatic: true);
        var hasOpenScope = GetterProperty("HasOpenScope", BoolType,
            Call(N("ActionScope"), "HasOpenScopeCore"),
            isStatic: true);
        var commit = Method("Commit", VoidType,
            [Param("token", N("ActionScopeToken"))],
            Locked(Gate, CommitBody()),
            isStatic: true);
        var rollback = Method("Rollback", VoidType,
            [Param("token", N("ActionScopeToken"))],
            Locked(Gate, RollbackBody()),
            isStatic: true);
        var resolve = Method("Resolve", N("Frame"),
            [Param("token", N("ActionScopeToken"))],
            ResolveBody(),
            isStatic: true, access: AccessModifier.Private);
        var close = Method("Close", VoidType,
            [Param("frame", N("Frame"))],
            CloseBody(),
            isStatic: true, access: AccessModifier.Private);
        var snapshotScoped = SnapshotScopedMethod();
        var snapshotBag = SnapshotBagMethod();
        var restoreBag = RestoreBagMethod();
        var restore = Method("Restore", VoidType,
            [Param("instance", ObjType), Param("snapshot", ObjType)],
            RestoreBody(),
            isStatic: true, access: AccessModifier.Private);
        var createdCore = Method("CreatedInstancesCore", IReadOnlyListOf(N("CreatedInstance")),
            body: Locked(Gate, CreatedInstancesBody()),
            isStatic: true, access: AccessModifier.Private);
        var hasOpenCore = Method("HasOpenScopeCore", BoolType,
            body: Locked(Gate, HasOpenScopeBody()),
            isStatic: true, access: AccessModifier.Private);

        return new TypeDefinitionNode(
            "ActionScope",
            RuntimeNamespace,
            Properties: [createdInstances, hasOpenScope],
            Methods: [begin, touch, create, commit, rollback, resolve, close, restore, snapshotScoped, snapshotBag, restoreBag, createdCore, hasOpenCore],
            Fields: [gate, ambient]) { IsStatic = true };
    }

    private static Node BeginBody() {
        var ambient = new Variable("ambient");
        var frame = new Variable("frame");
        var scopeId = new Variable("scopeId");
        return new Block([
            SetLocal(ambient, Optional(N("Frame")), AmbientValue),
            If(
                OrElse(IsNull(ambient), Neq(Prop(ambient, "State"), TypeMember(N("Frame"), "StateOpen"))),
                new Block([
                    SetLocal(frame, N("Frame"), new New(N("Frame"))),
                    Set(AmbientValue, frame),
                    Ret(new New(N("ActionScopeToken"), frame, new Constant(0)))
                ], [frame])),
            SetLocal(scopeId, IntType, Prop(ambient, "NextScopeId")),
            Set(Prop(ambient, "NextScopeId"), new Add(scopeId, new Constant(1))),
            Call(Prop(ambient, "OpenScopes"), "Add", scopeId),
            Ret(new New(N("ActionScopeToken"), ambient, scopeId))
        ], [ambient, scopeId]);
    }

    private static Node DictionaryType => Clr("System.Collections.Generic.IDictionary", StrType, Optional(ObjType));

    private static Node DictionaryNewType => Clr("System.Collections.Generic.Dictionary", StrType, Optional(ObjType));

    private static Node ListOfObjType => Clr("System.Collections.Generic.List", ObjType);

    private static Node IListType => Clr("System.Collections.IList");

    private static Node TouchBody() {
        var instance = new Parameter("instance", ObjType);
        var frame = new Variable("frame");
        var snapshot = new Variable("snapshot");
        var scoped = new Variable("scoped");
        var bag = new Variable("bag");
        return new Block([
            RequireNotNull(instance, "instance"),
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            If(IsNull(frame), B(Ret())),
            If(Neq(Prop(frame, "State"), TypeMember(N("Frame"), "StateOpen")),
                ThrowNew(typeof(InvalidOperationException),
                    new Constant("The ambient action scope is closed; the flow is holding a leaked frame."))),
            If(Call(Prop(frame, "TouchedSet"), "Contains", instance), B(Ret())),
            If(TypeIsPattern(instance, N("IActionScoped"), "scoped"),
                new Block([
                    SetLocal(snapshot, ObjType, Call(N("ActionScope"), "SnapshotScoped", instance)),
                    Call(Prop(frame, "TouchedSet"), "Add", instance),
                    Call(Prop(frame, "Touched"), "Add", instance),
                    Call(Prop(frame, "Snapshots"), "Add", snapshot)
                ], [snapshot]),
                B(If(TypeIsPattern(instance, DictionaryType, "bag"),
                    new Block([
                        SetLocal(snapshot, ObjType, Call(N("ActionScope"), "SnapshotBag", bag)),
                        Call(Prop(frame, "TouchedSet"), "Add", instance),
                        Call(Prop(frame, "Touched"), "Add", instance),
                        Call(Prop(frame, "Snapshots"), "Add", snapshot)
                    ], [snapshot]),
                    ThrowNew(typeof(ArgumentException),
                        new Add(
                            new Add(
                                new Add(new Constant("ActionScope.Touch cannot snapshot "), Prop(Call(instance, "GetType"), "FullName")),
                                new Constant(": an entity must implement Poly.Runtime.IActionScoped, and a simulator bag must be an IDictionary<string, object?>.")),
                            new Constant(string.Empty)),
                        new Constant("instance")))))
        ], [frame]);
    }

    private static Node CreateBody() {
        var instance = new Parameter("instance", ObjType);
        var entity = new Parameter("entity", StrType);
        var frame = new Variable("frame");
        return new Block([
            RequireNotNull(instance, "instance"),
            RequireNotNull(entity, "entity"),
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            If(IsNull(frame), B(Ret())),
            If(Neq(Prop(frame, "State"), TypeMember(N("Frame"), "StateOpen")),
                ThrowNew(typeof(InvalidOperationException),
                    new Constant("The ambient action scope is closed; the flow is holding a leaked frame."))),
            Call(Prop(frame, "Created"), "Add", new New(N("CreatedInstance"), instance, entity))
        ], [frame]);
    }

    private static Node CreatedInstancesBody() {
        var frame = new Variable("frame");
        return new Block([
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            If(
                OrElse(IsNull(frame), Neq(Prop(frame, "State"), TypeMember(N("Frame"), "StateOpen"))),
                Ret(new New(SyntaxListOf(N("CreatedInstance"))))),
            Ret(new New(SyntaxListOf(N("CreatedInstance")), Prop(frame, "Created")))
        ], [frame]);
    }

    private static Node HasOpenScopeBody() {
        var frame = new Variable("frame");
        return new Block([
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            Ret(AndAlso(IsNotNull(frame), Eq(Prop(frame, "State"), TypeMember(N("Frame"), "StateOpen"))))
        ], [frame]);
    }

    private static Node CommitBody() {
        var token = new Parameter("token", N("ActionScopeToken"));
        var frame = new Variable("frame");
        return new Block([
            SetLocal(frame, N("Frame"), Call(N("ActionScope"), "Resolve", token)),
            If(Eq(Prop(frame, "State"), TypeMember(N("Frame"), "StateCommitted")),
                ThrowNew(typeof(InvalidOperationException), new Constant("The action scope is already committed."))),
            If(Eq(Prop(frame, "State"), TypeMember(N("Frame"), "StateRolledBack")),
                ThrowNew(typeof(InvalidOperationException), new Constant("The action scope was rolled back; it cannot be committed."))),
            If(Neq(Prop(token, "ScopeId"), new Constant(0)), B(
                If(NotExpr(Call(Prop(frame, "OpenScopes"), "Remove", Prop(token, "ScopeId"))),
                    ThrowNew(typeof(InvalidOperationException), new Constant("The nested action scope is already complete."))),
                Ret())),
            If(new GreaterThan(Prop(Prop(frame, "OpenScopes"), "Count"), new Constant(1)),
                ThrowNew(typeof(InvalidOperationException), new Constant("A nested action scope is still open; the root cannot commit."))),
            Set(Prop(frame, "State"), TypeMember(N("Frame"), "StateCommitted")),
            Call(N("ActionScope"), "Close", frame)
        ], [frame]);
    }

    private static Node RollbackBody() {
        var token = new Parameter("token", N("ActionScopeToken"));
        var frame = new Variable("frame");
        var errors = new Variable("errors");
        var i = new Variable("i");
        var exception = new Variable("exception");
        return new Block([
            SetLocal(frame, N("Frame"), Call(N("ActionScope"), "Resolve", token)),
            If(Eq(Prop(frame, "State"), TypeMember(N("Frame"), "StateRolledBack")), Ret()),
            If(Eq(Prop(frame, "State"), TypeMember(N("Frame"), "StateCommitted")),
                ThrowNew(typeof(InvalidOperationException), new Constant("The action scope was committed; it cannot be rolled back."))),
            Set(errors, new New(ListOf(ExcType))),
            Set(i, Cast(new Subtract(Prop(Prop(frame, "Touched"), "Count"), new Constant(1)), IntType)),
            new WhileLoop(
                new GreaterThanOrEqual(i, new Constant(0)),
                B(
                    new TryCatchFinally(
                        B(Call(N("ActionScope"), "Restore",
                            new IndexAccess(Prop(frame, "Touched"), i),
                            new IndexAccess(Prop(frame, "Snapshots"), i))),
                        [new CatchClause(ExcType, "exception", B(Call(errors, "Add", exception)))]),
                    Set(i, new Subtract(i, new Constant(1))))),
            Set(Prop(frame, "State"), TypeMember(N("Frame"), "StateRolledBack")),
            Call(Prop(frame, "Touched"), "Clear"),
            Call(Prop(frame, "Snapshots"), "Clear"),
            Call(Prop(frame, "TouchedSet"), "Clear"),
            Call(Prop(frame, "Created"), "Clear"),
            Call(N("ActionScope"), "Close", frame),
            If(new GreaterThan(Prop(errors, "Count"), new Constant(0)),
                ThrowNew(typeof(AggregateException),
                    new Constant("ActionScope.Rollback could not restore every touched object."), errors))
        ], [frame, errors, i]);
    }

    private static Node ResolveBody() {
        var token = new Parameter("token", N("ActionScopeToken"));
        return B(
            If(OrElse(IsNull(token), IsNull(Prop(token, "Frame"))),
                ThrowNew(typeof(ArgumentException),
                    new Constant("The token did not come from ActionScope.Begin."), new Constant("token"))),
            Ret(new NullForgiving(Prop(token, "Frame"))));
    }

    private static Node CloseBody() {
        var frame = new Parameter("frame", N("Frame"));
        return B(
            Call(Prop(frame, "OpenScopes"), "Clear"),
            If(StaticCall(typeof(object), "ReferenceEquals", AmbientValue, frame),
                Set(AmbientValue, Null)));
    }

    private static Node RestoreBody() {
        var instance = new Parameter("instance", ObjType);
        var snapshot = new Parameter("snapshot", ObjType);
        var scoped = new Variable("scoped");
        var bag = new Variable("bag");
        var bag2 = new Variable("bag2");
        var saved = new Variable("saved");
        var keys = new Variable("keys");
        var remove = new Variable("remove");
        var key = new Variable("key");
        return B(
            If(TypeIsPattern(instance, N("IActionScoped"), "scoped"),
                B(
                    If(TypeIsPattern(instance, DictionaryType, "bag2"),
                        new Block([
                            SetLocal(saved, ListOfObjType, Cast(snapshot, ListOfObjType)),
                            Call(scoped, "__Restore", new NullForgiving(new IndexAccess(saved, new Constant(0)))),
                            SetLocal(keys, ListOfObjType,
                                Cast(new NullForgiving(new IndexAccess(saved, new Constant(1))), ListOfObjType)),
                            SetLocal(remove, ListOfObjType, new New(ListOfObjType)),
                            new ForEachLoop(key, Prop(bag2, "Keys"), B(
                                If(NotExpr(Call(keys, "Contains", key)), B(Call(remove, "Add", key))))),
                            new ForEachLoop(key, remove, B(Call(bag2, "Remove", Cast(key, StrType)))),
                            Ret()
                        ], [saved, keys, remove])),
                    Call(scoped, "__Restore", snapshot),
                    Ret())),
            If(TypeIsPattern(instance, DictionaryType, "bag"),
                B(Call(N("ActionScope"), "RestoreBag", bag, snapshot), Ret())),
            ThrowNew(typeof(InvalidOperationException),
                new Add(new Constant("ActionScope cannot restore "), Prop(Call(instance, "GetType"), "FullName"))));
    }

    private static MethodDefinitionNode SnapshotScopedMethod() {
        var instance = Param("instance", ObjType);
        var scoped = new Variable("scoped");
        var bag = new Variable("bag");
        var state = new Variable("state");
        var wrapped = new Variable("wrapped");
        var keys = new Variable("keys");
        var key = new Variable("key");
        return Method("SnapshotScoped", ObjType, [instance], new Block([
            If(TypeIsPattern(instance, N("IActionScoped"), "scoped"),
                B(
                    SetLocal(state, ObjType, Call(scoped, "__Snapshot")),
                    If(TypeIsPattern(instance, DictionaryType, "bag"),
                        B(
                            SetLocal(keys, ListOfObjType, new New(ListOfObjType)),
                            new ForEachLoop(key, Prop(bag, "Keys"), B(Call(keys, "Add", key))),
                            SetLocal(wrapped, ListOfObjType, new New(ListOfObjType)),
                            Call(wrapped, "Add", state),
                            Call(wrapped, "Add", keys),
                            Ret(wrapped))),
                    Ret(state))),
            ThrowNew(typeof(ArgumentException),
                new Add(new Constant("ActionScope.SnapshotScoped requires an IActionScoped instance: "),
                    Prop(Call(instance, "GetType"), "FullName")),
                new Constant("instance"))
        ], [state, wrapped, keys]), isStatic: true, access: AccessModifier.Private);
    }

    private static MethodDefinitionNode SnapshotBagMethod() {
        var bag = Param("bag", DictionaryType);
        var saved = new Variable("saved");
        var entries = new Variable("entries");
        var entry = new Variable("entry");
        var list = new Variable("list");
        var lists = new Variable("lists");
        var items = new Variable("items");
        var item = new Variable("item");
        return Method("SnapshotBag", ObjType, [bag], new Block([
            SetLocal(saved, ListOfObjType, new New(ListOfObjType)),
            SetLocal(entries, DictionaryType, new New(DictionaryNewType, bag)),
            Call(saved, "Add", entries),
            SetLocal(lists, ListOfObjType, new New(ListOfObjType)),
            Call(saved, "Add", lists),
            new ForEachLoop(entry, entries, B(
                If(TypeIsPattern(Prop(entry, "Value"), IListType, "list"),
                    B(If(AndAlso(NotExpr(Prop(list, "IsFixedSize")), NotExpr(Prop(list, "IsReadOnly"))),
                        B(
                            Call(lists, "Add", list),
                            SetLocal(items, ListOfObjType, new New(ListOfObjType)),
                            new ForEachLoop(item, list, B(Call(items, "Add", new NullForgiving(item)))),
                            Call(lists, "Add", items))))))),
            Ret(saved)
        ], [saved, entries, lists, items]), isStatic: true, access: AccessModifier.Private);
    }

    private static MethodDefinitionNode RestoreBagMethod() {
        var bag = Param("bag", DictionaryType);
        var snapshot = Param("snapshot", ObjType);
        var saved = new Variable("saved");
        var entries = new Variable("entries");
        var entry = new Variable("entry");
        var lists = new Variable("lists");
        var i = new Variable("i");
        var list = new Variable("list");
        var items = new Variable("items");
        var item = new Variable("item");
        return Method("RestoreBag", VoidType, [bag, snapshot], new Block([
            SetLocal(saved, ListOfObjType, Cast(snapshot, ListOfObjType)),
            SetLocal(entries, DictionaryType, Cast(new IndexAccess(saved, new Constant(0)), DictionaryType)),
            Call(bag, "Clear"),
            new ForEachLoop(entry, entries, B(Call(bag, "Add", Prop(entry, "Key"), Prop(entry, "Value")))),
            SetLocal(lists, ListOfObjType, Cast(new IndexAccess(saved, new Constant(1)), ListOfObjType)),
            SetLocal(i, IntType, new Constant(0)),
            new WhileLoop(
                new LessThan(i, Prop(lists, "Count")),
                B(
                    SetLocal(list, IListType, Cast(new IndexAccess(lists, i), IListType)),
                    SetLocal(items, ListOfObjType, Cast(new IndexAccess(lists, new Add(i, new Constant(1))), ListOfObjType)),
                    Call(list, "Clear"),
                    new ForEachLoop(item, items, B(Call(list, "Add", new NullForgiving(item)))),
                    Set(i, new Add(i, new Constant(2)))))
        ], [saved, entries, lists, i, list, items]), isStatic: true, access: AccessModifier.Private);
    }

    private static TypeDefinitionNode ActionScopeToken() {
        var frameCtorParam = Param("frame", N("Frame"));
        var scopeIdCtorParam = Param("scopeId", IntType);
        return new TypeDefinitionNode(
            "ActionScopeToken",
            RuntimeNamespace,
            Constructors: [Ctor([frameCtorParam, scopeIdCtorParam], B(
                Set(Prop(new ThisReference(), "Frame"), frameCtorParam),
                Set(Prop(new ThisReference(), "ScopeId"), scopeIdCtorParam)), AccessModifier.Internal)],
            Properties: [
                GetterProperty("IsRoot", BoolType,
                    AndAlso(IsNotNull(Prop(new ThisReference(), "Frame")),
                        Eq(Prop(new ThisReference(), "ScopeId"), new Constant(0)))),
                AutoProperty("Frame", Optional(N("Frame")), access: AccessModifier.Internal),
                AutoProperty("ScopeId", IntType, access: AccessModifier.Internal),
            ]) { IsSealed = true };
    }

    private static TypeDefinitionNode IActionScoped() {
        var hidden = new AttributeNode("System.ComponentModel.EditorBrowsable", [
            new Member(new NamedTypeReference("EditorBrowsableState", "System.ComponentModel"), "Never"),
        ]);
        return new TypeDefinitionNode(
            "IActionScoped",
            RuntimeNamespace,
            Form: TypeDeclarationForm.Interface,
            Methods: [
                Method("__Snapshot", ObjType) with { Attributes = [hidden] },
                Method("__Restore", VoidType, [Param("state", ObjType)]) with { Attributes = [hidden] },
            ]);
    }

    private static TypeDefinitionNode CreatedInstance() => new(
        "CreatedInstance",
        RuntimeNamespace,
        PrimaryConstructorParameters: [Param("Instance", ObjType), Param("Entity", StrType)],
        Form: TypeDeclarationForm.Record,
        Semantics: TypeDefinitionSemantics.ImmutableValue,
        AccessModifier: AccessModifier.Public) { IsSealed = true };

    private static TypeDefinitionNode Frame() {
        var openScopes = Clr("System.Collections.Generic.HashSet", IntType);
        var objectSet = Clr("System.Collections.Generic.HashSet", ObjType);
        var objects = ListOf(ObjType);
        var created = ListOf(N("CreatedInstance"));
        var ctorBody = B(
            Set(Prop(new ThisReference(), "OpenScopes"), new New(openScopes)),
            Call(Prop(new ThisReference(), "OpenScopes"), "Add", new Constant(0)),
            Set(Prop(new ThisReference(), "TouchedSet"),
                new New(objectSet,
                    Prop(new NamedTypeReference("System.Collections.Generic.ReferenceEqualityComparer"), "Instance"))),
            Set(Prop(new ThisReference(), "Touched"), new New(objects)),
            Set(Prop(new ThisReference(), "Snapshots"), new New(objects)),
            Set(Prop(new ThisReference(), "Created"), new New(created)),
            Set(Prop(new ThisReference(), "NextScopeId"), new Constant(1)),
            Set(Prop(new ThisReference(), "State"), new Constant(0)));
        return new TypeDefinitionNode(
            "Frame",
            RuntimeNamespace,
            Constructors: [Ctor(null, ctorBody, AccessModifier.Internal)],
            Properties: [
                AutoProperty("State", IntType, hasSetter: true, access: AccessModifier.Internal),
                AutoProperty("NextScopeId", IntType, hasSetter: true, access: AccessModifier.Internal),
                AutoProperty("OpenScopes", openScopes, access: AccessModifier.Internal),
                AutoProperty("TouchedSet", objectSet, access: AccessModifier.Internal),
                AutoProperty("Touched", objects, access: AccessModifier.Internal),
                AutoProperty("Snapshots", objects, access: AccessModifier.Internal),
                AutoProperty("Created", created, access: AccessModifier.Internal),
            ],
            Fields: [
                Field("StateOpen", IntType, new Constant(0), isStatic: true, isReadOnly: true, access: AccessModifier.Internal),
                Field("StateCommitted", IntType, new Constant(1), isStatic: true, isReadOnly: true, access: AccessModifier.Internal),
                Field("StateRolledBack", IntType, new Constant(2), isStatic: true, isReadOnly: true, access: AccessModifier.Internal),
            ],
            AccessModifier: AccessModifier.Internal) { IsSealed = true };
    }
}
