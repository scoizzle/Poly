using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Introspection;

namespace Poly.Extensions.Product;

// DbContextGenerator (Outbox) — producer-side boundary subscription outbox entity and mapping.
public sealed partial class DbContextGenerator {
    /// <summary>Generates the outbox row POCO as its own compilation unit (one producer per workspace).</summary>
    public CompilationUnitNode GenerateOutboxEntityCompilationUnit(string? @namespace = null) {
        @namespace ??= CSharpEmit.CSharpNamespace(_domain);
        var properties = new List<PropertyDefinitionNode> {
            OutboxString(SubscriptionOutboxFacts.SubscriptionIdProperty),
            OutboxString(SubscriptionOutboxFacts.ConsumerDomainProperty),
            OutboxString(SubscriptionOutboxFacts.ConsumerEntityProperty),
            OutboxOptionalString(SubscriptionOutboxFacts.ConsumerStageProperty),
            OutboxString(SubscriptionOutboxFacts.RelationshipNameProperty),
            OutboxString(SubscriptionOutboxFacts.ProducerEntityProperty),
            OutboxString(SubscriptionOutboxFacts.ProducerKeyProperty),
            OutboxValue(SubscriptionOutboxFacts.ProducerVersionProperty, typeof(long)),
            OutboxString(SubscriptionOutboxFacts.IdempotencyKeyProperty),
            OutboxString(SubscriptionOutboxFacts.CarriedFieldsJsonProperty),
            OutboxValue(SubscriptionOutboxFacts.HopProperty, typeof(int)),
            OutboxValue(SubscriptionOutboxFacts.DeliveredProperty, typeof(bool)),
            OutboxValue(SubscriptionOutboxFacts.DeadLetteredProperty, typeof(bool)),
            OutboxValue(SubscriptionOutboxFacts.AttemptsProperty, typeof(int)),
            OutboxOptionalString(SubscriptionOutboxFacts.LastErrorProperty),
        };
        var type = new TypeDefinitionNode(
            SubscriptionOutboxFacts.EntityName,
            Properties: properties,
            AccessModifier: AccessModifier.Public);
        return new CompilationUnitNode(
            Usings: [],
            Namespace: @namespace,
            Types: [type],
            TopLevelStatements: null);
    }

    /// <summary>Generates the consumer-side dedupe receipt POCO as its own compilation unit.</summary>
    public CompilationUnitNode GenerateInboxEntityCompilationUnit(string? @namespace = null) {
        @namespace ??= CSharpEmit.CSharpNamespace(_domain);
        var properties = new List<PropertyDefinitionNode> {
            OutboxString(SubscriptionOutboxFacts.IdempotencyKeyProperty),
            OutboxString(SubscriptionOutboxFacts.SubscriptionIdProperty),
            OutboxString(SubscriptionOutboxFacts.ProducerEntityProperty),
            OutboxString(SubscriptionOutboxFacts.ProducerKeyProperty),
            OutboxValue(SubscriptionOutboxFacts.ProducerVersionProperty, typeof(long)),
        };
        var type = new TypeDefinitionNode(
            SubscriptionOutboxFacts.InboxEntityName,
            Properties: properties,
            AccessModifier: AccessModifier.Public);
        return new CompilationUnitNode(
            Usings: [],
            Namespace: @namespace,
            Types: [type],
            TopLevelStatements: null);
    }

    private static PropertyDefinitionNode OutboxString(string name) => new(
        name,
        TypeReference.To(typeof(string)),
        Getter: new PropertyGetterDefinitionNode(),
        Setter: new PropertySetterDefinitionNode(),
        DefaultValue: new Constant(""));

    private static PropertyDefinitionNode OutboxOptionalString(string name) => new(
        name,
        new OptionalTypeReference(TypeReference.To(typeof(string))),
        Getter: new PropertyGetterDefinitionNode(),
        Setter: new PropertySetterDefinitionNode());

    private static PropertyDefinitionNode OutboxValue(string name, Type type) => new(
        name,
        TypeReference.To(type),
        Getter: new PropertyGetterDefinitionNode(),
        Setter: new PropertySetterDefinitionNode());

