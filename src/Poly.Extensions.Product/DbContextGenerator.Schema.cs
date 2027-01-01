using System.Globalization;
using System.Text;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Extensions.Storage;
using Poly.Interpretation;

namespace Poly.Extensions.Product;

// DbContextGenerator (Schema) — the physical schema facts the emitted DbContext creates, independent of
// relationship-config spelling, navigation visibility, or model annotations.
public sealed partial class DbContextGenerator {
    internal static bool IncludesOutbox(Domain domain) =>
        RuntimeAnalysisCache.Session(domain).Options.SubscriptionHooks.Any(hook =>
            hook.IsBoundary && string.Equals(hook.ProducerDomainName, domain.Name, StringComparison.Ordinal));

    internal static bool IncludesInbox(Domain domain) =>
        RuntimeAnalysisCache.Session(domain).Options.SubscriptionHooks.Any(hook =>
            hook.IsBoundary && string.Equals(hook.ConsumerDomainName, domain.Name, StringComparison.Ordinal));

    internal string SchemaIdInput() {
        var lines = new List<string>();
        var tables = new SortedSet<string>(StringComparer.Ordinal);
        var columns = new HashSet<(string Table, string Name)>();
        var checks = new HashSet<(string Table, string Name)>();
        var indexes = new List<SchemaIndex>();
        var foreignKeys = new List<SchemaForeignKey>();
        var joinPrimaryKeys = new List<(string Table, IReadOnlyList<string> Columns)>();
        var uniqueKeys = new HashSet<(string Table, string Name)>();

        void AddTable(string table) => tables.Add(table);

        void AddColumn(string table, string name, string clr, string sql, bool required,
            bool isEnum = false, string? maxLength = null, bool sentinel = false, string? defaultValue = null) {
            if (!columns.Add((table, name)))
                return;
            lines.Add($"column {table} {name} clr={clr} sql={sql} required={Bool(required)} enum={Bool(isEnum)} "
                + $"maxLength={maxLength ?? "-"} sentinel={Bool(sentinel)} default={defaultValue ?? "-"}");
        }

        void AddCheck(string table, string name, string sql) {
            if (!checks.Add((table, name)))
                return;
            lines.Add($"check {table} {name} sql={sql}");
        }

        void AddIndex(string table, string name, bool unique, IReadOnlyList<string> cols) {
            if (indexes.Any(index => string.Equals(index.Table, table, StringComparison.Ordinal)
                && string.Equals(index.Name, name, StringComparison.Ordinal)))
                return;
            indexes.Add(new SchemaIndex(table, name, unique, cols));
            lines.Add($"index {table} {name} unique={Bool(unique)} cols={string.Join(",", cols)}");
        }

        void AddUniqueKey(string table, string name, IReadOnlyList<string> cols) {
            if (!uniqueKeys.Add((table, name)))
                return;
            lines.Add($"unique-key {table} {name} cols={string.Join(",", cols)}");
        }

        var entityByName = _entities.ToDictionary(entity => entity.Name, StringComparer.Ordinal);
        var storeByName = _storageLookup;

        if (_usesIdentity)
            lines.Add("identity ApplicationUser AspNetUsers");
        foreach (var store in _storageModel.Entities) {
            var table = store.TableName;
            AddTable(table);
            var entity = entityByName[store.Name];

            if (UsesSharedActorKey(entity, store)) {
                lines.Add($"primary-key {table} PK_{table} cols={PrimaryKeyPropertyName(entity, store)}");
            }
            else {
                var shadowKey = ShadowKeyName(entity, store);
                AddColumn(table, shadowKey, "int", "INTEGER", required: true);
                lines.Add($"primary-key {table} PK_{table} cols={shadowKey}");
            }

            AddColumn(table, _versionProperty, "long", "INTEGER", required: true, defaultValue: "0");

            foreach (var column in store.Columns) {
                var physical = PhysicalColumnName(column);
                var defaultNode = DefaultValueNode(column);
                var defaultValue = defaultNode is null ? null : Render(defaultNode);
                AddColumn(table, physical, column.ClrTypeName, column.ColumnType, column.IsRequired,
                    isEnum: column.IsEnum,
                    maxLength: column.MaxLength?.ToString(CultureInfo.InvariantCulture),
                    sentinel: defaultNode is not null && NeedsSentinel(column),
                    defaultValue: defaultValue);
            }

            if (EntityProducesSubscriptionVersion(entity)) {
                var columnName = SubscriptionVersionNames.ColumnName(TakenColumnNames(entity, store));
                AddColumn(table, columnName, "long", "INTEGER", required: true);
            }

            if (store.HasStages && store.StagePropertyName is { } stageProperty) {
                AddColumn(table, stageProperty, store.StageEnumTypeName ?? StageEnumName.Default(entity.Name),
                    "INTEGER", required: true, isEnum: true);
            }

            if (!_dialect.IsProviderNeutral) {
                foreach (var column in store.Columns) {
                    if (column.IsRangeVerified && column.VerifiedRange is { } range
                        && (range.Min is not null || range.Max is not null))
                        AddCheck(table, _dialect.ConstraintName(table, column.ColumnName), CheckSql(column));
                    if (LengthCheckSql(column) is { } lengthSql)
                        AddCheck(table, _dialect.ConstraintName(table, column.ColumnName, "_length"), lengthSql);
                }
            }

            var primaryKeyProperty = PrimaryKeyPropertyName(entity, store);
            var primaryKeyIsSharedActor = UsesSharedActorKey(entity, store);
            foreach (var column in store.Columns.Where(static column => column.IsUnique)) {
                if (primaryKeyIsSharedActor && string.Equals(column.Name, primaryKeyProperty, StringComparison.Ordinal))
                    continue;
                var physical = PhysicalColumnName(column);
                AddIndex(table, $"IX_{table}_{physical}", unique: true, [physical]);
            }

            if (store.KeyIndex is { IsUnique: true } keyIndex
                && !(primaryKeyIsSharedActor && keyIndex.Columns.Count == 1
                    && string.Equals(keyIndex.Columns[0].Name, primaryKeyProperty, StringComparison.Ordinal))) {
                if (keyIndex.Columns.Count == 1 && !keyIndex.Columns[0].IsUnique) {
                    var physical = PhysicalColumnName(keyIndex.Columns[0]);
                    AddIndex(table, $"IX_{table}_{physical}", unique: true, [physical]);
                }
                else if (keyIndex.Columns.Count > 1) {
                    var physical = keyIndex.Columns.Select(PhysicalColumnName).ToList();
                    AddIndex(table, $"IX_{table}_{string.Join("_", physical)}", unique: true, physical);
                }
            }

            var directIndexProperties = new HashSet<string>(StringComparer.Ordinal);
            foreach (var relationship in entity.Navigations) {
                if (!DirectRelationshipFacts.IsCrossDomain(_domain, relationship)
                    || !DirectRelationshipFacts.TryGetDerivedProperty(_domain, relationship, analysis: null, out var property))
                    continue;
                var column = store.Columns.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                if (column is null
                    || !directIndexProperties.Add(property.Name)
                    || IsLeadingIndexCovered(entity, store, column, property.Name))
                    continue;
                var physical = PhysicalColumnName(column);
                AddIndex(table, $"IX_{table}_{physical}", unique: false, [physical]);
            }
        }

        foreach (var scoped in _storageModel.ScopedUniqueIndexes) {
            var entity = _entities.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, scoped.EntityName, StringComparison.Ordinal));
            if (entity is null || !storeByName.TryGetValue(entity.Name, out var store))
                continue;
            var indexColumns = scoped.Properties.Select(property => ResolvePhysicalColumn(store, property)).ToList();
            AddIndex(store.TableName, $"IX_{store.TableName}_{string.Join("_", indexColumns)}", unique: true, indexColumns);
        }

        foreach (var entity in _entities) {
            var store = GetStorageEntity(entity);
            foreach (var navigation in store.ReferenceNavigations.Concat(store.CollectionNavigations)) {
                if (!navigation.ConfiguresForeignKey || navigation.OnDelete is not { } onDelete)
                    continue;
                var dependentStore = navigation.IsCollection
                    ? storeByName[navigation.TargetEntityName]
                    : store;
                var principalStore = navigation.IsCollection
                    ? store
                    : storeByName[navigation.TargetEntityName];
                var provenScalar = !navigation.IsCollection
                    && navigation.ForeignKeyPropertyName is not null
                    && navigation.PrincipalKeyPropertyName is not null;
                string foreignKeyColumn;
                string principalColumn;
                if (provenScalar) {
                    foreignKeyColumn = ResolvePhysicalColumn(dependentStore, navigation.ForeignKeyPropertyName!);
                    principalColumn = ResolvePhysicalColumn(principalStore, navigation.PrincipalKeyPropertyName!);
                }
                else {
                    var keyName = ShadowFkTargetKeyName(navigation);
                    foreignKeyColumn = ShadowForeignKeyName(entity, navigation, keyName);
                    var principalEntity = entityByName[principalStore.Name];
                    if (UsesSharedActorKey(principalEntity, principalStore)) {
                        var principalKeyProperty = PrimaryKeyPropertyName(principalEntity, principalStore);
                        var principalKeyColumn = principalStore.Columns.First(column =>
                            string.Equals(column.Name, principalKeyProperty, StringComparison.Ordinal));
                        principalColumn = ResolvePhysicalColumn(principalStore, principalKeyProperty);
                        AddColumn(dependentStore.TableName, foreignKeyColumn,
                            principalKeyColumn.ClrTypeName, principalKeyColumn.ColumnType,
                            required: navigation.IsRequired,
                            isEnum: principalKeyColumn.IsEnum,
                            maxLength: principalKeyColumn.MaxLength?.ToString(CultureInfo.InvariantCulture));
                    }
                    else {
                        principalColumn = ShadowKeyName(principalEntity, principalStore);
                        AddColumn(dependentStore.TableName, foreignKeyColumn, "int", "INTEGER",
                            required: navigation.IsRequired);
                    }
                }

                var foreignKeyName = $"FK_{dependentStore.TableName}_{principalStore.TableName}_{foreignKeyColumn}";
                var uniqueRelation = !navigation.IsCollection
                    && navigation.InversePropertyName is not null
                    && !navigation.InverseIsCollection;
                var foreignKey = new SchemaForeignKey(
                    dependentStore.TableName, foreignKeyName, [foreignKeyColumn],
                    principalStore.TableName, [principalColumn], navigation.IsRequired, onDelete.ToString(), uniqueRelation);
                if (foreignKeys.Any(existing => string.Equals(existing.Table, foreignKey.Table, StringComparison.Ordinal)
                    && string.Equals(existing.Name, foreignKey.Name, StringComparison.Ordinal)))
                    continue;
                foreignKeys.Add(foreignKey);
                lines.Add($"foreign-key {foreignKey.Table} {foreignKey.Name} cols={string.Join(",", foreignKey.Columns)} "
                    + $"principal={foreignKey.PrincipalTable}({string.Join(",", foreignKey.PrincipalColumns)}) "
                    + $"required={Bool(foreignKey.Required)} delete={foreignKey.DeleteBehavior}");

                if (provenScalar) {
                    var principalEntity = entityByName[principalStore.Name];
                    var primaryKey = PrimaryKeyPropertyName(principalEntity, principalStore);
                    if (!string.Equals(navigation.PrincipalKeyPropertyName, primaryKey, StringComparison.Ordinal)) {
                        var alternateKeyName = $"AK_{principalStore.TableName}_{principalColumn}";
                        AddUniqueKey(principalStore.TableName, alternateKeyName, [principalColumn]);
                    }
                }
            }
        }

        AddManyToManyTables(storeByName, AddTable, AddColumn, lines, foreignKeys, joinPrimaryKeys);

        if (_includeOutbox) {
            const string table = SubscriptionOutboxFacts.TableName;
            AddTable(table);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.SubscriptionIdProperty, "string", "TEXT", true, 200);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.ConsumerDomainProperty, "string", "TEXT", true, 128);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.ConsumerEntityProperty, "string", "TEXT", true, 128);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.ConsumerStageProperty, "string", "TEXT", false, 128);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.RelationshipNameProperty, "string", "TEXT", true, 128);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.ProducerEntityProperty, "string", "TEXT", true, 100);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.ProducerKeyProperty, "string", "TEXT", true, 128);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.ProducerVersionProperty, "long", "INTEGER", true, null);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.IdempotencyKeyProperty, "string", "TEXT", true, 512);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.CarriedFieldsJsonProperty, "string", "TEXT", true, null);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.HopProperty, "int", "INTEGER", true, null);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.DeliveredProperty, "bool", "INTEGER", true, null);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.DeadLetteredProperty, "bool", "INTEGER", true, null);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.AttemptsProperty, "int", "INTEGER", true, null);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.LastErrorProperty, "string", "TEXT", false, 2048);
            string[] keyColumns = [
                SubscriptionOutboxFacts.SubscriptionIdProperty,
                SubscriptionOutboxFacts.ProducerEntityProperty,
                SubscriptionOutboxFacts.ProducerKeyProperty,
                SubscriptionOutboxFacts.ProducerVersionProperty,
            ];
            lines.Add($"primary-key {table} PK_{table} cols={string.Join(",", keyColumns)}");
            string[] indexColumns = [
                SubscriptionOutboxFacts.SubscriptionIdProperty,
                SubscriptionOutboxFacts.ProducerEntityProperty,
                SubscriptionOutboxFacts.DeliveredProperty,
                SubscriptionOutboxFacts.DeadLetteredProperty,
                SubscriptionOutboxFacts.ProducerKeyProperty,
                SubscriptionOutboxFacts.ProducerVersionProperty,
            ];
            AddIndex(table, $"IX_{table}_{string.Join("_", indexColumns)}", unique: false, indexColumns);
        }

        if (_includeInbox) {
            const string table = SubscriptionOutboxFacts.InboxTableName;
            AddTable(table);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.IdempotencyKeyProperty, "string", "TEXT", true, 512);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.SubscriptionIdProperty, "string", "TEXT", true, 200);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.ProducerEntityProperty, "string", "TEXT", true, 100);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.ProducerKeyProperty, "string", "TEXT", true, 128);
            AddOutboxColumn(AddColumn, table, SubscriptionOutboxFacts.ProducerVersionProperty, "long", "INTEGER", true, null);
            lines.Add($"primary-key {table} PK_{table} cols={SubscriptionOutboxFacts.IdempotencyKeyProperty}");
        }

        AddAutomaticIndexes(indexes, foreignKeys, joinPrimaryKeys, lines);

        var emittedEnums = new HashSet<string>(StringComparer.Ordinal);
        foreach (var store in _storageModel.Entities) {
            foreach (var column in store.Columns.Where(static column => column.IsEnum)) {
                if (!emittedEnums.Add(column.DomainType))
                    continue;
                if (DomainEnums.ByName(_domain).TryGetValue(column.DomainType, out var enumType))
                    lines.Add($"enum {enumType.Name}: {Ordinals(enumType.MemberNames)}");
            }
            if (store.HasStages && store.StageEnumTypeName is { } stageEnum) {
                if (entityByName[store.Name] is { } entity && emittedEnums.Add(stageEnum))
                    lines.Add($"stage-enum {stageEnum}: {Ordinals(entity.Stages.Select(stage => stage.Name))}");
            }
        }

        lines.Sort(StringComparer.Ordinal);
        var input = new StringBuilder("poly-schema-id/2\n");
        foreach (var table in tables)
            input.Append("table ").Append(table).Append('\n');
        foreach (var line in lines)
            input.Append(line).Append('\n');
        return input.ToString();
    }

    private static string Bool(bool value) => value ? "true" : "false";

    private static string Ordinals(IEnumerable<string> members) =>
        string.Join(",", members.Select((member, ordinal) => $"{member}={ordinal}"));

    private string PhysicalColumnName(StorageColumn column) =>
        string.Equals(column.ColumnName, column.Name, StringComparison.Ordinal)
            ? DomainTypeMapping.ToPascalCase(column.Name)
            : column.ColumnName;

    private string ResolvePhysicalColumn(StorageEntity store, string propertyName) {
        var column = store.Columns.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, propertyName, StringComparison.Ordinal))
            ?? store.Columns.FirstOrDefault(candidate =>
                string.Equals(DomainTypeMapping.ToPascalCase(candidate.Name), DomainTypeMapping.ToPascalCase(propertyName), StringComparison.Ordinal));
        return column is null ? propertyName : PhysicalColumnName(column);
    }

    private string Render(Node node) =>
        new CSharpWriter(
                DomainSessionEmitExtensions.MemberNameMap(_domain), CSharpEmit.CSharpNamespace(_domain),
                CSharpEmit.DomainTypeNames(_domain))
            .Write(node).Trim().Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static void AddOutboxColumn(System.Action<string, string, string, string, bool, bool, string?, bool, string?> addColumn,
        string table, string name, string clr, string sql, bool required, int? maxLength) =>
        addColumn(table, name, clr, sql, required, false,
            maxLength?.ToString(CultureInfo.InvariantCulture), false, null);

    private void AddManyToManyTables(
        Dictionary<string, StorageEntity> storeByName,
        System.Action<string> addTable,
        System.Action<string, string, string, string, bool, bool, string?, bool, string?> addColumn,
        List<string> lines,
        List<SchemaForeignKey> foreignKeys,
        List<(string Table, IReadOnlyList<string> Columns)> joinPrimaryKeys) {
        var groups = new Dictionary<(string First, string Second), List<(string Owner, StorageNavigation Navigation)>>();
        foreach (var store in _storageModel.Entities) {
            foreach (var navigation in store.CollectionNavigations.Where(IsSkipNavigation)) {
                var left = store.Name;
                var right = navigation.TargetEntityName;
                var key = string.CompareOrdinal(left, right) <= 0 ? (left, right) : (right, left);
                if (!groups.TryGetValue(key, out var group))
                    groups[key] = group = [];
                group.Add((store.Name, navigation));
            }
        }
        foreach (var (pair, navigations) in groups) {
            if (navigations.All(navigation => !navigation.Navigation.IsEmitted))
                continue;
            if (!storeByName.TryGetValue(pair.First, out var firstStore)
                || !storeByName.TryGetValue(pair.Second, out var secondStore))
                continue;
            var join = ResolveManyToManyJoin(navigations[0].Navigation);
            if (join is null)
                continue;
            var table = join.JoinName;
            addTable(table);
            var firstKey = join.FirstKey;
            var secondKey = join.SecondKey;
            var firstColumn = join.FirstColumn;
            var secondColumn = join.SecondColumn;
            var firstKeyColumn = firstStore.Columns.FirstOrDefault(column =>
                string.Equals(column.Name, firstKey, StringComparison.Ordinal));
            var secondKeyColumn = secondStore.Columns.FirstOrDefault(column =>
                string.Equals(column.Name, secondKey, StringComparison.Ordinal));
            addColumn(table, firstColumn,
                firstKeyColumn?.ClrTypeName ?? "int", firstKeyColumn?.ColumnType ?? "INTEGER",
                true, firstKeyColumn?.IsEnum ?? false,
                firstKeyColumn?.MaxLength?.ToString(CultureInfo.InvariantCulture), false, null);
            addColumn(table, secondColumn,
                secondKeyColumn?.ClrTypeName ?? "int", secondKeyColumn?.ColumnType ?? "INTEGER",
                true, secondKeyColumn?.IsEnum ?? false,
                secondKeyColumn?.MaxLength?.ToString(CultureInfo.InvariantCulture), false, null);
            lines.Add($"primary-key {table} PK_{table} cols={firstColumn},{secondColumn}");
            joinPrimaryKeys.Add((table, [firstColumn, secondColumn]));
            var firstPrincipalColumn = firstKeyColumn is null
                ? firstKey
                : ResolvePhysicalColumn(firstStore, firstKey);
            var secondPrincipalColumn = secondKeyColumn is null
                ? secondKey
                : ResolvePhysicalColumn(secondStore, secondKey);
            var firstForeignKey = new SchemaForeignKey(
                table, $"FK_{table}_{firstStore.TableName}_{firstColumn}", [firstColumn],
                firstStore.TableName, [firstPrincipalColumn], true, StorageDeleteBehavior.Cascade.ToString(), false);
            var secondForeignKey = new SchemaForeignKey(
                table, $"FK_{table}_{secondStore.TableName}_{secondColumn}", [secondColumn],
                secondStore.TableName, [secondPrincipalColumn], true, StorageDeleteBehavior.Cascade.ToString(), false);
            foreignKeys.Add(firstForeignKey);
            foreignKeys.Add(secondForeignKey);
            lines.Add($"foreign-key {firstForeignKey.Table} {firstForeignKey.Name} cols={firstColumn} "
                + $"principal={firstForeignKey.PrincipalTable}({firstPrincipalColumn}) required=true delete=Cascade");
            lines.Add($"foreign-key {secondForeignKey.Table} {secondForeignKey.Name} cols={secondColumn} "
                + $"principal={secondForeignKey.PrincipalTable}({secondPrincipalColumn}) required=true delete=Cascade");
        }
    }

    private void AddAutomaticIndexes(
        List<SchemaIndex> indexes,
        List<SchemaForeignKey> foreignKeys,
        List<(string Table, IReadOnlyList<string> Columns)> joinPrimaryKeys,
        List<string> lines) {
        foreach (var foreignKey in foreignKeys) {
            if (indexes.Any(index => string.Equals(index.Table, foreignKey.Table, StringComparison.Ordinal)
                && StartsWith(index.Columns, foreignKey.Columns)))
                continue;
            if (joinPrimaryKeys.Any(key => string.Equals(key.Table, foreignKey.Table, StringComparison.Ordinal)
                && StartsWith(key.Columns, foreignKey.Columns)))
                continue;
            var name = $"IX_{foreignKey.Table}_{string.Join("_", foreignKey.Columns)}";
            if (indexes.Any(index => string.Equals(index.Table, foreignKey.Table, StringComparison.Ordinal)
                && string.Equals(index.Name, name, StringComparison.Ordinal)))
                continue;
            indexes.Add(new SchemaIndex(foreignKey.Table, name, foreignKey.Unique, foreignKey.Columns));
            lines.Add($"index {foreignKey.Table} {name} unique={Bool(foreignKey.Unique)} cols={string.Join(",", foreignKey.Columns)}");
        }
    }

    private static bool StartsWith(IReadOnlyList<string> columns, IReadOnlyList<string> prefix) {
        if (prefix.Count > columns.Count)
            return false;
        for (var i = 0; i < prefix.Count; i++)
            if (!string.Equals(columns[i], prefix[i], StringComparison.Ordinal))
                return false;
        return true;
    }

    private static bool IsSkipNavigation(StorageNavigation navigation) =>
        navigation.IsCollection
        && (navigation.InverseIsCollection
            || (navigation.InversePropertyName is null
                && navigation.Source.Cardinality == RelationshipCardinality.ManyToMany));

    private sealed record SchemaIndex(string Table, string Name, bool Unique, IReadOnlyList<string> Columns);
    private sealed record SchemaForeignKey(
        string Table, string Name, IReadOnlyList<string> Columns,
        string PrincipalTable, IReadOnlyList<string> PrincipalColumns,
        bool Required, string DeleteBehavior, bool Unique);
}
