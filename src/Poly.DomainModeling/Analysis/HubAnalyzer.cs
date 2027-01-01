using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Validates realtime hub declarations: composition-only (non-persistent, <c>uses http</c>), unique
/// hub/group/method names, group-key and notice-field bindings, notice producer actions, the
/// generated presence shape, and modeled principal-only actor policy requirements (#1504 slice 6b).
/// </summary>
internal sealed class HubAnalyzer : INodeAnalyzer {
    public const string Id = "DomainHubAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(EntityStructureMetadata), typeof(ActorAuthorizationMetadata)];
    public IReadOnlyList<Type> Produces => [];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is Domain domain)
            ValidateDomain(context, domain);
    }

    private static void ValidateDomain(AnalysisContext context, Domain domain) {
        if (domain.Hubs.Count == 0)
            return;
        var nonPersistent = !domain.Extensions.Any(id =>
            id is "storage" or "persistence" or "sqlite" or "sqlserver" or "mysql");
        var http = domain.Extensions.Contains("http", StringComparer.Ordinal);
        var hubNames = domain.Types.Select(type => type.Name)
            .Concat(domain.Views.Select(view => view.Name))
            .Concat(domain.Functions.Select(function => function.Name))
            .ToHashSet(StringComparer.Ordinal);
        var hubPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hub in domain.Hubs) {
            if (!hubNames.Add(hub.Name))
                Report(context, domain, $"Hub name '{hub.Name}' duplicates another domain declaration.", DomainModelDiagnosticCodes.HubInvalid);
            if (!nonPersistent)
                Report(context, domain, $"Hub '{hub.Name}' is declared in a domain that loads storage or a storage vendor; realtime hubs require a non-persistent composition domain.", DomainModelDiagnosticCodes.HubInvalid);
            if (!http)
                Report(context, domain, $"Hub '{hub.Name}' is declared without 'uses http'; realtime hubs require the HTTP composition domain.", DomainModelDiagnosticCodes.HubInvalid);
            if (string.IsNullOrEmpty(hub.Path) || hub.Path[0] != '/' || hub.Path.Contains('{') || hub.Path.Contains('}'))
                Report(context, domain, $"Hub '{hub.Name}' route path must start with '/' and contain no placeholders.", DomainModelDiagnosticCodes.HubInvalid);
            else if (!hubPaths.TryAdd(hub.Path, hub.Name))
                Report(context, domain, $"Hub '{hub.Name}' repeats hub path '{hub.Path}' already mapped by hub '{hubPaths[hub.Path]}'.", DomainModelDiagnosticCodes.HubInvalid);

            if (hub.Requires.Count > 1)
                Report(context, hub.Requires[1],
                    $"Hub '{hub.Name}' declares more than one hub-level require; declare one hub-level policy and put additional policies on the subscribe/unsubscribe or presence statement.",
                    DomainModelDiagnosticCodes.HubInvalidPolicy);
            ValidateHubRequires(context, domain, hub.Name, "hub", hub.Requires);

            var groups = new Dictionary<string, HubGroup>(StringComparer.Ordinal);
            foreach (var group in hub.Groups) {
                if (!groups.TryAdd(group.Name, group))
                    Report(context, domain, $"Hub '{hub.Name}' declares group '{group.Name}' more than once.", DomainModelDiagnosticCodes.HubInvalid);
                if (string.IsNullOrWhiteSpace(group.KeyField) || !IsIdentifier(group.KeyField))
                    Report(context, domain, $"Hub '{hub.Name}' group '{group.Name}' has invalid key field '{group.KeyField}'.", DomainModelDiagnosticCodes.HubInvalid);
                if (!IsScalarOrEnum(domain, group.KeyType.TypeName))
                    Report(context, domain, $"Hub '{hub.Name}' group '{group.Name}' key type '{group.KeyType.TypeName}' is not a scalar or enum type.", DomainModelDiagnosticCodes.HubInvalid);
            }

            var methodNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var subscription in hub.Subscriptions) {
                if (!methodNames.Add(subscription.Name))
                    Report(context, domain, $"Hub '{hub.Name}' declares hub method '{subscription.Name}' more than once.", DomainModelDiagnosticCodes.HubInvalid);
                ValidateFieldList(context, domain, hub, $"method '{subscription.Name}'", subscription.Parameters);
                ValidateHubRequires(context, domain, hub.Name, $"method '{subscription.Name}'", subscription.Requires);
                if (!groups.TryGetValue(subscription.GroupName, out var group)) {
                    Report(context, domain, $"Hub '{hub.Name}' method '{subscription.Name}' targets undeclared group '{subscription.GroupName}'.", DomainModelDiagnosticCodes.HubUnknownGroup);
                }
                else {
                    ValidateGroupKey(context, domain, hub, subscription.GroupName, group, subscription.KeyField, subscription.Parameters);
                }
            }

            var noticeNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var notice in hub.Notices) {
                if (!noticeNames.Add(notice.Name))
                    Report(context, domain, $"Hub '{hub.Name}' declares notice '{notice.Name}' more than once.", DomainModelDiagnosticCodes.HubInvalid);
                ValidateFieldList(context, domain, hub, $"notice '{notice.Name}'", notice.Fields);
                HubGroup? group = null;
                if (!groups.TryGetValue(notice.GroupName, out group))
                    Report(context, domain, $"Hub '{hub.Name}' notice '{notice.Name}' targets undeclared group '{notice.GroupName}'.", DomainModelDiagnosticCodes.HubUnknownGroup);
                else
                    ValidateGroupKey(context, domain, hub, notice.GroupName, group, notice.KeyField, notice.Fields);
                ValidateNoticeAction(context, domain, hub, notice);
            }

            if (hub.Presence is { } presence) {
                if (noticeNames.Contains("Presence"))
                    Report(context, domain, $"Hub '{hub.Name}' notice 'Presence' collides with the generated presence push.", DomainModelDiagnosticCodes.HubInvalid);
                foreach (var generated in new[] { "Join", "SetProposing", "Leave", "GetPresence" }) {
                    if (methodNames.Contains(generated))
                        Report(context, domain, $"Hub '{hub.Name}' subscription method '{generated}' collides with the generated presence method.", DomainModelDiagnosticCodes.HubInvalid);
                }
                if (!IsIdentifier(presence.Name))
                    Report(context, domain, $"Hub '{hub.Name}' presence type name '{presence.Name}' is not a valid identifier.", DomainModelDiagnosticCodes.HubPresenceShape);
                else if (!hubNames.Add(presence.Name))
                    Report(context, domain, $"Hub '{hub.Name}' presence type '{presence.Name}' duplicates another domain declaration.", DomainModelDiagnosticCodes.HubInvalid);
                ValidateFieldList(context, domain, hub, $"presence '{presence.Name}'", presence.Fields);
                if (!groups.TryGetValue(presence.GroupName, out var group))
                    Report(context, domain, $"Hub '{hub.Name}' presence targets undeclared group '{presence.GroupName}'.", DomainModelDiagnosticCodes.HubUnknownGroup);
                else
                    ValidateGroupKey(context, domain, hub, presence.GroupName, group, presence.KeyField, presence.Fields);
                ValidatePresenceShape(context, domain, hub, presence);
                ValidateHubRequires(context, domain, hub.Name, $"presence '{presence.Name}'", presence.Requires);
            }
        }
    }

    private static void ValidateHubRequires(
        AnalysisContext context,
        Domain domain,
        string hubName,
        string owner,
        IReadOnlyList<QualifiedPolicyReference> requires) {
        if (requires.Count == 0)
            return;
        var entities = domain.Types.OfType<Entity>()
            .GroupBy(entity => entity.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var classifications = context.GetMetadata<ActorAuthorizationMetadata>(domain)?.Policies ?? [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in requires) {
            var label = $"{reference.EntityName}.{reference.PolicyName}";
            if (!seen.Add(label)) {
                Report(context, reference,
                    $"Hub '{hubName}' {owner} repeats required policy '{label}'.",
                    DomainModelDiagnosticCodes.HubInvalidPolicy);
                continue;
            }
            if (!entities.TryGetValue(reference.EntityName, out var target)) {
                Report(context, reference,
                    $"Hub '{hubName}' {owner} requires '{label}', which names no entity in domain '{domain.Name}'.",
                    DomainModelDiagnosticCodes.HubInvalidPolicy);
                continue;
            }
            if (target.Actor is null) {
                Report(context, reference,
                    $"Hub '{hubName}' {owner} requires '{label}', but '{target.Name}' is not an actor.",
                    DomainModelDiagnosticCodes.HubInvalidPolicy);
                continue;
            }
            if (!target.Policies.Any(candidate => !candidate.IsInlineGuard
                    && string.Equals(candidate.Name, reference.PolicyName, StringComparison.Ordinal))) {
                Report(context, reference,
                    $"Hub '{hubName}' {owner} requires '{label}', which is not an entity-level inline policy on actor '{target.Name}'.",
                    DomainModelDiagnosticCodes.HubInvalidPolicy);
                continue;
            }
            var classification = classifications.FirstOrDefault(candidate =>
                string.Equals(candidate.EntityName, reference.EntityName, StringComparison.Ordinal)
                && string.Equals(candidate.PolicyName, reference.PolicyName, StringComparison.Ordinal));
            if (classification is null) {
                Report(context, reference,
                    $"Hub '{hubName}' {owner} requires '{label}', which is not an actor policy: it never reads 'actor'.",
                    DomainModelDiagnosticCodes.HubInvalidPolicy);
                continue;
            }
            if (classification.Kind != ActorPolicyKind.PrincipalOnly) {
                Report(context, reference,
                    $"Hub '{hubName}' {owner} requires '{label}', which reads entity state; hub requirements must be principal-only policies (roles, claims, actor.Id).",
                    DomainModelDiagnosticCodes.HubInvalidPolicy);
            }
        }
    }

    private static void ValidateGroupKey(
        AnalysisContext context,
        Domain domain,
        DomainHub hub,
        string groupName,
        HubGroup group,
        string keyField,
        IReadOnlyList<HubField> fields) {
        if (!string.Equals(group.KeyField, keyField, StringComparison.Ordinal)) {
            Report(context, domain,
                $"Hub '{hub.Name}' references group '{groupName}' with key field '{keyField}', but the group declares key field '{group.KeyField}'.",
                DomainModelDiagnosticCodes.HubUnknownField);
            return;
        }
        var field = fields.FirstOrDefault(candidate => string.Equals(candidate.Name, keyField, StringComparison.Ordinal));
        if (field is null) {
            Report(context, domain,
                $"Hub '{hub.Name}' statement targets group '{groupName}' but declares no field '{keyField}'.",
                DomainModelDiagnosticCodes.HubUnknownField);
            return;
        }
        if (!string.Equals(field.Type.TypeName, group.KeyType.TypeName, StringComparison.Ordinal))
            Report(context, domain,
                $"Hub '{hub.Name}' field '{field.Name}' type '{field.Type.TypeName}' does not match group '{groupName}' key type '{group.KeyType.TypeName}'.",
                DomainModelDiagnosticCodes.HubUnknownField);
    }

    private static void ValidateFieldList(
        AnalysisContext context,
        Domain domain,
        DomainHub hub,
        string owner,
        IReadOnlyList<HubField> fields) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (fields.Count == 0)
            Report(context, domain, $"Hub '{hub.Name}' {owner} must declare at least one field.", DomainModelDiagnosticCodes.HubInvalid);
        foreach (var field in fields) {
            if (!names.Add(field.Name))
                Report(context, domain, $"Hub '{hub.Name}' {owner} declares field '{field.Name}' more than once.", DomainModelDiagnosticCodes.HubInvalid);
            if (field.Type.Issue is { } issue)
                Report(context, domain, $"Hub '{hub.Name}' {owner} field '{field.Name}': {issue.Message}", issue.Code);
            else if (!IsKnownFieldType(domain, field.Type.TypeName))
                Report(context, domain, $"Hub '{hub.Name}' {owner} field '{field.Name}' has unknown type '{field.Type.TypeName}'.", DomainModelDiagnosticCodes.HubUnknownField);
        }
    }

    private static bool IsKnownFieldType(Domain domain, string typeName) =>
        ContractValueShape.IsBuiltInClrType(typeName)
        || domain.Types.OfType<EnumType>().Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || domain.Types.OfType<ValueType>().Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || domain.ImportedContracts.Any(contract =>
            contract.Enums.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
            || contract.Types.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
            || contract.EntityKeys.Any(key => string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal)));

    private static void ValidateNoticeAction(AnalysisContext context, Domain domain, DomainHub hub, HubNotice notice) {
        var entity = domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, notice.AfterEntity, StringComparison.Ordinal));
        Action? action = null;
        if (entity is not null) {
            action = entity.Actions.Concat(entity.InitialStage?.Actions ?? [])
                .FirstOrDefault(candidate => string.Equals(candidate.Name, notice.AfterAction, StringComparison.Ordinal)
                    && candidate.Route is not null);
        }
        if (entity is null || action is null) {
            Report(context, domain,
                $"Hub '{hub.Name}' notice '{notice.Name}' is emitted after '{notice.AfterEntity}.{notice.AfterAction}', which is not a routed action on this composition domain.",
                DomainModelDiagnosticCodes.HubUnknownAction);
            return;
        }

        DomainView? responseView = null;
        if (action.Result.Members.Count > 0) {
            var resultType = action.Result.Members[0].Type.TypeName;
            responseView = domain.Views.FirstOrDefault(view =>
                string.Equals(view.Name, resultType, StringComparison.Ordinal));
        }
        var createSlots = context.GetStructure(entity)?.CreateSlots
            .Where(slot => slot.Kind == CreateSlotKind.Required && slot.Default is null)
            .ToList() ?? [];
        foreach (var field in notice.Fields) {
            string? boundType = null;
            var parameter = action.Parameters.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, field.Name, StringComparison.OrdinalIgnoreCase));
            if (parameter is not null) {
                boundType = parameter.Type.TypeName;
            }
            else {
                var slot = createSlots.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, field.Name, StringComparison.OrdinalIgnoreCase));
                if (slot is not null)
                    boundType = slot.Type.TypeName;
                else if (responseView is not null
                    && TryResolveViewFieldType(domain, responseView, field.Name, out var viewFieldType))
                    boundType = viewFieldType;
            }
            if (boundType is null) {
                Report(context, domain,
                    $"Hub '{hub.Name}' notice '{notice.Name}' field '{field.Name}' binds no parameter or response-view field of '{notice.AfterEntity}.{notice.AfterAction}'.",
                    DomainModelDiagnosticCodes.HubUnknownField);
            }
            else if (!TypesMatch(field.Type.TypeName, boundType)) {
                Report(context, domain,
                    $"Hub '{hub.Name}' notice '{notice.Name}' field '{field.Name}' type '{field.Type.TypeName}' does not match bound type '{boundType}'.",
                    DomainModelDiagnosticCodes.HubUnknownField);
            }
        }
    }

    private static bool TryResolveViewFieldType(Domain domain, DomainView view, string fieldName, out string typeName) {
        var viewField = view.Fields.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, fieldName, StringComparison.OrdinalIgnoreCase));
        if (viewField is null) {
            typeName = "";
            return false;
        }
        var source = view.Sources.FirstOrDefault(candidate => string.Equals(candidate.Name, viewField.SourceName, StringComparison.Ordinal));
        if (source is null) {
            typeName = "";
            return false;
        }
        foreach (var contract in domain.ImportedContracts) {
            var surface = contract.EntitySurfaces.FirstOrDefault(candidate =>
                string.Equals(candidate.Entity, source.Entity, StringComparison.Ordinal));
            var exported = surface?.Fields.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, viewField.FieldName, StringComparison.Ordinal));
            if (exported is not null) {
                typeName = exported.TypeName;
                return true;
            }
            var key = contract.EntityKeys.FirstOrDefault(candidate =>
                string.Equals(candidate.Entity, source.Entity, StringComparison.Ordinal));
            var keyField = key?.KeyFields.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, viewField.FieldName, StringComparison.Ordinal));
            if (keyField is not null) {
                typeName = keyField.TypeName;
                return true;
            }
        }
        typeName = "";
        return false;
    }

    private static bool TypesMatch(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal)
        || string.Equals(ContractValueShape.ClrTypeName(left), ContractValueShape.ClrTypeName(right), StringComparison.Ordinal);

    private static void ValidatePresenceShape(AnalysisContext context, Domain domain, DomainHub hub, HubPresence presence) {
        if (presence.Fields.Count != 3
            || presence.Fields.Count(field => string.Equals(field.Name, presence.KeyField, StringComparison.Ordinal)) != 1
            || presence.Fields.FirstOrDefault(field => string.Equals(field.Name, "actorName", StringComparison.Ordinal)) is not { } actor
            || !string.Equals(actor.Type.TypeName, "Text", StringComparison.Ordinal)
            || presence.Fields.FirstOrDefault(field => string.Equals(field.Name, "proposing", StringComparison.Ordinal)) is not { } proposing
            || !string.Equals(proposing.Type.TypeName, "Boolean", StringComparison.Ordinal)) {
            Report(context, domain,
                $"Hub '{hub.Name}' presence '{presence.Name}' must declare exactly the group key field plus actorName: Text and proposing: Boolean.",
                DomainModelDiagnosticCodes.HubPresenceShape);
        }
        if (string.Equals(presence.KeyField, "actorName", StringComparison.OrdinalIgnoreCase)
            || string.Equals(presence.KeyField, "proposing", StringComparison.OrdinalIgnoreCase)
            || string.Equals(presence.KeyField, "connectionId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(presence.KeyField, "group", StringComparison.OrdinalIgnoreCase)
            || string.Equals(presence.KeyField, "entries", StringComparison.OrdinalIgnoreCase)
            || string.Equals(presence.KeyField, "exception", StringComparison.OrdinalIgnoreCase)) {
            Report(context, domain,
                $"Hub '{hub.Name}' presence '{presence.Name}' key field '{presence.KeyField}' collides with a generated presence identifier; rename the key field.",
                DomainModelDiagnosticCodes.HubPresenceShape);
        }
    }

    private static bool IsScalarOrEnum(Domain domain, string typeName) =>
        ContractValueShape.IsBuiltInClrType(typeName)
        || domain.Types.OfType<EnumType>().Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || domain.ImportedContracts.Any(contract => contract.Enums.Any(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal)));

    private static bool IsIdentifier(string? text) {
        if (string.IsNullOrEmpty(text))
            return false;
        if (!char.IsLetter(text[0]) && text[0] != '_')
            return false;
        for (var i = 1; i < text.Length; i++) {
            if (!char.IsLetterOrDigit(text[i]) && text[i] != '_')
                return false;
        }
        return true;
    }

    private static void Report(AnalysisContext context, Domain domain, string message, string code) =>
        context.ReportError(domain, message, code);

    private static void Report(AnalysisContext context, Node node, string message, string code) =>
        context.ReportError(node, message, code);
}
