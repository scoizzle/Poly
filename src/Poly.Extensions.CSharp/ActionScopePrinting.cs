using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;
using Poly.Interpretation;

namespace Poly.Extensions.CSharp;

/// <summary>
/// #1598: rewrites the lowered <c>IActionScoped</c> snapshot pair into the hand-written aggregate shape
/// at print time: explicit interface implementations and a private nested typed snapshot record, so the
/// mutator is not public API and foreign or stale state is rejected by type. The lowered module keeps the
/// slot-array body because the VM compiles it; the simulator has its own snapshot host.
/// </summary>
internal static class ActionScopePrinting {
    private readonly record struct Slot(string Name, Node Type);

    public static TypeDefinitionNode Transform(TypeDefinitionNode type) {
        if (type.Methods is not { Count: > 0 } methods
            || !type.Interfaces?.Any(static i => i is NamedTypeReference named
                && (named.TypeName is "IActionScoped" or "Poly.Runtime.IActionScoped")) == true
            || !methods.Any(static m => string.Equals(m.Name, "__Snapshot", StringComparison.Ordinal))
            || !methods.Any(static m => string.Equals(m.Name, "__Restore", StringComparison.Ordinal))
            || methods.Any(static m => string.Equals(m.Name, "__Snapshot", StringComparison.Ordinal)
                && m.ExplicitInterface is not null))
            return type;

        var slots = new List<Slot>();
        foreach (var prop in type.Properties ?? [])
            if (prop.Setter is not null && prop.Getter?.Body is null && !prop.IsStatic)
                slots.Add(new Slot(prop.Name, prop.MemberType));
        foreach (var field in type.Fields ?? []) {
            if (field.IsStatic || field.IsConst)
                continue;
            if (field.IsReadOnly && OptionalListElement(field.MemberType, out _) is null)
                throw new InvalidOperationException(
                    $"Readonly field '{type.Name}.{field.Name}' must be a non-nullable List<T> to restore in place.");
            slots.Add(new Slot(field.Name, field.MemberType));
        }

        var objectType = TypeReference.To(typeof(object));
        var snapshotName = $"__{type.Name}SnapshotState";
        var snapshotTypeRef = new NamedTypeReference(snapshotName);
        var parameters = new List<Parameter>();
        for (var i = 0; i < slots.Count; i++)
            parameters.Add(new Parameter($"Slot{i}", SnapshotSlotType(slots[i].Type)));

        static Node Field(string name) => new Member(new ThisReference(), name);
        var stateVariable = new Variable("__state") { DeclaredType = snapshotTypeRef };
        Node StateSlot(int index) => new Member(stateVariable, $"Slot{index}");

        var snapshotArgs = new List<Node>();
        var restore = new List<Node> {
            new Assignment(stateVariable, new TypeCast(new Parameter("state", objectType), snapshotTypeRef)),
        };
        for (var i = 0; i < slots.Count; i++) {
            var (name, slotType) = slots[i];
            switch (ListElement(slotType, out var optionalList)) {
                case { } element when optionalList: {
                        var listType = new NamedTypeReference("List", TypeArguments: [element]);
                        // Append-only collections use a count watermark: snapshot is O(1) and restore trims
                        // the rows the action appended instead of copying and re-adding the whole list.
                        snapshotArgs.Add(new Conditional(
                            new Equal(Field(name), new Constant(null)),
                            new Constant(-1),
                            new Member(Field(name), "Count")));
                        restore.Add(new IfStatement(
                            new Equal(StateSlot(i), new Constant(-1)),
                            new Assignment(Field(name), new Constant(null)),
                            new Block(
                                new IfStatement(
                                    new Equal(Field(name), new Constant(null)),
                                    new Assignment(Field(name), new New(listType))),
                                new IfStatement(
                                    new GreaterThan(
                                        new Member(Field(name), "Count"),
                                        StateSlot(i)),
                                    new Invoke(
                                        new Member(Field(name), "RemoveRange"),
                                        StateSlot(i),
                                        new Subtract(
                                            new Member(Field(name), "Count"),
                                            StateSlot(i)))))));
                        break;
                    }
                case { } element: {
                        var listType = new NamedTypeReference("List", TypeArguments: [element]);
                        snapshotArgs.Add(new Member(Field(name), "Count"));
                        restore.Add(new IfStatement(
                            new GreaterThan(
                                new Member(Field(name), "Count"),
                                StateSlot(i)),
                            new Invoke(
                                new Member(Field(name), "RemoveRange"),
                                StateSlot(i),
                                new Subtract(
                                    new Member(Field(name), "Count"),
                                    StateSlot(i)))));
                        break;
                    }
                default: {
                        if (IsOptionalSet(slotType, out var setType)) {
                            var enumerable = new NamedTypeReference(
                                "IEnumerable", TypeArguments: [TypeReference.To(typeof(string))]);
                            snapshotArgs.Add(new Conditional(
                                new Equal(Field(name), new Constant(null)),
                                new Constant(null),
                                new New(setType, Field(name))));
                            restore.Add(new Assignment(Field(name), new Conditional(
                                new Equal(StateSlot(i), new Constant(null)),
                                new Constant(null),
                                new New(setType, new TypeCast(StateSlot(i), enumerable)))));
                            break;
                        }

                        snapshotArgs.Add(Field(name));
                        restore.Add(new Assignment(Field(name), StateSlot(i)));
                        break;
                    }
            }
        }

        var snapshotType = new TypeDefinitionNode(
            snapshotName,
            Form: TypeDeclarationForm.Record,
            PrimaryConstructorParameters: parameters,
            AccessModifier: AccessModifier.Private,
            Semantics: TypeDefinitionSemantics.ImmutableValue) { IsSealed = true };

        var rewritten = new List<MethodDefinitionNode>(methods.Count);
        foreach (var method in methods) {
            if (string.Equals(method.Name, "__Snapshot", StringComparison.Ordinal)) {
                rewritten.Add(new MethodDefinitionNode(
                    "__Snapshot", objectType,
                    Body: new Block([new Return(new New(snapshotTypeRef, [.. snapshotArgs]))])) {
                    ExplicitInterface = "IActionScoped",
                });
            }
            else if (string.Equals(method.Name, "__Restore", StringComparison.Ordinal)) {
                rewritten.Add(new MethodDefinitionNode(
                    "__Restore", new TypeReference("void"), [new Parameter("state", objectType)],
                    new Block(restore, [stateVariable])) {
                    ExplicitInterface = "IActionScoped",
                });
            }
            else {
                rewritten.Add(method);
            }
        }
        return type with {
            Methods = rewritten,
            NestedTypes = [.. type.NestedTypes ?? [], snapshotType],
        };
    }