    private Node BuildOutboxConfig() {
        var bParam = new Parameter("b");
        var body = new List<Node> {
            new Invoke(new Member(bParam, "ToTable"), new Constant(SubscriptionOutboxFacts.TableName)),
            new Invoke(
                new Member(bParam, "HasKey"),
                new Constant(SubscriptionOutboxFacts.SubscriptionIdProperty),
                new Constant(SubscriptionOutboxFacts.ProducerEntityProperty),
                new Constant(SubscriptionOutboxFacts.ProducerKeyProperty),
                new Constant(SubscriptionOutboxFacts.ProducerVersionProperty)),
        };
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.SubscriptionIdProperty, required: true, maxLength: 200));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.ConsumerDomainProperty, required: true, maxLength: 128));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.ConsumerEntityProperty, required: true, maxLength: 128));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.ConsumerStageProperty, required: false, maxLength: 128));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.RelationshipNameProperty, required: true, maxLength: 128));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.ProducerEntityProperty, required: true, maxLength: 100));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.ProducerKeyProperty, required: true, maxLength: 128));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.ProducerVersionProperty, required: true, maxLength: null));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.IdempotencyKeyProperty, required: true, maxLength: 512));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.CarriedFieldsJsonProperty, required: true, maxLength: null));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.HopProperty, required: true, maxLength: null));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.DeliveredProperty, required: true, maxLength: null));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.DeadLetteredProperty, required: true, maxLength: null));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.AttemptsProperty, required: true, maxLength: null));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.LastErrorProperty, required: false, maxLength: 2048));
        // Pending-only drain lookup covering the per-subscription query, head-version check and
        // deterministic producer-key/version order without scanning delivered history.
        body.Add(new Invoke(
            new Member(bParam, "HasIndex"),
            new Constant(SubscriptionOutboxFacts.SubscriptionIdProperty),
            new Constant(SubscriptionOutboxFacts.ProducerEntityProperty),
            new Constant(SubscriptionOutboxFacts.DeliveredProperty),
            new Constant(SubscriptionOutboxFacts.DeadLetteredProperty),
            new Constant(SubscriptionOutboxFacts.ProducerKeyProperty),
            new Constant(SubscriptionOutboxFacts.ProducerVersionProperty)));
        return new Invoke(
            new Member(new TypeReference("modelBuilder"), "Entity"),
            new Lambda([bParam], new Block(body))) {
            TypeArguments = [new TypeReference(SubscriptionOutboxFacts.EntityName)],
        };
    }

    private Node BuildInboxConfig() {
        var bParam = new Parameter("b");
        var body = new List<Node> {
            new Invoke(new Member(bParam, "ToTable"), new Constant(SubscriptionOutboxFacts.InboxTableName)),
            new Invoke(
                new Member(bParam, "HasKey"),
                new Constant(SubscriptionOutboxFacts.IdempotencyKeyProperty)),
        };
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.IdempotencyKeyProperty, required: true, maxLength: 512));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.SubscriptionIdProperty, required: true, maxLength: 200));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.ProducerEntityProperty, required: true, maxLength: 100));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.ProducerKeyProperty, required: true, maxLength: 128));
        body.Add(OutboxPropertyConfig(bParam, SubscriptionOutboxFacts.ProducerVersionProperty, required: true, maxLength: null));
        return new Invoke(
            new Member(new TypeReference("modelBuilder"), "Entity"),
            new Lambda([bParam], new Block(body))) {
            TypeArguments = [new TypeReference(SubscriptionOutboxFacts.InboxEntityName)],
        };
    }

    private static Node OutboxPropertyConfig(Parameter bParam, string propertyName, bool required, int? maxLength) {
        var xParam = new Parameter("x");
        Node property = new Invoke(
            new Member(bParam, "Property"),
            new Lambda([xParam], new Member(xParam, propertyName)));
        if (required)
            property = new Invoke(new Member(property, "IsRequired"));
        if (maxLength is { } length)
            property = new Invoke(new Member(property, "HasMaxLength"), new Constant(length));
        return property;
    }
}
