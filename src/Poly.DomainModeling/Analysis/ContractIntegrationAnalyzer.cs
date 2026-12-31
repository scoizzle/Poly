using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Interpretation.Contracts;

using Action = Poly.DomainModeling.Ontology.Action;
using Poly.DomainModeling.Lowering;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Imported-contract facts and checks, plus exported-surface closure checks.
/// Writes <see cref="ContractSurfaceMetadata"/> on each contract (the resolved surface, its
/// fingerprint, and the pin outcome). Top-level <c>bind</c> and <c>event</c> declarations were
/// removed: cross-domain operations are direct calls and subscriptions are declared by consumers.
/// </summary>
internal sealed class ContractIntegrationAnalyzer : INodeAnalyzer {
    public const string Id = "DomainContractIntegrationAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(DirectRelationshipMetadata), typeof(ResolvedTypeReferenceMetadata), typeof(DomainCatalogMetadata)];
    public IReadOnlyList<Type> Produces => [typeof(ContractSurfaceMetadata), typeof(ContractToleranceMetadata)];
    public void Analyze(AnalysisContext context, Node node) {

        if (node is Domain domain) {
            ValidateDomain(context, domain);
            return;
        }

        this.AnalyzeChildren(context, node);
    }

    private static void ValidateDomain(AnalysisContext context, Domain domain) {
        ReportTypeNameClashes(context, domain);

        foreach (var contract in domain.ImportedContracts) {
            ValidateContract(context, domain, contract);
        }

        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var prop in DirectRelationshipFacts.GetProperties(domain, entity, context)) {
                if (FindContractOwningType(domain, prop.Type.TypeName) is { } owner) {
                    var isReference = owner.EntityKeys.Any(key =>
                        string.Equals(key.ReferenceTypeName, prop.Type.TypeName, StringComparison.Ordinal));
                    context.ReportError(
                        prop,
                        isReference
                            ? $"Entity '{entity.Name}' property '{prop.Name}' is typed as contract reference type '{prop.Type.TypeName}' from '{owner.Name}'. Store the underlying key scalar instead; a reference type is payload-only."
                            : $"Entity '{entity.Name}' property '{prop.Name}' is typed as contract value type '{prop.Type.TypeName}' from '{owner.Name}'. Stored state must use parent-domain types; use the contract type only on a bound action parameter.",
                        DomainModelDiagnosticCodes.ContractIntegration);
                }
            }
        }

        ValidatePublicSurface(context, domain);
    }

    internal static bool IsPrimitiveSurfaceType(string typeName) => typeName is
        "Text" or "String" or "Number" or "Int" or "Int32" or "Int64" or "Boolean" or "Bool"
        or "Decimal" or "Float" or "Float32" or "Float64" or "Double" or "Uuid" or "Guid"
        or "Date" or "Time" or "DateTime" or "Timestamp" or "Duration" or "TimeSpan" or "Binary";

    private static void ValidatePublicSurface(AnalysisContext context, Domain domain) {
        foreach (var valueType in domain.Types.OfType<ValueType>()) {
            if (valueType.Visibility == Visibility.Private)
                continue;
            foreach (var property in valueType.Properties) {
                ReportUnclosedSignature(
                    context, domain, valueType, property.Type,
                    valueType.Visibility, valueType,
                    $"{VisibilityLabel(valueType.Visibility)} value type '{valueType.Name}'",
                    $"in property '{property.Name}'");
            }
        }

        foreach (var namedType in domain.Types.OfType<NamedConstrainedType>()) {
            if (namedType.Visibility == Visibility.Private)
                continue;
            ReportUnclosedNamedType(context, domain, namedType, namedType.BaseType,
                namedType.Visibility,
                $"{VisibilityLabel(namedType.Visibility)} named type '{namedType.Name}'", "as its base type");
        }

        foreach (var entity in domain.Types.OfType<Entity>()) {
            if (entity.Visibility != Visibility.Private)
                ValidateEntityInternalTargets(context, domain, entity);
            if (entity.Visibility != Visibility.Private)
                ValidateStageGroups(context, domain, entity);
            foreach (var action in entity.Actions)
                ValidateAction(context, domain, entity, action);
            foreach (var stage in entity.Stages) {
                foreach (var action in stage.Actions)
                    ValidateAction(context, domain, entity, action);
            }
        }
    }

    /// <summary>
    /// D6: a member may not be more visible than its owner. A stage copy obeys the same
    /// owner ceiling as its entity-level action and the rest of its group.
    /// </summary>
    private static void ValidateAction(
        AnalysisContext context,
        Domain domain,
        Entity entity,
        Action action) {
        if (action.Visibility > entity.Visibility) {
            var actionKind = VisibilityLabel(action.Visibility);
            var ownerKind = VisibilityLabel(entity.Visibility);
            context.ReportError(
                action,
                $"{actionKind} action '{action.Name}' on entity '{entity.Name}' is not reachable: " +
                $"entity '{entity.Name}' is {ownerKind.ToLowerInvariant()}. Mark '{entity.Name}' " +
                $"{actionKind.ToLowerInvariant()}, or remove the {actionKind.ToLowerInvariant()} mark from '{action.Name}'.",
                DomainModelDiagnosticCodes.PublicMemberOnInternalOwner);
            return;
        }

        if (action.Visibility == Visibility.Private)
            return;

        var subject = $"{VisibilityLabel(action.Visibility)} action '{action.Name}' on entity '{entity.Name}'";
        foreach (var parameter in action.Parameters) {
            ReportUnclosedSignature(
                context, domain, action, parameter.Type,
                action.Visibility, action, subject, $"in parameter '{parameter.Name}'");
        }
        foreach (var member in action.Result.Members) {
            ReportUnclosedSignature(
                context, domain, action, member.Type,
                action.Visibility, action, subject, "as its result");
        }
    }

    /// <summary>
    /// L-22 (#604): stage copies of one action name print as ONE method at the group's maximum
    /// visibility. A lower-visibility copy whose result names a type below that maximum would be
    /// exported through the stronger method, so it is reported on that copy like any signature.
    /// (Parameter lists must agree across copies, so the strongest copy's own check covers them.)
    /// </summary>
    private static void ValidateStageGroups(AnalysisContext context, Domain domain, Entity entity) {
        var variants = entity.Actions.Concat(entity.Stages.SelectMany(s => s.Actions));
        foreach (var group in variants.GroupBy(a => a.Name, StringComparer.Ordinal)) {
            var maxVisibility = group.Max(a => a.Visibility);
            if (maxVisibility == Visibility.Private)
                continue;

            foreach (var variant in group.Where(a => a.Visibility < maxVisibility)) {
                foreach (var member in variant.Result.Members) {
                    ReportUnclosedSignature(
                        context, domain, variant, member.Type,
                        maxVisibility, variant,
                        $"{VisibilityLabel(maxVisibility)} action '{variant.Name}' on entity '{entity.Name}' (one method across its stage copies)",
                        "as the result of a stage copy");
                }
            }
        }
    }

    /// <summary>
    /// L-22 (#604): an entity-typed property (the DSL reads one as a navigation; the model API can build one) of a
    /// non-private entity names a less-visible entity. Persistence ignores such a property, so demoting it would
    /// lose its data silently: an error (not acknowledgeable), positioned on the property.
    /// A navigation is not an error: it prints internal and the pack maps it explicitly (L-22d, #807).
    /// </summary>
    private static void ValidateEntityInternalTargets(AnalysisContext context, Domain domain, Entity entity) {
        foreach (var property in DirectRelationshipFacts.GetProperties(domain, entity, context)) {
            var target = context.GetMetadata<ResolvedTypeReferenceMetadata>(property.Type)?.Type as Entity
                ?? domain.Types.OfType<Entity>().FirstOrDefault(e => e.Name == property.Type.TypeName);
            if (target is null || !IsDeclaredInDomain(domain, target) || target.Visibility >= entity.Visibility)
                continue;

            var ownerKind = VisibilityLabel(entity.Visibility);
            var targetKind = VisibilityLabel(target.Visibility);
            context.ReportError(
                property,
                $"{ownerKind} entity '{entity.Name}' property '{property.Name}' is typed as {targetKind.ToLowerInvariant()} entity " +
                $"'{target.Name}'. Mark '{target.Name}' {ownerKind.ToLowerInvariant()}, or remove the {ownerKind.ToLowerInvariant()} mark from '{entity.Name}'.",
                DomainModelDiagnosticCodes.PublicEntityPropertyTypedInternalEntity);
        }
    }

    /// <summary>
    /// Reports one finding when <paramref name="typeReference"/> resolves to a type this
    /// domain declares with lower visibility than <paramref name="required"/>. An unresolved reference is
    /// skipped: <see cref="DomainCatalogPass"/> already reported the unknown type.
    /// </summary>
    private static void ReportUnclosedSignature(
        AnalysisContext context,
        Domain domain,
        Node reportNode,
        DomainTypeReference typeReference,
        Visibility required,
        string subject,
        string position) =>
        ReportUnclosedSignature(context, domain, reportNode, typeReference, required, reportNode, subject, position);

    private static void ReportUnclosedSignature(
        AnalysisContext context,
        Domain domain,
        Node reportNode,
        DomainTypeReference typeReference,
        Visibility required,
        Node findingNode,
        string subject,
        string position) {
        ReportUnclosedNamedType(context, domain, reportNode, typeReference, required, subject, position);
        if (context.GetMetadata<ResolvedTypeReferenceMetadata>(typeReference)
            is not ResolvedTypeReferenceMetadata resolved)
            return;

        if (!IsDeclaredInDomain(domain, resolved.Type))
            return;

        var isVisible = resolved.Type switch {
            Entity entity => entity.Visibility >= required,
            ValueType valueType => valueType.Visibility >= required,
            // D4 keeps the existing reached-enum reachability for an unmarked (private) enum.
            // An explicitly family-level (internal) enum is not externally visible.
            EnumType enumType => enumType.Visibility == Visibility.Private || enumType.Visibility >= required,
            _ => true
        };
        if (isVisible)
            return;

        var kind = resolved.Type is Entity ? "entity" : "value";
        var actualVisibility = resolved.Type switch {
            Entity entity => entity.Visibility,
            ValueType valueType => valueType.Visibility,
            _ => Visibility.Public,
        };
        var requiredKind = VisibilityLabel(required);
        ReportContractFinding(
            context, domain, findingNode,
            DomainModelDiagnosticCodes.PublicSurfaceNotClosed,
            $"{subject} names {VisibilityLabel(actualVisibility).ToLowerInvariant()} {kind} type '{resolved.Type.Name}' {position}. " +
            $"Mark '{resolved.Type.Name}' {requiredKind.ToLowerInvariant()}, or lower the visibility of the declaration.");
    }

    private static void ReportUnclosedNamedType(
        AnalysisContext context,
        Domain domain,
        Node reportNode,
        DomainTypeReference typeReference,
        Visibility required,
        string subject,
        string position) {
        if (typeReference.NamedType is not { } namedName)
            return;
        var named = domain.Types.OfType<NamedConstrainedType>()
            .FirstOrDefault(candidate => string.Equals(candidate.Name, namedName, StringComparison.Ordinal));
        if (named is null || named.Visibility >= required)
            return;
        var requiredKind = VisibilityLabel(required);
        ReportContractFinding(
            context, domain, reportNode,
            DomainModelDiagnosticCodes.PublicSurfaceNotClosed,
            $"{subject} names {VisibilityLabel(named.Visibility).ToLowerInvariant()} named type '{named.Name}' {position}. " +
            $"Mark '{named.Name}' {requiredKind.ToLowerInvariant()}, or lower the visibility of the declaration.");
    }

    private static string VisibilityLabel(Visibility visibility) => visibility switch {
        Visibility.Public => "Public",
        Visibility.Internal => "Internal",
        _ => "Private",
    };

    /// <summary>
    /// Reference identity, not record equality: a contract ACL value type with the same shape
    /// as a domain value type must not count as declared here.
    /// </summary>
    private static bool IsDeclaredInDomain(Domain domain, DomainType type) =>
        domain.Types.Any(candidate => ReferenceEquals(candidate, type));


    private static void ReportTypeNameClashes(AnalysisContext context, Domain domain) {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in domain.Types.OfType<ValueType>())
            seen[t.Name] = $"domain value type '{t.Name}'";
        foreach (var t in domain.Types.OfType<EnumType>())
            seen[t.Name] = $"enum '{t.Name}'";
        foreach (var t in domain.Types.OfType<Entity>())
            seen[t.Name] = $"entity '{t.Name}'";
        foreach (var t in domain.Types.OfType<NamedConstrainedType>())
            seen[t.Name] = $"named type '{t.Name}'";

        foreach (var contract in domain.ImportedContracts) {
            foreach (var vt in contract.Types) {
                if (seen.TryGetValue(vt.Name, out var prior)) {
                    context.ReportError(
                        vt,
                        $"Value type '{vt.Name}' on contract '{contract.Name}' clashes with {prior}.",
                        DomainModelDiagnosticCodes.ContractIntegration);
                }
                else {
                    seen[vt.Name] = $"contract '{contract.Name}' value type '{vt.Name}'";
                }
            }
            foreach (var importedEntity in contract.Entities) {
                if (seen.TryGetValue(importedEntity, out var prior)) {
                    context.ReportError(
                        contract,
                        $"Entity '{importedEntity}' on contract '{contract.Name}' clashes with {prior}.",
                        DomainModelDiagnosticCodes.ContractIntegration);
                }
                else {
                    seen[importedEntity] = $"contract '{contract.Name}' entity '{importedEntity}'";
                }
            }
            foreach (var importedNamed in contract.NamedTypes) {
                if (seen.TryGetValue(importedNamed.Name, out var prior)) {
                    context.ReportError(
                        contract,
                        $"Named type '{importedNamed.Name}' on contract '{contract.Name}' clashes with {prior}.",
                        DomainModelDiagnosticCodes.ContractIntegration);
                }
                else {
                    seen[importedNamed.Name] = $"contract '{contract.Name}' named type '{importedNamed.Name}'";
                }
            }
            foreach (var importedEnum in contract.Enums) {
                if (seen.TryGetValue(importedEnum.Name, out var prior)) {
                    context.ReportError(
                        contract,
                        $"Enum '{importedEnum.Name}' on contract '{contract.Name}' clashes with {prior}.",
                        DomainModelDiagnosticCodes.ContractIntegration);
                }
                else {
                    seen[importedEnum.Name] = $"contract '{contract.Name}' enum '{importedEnum.Name}'";
                }
            }
            foreach (var entityKey in contract.EntityKeys) {
                var reference = entityKey.ReferenceTypeName;
                if (seen.TryGetValue(reference, out var prior)) {
                    context.ReportError(
                        contract,
                        $"Reference type '{reference}' for entity '{entityKey.Entity}' on contract '{contract.Name}' clashes with {prior}.",
                        DomainModelDiagnosticCodes.ContractIntegration);
                }
                else {
                    seen[reference] = $"contract '{contract.Name}' reference type '{reference}'";
                }
            }
        }
    }

    private static ImportedContract? FindContractOwningType(Domain domain, string typeName) {
        foreach (var contract in domain.ImportedContracts) {
            if (contract.Types.Any(t => string.Equals(t.Name, typeName, StringComparison.Ordinal))
                || contract.EntityKeys.Any(key =>
                    string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal)))
                return contract;
        }
        return null;
    }

    private static bool PayloadTypeExists(Domain domain, ImportedContract contract, string typeName) {
        if (typeName is "Text" or "Number" or "Boolean")
            return true;
        if (contract.Types.Any(t => string.Equals(t.Name, typeName, StringComparison.Ordinal)))
            return true;
        if (contract.Enums.Any(e => string.Equals(e.Name, typeName, StringComparison.Ordinal)))
            return true;
        if (contract.EntityKeys.Any(key => string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal)))
            return true;
        if (contract.NamedTypes.Any(named => string.Equals(named.Name, typeName, StringComparison.Ordinal)))
            return true;
        return domain.Types.Any(t => string.Equals(t.Name, typeName, StringComparison.Ordinal));
    }

    private static void ValidateContract(AnalysisContext context, Domain domain, ImportedContract contract) {
        var pin = contract.Pin;
        var pinKind = ContractPin.KindOf(pin);
        var pinMatched = pin is null || ContractPin.Matches(contract, pin);
        context.SetMetadata(contract, new ContractSurfaceMetadata(
            contract.UsesId,
            contract.Name,
            contract.SourceIdentifier,
            contract.Version,
            contract.Fingerprint,
            pin,
            pinKind,
            pinMatched));

        if (string.IsNullOrWhiteSpace(contract.SourceIdentifier)) {
            context.ReportError(
                contract,
                $"Imported contract '{contract.Name}' is missing a source identifier.",
                DomainModelDiagnosticCodes.ContractIntegration);
        }

        if (string.IsNullOrWhiteSpace(contract.Version)) {
            context.ReportError(
                contract,
                $"Imported contract '{contract.Name}' is missing a version.",
                DomainModelDiagnosticCodes.ContractIntegration);
        }

        ValidatePlatformTarget(context, domain, contract);

        if (pin is not null && !pinMatched) {
            var pinnedBy = contract.UsesId is null ? "on the contract" : $"on `uses {contract.UsesId}`";
            ReportContractFinding(
                context, domain, contract,
                DomainModelDiagnosticCodes.ContractPinMismatch,
                $"Contract '{contract.Name}' is pinned to '{pin}' {pinnedBy}, but the loaded surface is " +
                $"version '{contract.Version}' with fingerprint '{contract.Fingerprint}'. A pin is the " +
                "public surface only; re-pin to the loaded surface.");
        }

        foreach (var endpoint in contract.Endpoints) {
            if (!PayloadTypeExists(domain, contract, endpoint.PayloadType.TypeName)) {
                context.ReportError(
                    endpoint,
                    $"Contract '{contract.Name}' endpoint '{endpoint.Name}' payload type '{endpoint.PayloadType.TypeName}' is not a primitive or a value type on that contract (or the parent domain).",
                    DomainModelDiagnosticCodes.ContractIntegration);
            }
        }
    }

    /// <summary>
    /// A seeded contract whose package declares host targets must match the host target named
    /// on the session (spike #413 decision 3, #424). The target is a host fact: <c>uses posix</c>
    /// names the package, never the OS it runs on. An absent host target is a refusal too, not a
    /// skip: a platform package cannot be proven sound on an unnamed target. Read only for a
    /// domain that has a seeded contract, so a standalone pass over a contract-free tree never
    /// reaches the session fallback.
    /// </summary>
    private static void ValidatePlatformTarget(
        AnalysisContext context, Domain domain, ImportedContract contract) {
        if (contract.UsesId is null)
            return;

        var session = RuntimeAnalysisCache.Session(domain);
        var targets = session.FindContractContribution(contract.UsesId)?.Targets;
        if (targets is not { Count: > 0 })
            return;

        var declared = string.Join(", ", targets.Select(target => $"'{target}'"));
        if (session.Target is null) {
            ReportContractFinding(
                context, domain, contract,
                DomainModelDiagnosticCodes.PlatformTargetMismatch,
                $"Contract '{contract.Name}' comes from library '{contract.UsesId}', which is for host target {declared}, but the host named no target. Pass the host target for this compile; 'uses {contract.UsesId}' does not choose it.");
            return;
        }

        if (targets.Contains(session.Target, StringComparer.Ordinal))
            return;

        ReportContractFinding(
            context, domain, contract,
            DomainModelDiagnosticCodes.PlatformTargetMismatch,
            $"Contract '{contract.Name}' comes from library '{contract.UsesId}', which is for host target {declared}; the host target is '{session.Target}'. Pass the host target this compilation is for; 'uses {contract.UsesId}' does not choose it.");
    }

    /// <summary>
    /// The post-resolve classification shared by a bind and an expression call (#426): the pin
    /// check, the #425 boundary check (which reports DMCON014/DMCON015 on <paramref name="site"/>),
    /// and the status mapping. The bind and the call differ only in how they report a plain
    /// incompatibility, an ambiguity and a name that is not on the surface.
    /// </summary>
    internal static ContractClassification ClassifyResolution(
        AnalysisContext context,
        Domain domain,
        Node site,
        string subject,
        ImportedContract contract,
        ContractEndpointResolution resolution,
        Property localParameter) {
        var pinMismatch = contract.Pin is not null && !ContractPin.Matches(contract, contract.Pin);

        // #425: a same-shape constraint mismatch is a boundary verdict, not a generic
        // incompatibility. The resolver refuses a wider caller; the boundary check decides
        // whether that is a violation (DMCON014) or cannot-decide (DMCON015). A shape
        // mismatch stays Incompatible: there is no constraint pair to compare.
        var boundaryEndpoint = resolution.Endpoint
            ?? (resolution.Status == ContractBindingStatus.Incompatible && resolution.Candidates.Count == 1
                ? resolution.Candidates[0]
                : null);
        var boundary = boundaryEndpoint is not null
                       && ContractPayloadRelation.SameShape(
                           contract, domain, localParameter.Type.TypeName, boundaryEndpoint.PayloadType.TypeName)
            ? ContractBoundaryCheck.Check(
                context, site, subject, contract, domain, boundaryEndpoint, localParameter,
                HasContributedBody(domain, contract, boundaryEndpoint))
            : null;

        var resolvedByBoundary = boundary is not null
                                 && resolution.Status == ContractBindingStatus.Incompatible;
        var status = pinMismatch && boundaryEndpoint is not null
            ? ContractBindingStatus.PinMismatch
            : resolvedByBoundary ? ContractBindingStatus.Bound : resolution.Status;
        return new ContractClassification(status, boundaryEndpoint, boundary);
    }

    /// <summary>The outcome of <see cref="ClassifyResolution"/>.</summary>
    internal sealed record ContractClassification(
        ContractBindingStatus Status,
        ContractEndpoint? Endpoint,
        ContractBoundaryMetadata? Boundary);

    /// <summary>
    /// #425: whether the loaded library contributed an implementation body for this endpoint.
    /// A surface-only contribution (a sibling export) has none and stays unknown on the
    /// postcondition half. A present body is walked by <c>ContractBoundaryCheck</c>.
    /// Reads the session the same way <see cref="ValidatePlatformTarget"/> does; a domain whose
    /// <c>uses</c> id the catalog cannot load throws in <c>DomainEvolution.ResolveSession</c>
    /// before either runs.
    /// </summary>
    private static bool HasContributedBody(Domain domain, ImportedContract contract, ContractEndpoint endpoint) {
        if (contract.UsesId is null)
            return false;
        var contribution = RuntimeAnalysisCache.Session(domain).FindContractContribution(contract.UsesId);
        return contribution is not null && contribution.Bodies.ContainsKey(endpoint.Name);
    }

    /// <summary>
    /// Reports one #422 contract finding. A matching acknowledged allowance downgrades it to a
    /// warning and stores the fact that makes Lower refuse; without a match it is an error. Only
    /// the decision-8 set is routed here, never <see cref="DomainModelDiagnosticCodes.ContractIntegration"/>
    /// metadata errors, <see cref="DomainModelDiagnosticCodes.ContractOverloadAmbiguous"/>, or a flow code.
    /// </summary>
    internal static void ReportContractFinding(
        AnalysisContext context, Domain domain, Node finding, string code, string message) {
        if (!DiagnosticAllowanceMatch.TryConsume(context, domain, finding, code)) {
            context.ReportError(finding, message, code);
            return;
        }

        context.ReportWarning(finding, message, code);
        var tolerated = context.GetMetadata<ContractToleranceMetadata>(domain) ?? new ContractToleranceMetadata();
        context.SetMetadata(domain, tolerated.With(
            new ContractToleranceFact(code, DomainElementPath.Resolve(domain, finding), message)));
    }

    internal static string DescribeCandidates(IReadOnlyList<ContractEndpoint> candidates) =>
        candidates.Count switch {
            0 => "no endpoint",
            1 => $"endpoint '{candidates[0].Name}' ({candidates[0].PayloadType.TypeName})",
            _ => "endpoints " + string.Join(", ",
                candidates.Select(candidate => $"'{candidate.Name}' ({candidate.PayloadType.TypeName})")),
        };
}