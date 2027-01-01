using Poly.Extensions.Storage;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.Extensions.CSharp;

namespace Poly.Extensions.Product;

/// <summary>
/// Persistence host call-site: emits <c>{Domain}DbContext.cs</c> from the
/// persistence surface bag. Registered at Load when persistence/sqlite/sqlserver
/// is loaded — not invented mid-compile from bags.
/// </summary>
public sealed class DbContextArtifactContributor : IArtifactContributor {
    public ArtifactContribution Contribute(Domain domain, AnalysisResult analysis, ArtifactCatalog catalog) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);

        if (analysis.GetMetadata<PersistenceSurfaceMetadata>(domain) is null
            || !domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>().Any())
            return ArtifactContribution.From([]);

        var models = DerivedDomainModels.Require(domain, analysis);
        var storageModel = models.Storage;

        if (storageModel.Entities.Any(store => store.Source.Actor is not null)) {
            if (domain.Types.FirstOrDefault(type => type is not Poly.DomainModeling.Ontology.PrimitiveType
                    && string.Equals(type.Name, "ApplicationUser", StringComparison.Ordinal)) is { } identityCollision) {
                return ArtifactContribution.Refused(new ArtifactRefusal(
                    $"Domain type '{identityCollision.Name}' collides with the generated Identity store type 'ApplicationUser'. Rename the domain type.",
                    DomainElementPath.Resolve(domain, identityCollision),
                    identityCollision.Location ?? domain.Location));
            }
            var reservedIdentityDbSets = new HashSet<string>(StringComparer.Ordinal) {
                "Users", "Roles", "UserClaims", "UserLogins", "UserRoles", "RoleClaims", "UserTokens", "UserPasskeys",
            };
            var reservedIdentityTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                "AspNetUsers", "AspNetRoles", "AspNetUserClaims", "AspNetUserLogins", "AspNetUserRoles",
                "AspNetRoleClaims", "AspNetUserTokens", "AspNetUserPasskeys",
            };
            foreach (var store in storageModel.Entities) {
                var dbSetName = Pluralizer.Pluralize(store.Name);
                if (reservedIdentityDbSets.Contains(dbSetName)) {
                    var entity = domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>()
                        .First(candidate => string.Equals(candidate.Name, store.Name, StringComparison.Ordinal));
                    return ArtifactContribution.Refused(new ArtifactRefusal(
                        $"Entity '{entity.Name}' would generate DbSet '{dbSetName}', which collides with an inherited property of the generated Identity store. Rename the entity.",
                        DomainElementPath.Resolve(domain, entity),
                        entity.Location ?? domain.Location));
                }
                if (reservedIdentityTables.Contains(store.TableName)) {
                    var entity = domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>()
                        .First(candidate => string.Equals(candidate.Name, store.Name, StringComparison.Ordinal));
                    return ArtifactContribution.Refused(new ArtifactRefusal(
                        $"Entity '{entity.Name}' maps to table '{store.TableName}', which collides with a generated Identity table. Rename the entity or its table.",
                        DomainElementPath.Resolve(domain, entity),
                        entity.Location ?? domain.Location));
                }
            }
        }

        var dbContextName = $"{domain.Name}DbContext";
        var fileName = $"{dbContextName}.cs";
        var catalogIndex = catalog.Index;
        var implementsStoragePort = catalogIndex.RequiresStoragePort;
        var includeOutbox = DbContextGenerator.IncludesOutbox(domain);
        var includeInbox = DbContextGenerator.IncludesInbox(domain);
        var generator = new DbContextGenerator(domain, storageModel,
            implementsStoragePort: implementsStoragePort, includeOutbox: includeOutbox, includeInbox: includeInbox);
        var unit = generator.GenerateCompilationUnit();
        var tree = GeneratedTree.Create(domain, fileName, unit, nameof(DbContextArtifactContributor));
        var source = new CSharpWriter(
                DomainSessionEmitExtensions.MemberNameMap(domain), CSharpEmit.CSharpNamespace(domain), CSharpEmit.DomainTypeNames(domain))
            .Write(unit);
        var artifacts = new List<Artifact> {
            tree,
            ContributedFile.Create(
                domain,
                fileName,
                source,
                nameof(DbContextArtifactContributor),
                [tree.Descriptor.Id]),
        };
        if (includeOutbox) {
            var outboxUnit = generator.GenerateOutboxEntityCompilationUnit();
            var outboxTree = GeneratedTree.Create(domain, SubscriptionOutboxFacts.EntityFileName, outboxUnit,
                nameof(DbContextArtifactContributor));
            var outboxSource = new CSharpWriter(
                    DomainSessionEmitExtensions.MemberNameMap(domain), CSharpEmit.CSharpNamespace(domain), CSharpEmit.DomainTypeNames(domain))
                .Write(outboxUnit);
            artifacts.Add(outboxTree);
            artifacts.Add(ContributedFile.Create(
                domain,
                SubscriptionOutboxFacts.EntityFileName,
                outboxSource,
                nameof(DbContextArtifactContributor),
                [outboxTree.Descriptor.Id]));
        }
        if (includeInbox) {
            var inboxUnit = generator.GenerateInboxEntityCompilationUnit();
            var inboxTree = GeneratedTree.Create(domain, SubscriptionOutboxFacts.InboxEntityFileName, inboxUnit,
                nameof(DbContextArtifactContributor));
            var inboxSource = new CSharpWriter(
                    DomainSessionEmitExtensions.MemberNameMap(domain), CSharpEmit.CSharpNamespace(domain), CSharpEmit.DomainTypeNames(domain))
                .Write(inboxUnit);
            artifacts.Add(inboxTree);
            artifacts.Add(ContributedFile.Create(
                domain,
                SubscriptionOutboxFacts.InboxEntityFileName,
                inboxSource,
                nameof(DbContextArtifactContributor),
                [inboxTree.Descriptor.Id]));
        }
        var vendor = storageModel.Dialect.Name is "sqlite" or "sqlserver" ? storageModel.Dialect.Name : null;
        var apiGenerator = new MinimalApiGenerator(domain, analysis, models,
            vendor, catalogIndex);
        var handlerUnit = apiGenerator.GenerateHandlersCompilationUnit(dbContextName);
        if (apiGenerator.Refusal is { } refusal)
            return ArtifactContribution.Refused(refusal);
        if (handlerUnit is not null) {
            var handlerFileName = $"{domain.Name}Handlers.cs";
            var handlerTree = GeneratedTree.Create(domain, handlerFileName, handlerUnit,
                nameof(DbContextArtifactContributor));
            var handlerSource = new CSharpWriter(
                    DomainSessionEmitExtensions.MemberNameMap(domain), CSharpEmit.CSharpNamespace(domain), CSharpEmit.DomainTypeNames(domain))
                .Write(handlerUnit);
            artifacts.Add(handlerTree);
            artifacts.Add(ContributedFile.Create(
                domain,
                handlerFileName,
                handlerSource,
                nameof(DbContextArtifactContributor),
                [handlerTree.Descriptor.Id]));
        }
        if (domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>().Any(entity => entity.Actor is not null)
            && apiGenerator.GenerateAuthorizationSource() is { } authorizationSource) {
            var authorizationFile = $"{domain.Name}Authorization.cs";
            artifacts.Add(ContributedFile.Create(
                domain,
                authorizationFile,
                authorizationSource,
                nameof(DbContextArtifactContributor)));
        }
        return ArtifactContribution.From(artifacts);
    }
}