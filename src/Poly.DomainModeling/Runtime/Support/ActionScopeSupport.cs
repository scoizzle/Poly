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
    /// <summary>A cast that carries the VM's operand type only; the printed expression's own C# type is
    /// already the target, so the writer omits it rather than emit a redundant cast (IDE0004).</summary>
    private static Node TypeOnlyCast(Node operand, Node targetType) =>
        new TypeCast(operand, targetType) { IsTypeAnnotation = true };

    internal static IEnumerable<TypeDefinitionNode> Build() {
        yield return ActionScope();
        yield return ActionScopeToken();
        yield return IActionScoped();
        yield return CreatedInstance();
        yield return PendingReservation();
        yield return RequiredCollection();
        yield return FrameState();
        yield return Frame();
    }

    private static Node AmbientValue => Prop(Prop(N("ActionScope"), "Ambient"), "Value");

    private static TypeDefinitionNode ActionScope() {
        var ambientType = Clr("System.Threading.AsyncLocal", Optional(N("Frame")));
        var pendingType = Clr("System.Runtime.CompilerServices.ConditionalWeakTable", ObjType, ObjType);
        var requiredType = Clr("System.Runtime.CompilerServices.ConditionalWeakTable", ObjType, ListOf(N("RequiredCollection")));
        var ambient = Field("Ambient", ambientType, new New(ambientType), isStatic: true, isReadOnly: true, access: AccessModifier.Private);
        var touchMarker = Field("TouchMarker", ObjType, new New(ObjType), isStatic: true, isReadOnly: true, access: AccessModifier.Private);
        var consumedMarker = Field("ConsumedMarker", ObjType, new New(ObjType), isStatic: true, isReadOnly: true, access: AccessModifier.Private);
        var pendingTouched = Field("PendingTouched", pendingType, new New(pendingType), isStatic: true, isReadOnly: true, access: AccessModifier.Private);
        var pendingVersion = Field("PendingVersion", pendingType, new New(pendingType), isStatic: true, isReadOnly: true, access: AccessModifier.Private);
        var pendingRequired = Field("PendingRequired", requiredType, new New(requiredType), isStatic: true, isReadOnly: true, access: AccessModifier.Private);
        var pendingRequiredGate = Field("PendingRequiredGate", pendingType, new New(pendingType), isStatic: true, isReadOnly: true, access: AccessModifier.Private);
        var noRequired = Field("NoRequired", IReadOnlyListOf(N("RequiredCollection")),
            new New(ListOf(N("RequiredCollection"))), isStatic: true, isReadOnly: true, access: AccessModifier.Private);

        var begin = Method("Begin", N("ActionScopeToken"),
            body: BeginBody(),
            isStatic: true);
        var touch = Method("Touch", VoidType,
            [Param("instance", ObjType)],
            TouchBody(),
            isStatic: true);
        var requireCollection = Method("RequireCollection", VoidType,
            [Param("instance", ObjType), Param("navigation", StrType), Param("count", IntType)],
            RequireCollectionBody(),
            isStatic: true);
        var requireVersion = Method("RequireVersion", VoidType,
            [Param("instance", ObjType)],
            RequireVersionBody(),
            isStatic: true);
        var peekTouched = Method("PeekTouched", BoolType,
            [Param("instance", ObjType)],
            PeekTouchedBody(),
            isStatic: true);
        var peekVersion = Method("PeekVersion", BoolType,
            [Param("instance", ObjType)],
            PeekVersionBody(),
            isStatic: true);
        var requiredCollections = Method("RequiredCollections", IReadOnlyListOf(N("RequiredCollection")),
            [Param("instance", ObjType)],
            RequiredCollectionsBody(),
            isStatic: true);
        var consumeTouched = Method("ConsumeTouched", BoolType,
            [Param("instance", ObjType)],
            ConsumeTouchedBody(),
            isStatic: true);
        var portExists = Method("Exists", BoolType,
            [Param("port", N("IStoragePort")), Param("entity", StrType), Param("property", StrType), Param("value", StrType)],
            PortExistsBody(),
            isStatic: true);
        var portRecord = Method("Record", VoidType,
            [Param("port", N("IStoragePort")), Param("entity", StrType), Param("property", StrType), Param("value", StrType)],
            PortRecordBody(),
            isStatic: true);
        var portRelease = Method("Release", VoidType,
            [Param("port", N("IStoragePort")), Param("entity", StrType), Param("property", StrType), Param("value", StrType)],
            PortReleaseBody(),
            isStatic: true);
        var create = Method("Create", VoidType,
            [Param("instance", ObjType), Param("entity", StrType)],
            CreateBody(),
            isStatic: true);
        var createdInstances = GetterProperty("CreatedInstances", IReadOnlyListOf(N("CreatedInstance")),
            Call(N("ActionScope"), "CreatedInstancesCore"),
            isStatic: true);
        var hasOpenScope = GetterProperty("HasOpenScope", BoolType,
            Call(N("ActionScope"), "HasOpenScopeCore"),
            isStatic: true);
        var commit = Method("Commit", VoidType,
            [Param("token", N("ActionScopeToken"))],
            CommitBody(),
            isStatic: true);
        var rollback = Method("Rollback", VoidType,
            [Param("token", N("ActionScopeToken"))],
            RollbackBody(),
            isStatic: true);
        var resolve = Method("Resolve", N("Frame"),
            [Param("token", N("ActionScopeToken"))],
            ResolveBody(),
            isStatic: true, access: AccessModifier.Private);
        var close = Method("Close", VoidType,
            [Param("frame", N("Frame"))],
            CloseBody(),
            isStatic: true, access: AccessModifier.Private);
        var merge = Method("MergeInto", VoidType,
            [Param("child", N("Frame")), Param("parent", N("Frame"))],
            MergeIntoBody(),
            isStatic: true, access: AccessModifier.Private);
        var restore = Method("Restore", VoidType,
            [Param("instance", ObjType), Param("snapshot", ObjType)],
            RestoreBody(),
            isStatic: true, access: AccessModifier.Private);
        var createdCore = Method("CreatedInstancesCore", IReadOnlyListOf(N("CreatedInstance")),
            body: CreatedInstancesBody(),
            isStatic: true, access: AccessModifier.Private);
        var hasOpenCore = Method("HasOpenScopeCore", BoolType,
            body: HasOpenScopeBody(),
            isStatic: true, access: AccessModifier.Private);
        var markRequired = Method("MarkRequired", VoidType,
            [Param("frame", N("Frame"))],
            MarkRequiredBody(),
            isStatic: true, access: AccessModifier.Private);

        return new TypeDefinitionNode(
            "ActionScope",
            RuntimeNamespace,
            Properties: [createdInstances, hasOpenScope],
            Methods: [begin, touch, requireCollection, peekTouched, requiredCollections, consumeTouched,
                create, commit, rollback, resolve, close, merge, restore, createdCore, hasOpenCore, markRequired,
                requireVersion, peekVersion, portExists, portRecord, portRelease],
            Fields: [touchMarker, ambient, consumedMarker, pendingTouched, pendingVersion, pendingRequired, pendingRequiredGate, noRequired]) { IsStatic = true };
    }

    private static Node MarkRequiredBody() {
        var frame = new Parameter("frame", N("Frame"));
        var index = new Variable("requiredIndex");
        var pendingRequired = TypeMember(N("ActionScope"), "PendingRequired");
        Node RequiredAdd() => Call(
            Call(pendingRequired, "GetOrCreateValue", new IndexAccess(Prop(frame, "RequiredInstances"), index)),
            "Add",
            new IndexAccess(Prop(frame, "RequiredCollections"), index));
        return new Block([
            Set(index, new Constant(0)),
            Locked(Prop(frame, "Sync"), B(
                new WhileLoop(
                    new LessThan(index, Prop(Prop(frame, "RequiredInstances"), "Count")),
                    B(
                        Locked(Call(TypeMember(N("ActionScope"), "PendingRequiredGate"),
                            "GetOrCreateValue", new IndexAccess(Prop(frame, "RequiredInstances"), index)),
                            B(RequiredAdd())),
                        Set(index, new Add(index, new Constant(1)))))))
        ], [index]);
    }

    private static Node RequireCollectionBody() {
        var instance = new Parameter("instance", ObjType);
        var navigation = new Parameter("navigation", StrType);
        var count = new Parameter("count", IntType);
        var frame = new Variable("frame") { DeclaredType = Optional(N("Frame")) };
        return new Block([
            RequireNotNull(instance, "instance"),
            RequireNotNull(navigation, "navigation"),
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            If(IsNull(frame), B(Ret())),
            If(Neq(Prop(frame, "State"), TypeMember(N("FrameState"), "Open")),
                ThrowNew(typeof(InvalidOperationException),
                    new Constant("The ambient action scope is closed; the flow is holding a leaked frame."))),
            Locked(new NullForgiving(Prop(frame, "Sync")), B(
                Call(Prop(frame, "VersionSet"), "Add", instance),
                Call(Prop(frame, "RequiredInstances"), "Add", instance),
                Call(Prop(frame, "RequiredCollections"), "Add",
                    new New(N("RequiredCollection"), navigation, count))))
        ], [frame]);
    }

    private static Node RequireVersionBody() {
        var instance = new Parameter("instance", ObjType);
        var frame = new Variable("frame") { DeclaredType = Optional(N("Frame")) };
        return new Block([
            RequireNotNull(instance, "instance"),
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            If(IsNull(frame), B(Ret())),
            If(Neq(Prop(frame, "State"), TypeMember(N("FrameState"), "Open")),
                ThrowNew(typeof(InvalidOperationException),
                    new Constant("The ambient action scope is closed; the flow is holding a leaked frame."))),
            Locked(new NullForgiving(Prop(frame, "Sync")), B(
                Call(Prop(frame, "VersionSet"), "Add", instance)))
        ], [frame]);
    }

    private static Node PeekTouchedBody() {
        var instance = new Parameter("instance", ObjType);
        var markerOut = new Variable("marker") { IsOut = true, OutVar = true };
        var marker = new Variable("marker");
        var pending = TypeMember(N("ActionScope"), "PendingTouched");
        return new Block([
            If(IsNull(instance), B(Ret(False))),
            If(NotExpr(Call(pending, "TryGetValue", instance, markerOut)), B(Ret(False))),
            Ret(Eq(marker, TypeMember(N("ActionScope"), "TouchMarker")))
        ], [markerOut]);
    }

    private static Node PeekVersionBody() {
        var instance = new Parameter("instance", ObjType);
        var markerOut = new Variable("marker") { IsOut = true, OutVar = true };
        var marker = new Variable("marker");
        var pending = TypeMember(N("ActionScope"), "PendingVersion");
        return new Block([
            If(IsNull(instance), B(Ret(False))),
            If(NotExpr(Call(pending, "TryGetValue", instance, markerOut)), B(Ret(False))),
            Ret(Eq(marker, TypeMember(N("ActionScope"), "TouchMarker")))
        ], [markerOut]);
    }

    private static Node RequiredCollectionsBody() {
        var instance = new Parameter("instance", ObjType);
        var listOut = new Variable("list") { IsOut = true, OutVar = true };
        var list = new Variable("list");
        var pending = TypeMember(N("ActionScope"), "PendingRequired");
        return new Block([
            If(IsNull(instance), B(Ret(TypeMember(N("ActionScope"), "NoRequired")))),
            If(Call(pending, "TryGetValue", instance, listOut),
                B(Ret(list))),
            Ret(TypeMember(N("ActionScope"), "NoRequired"))
        ], [listOut]);
    }

    // Consumed entries are marked rather than removed: ConditionalWeakTable.Remove has two overloads, and every
    // new support-scaffold CLR call site is pinned to a single-overload member in the overload sweep. The
    // tables are only written when an entry exists, so a save with no action scope does no weak-table writes.
    private static Node ConsumeTouchedBody() {
        var instance = new Parameter("instance", ObjType);
        var markerOut = new Variable("marker") { IsOut = true, OutVar = true };
        var marker = new Variable("marker");
        var versionOut = new Variable("versionMarker") { IsOut = true, OutVar = true };
        var versionMarker = new Variable("versionMarker");
        var requiredOut = new Variable("requiredList") { IsOut = true, OutVar = true };
        var requiredList = new Variable("requiredList");
        var touched = new Variable("touched");
        var pending = TypeMember(N("ActionScope"), "PendingTouched");
        var pendingVersion = TypeMember(N("ActionScope"), "PendingVersion");
        var pendingRequired = TypeMember(N("ActionScope"), "PendingRequired");
        return new Block([
            If(IsNull(instance), B(Ret(False))),
            Set(touched, False),
            If(Call(pending, "TryGetValue", instance, markerOut),
                If(Eq(marker, TypeMember(N("ActionScope"), "TouchMarker")),
                    B(
                        Set(touched, True),
                        Call(pending, "AddOrUpdate", instance, TypeMember(N("ActionScope"), "ConsumedMarker"))))),
            If(Call(pendingVersion, "TryGetValue", instance, versionOut),
                If(Eq(versionMarker, TypeMember(N("ActionScope"), "TouchMarker")),
                    Call(pendingVersion, "AddOrUpdate", instance, TypeMember(N("ActionScope"), "ConsumedMarker")))),
            If(Call(pendingRequired, "TryGetValue", instance, requiredOut),
                Locked(Call(TypeMember(N("ActionScope"), "PendingRequiredGate"), "GetOrCreateValue", instance),
                    B(Call(requiredList, "Clear")))),
            Ret(touched)
        ], [markerOut, versionOut, requiredOut, touched]);
    }

    private static Node ReservationMatches(Node reservation, Node port, Node entity, Node property, Node value) {
        var typed = TypeOnlyCast(reservation, N("PendingReservation"));
        return AndAlso(
            StaticCall(typeof(object), "ReferenceEquals", Prop(typed, "Port"), port),
            AndAlso(
                Eq(Prop(typed, "Entity"), entity),
                AndAlso(Eq(Prop(typed, "Property"), property), Eq(Prop(typed, "Value"), value))));
    }

    private static Node PortExistsBody() {
        var port = new Parameter("port", N("IStoragePort"));
        var entity = new Parameter("entity", StrType);
        var property = new Parameter("property", StrType);
        var value = new Parameter("value", StrType);
        var frame = new Variable("frame") { DeclaredType = Optional(N("Frame")) };
        var scan = new Variable("scan") { DeclaredType = Optional(N("Frame")) };
        var reservation = new Variable("reservation");
        Node Reservations(Node scope) => Prop(scope, "Reservations");
        return new Block([
            RequireNotNull(port, "port"),
            RequireNotNull(entity, "entity"),
            RequireNotNull(property, "property"),
            RequireNotNull(value, "value"),
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            SetLocal(scan, Optional(N("Frame")), frame),
            If(AndAlso(IsNotNull(frame), Eq(Prop(frame, "State"), TypeMember(N("FrameState"), "Open"))),
                B(new WhileLoop(IsNotNull(scan),
                    B(
                        new ForEachLoop(reservation, Reservations(scan),
                            B(If(ReservationMatches(reservation, port, entity, property, value),
                                B(Ret(Prop(TypeOnlyCast(reservation, N("PendingReservation")), "Added")))))),
                        Set(scan, Prop(scan, "Parent")))))),
            Ret(Call(port, "Exists", entity, property, value))
        ], [frame, scan]);
    }

    private static Node PortRecordBody() {
        var port = new Parameter("port", N("IStoragePort"));
        var entity = new Parameter("entity", StrType);
        var property = new Parameter("property", StrType);
        var value = new Parameter("value", StrType);
        var frame = new Variable("frame") { DeclaredType = Optional(N("Frame")) };
        var scan = new Variable("scan") { DeclaredType = Optional(N("Frame")) };
        var index = new Variable("index") { DeclaredType = IntType };
        return new Block([
            RequireNotNull(port, "port"),
            RequireNotNull(entity, "entity"),
            RequireNotNull(property, "property"),
            RequireNotNull(value, "value"),
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            If(IsNull(frame),
                B(Call(port, "Record", entity, property, value), Ret())),
            If(Neq(Prop(frame, "State"), TypeMember(N("FrameState"), "Open")),
                ThrowNew(typeof(InvalidOperationException),
                    new Constant("The ambient action scope is closed; the flow is holding a leaked frame."))),
            SetLocal(scan, Optional(N("Frame")), frame),
            new WhileLoop(IsNotNull(scan),
                new Block([
                    Set(index, TypeOnlyCast(new Poly.AbstractSyntax.Nodes.Subtract(
                        Prop(Prop(scan, "Reservations"), "Count"), new Constant(1)), IntType)),
                    new WhileLoop(
                        new GreaterThanOrEqual(index, new Constant(0)),
                        B(
                            If(ReservationMatches(new IndexAccess(Prop(scan, "Reservations"), index),
                                    port, entity, property, value),
                                B(
                                    If(Prop(TypeOnlyCast(new IndexAccess(Prop(scan, "Reservations"), index),
                                            N("PendingReservation")), "Added"),
                                        B(Ret())),
                                    Call(Prop(frame, "Reservations"), "Add",
                                        new New(N("PendingReservation"), port, entity, property, value, True)),
                                    Ret())),
                            Set(index, new Poly.AbstractSyntax.Nodes.Subtract(index, new Constant(1))))),
                    Set(scan, Prop(scan, "Parent"))], [index])),
            Call(Prop(frame, "Reservations"), "Add",
                new New(N("PendingReservation"), port, entity, property, value, True))
        ], [frame, scan]);
    }

    private static Node PortReleaseBody() {
        var port = new Parameter("port", N("IStoragePort"));
        var entity = new Parameter("entity", StrType);
        var property = new Parameter("property", StrType);
        var value = new Parameter("value", StrType);
        var frame = new Variable("frame") { DeclaredType = Optional(N("Frame")) };
        var scan = new Variable("scan") { DeclaredType = Optional(N("Frame")) };
        var index = new Variable("index") { DeclaredType = IntType };
        return new Block([
            RequireNotNull(port, "port"),
            RequireNotNull(entity, "entity"),
            RequireNotNull(property, "property"),
            RequireNotNull(value, "value"),
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            If(IsNull(frame),
                B(Call(port, "Release", entity, property, value), Ret())),
            If(Neq(Prop(frame, "State"), TypeMember(N("FrameState"), "Open")),
                ThrowNew(typeof(InvalidOperationException),
                    new Constant("The ambient action scope is closed; the flow is holding a leaked frame."))),
            SetLocal(scan, Optional(N("Frame")), frame),
            new WhileLoop(IsNotNull(scan),
                new Block([
                    Set(index, TypeOnlyCast(new Poly.AbstractSyntax.Nodes.Subtract(
                        Prop(Prop(scan, "Reservations"), "Count"), new Constant(1)), IntType)),
                    new WhileLoop(
                        new GreaterThanOrEqual(index, new Constant(0)),
                        B(
                            If(ReservationMatches(new IndexAccess(Prop(scan, "Reservations"), index),
                                    port, entity, property, value),
                                B(
                                    If(Prop(TypeOnlyCast(new IndexAccess(Prop(scan, "Reservations"), index),
                                            N("PendingReservation")), "Added"),
                                        B(Call(Prop(frame, "Reservations"), "Add",
                                            new New(N("PendingReservation"), port, entity, property, value, False)))),
                                    Ret())),
                            Set(index, new Poly.AbstractSyntax.Nodes.Subtract(index, new Constant(1))))),
                    Set(scan, Prop(scan, "Parent"))], [index])),
            If(Call(port, "Exists", entity, property, value),
                B(Call(Prop(frame, "Reservations"), "Add",
                    new New(N("PendingReservation"), port, entity, property, value, False))))
        ], [frame, scan]);
    }

    private static Node BeginBody() {
        var ambient = new Variable("ambient") { DeclaredType = Optional(N("Frame")) };
        var rootFrame = new Variable("frame") { DeclaredType = Optional(N("Frame")) };
        var nestedFrame = new Variable("frame") { DeclaredType = Optional(N("Frame")) };
        var scopeId = new Variable("scopeId") { DeclaredType = IntType };
        return new Block([
            SetLocal(ambient, Optional(N("Frame")), AmbientValue),
            If(AndAlso(IsNotNull(ambient), Eq(Prop(ambient, "State"), TypeMember(N("FrameState"), "RolledBack"))),
                ThrowNew(typeof(InvalidOperationException),
                    new Constant("The ambient action scope was rolled back; roll back its root token before beginning again."))),
            If(
                OrElse(IsNull(ambient), Neq(Prop(ambient, "State"), TypeMember(N("FrameState"), "Open"))),
                new Block([
                    SetLocal(rootFrame, Optional(N("Frame")), new New(N("Frame"), Null)),
                    Set(AmbientValue, rootFrame),
                    Ret(new New(N("ActionScopeToken"), rootFrame, new Constant(0)))
                ], [rootFrame])),
            Locked(new NullForgiving(Prop(ambient, "Sync")), new Block([
                SetLocal(scopeId, IntType, Prop(ambient, "NextScopeId")),
                Set(Prop(ambient, "NextScopeId"), new Add(scopeId, new Constant(1))),
                Call(Prop(ambient, "OpenScopes"), "Add", scopeId),
                SetLocal(nestedFrame, Optional(N("Frame")), new New(N("Frame"), ambient)),
                Set(AmbientValue, nestedFrame),
                Ret(new New(N("ActionScopeToken"), nestedFrame, scopeId))
            ], [scopeId, nestedFrame]))
        ], [ambient]);
    }

    private static Node TouchBody() {
        var instance = new Parameter("instance", ObjType);
        var frame = new Variable("frame") { DeclaredType = Optional(N("Frame")) };
        var snapshot = new Variable("snapshot") { DeclaredType = ObjType };
        var scoped = new Variable("scoped");
        return new Block([
            RequireNotNull(instance, "instance"),
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            If(IsNull(frame), B(Ret())),
            If(Neq(Prop(frame, "State"), TypeMember(N("FrameState"), "Open")),
                ThrowNew(typeof(InvalidOperationException),
                    new Constant("The ambient action scope is closed; the flow is holding a leaked frame."))),
            Locked(new NullForgiving(Prop(frame, "Sync")), B(
                If(Call(Prop(frame, "TouchedSet"), "Contains", instance), B(Ret())),
                If(TypeIsPattern(instance, N("IActionScoped"), "scoped"),
                    new Block([
                        SetLocal(snapshot, ObjType, Call(scoped, "__Snapshot")),
                        Call(Prop(frame, "TouchedSet"), "Add", instance),
                        Call(Prop(frame, "Touched"), "Add", instance),
                        Call(Prop(frame, "Snapshots"), "Add", snapshot)
                    ], [snapshot]),
                    B(ThrowNew(typeof(ArgumentException),
                        new Add(
                            new Add(new Constant("ActionScope.Touch cannot snapshot "), Prop(Call(instance, "GetType"), "FullName")),
                            new Constant(": an entity must implement Poly.Runtime.IActionScoped.")),
                        new Constant("instance"))))))
        ], [frame]);
    }

    private static Node CreateBody() {
        var instance = new Parameter("instance", ObjType);
        var entity = new Parameter("entity", StrType);
        var frame = new Variable("frame") { DeclaredType = Optional(N("Frame")) };
        return new Block([
            RequireNotNull(instance, "instance"),
            RequireNotNull(entity, "entity"),
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            If(IsNull(frame), B(Ret())),
            If(Neq(Prop(frame, "State"), TypeMember(N("FrameState"), "Open")),
                ThrowNew(typeof(InvalidOperationException),
                    new Constant("The ambient action scope is closed; the flow is holding a leaked frame."))),
            Locked(new NullForgiving(Prop(frame, "Sync")), B(
                Call(Prop(frame, "Created"), "Add", new New(N("CreatedInstance"), instance, entity))))
        ], [frame]);
    }

    private static Node CreatedInstancesBody() {
        var frame = new Variable("frame") { DeclaredType = Optional(N("Frame")) };
        return new Block([
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            If(
                OrElse(IsNull(frame), Neq(Prop(frame, "State"), TypeMember(N("FrameState"), "Open"))),
                Ret(new New(SyntaxListOf(N("CreatedInstance"))))),
            Locked(new NullForgiving(Prop(frame, "Sync")),
                Ret(Prop(frame, "Created")))
        ], [frame]);
    }

    private static Node HasOpenScopeBody() {
        var frame = new Variable("frame") { DeclaredType = Optional(N("Frame")) };
        return new Block([
            SetLocal(frame, Optional(N("Frame")), AmbientValue),
            Ret(AndAlso(IsNotNull(frame), Eq(Prop(frame, "State"), TypeMember(N("FrameState"), "Open"))))
        ], [frame]);
    }

    private static Node CommitBody() {
        var token = new Parameter("token", N("ActionScopeToken"));
        var frame = new Variable("frame") { DeclaredType = N("Frame") };
        var reservation = new Variable("reservation");
        var instance = new Variable("instance");
        return new Block([
            SetLocal(frame, N("Frame"), Call(N("ActionScope"), "Resolve", token)),
            Locked(Prop(frame, "Sync"), B(
                If(Eq(Prop(frame, "State"), TypeMember(N("FrameState"), "Committed")),
                    ThrowNew(typeof(InvalidOperationException), new Constant("The action scope is already committed."))),
                If(Eq(Prop(frame, "State"), TypeMember(N("FrameState"), "RolledBack")),
                    ThrowNew(typeof(InvalidOperationException), new Constant("The action scope was rolled back; it cannot be committed."))),
                If(IsNotNull(Prop(frame, "Parent")), B(
                    If(NotExpr(Call(Prop(new NullForgiving(Prop(frame, "Parent")), "OpenScopes"), "Remove", Prop(token, "ScopeId"))),
                        ThrowNew(typeof(InvalidOperationException), new Constant("The nested action scope is already complete."))),
                    Call(N("ActionScope"), "MergeInto", frame, new NullForgiving(Prop(frame, "Parent"))),
                    Set(Prop(frame, "State"), TypeMember(N("FrameState"), "Committed")),
                    Call(N("ActionScope"), "Close", frame),
                    Ret())),
                If(new GreaterThan(Prop(Prop(frame, "OpenScopes"), "Count"), new Constant(1)),
                    ThrowNew(typeof(InvalidOperationException), new Constant("A nested action scope is still open; the root cannot commit."))),
                new ForEachLoop(new Variable("touched"), Prop(frame, "Touched"), B(
                    Call(TypeMember(N("ActionScope"), "PendingTouched"), "AddOrUpdate",
                        new Variable("touched"), TypeMember(N("ActionScope"), "TouchMarker")))),
                new ForEachLoop(new Variable("instance"), Prop(frame, "VersionSet"), B(
                    Call(TypeMember(N("ActionScope"), "PendingVersion"), "AddOrUpdate",
                        instance, TypeMember(N("ActionScope"), "TouchMarker")))),
                new ForEachLoop(new Variable("reservation"), Prop(frame, "Reservations"), B(
                    If(Prop(TypeOnlyCast(reservation, N("PendingReservation")), "Added"),
                        B(Call(Prop(TypeOnlyCast(reservation, N("PendingReservation")), "Port"), "Record",
                            Prop(TypeOnlyCast(reservation, N("PendingReservation")), "Entity"),
                            Prop(TypeOnlyCast(reservation, N("PendingReservation")), "Property"),
                            Prop(TypeOnlyCast(reservation, N("PendingReservation")), "Value"))),
                        B(Call(Prop(TypeOnlyCast(reservation, N("PendingReservation")), "Port"), "Release",
                            Prop(TypeOnlyCast(reservation, N("PendingReservation")), "Entity"),
                            Prop(TypeOnlyCast(reservation, N("PendingReservation")), "Property"),
                            Prop(TypeOnlyCast(reservation, N("PendingReservation")), "Value")))))),
                Call(N("ActionScope"), "MarkRequired", frame),
                Set(Prop(frame, "State"), TypeMember(N("FrameState"), "Committed")),
                Call(N("ActionScope"), "Close", frame)))
        ], [frame]);
    }

    private static Node RollbackBody() {
        var token = new Parameter("token", N("ActionScopeToken"));
        var frame = new Variable("frame") { DeclaredType = N("Frame") };
        var errors = new Variable("errors");
        var i = new Variable("i") { DeclaredType = IntType };
        var exception = new Variable("exception");
        var body = new Block([
            Set(errors, new New(ListOf(ExcType))),
            Set(i, new Poly.AbstractSyntax.Nodes.Subtract(Prop(Prop(frame, "Touched"), "Count"), new Constant(1))),
            new WhileLoop(
                new GreaterThanOrEqual(i, new Constant(0)),
                B(
                    new TryCatchFinally(
                        B(Call(N("ActionScope"), "Restore",
                            new IndexAccess(Prop(frame, "Touched"), i),
                            new IndexAccess(Prop(frame, "Snapshots"), i))),
                        [new CatchClause(ExcType, "exception", B(Call(errors, "Add", exception)))]),
                    Set(i, new Poly.AbstractSyntax.Nodes.Subtract(i, new Constant(1))))),
            Set(Prop(frame, "State"), TypeMember(N("FrameState"), "RolledBack")),
            Call(Prop(frame, "Touched"), "Clear"),
            Call(Prop(frame, "Snapshots"), "Clear"),
            Call(Prop(frame, "TouchedSet"), "Clear"),
            Call(Prop(frame, "Created"), "Clear"),
            Call(Prop(frame, "RequiredInstances"), "Clear"),
            Call(Prop(frame, "RequiredCollections"), "Clear"),
            Call(Prop(frame, "Reservations"), "Clear"),
            Call(Prop(frame, "VersionSet"), "Clear"),
            If(IsNotNull(Prop(frame, "Parent")),
                Call(Prop(new NullForgiving(Prop(frame, "Parent")), "OpenScopes"), "Remove", Prop(token, "ScopeId"))),
            Call(N("ActionScope"), "Close", frame),
            If(new GreaterThan(Prop(errors, "Count"), new Constant(0)),
                ThrowNew(typeof(AggregateException),
                    new Constant("ActionScope.Rollback could not restore every touched object."), errors))
        ], [errors, i]);
        return new Block([
            SetLocal(frame, N("Frame"), Call(N("ActionScope"), "Resolve", token)),
            Locked(Prop(frame, "Sync"), B(
                If(Eq(Prop(frame, "State"), TypeMember(N("FrameState"), "RolledBack")),
                    B(Ret())),
                If(Eq(Prop(frame, "State"), TypeMember(N("FrameState"), "Committed")),
                    ThrowNew(typeof(InvalidOperationException), new Constant("The action scope was committed; it cannot be rolled back."))),
                body))
        ], [frame]);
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
                Set(AmbientValue, Prop(frame, "Parent"))));
    }

    private static Node MergeIntoBody() {
        var child = new Parameter("child", N("Frame"));
        var parent = new Parameter("parent", N("Frame"));
        var i = new Variable("i") { DeclaredType = IntType };
        var version = new Variable("version");
        var created = new Variable("created");
        var reservation = new Variable("reservation");
        Node Child(string name) => Prop(child, name);
        Node Parent(string name) => Prop(parent, name);
        return new Block([
            Set(i, new Constant(0)),
            new WhileLoop(
                new LessThan(i, Prop(Child("Touched"), "Count")),
                B(
                    If(Call(Parent("TouchedSet"), "Add", new IndexAccess(Child("Touched"), i)),
                        B(
                            Call(Parent("Touched"), "Add", new IndexAccess(Child("Touched"), i)),
                            Call(Parent("Snapshots"), "Add",
                                new IndexAccess(Child("Snapshots"), i)))),
                    Set(i, new Add(i, new Constant(1))))),
            new ForEachLoop(version, Child("VersionSet"), B(
                Call(Parent("VersionSet"), "Add", version))),
            new ForEachLoop(created, Child("Created"), B(
                Call(Parent("Created"), "Add", created))),
            new ForEachLoop(reservation, Child("Reservations"), B(
                Call(Parent("Reservations"), "Add", reservation))),
            Set(i, new Constant(0)),
            new WhileLoop(
                new LessThan(i, Prop(Child("RequiredInstances"), "Count")),
                B(
                    Call(Parent("RequiredInstances"), "Add",
                        new IndexAccess(Child("RequiredInstances"), i)),
                    Call(Parent("RequiredCollections"), "Add",
                        new IndexAccess(Child("RequiredCollections"), i)),
                    Set(i, new Add(i, new Constant(1)))))
        ], [i]);
    }

    private static Node RestoreBody() {
        var instance = new Parameter("instance", ObjType);
        var snapshot = new Parameter("snapshot", ObjType);
        var scoped = new Variable("scoped");
        return B(
            If(TypeIsPattern(instance, N("IActionScoped"), "scoped"),
                B(Call(scoped, "__Restore", snapshot), Ret())),
            ThrowNew(typeof(InvalidOperationException),
                new Add(new Constant("ActionScope cannot restore "), Prop(Call(instance, "GetType"), "FullName"))));
    }

    private static TypeDefinitionNode ActionScopeToken() {
        var frameCtorParam = Param("frame", Optional(N("Frame")));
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

    private static TypeDefinitionNode PendingReservation() => new(
        "PendingReservation",
        RuntimeNamespace,
        PrimaryConstructorParameters: [
            Param("Port", N("IStoragePort")),
            Param("Entity", StrType),
            Param("Property", StrType),
            Param("Value", StrType),
            Param("Added", BoolType)
        ],
        Form: TypeDeclarationForm.Record,
        Semantics: TypeDefinitionSemantics.ImmutableValue,
        AccessModifier: AccessModifier.Public) { IsSealed = true };

    private static TypeDefinitionNode RequiredCollection() => new(
        "RequiredCollection",
        RuntimeNamespace,
        PrimaryConstructorParameters: [Param("Navigation", StrType), Param("Count", IntType)],
        Form: TypeDeclarationForm.Record,
        Semantics: TypeDefinitionSemantics.ImmutableValue,
        AccessModifier: AccessModifier.Public) { IsSealed = true };

    private static TypeDefinitionNode Frame() {
        var objectSet = Clr("System.Collections.Generic.HashSet", ObjType);
        var objects = ListOf(ObjType);
        var created = ListOf(N("CreatedInstance"));
        var reservations = ListOf(N("PendingReservation"));
        var requiredCollections = ListOf(N("RequiredCollection"));
        var parent = Param("parent", Optional(N("Frame")));
        var openScopes = Clr("System.Collections.Generic.HashSet", IntType);
        var ctorBody = B(
            Set(Prop(new ThisReference(), "Parent"), parent),
            Set(Prop(new ThisReference(), "Sync"),
                Cond(IsNotNull(parent), Prop(parent, "Sync"), new New(ObjType))),
            Set(Prop(new ThisReference(), "NextScopeId"), new Constant(1)),
            Set(Prop(new ThisReference(), "OpenScopes"), new New(openScopes)),
            Call(Prop(new ThisReference(), "OpenScopes"), "Add", new Constant(0)),
            Set(Prop(new ThisReference(), "TouchedSet"),
                new New(objectSet,
                    Prop(new NamedTypeReference("System.Collections.Generic.ReferenceEqualityComparer"), "Instance"))),
            Set(Prop(new ThisReference(), "VersionSet"),
                new New(objectSet,
                    Prop(new NamedTypeReference("System.Collections.Generic.ReferenceEqualityComparer"), "Instance"))),
            Set(Prop(new ThisReference(), "Touched"), new New(objects)),
            Set(Prop(new ThisReference(), "Snapshots"), new New(objects)),
            Set(Prop(new ThisReference(), "Created"), new New(created)),
            Set(Prop(new ThisReference(), "Reservations"), new New(reservations)),
            Set(Prop(new ThisReference(), "RequiredInstances"), new New(objects)),
            Set(Prop(new ThisReference(), "RequiredCollections"), new New(requiredCollections)),
            Set(Prop(new ThisReference(), "State"), TypeMember(N("FrameState"), "Open")));
        return new TypeDefinitionNode(
            "Frame",
            RuntimeNamespace,
            Constructors: [Ctor([parent], ctorBody, AccessModifier.Internal)],
            Properties: [
                AutoProperty("Parent", Optional(N("Frame")), access: AccessModifier.Internal),
                AutoProperty("Sync", ObjType, access: AccessModifier.Internal),
                AutoProperty("NextScopeId", IntType, hasSetter: true, access: AccessModifier.Internal),
                AutoProperty("OpenScopes", openScopes, access: AccessModifier.Internal),
                AutoProperty("State", N("FrameState"), hasSetter: true, access: AccessModifier.Internal),
                AutoProperty("TouchedSet", objectSet, access: AccessModifier.Internal),
                AutoProperty("VersionSet", objectSet, access: AccessModifier.Internal),
                AutoProperty("Touched", objects, access: AccessModifier.Internal),
                AutoProperty("Snapshots", objects, access: AccessModifier.Internal),
                AutoProperty("Created", created, access: AccessModifier.Internal),
                AutoProperty("Reservations", reservations, access: AccessModifier.Internal),
                AutoProperty("RequiredInstances", objects, access: AccessModifier.Internal),
                AutoProperty("RequiredCollections", requiredCollections, access: AccessModifier.Internal),
            ],
            AccessModifier: AccessModifier.Internal) { IsSealed = true };
    }

    private static TypeDefinitionNode FrameState() => new(
        "FrameState",
        RuntimeNamespace,
        Fields: new[] { "Open", "Committed", "RolledBack" }
            .Select(member => new FieldDefinitionNode(
                member, new NamedTypeReference("FrameState"), DefaultValue: new Constant(member),
                IsStatic: true, IsConst: true, AccessModifier: AccessModifier.Public))
            .ToList(),
        Form: TypeDeclarationForm.Enum,
        AccessModifier: AccessModifier.Internal);
}
