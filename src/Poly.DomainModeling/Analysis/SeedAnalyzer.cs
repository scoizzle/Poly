using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;

using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Validates modeled seed blocks: local persistent entities only, unique natural keys over scalar
/// create slots, literal values matching slot types, required create slots supplied, references to
/// records in the same block, no duplicate natural keys, and an acyclic record dependency graph.
/// </summary>
internal sealed class SeedAnalyzer : INodeAnalyzer {
    public const string Id = "DomainSeedAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(EntityStructureMetadata)];
    public IReadOnlyList<Type> Produces => [];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is Domain domain)
            ValidateDomain(context, domain);
    }

    private sealed record ValidatedRecord(
        int Index,
        SeedRecord Record,
        Entity Entity,
        Dictionary<string, SeedValue> Values,
        List<int> Dependencies);

    private static void ValidateDomain(AnalysisContext context, Domain domain) {
        if (domain.Seeds.Count == 0)
            return;
        var vendor = CommitBoundaryFacts.VendorOf(domain);
        var declared = domain.Types.Select(type => type.Name)
            .Concat(domain.Views.Select(view => view.Name))
            .Concat(domain.Hubs.Select(hub => hub.Name))
            .Concat(domain.Ports.Select(port => port.Name))
            .Concat(domain.Functions.Select(function => function.Name))
            .Concat(domain.ImportedContracts.Select(contract => contract.Name))
            .ToHashSet(StringComparer.Ordinal);
        var naturalKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var seed in domain.Seeds) {
            if (!declared.Add(seed.Name)) {
                Report(context, domain,
                    $"Seed '{seed.Name}' duplicates another domain declaration.",
                    DomainModelDiagnosticCodes.SeedInvalid);
            }
            if (vendor is not ("sqlite" or "sqlserver")) {
                Report(context, domain,
                    vendor is null
                        ? $"Seed '{seed.Name}' is declared in a domain without a concrete storage vendor; seeds require sqlite or sqlserver so the composition host can seed inside a transaction."
                        : $"Seed '{seed.Name}' is declared in a domain using vendor '{vendor}'; the composition host seeds only sqlite or sqlserver domains.",
                    DomainModelDiagnosticCodes.SeedInvalid);
            }
            if (seed.Records.Count == 0) {
                Report(context, domain,
                    $"Seed '{seed.Name}' declares no records.",
                    DomainModelDiagnosticCodes.SeedInvalid);
                continue;
            }
            ValidateSeed(context, domain, seed, naturalKeys);
        }
    }

    private static void ValidateSeed(
        AnalysisContext context,
        Domain domain,
        DomainSeed seed,
        Dictionary<string, string> seenNaturalKeys) {
        var entities = domain.Types.OfType<Entity>()
            .ToDictionary(entity => entity.Name, StringComparer.Ordinal);
        var actorReach = new ActorReach(domain, context);
        var records = new List<ValidatedRecord>();
        for (var index = 0; index < seed.Records.Count; index++) {
            var record = seed.Records[index];
            if (!entities.TryGetValue(record.Entity, out var entity)) {
                Report(context, domain,
                    $"Seed '{seed.Name}' record {index + 1} targets unknown local entity '{record.Entity}'.",
                    DomainModelDiagnosticCodes.SeedUnknownEntityOrField);
                continue;
            }
            var structure = context.GetStructure(entity);
            if (structure is null)
                continue;
            if (actorReach.CreateReadsActor(entity)) {
                Report(context, domain,
                    $"Seed '{seed.Name}' record '{record.Entity}' creates an entity whose create reads 'actor'; seeding runs with no operation principal.",
                    DomainModelDiagnosticCodes.SeedReadsActor);
            }
            var slots = structure.CreateSlots
                .Where(slot => slot.Kind is not (CreateSlotKind.Generated or CreateSlotKind.ActionInitialized))
                .ToList();
            var slotsByName = slots.ToDictionary(slot => slot.Name, StringComparer.Ordinal);
            var properties = entity.Properties.ToDictionary(property => property.Name, StringComparer.Ordinal);

            if (record.NaturalKey.Count == 0) {
                Report(context, domain,
                    $"Seed '{seed.Name}' record '{record.Entity}' declares no natural key fields.",
                    DomainModelDiagnosticCodes.SeedInvalid);
            }
            var naturalSeen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var keyField in record.NaturalKey) {
                if (!naturalSeen.Add(keyField)) {
                    Report(context, domain,
                        $"Seed '{seed.Name}' record '{record.Entity}' declares natural key field '{keyField}' more than once.",
                        DomainModelDiagnosticCodes.SeedInvalid);
                }
                if (!properties.TryGetValue(keyField, out var property)) {
                    Report(context, domain,
                        $"Seed '{seed.Name}' record '{record.Entity}' natural key field '{keyField}' is not a property of '{record.Entity}'.",
                        DomainModelDiagnosticCodes.SeedUnknownEntityOrField);
                    continue;
                }
                if (!IsSupportedScalarType(domain, property.Type.TypeName)) {
                    Report(context, domain,
                        $"Seed '{seed.Name}' record '{record.Entity}' natural key field '{keyField}' type '{property.Type.TypeName}' is not a supported scalar type.",
                        DomainModelDiagnosticCodes.SeedValueMismatch);
                }
                var uniqueKey = property.Constraints.OfType<UniqueConstraint>().Any()
                    || (entity.KeyProperties.Count > 0
                        && entity.KeyProperties.All(candidate => record.NaturalKey.Contains(candidate, StringComparer.Ordinal)));
                if (!uniqueKey) {
                    Report(context, domain,
                        $"Seed '{seed.Name}' record '{record.Entity}' natural key field '{keyField}' is not unique on '{record.Entity}'; mark it unique or use the entity key.",
                        DomainModelDiagnosticCodes.SeedInvalid);
                }
            }

            var values = new Dictionary<string, SeedValue>(StringComparer.Ordinal);
            foreach (var field in record.Fields) {
                if (!values.TryAdd(field.Name, field.Value)) {
                    Report(context, domain,
                        $"Seed '{seed.Name}' record '{record.Entity}' sets field '{field.Name}' more than once.",
                        DomainModelDiagnosticCodes.SeedUnknownEntityOrField);
                    continue;
                }
                if (!slotsByName.TryGetValue(field.Name, out var slot)) {
                    Report(context, domain,
                        $"Seed '{seed.Name}' record '{record.Entity}' field '{field.Name}' is not a create input of '{record.Entity}'.",
                        DomainModelDiagnosticCodes.SeedUnknownEntityOrField);
                    continue;
                }
                if (slot.Shape == CreateSlotShape.Reference) {
                    if (field.Value.Kind != SeedValueKind.Reference) {
                        Report(context, domain,
                            $"Seed '{seed.Name}' record '{record.Entity}' field '{field.Name}' is a reference slot and requires a '{slot.Type.TypeName}(...)' reference value.",
                            DomainModelDiagnosticCodes.SeedValueMismatch);
                    }
                    else if (!string.Equals(field.Value.ReferenceEntity, slot.Type.TypeName, StringComparison.Ordinal)) {
                        Report(context, domain,
                            $"Seed '{seed.Name}' record '{record.Entity}' field '{field.Name}' references '{field.Value.ReferenceEntity}', expected '{slot.Type.TypeName}'.",
                            DomainModelDiagnosticCodes.SeedValueMismatch);
                    }
                }
                else if (slot.Shape == CreateSlotShape.Scalar) {
                    if (field.Value.Kind != SeedValueKind.Literal) {
                        Report(context, domain,
                            $"Seed '{seed.Name}' record '{record.Entity}' field '{field.Name}' is scalar and requires a literal value.",
                            DomainModelDiagnosticCodes.SeedValueMismatch);
                    }
                    else if (!IsCompatibleLiteral(domain, slot.Type.TypeName, field.Value.Literal)) {
                        Report(context, domain,
                            $"Seed '{seed.Name}' record '{record.Entity}' field '{field.Name}' value does not match type '{slot.Type.TypeName}'.",
                            DomainModelDiagnosticCodes.SeedValueMismatch);
                    }
                }
                else {
                    Report(context, domain,
                        $"Seed '{seed.Name}' record '{record.Entity}' field '{field.Name}' targets an unsupported create slot shape.",
                        DomainModelDiagnosticCodes.SeedValueMismatch);
                }
            }
            foreach (var keyField in record.NaturalKey) {
                if (!values.TryGetValue(keyField, out var keyValue) || keyValue.Kind != SeedValueKind.Literal) {
                    Report(context, domain,
                        $"Seed '{seed.Name}' record '{record.Entity}' natural key field '{keyField}' must be supplied as a literal field.",
                        DomainModelDiagnosticCodes.SeedValueMismatch);
                }
            }
            foreach (var slot in slots.Where(slot => slot.Kind == CreateSlotKind.Required)) {
                if (!values.ContainsKey(slot.Name)) {
                    Report(context, domain,
                        $"Seed '{seed.Name}' record '{record.Entity}' omits required field '{slot.Name}'.",
                        DomainModelDiagnosticCodes.SeedValueMismatch);
                }
            }
            var signature = NaturalKeySignature(domain, entity, record, values);
            if (seenNaturalKeys.TryGetValue(signature, out var existingSeed)) {
                Report(context, domain,
                    $"Seed '{seed.Name}' declares duplicate natural key for entity '{record.Entity}' already seeded by '{existingSeed}'.",
                    DomainModelDiagnosticCodes.SeedDependency);
            }
            else {
                seenNaturalKeys[signature] = seed.Name;
            }
            records.Add(new ValidatedRecord(index, record, entity, values, []));
        }


        foreach (var validated in records) {
            foreach (var field in validated.Record.Fields) {
                if (field.Value.Kind != SeedValueKind.Reference)
                    continue;
                var reference = field.Value;
                if (!entities.ContainsKey(reference.ReferenceEntity ?? "")) {
                    Report(context, domain,
                        $"Seed '{seed.Name}' record '{validated.Record.Entity}' field '{field.Name}' references unknown local entity '{reference.ReferenceEntity}'.",
                        DomainModelDiagnosticCodes.SeedUnknownEntityOrField);
                    continue;
                }
                var target = records.FirstOrDefault(candidate =>
                    string.Equals(candidate.Record.Entity, reference.ReferenceEntity, StringComparison.Ordinal)
                    && ReferenceKeyMatches(domain, candidate, reference.ReferenceKey ?? []));
                if (target is null) {
                    Report(context, domain,
                        $"Seed '{seed.Name}' record '{validated.Record.Entity}' field '{field.Name}' references no '{reference.ReferenceEntity}' record with that natural key in seed '{seed.Name}'.",
                        DomainModelDiagnosticCodes.SeedDependency);
                    continue;
                }
                validated.Dependencies.Add(target.Index);
            }
        }

        if (HasCycle(records)) {
            Report(context, domain,
                $"Seed '{seed.Name}' record references form a cycle; seed records must be acyclic and are created after their references.",
                DomainModelDiagnosticCodes.SeedDependency);
        }
    }

    private static bool ReferenceKeyMatches(
        Domain domain, ValidatedRecord target, IReadOnlyList<object> keyValues) {
        if (keyValues.Count != target.Record.NaturalKey.Count)
            return false;
        for (var index = 0; index < keyValues.Count; index++) {
            var keyField = target.Record.NaturalKey[index];
            if (!target.Values.TryGetValue(keyField, out var value)
                || value.Kind != SeedValueKind.Literal)
                return false;
            var property = target.Entity.Properties.First(item =>
                string.Equals(item.Name, keyField, StringComparison.Ordinal));
            if (!LiteralEquals(domain, property.Type.TypeName, value.Literal, keyValues[index]))
                return false;
        }
        return true;
    }

    private static string NaturalKeySignature(
        Domain domain, Entity entity, SeedRecord record, IReadOnlyDictionary<string, SeedValue> values) {
        var parts = new List<string> { record.Entity };
        foreach (var keyField in record.NaturalKey) {
            var property = entity.Properties.First(item => string.Equals(item.Name, keyField, StringComparison.Ordinal));
            var literal = values.TryGetValue(keyField, out var value) ? value.Literal : null;
            var normalized = NormalizeLiteral(domain, property.Type.TypeName, literal);
            parts.Add(keyField);
            parts.Add(normalized is null ? "null" : $"{normalized.GetType().Name}:{normalized}");
        }
        return string.Join("|", parts);
    }

    private static bool LiteralEquals(Domain domain, string typeName, object? left, object? right) {
        var normalizedLeft = NormalizeLiteral(domain, typeName, left);
        var normalizedRight = NormalizeLiteral(domain, typeName, right);
        return normalizedLeft is not null && normalizedRight is not null
            && Equals(normalizedLeft, normalizedRight);
    }

    private static object? NormalizeLiteral(Domain domain, string typeName, object? literal) {
        if (literal is null)
            return null;
        if (domain.Types.OfType<EnumType>().Any(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal)))
            return literal as string;
        return typeName switch {
            "Text" or "String" => literal as string,
            "Boolean" or "Bool" => literal is bool flag ? flag : null,
            "Number" or "Int64" or "Int" or "Int32" => literal switch {
                long whole => whole,
                decimal fraction when fraction == decimal.Truncate(fraction) => (long)fraction,
                _ => null,
            },
            "Decimal" or "Float" or "Double" or "Float32" => literal switch {
                long whole => (decimal)whole,
                decimal fraction => fraction,
                _ => null,
            },
            "Uuid" or "Guid" => literal is string text && Guid.TryParse(text, out var guid)
                ? guid.ToString("D")
                : null,
            _ => null,
        };
    }

    private static bool HasCycle(IReadOnlyList<ValidatedRecord> records) {
        var state = new Dictionary<int, int>();
        bool Visit(int index) {
            if (state.TryGetValue(index, out var mark))
                return mark == 1;
            state[index] = 1;
            foreach (var dependency in records[index].Dependencies) {
                if (Visit(dependency))
                    return true;
            }
            state[index] = 2;
            return false;
        }
        for (var index = 0; index < records.Count; index++) {
            if (Visit(index))
                return true;
        }
        return false;
    }

    private static bool IsSupportedScalarType(Domain domain, string typeName) =>
        typeName is "Text" or "String" or "Number" or "Int64" or "Int" or "Int32"
            or "Boolean" or "Bool" or "Decimal" or "Float" or "Double" or "Float32"
            or "Uuid" or "Guid"
        || domain.Types.OfType<EnumType>().Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal));

    private static bool IsCompatibleLiteral(Domain domain, string typeName, object? literal) {
        if (!IsSupportedScalarType(domain, typeName))
            return false;
        if (domain.Types.OfType<EnumType>().FirstOrDefault(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal)) is { } enumType)
            return literal is string member && enumType.MemberNames.Contains(member, StringComparer.Ordinal);
        return typeName switch {
            "Text" or "String" => literal is string,
            "Number" or "Int64" => literal is long,
            "Int" or "Int32" => literal is long value && value is >= int.MinValue and <= int.MaxValue,
            "Boolean" or "Bool" => literal is bool,
            "Decimal" or "Float" or "Double" or "Float32" => literal is long or decimal,
            "Uuid" or "Guid" => literal is string text && Guid.TryParse(text, out _),
            _ => false,
        };
    }

    private static void Report(AnalysisContext context, Domain domain, string message, string code) =>
        context.ReportError(domain, message, code);
}