    private static Node ClearList(Node list) =>
        new Invoke(new Member(new TypeCast(list, TypeReference.To(typeof(System.Collections.IList))), "Clear"));

    private static Node SnapshotSlotType(Node slotType) {
        if (slotType is OptionalTypeReference optional) {
            if (ListElement(optional, out _) is not null)
                return TypeReference.To(typeof(int));
            if (IsOptionalSet(slotType, out var setType))
                return new OptionalTypeReference(setType);
            return optional;
        }
        if (ListElement(slotType, out _) is not null)
            return TypeReference.To(typeof(int));
        return slotType;
    }

    private static Node? ListElement(Node type, out bool optional) {
        optional = type is OptionalTypeReference;
        var inner = type is OptionalTypeReference opt ? opt.InnerType : type;
        return inner is NamedTypeReference { TypeArguments: [var element] } named
            && named.TypeName is "List" or "System.Collections.Generic.List"
                ? element
                : null;
    }

    private static Node? OptionalListElement(Node type, out bool optional) {
        optional = type is OptionalTypeReference;
        if (optional)
            return null;
        return ListElement(type, out _);
    }

    private static bool IsOptionalSet(Node type, out NamedTypeReference setType) {
        if (type is OptionalTypeReference { InnerType: NamedTypeReference { TypeName: "HashSet" } set }) {
            setType = set;
            return true;
        }
        setType = null!;
        return false;
    }
}
