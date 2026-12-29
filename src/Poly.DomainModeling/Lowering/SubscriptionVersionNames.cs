using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Deterministic member and column names for the per-transition subscription version an entity
/// increments whenever it dispatches a subscription hook. Both are needed by lowering (the private
/// field the generated action increments) and DbContext mapping (the column that persists it across
/// reloads); a suffix (<c>_subscriptionVersion2</c>, <c>SubscriptionVersion2</c>, …) is chosen only
/// when a declared or generated member/column already takes the default.
/// </summary>
public static class SubscriptionVersionNames {
    internal const string DefaultFieldName = DomainModuleLowering.SubscriptionVersionFieldName;
    internal const string DefaultColumnName = "SubscriptionVersion";

    /// <summary>The entity's private subscription-version field name, avoiding every generated CLR member.</summary>
    public static string FieldName(Entity entity) {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in entity.Properties)
            taken.Add(property.Name);
        foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(static stage => stage.Actions)))
            taken.Add(action.Name);
        foreach (var policy in entity.Policies
            .Concat(entity.Stages.SelectMany(static stage => stage.Policies))
            .Concat(entity.Actions.Concat(entity.Stages.SelectMany(static stage => stage.Actions)).SelectMany(static action => action.Policies)))
            taken.Add(policy.Name);

        taken.Add("Create");
        taken.Add("CurrentStage");
        if (entity.Properties.Any(static property => property.Constraints.OfType<Poly.DomainModeling.Ontology.Constraints.UniqueConstraint>().Any()))
            taken.Add("EnsureUnique");
        taken.Add("_notifyDepth");
        taken.Add("_automaticStageChain");
        foreach (var navigation in entity.Navigations) {
            var pascal = DomainTypeMapping.ToPascalCase(navigation.Name);
            var camel = DomainTypeMapping.ToCamelCase(pascal);
            taken.Add(pascal);
            taken.Add("_" + camel);
            taken.Add("Create" + pascal);
            taken.Add("Attach" + pascal);
        }
        // Subscription handlers and registries are derived from this entity's relationship and
        // stage names; reserve the fixed generated members too so a suffix never lands on one.
        taken.Add("InitializeSubscriptions");
        return NextFree(DefaultFieldName, taken);
    }

    /// <summary>The entity's subscription-version database column, avoiding every mapped column case-insensitively.</summary>
    public static string ColumnName(IEnumerable<string> takenColumns) {
        var taken = new HashSet<string>(takenColumns, StringComparer.OrdinalIgnoreCase);
        return NextFree(DefaultColumnName, taken);
    }

    private static string NextFree(string baseName, HashSet<string> taken) {
        if (!taken.Contains(baseName))
            return baseName;
        for (var suffix = 2; ; suffix++) {
            var candidate = baseName + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!taken.Contains(candidate))
                return candidate;
        }
    }
}
