using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Ontology.Constraints;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// The action-boundary guards for a value-type payload (#612, #571). A value type is a contract
/// payload or action parameter with no factory of its own, so its member constraints are checked
/// where the parameter enters the action. The checks come from <see cref="ConstraintCheckWriter"/>,
/// the same writer the create factory and the assign composer use, so both hosts refuse the same
/// payload with the same Range/Length/Pattern failure. A null payload is a Required failure, never
/// an NRE; a nested value-type member is checked recursively.
/// </summary>
public static class ValuePayloadGuardWriter {
    /// <summary>The entry checks for every value-type action parameter, in declaration order.</summary>
    public static IReadOnlyList<Node> Guards(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, Node actionResultType) =>
        GuardsCore(entity, action, domain, analysis, spec => FailureLowering.Return(actionResultType, spec), includedFields: null);

    /// <summary>
    /// The entry checks for every value-type action parameter, in declaration order, restricted to
    /// the top-level payload fields named by <paramref name="includedFields"/> when given. Null
    /// means every declared field (the ordinary action entry rule).
    /// </summary>
    public static IReadOnlyList<Node> Guards(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, Node actionResultType,
        IReadOnlySet<string>? includedFields) =>
        GuardsCore(entity, action, domain, analysis, spec => FailureLowering.Return(actionResultType, spec), includedFields);

    /// <summary>The entry checks for a shared validation method returning the bare failure, or null when valid.</summary>
    internal static IReadOnlyList<Node> ValidationGuards(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis) =>
        GuardsCore(entity, action, domain, analysis, spec => new Return(FailureLowering.Call(spec)), includedFields: null);

    private static IReadOnlyList<Node> GuardsCore(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis,
        Func<FailureLowering.Spec, Node> failureReturn, IReadOnlySet<string>? includedFields) {
        var guards = new List<Node>();
        foreach (var parameter in action.Parameters) {
            if (ValueTypeOf(domain, parameter.Type.TypeName) is null
                && (parameter.Type.NamedType is not null || parameter.Type.ReferenceOwner is not null)) {
                AppendNamedParameterGuards(guards, entity, action, parameter, domain, analysis, failureReturn);
                continue;
            }
            if (ValueTypeOf(domain, parameter.Type.TypeName) is not { } valueType)
                continue;
            var required = !parameter.Constraints.OfType<OptionalConstraint>().Any();
            var value = (Node)new Parameter(parameter.Name);
            var path = $"{entity.Name}.{action.Name}";
            // Workspace contract value/ref records are readonly record structs: a non-nullable struct
            // parameter has no null value to refuse, while its member guards still run. A reference
            // record (single-domain/internals) keeps the entry null guard.
            var isValueStruct = ContractValueShape.IsWorkspaceContractValueType(domain, valueType.Name);
            if (required && !isValueStruct)
                guards.Add(RequiredGuard(value, parameter.Name, path, failureReturn, domain.Name));
            var memberGuards = MemberGuards(valueType, value, domain, analysis, failureReturn,
                parameter.Name, new HashSet<string>(StringComparer.Ordinal) { valueType.Name }, includedFields);
            if (required) {
                guards.AddRange(memberGuards);
                continue;
            }
            // An optional payload is checked only when it is present; an absent one is fine.
            if (memberGuards.Count > 0) {
                if (isValueStruct)
                    guards.AddRange(memberGuards);
                else
                    guards.Add(new IfStatement(
                        new NotEqual(value, new Constant(null)),
                        new Block(memberGuards)));
            }
        }
        return guards;
    }

    /// <summary>
    /// Entry checks for an action parameter typed from a named constrained type or a property
    /// reference: the same ConstraintCheckWriter checks a create/assign runs, on the canonical
    /// base scalar at the parameter's own element path (<c>Entity.Action.Parameter</c>).
    /// </summary>
    private static void AppendNamedParameterGuards(
        List<Node> guards, Entity entity, Action action, Property parameter, Domain domain,
        INodeMetadataProvider analysis, Func<FailureLowering.Spec, Node> failureReturn) {
        var value = (Node)new Parameter(parameter.Name);
        var path = $"{entity.Name}.{action.Name}.{parameter.Name}";
        var required = !parameter.Constraints.OfType<OptionalConstraint>().Any();
        foreach (var check in ConstraintCheckWriter.ChecksForValueMember(
                     parameter, required, domain, analysis,
                     ConstraintCheckWriter.ConstraintCheckStyle.Create,
                     value, nullableValue: !required, includeRequired: true)) {
            guards.Add(new IfStatement(
                check.GuardedCondition,
                new Block([failureReturn(new FailureLowering.Spec(
                    ConstraintCheckWriter.FailureKindOf(check.Kind), check.Message, path,
                    Code: FailureCodes.At(domain.Name, path, ConstraintCheckWriter.FailureKindOf(check.Kind))))])));
        }
    }

    /// <summary>
    /// The member checks for one declared value type whose top-level member expressions are
    /// supplied by <paramref name="sourceOf"/> (a contract-event producer's resolved payload
    /// sources). Every declared member is checked, covering the full public payload.
    /// </summary>
    internal static IReadOnlyList<Node> GuardsForResolvedPayload(
        ValueType payloadType,
        Domain domain,
        INodeMetadataProvider analysis,
        Node actionResultType,
        Func<Property, Node> sourceOf,
        string pathPrefix) {
        ArgumentNullException.ThrowIfNull(payloadType);
        ArgumentNullException.ThrowIfNull(sourceOf);
        var guards = new List<Node>();
        var nesting = new HashSet<string>(StringComparer.Ordinal) { payloadType.Name };
        foreach (var prop in payloadType.Properties) {
            AppendPropertyGuards(
                guards, prop, sourceOf(prop), domain, analysis,
                spec => FailureLowering.Return(actionResultType, spec), pathPrefix, nesting);
        }
        return guards;
    }

    private static List<Node> MemberGuards(
        ValueType valueType, Node value, Domain domain, INodeMetadataProvider analysis,
        Func<FailureLowering.Spec, Node> failureReturn,
        string pathPrefix, HashSet<string> nesting, IReadOnlySet<string>? includedFields = null) {
        var guards = new List<Node>();
        foreach (var prop in valueType.Properties) {
            if (includedFields is not null
                && !includedFields.Contains(prop.Name)
                && !includedFields.Contains(ContractValueShape.PropertyName(prop.Name)))
                continue;
            AppendPropertyGuards(
                guards, prop, new Member(value, prop.Name), domain, analysis, failureReturn, pathPrefix, nesting);
        }
        return guards;
    }

    private static void AppendPropertyGuards(
        List<Node> guards, Property prop, Node access, Domain domain, INodeMetadataProvider analysis,
        Func<FailureLowering.Spec, Node> failureReturn, string pathPrefix, HashSet<string> nesting) {
        var required = !prop.Constraints.OfType<OptionalConstraint>().Any();
        var path = $"{pathPrefix}.{prop.Name}";
        if (ConstraintRules.IsNamedStructMember(domain, prop)) {
            access = new Member(access, "Value");
        }
        if (ValueTypeOf(domain, prop.Type.TypeName) is { } nested) {
            if (!nesting.Add(nested.Name))
                throw new NotSupportedException(
                    $"Value type '{nested.Name}' contains itself, so its payload constraints cannot be lowered soundly.");
            var nestedIsStruct = ContractValueShape.IsWorkspaceContractValueType(domain, nested.Name);
            if (required && !nestedIsStruct)
                guards.Add(RequiredGuard(access, prop.Name, path, failureReturn, domain.Name));
            var nestedGuards = MemberGuards(nested, access, domain, analysis, failureReturn, path, nesting, includedFields: null);
            nesting.Remove(nested.Name);
            if (required) {
                guards.AddRange(nestedGuards);
                return;
            }
            if (nestedGuards.Count > 0) {
                if (nestedIsStruct) {
                    guards.AddRange(nestedGuards);
                }
                else {
                    guards.Add(new IfStatement(
                        new NotEqual(access, new Constant(null)),
                        new Block(nestedGuards)));
                }
            }
            return;
        }

        foreach (var check in ConstraintCheckWriter.ChecksForValueMember(
                     prop, required, domain, analysis,
                     ConstraintCheckWriter.ConstraintCheckStyle.Create,
                     access, nullableValue: !required, includeRequired: true)) {
            guards.Add(new IfStatement(
                check.GuardedCondition,
                new Block([failureReturn(new FailureLowering.Spec(
                    ConstraintCheckWriter.FailureKindOf(check.Kind), check.Message, path,
                    Code: FailureCodes.At(domain.Name, path, ConstraintCheckWriter.FailureKindOf(check.Kind))))])));
        }
    }

    private static Node RequiredGuard(Node value, string name, string path, Func<FailureLowering.Spec, Node> failureReturn, string? domainName) =>
        new IfStatement(
            new Equal(value, new Constant(null)),
            new Block([failureReturn(new FailureLowering.Spec(
                FailureKind.Required, new Constant($"'{name}' is required."), path,
                Code: FailureCodes.At(domainName, path, FailureKind.Required)))]));

    /// <summary>The value type of a name, a contract payload included. The same lookup order the module projection uses.</summary>
    private static ValueType? ValueTypeOf(Domain domain, string typeName) =>
        domain.Types.OfType<ValueType>().FirstOrDefault(t =>
            string.Equals(t.Name, typeName, StringComparison.Ordinal))
        ?? domain.ImportedContracts
            .SelectMany(contract => contract.Types)
            .OfType<ValueType>()
            .FirstOrDefault(t => string.Equals(t.Name, typeName, StringComparison.Ordinal));
}