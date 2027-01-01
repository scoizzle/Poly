using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

namespace Poly.Extensions.Dsl;

// DomainDslPrinter partial: domain-level printers with no concern partial (function, contract, binding, policy, subscription; G-00b mechanical split).
public sealed partial class DomainDslPrinter {
    private void PrintFailureContractEntry(FailureContractEntry failure, string indent) {
        _sb.Append(indent);
        _sb.Append("failure ");
        _sb.Append(failure.Code);
        if (failure.Status is { } status)
            _sb.Append(" status ").Append(status);
        if (failure.Alias is { } alias) {
            _sb.Append(" alias \"");
            _sb.Append(EscapeStringLiteral(alias));
            _sb.Append('"');
        }
        if (failure.Message is { } message)
            _sb.Append(" or \"").Append(EscapeStringLiteral(message.Text)).Append('"');
        _sb.AppendLine();
    }

    /// <summary>The <c>or</c> message tail of a guard or policy (#1982), or nothing.</summary>
    private string MessageTail(FailureMessage? message) {
        if (message is null)
            return "";
        if (message.Template is { } template)
            return " or \"" + EscapeStringLiteral(template.Text) + "\"";
        var catalog = message.Catalog
            ?? throw new InvalidOperationException("A failure message has neither a template nor a catalog.");
        return message.Key is { } key ? $" or {catalog}.{key}" : $" or {catalog}";
    }

    private void PrintMessageCatalog(MessageCatalog catalog) {
        _sb.Append(catalog.Name).AppendLine(": messages {");
        _sb.Append("  locale \"").Append(EscapeStringLiteral(catalog.Locale)).AppendLine("\"");
        foreach (var entry in catalog.Entries.Where(static entry => entry.Culture is null))
            PrintMessageCatalogEntry(entry, "  ");
        foreach (var culture in catalog.Entries.Select(static entry => entry.Culture).OfType<string>().Distinct(StringComparer.Ordinal)) {
            _sb.Append("  culture \"").Append(EscapeStringLiteral(culture)).AppendLine("\" {");
            foreach (var entry in catalog.Entries.Where(entry => string.Equals(entry.Culture, culture, StringComparison.Ordinal)))
                PrintMessageCatalogEntry(entry, "    ");
            _sb.AppendLine("  }");
        }
        _sb.AppendLine("}");
    }

    private void PrintMessageCatalogEntry(MessageCatalogEntry entry, string indent) {
        _sb.Append(indent);
        if (entry.Title)
            _sb.Append("title ");
        _sb.Append(entry.Key).Append(": \"").Append(EscapeStringLiteral(entry.Template.Text)).AppendLine("\"");
    }

    private void PrintFunction(DomainFunction function) {
        if (function.Visibility != Visibility.Private)
            throw new FormatException($"Cannot print function '{function.Name}': functions take no visibility mark.");
        _sb.Append(function.Name);
        _sb.Append(": function (");
        var first = true;
        foreach (var param in function.Parameters) {
            if (!first) _sb.Append(", ");
            first = false;
            _sb.Append(param.Name);
            _sb.Append(": ");
            _sb.Append(PrintTypeName(param.Type));
            if (param.Type.NamedType is not null || param.Type.IsPropertyReference)
                AppendPrintedConstraints(param.DeclaredConstraints ?? param.Constraints);
        }
        _sb.Append(") -> ");
        _sb.Append(PrintTypeName(function.ReturnType));
        _sb.Append(" = ");
        _sb.Append(PrintExpression(function.Body));
        _sb.AppendLine();
    }

    private void PrintView(DomainView view) {
        _sb.Append(view.Name);
        _sb.Append(view.Visibility switch { Visibility.Public => ": public view (", Visibility.Internal => ": internal view (", _ => ": view (" });
        for (var i = 0; i < view.Parameters.Count; i++) {
            if (i > 0) _sb.Append(", ");
            var parameter = view.Parameters[i];
            _sb.Append(parameter.Name);
            _sb.Append(": ");
            _sb.Append(PrintTypeName(parameter.Type));
        }
        _sb.AppendLine(") {");
        _sb.Append("  route GET \"");
        _sb.Append(EscapeStringLiteral(view.RoutePath));
        _sb.AppendLine("\"");
        if (view.NotFoundNull) {
            if (view.NotFoundNullAlias is { } notFoundAlias)
                _sb.AppendLine($"  notFoundNull \"{EscapeStringLiteral(notFoundAlias)}\"");
            else
                _sb.AppendLine("  notFoundNull");
        }
        if (view.Failures is not null) {
            foreach (var failure in view.Failures)
                PrintFailureContractEntry(failure, "  ");
        }
        foreach (var source in view.Sources) {
            _sb.AppendLine($"  {source.Name}: {source.Entity} where {source.KeyField} == {source.ParameterName}");
        }
        foreach (var field in view.Fields) {
            _sb.AppendLine($"  {field.Name}: {field.SourceName}.{field.FieldName}");
        }
        _sb.AppendLine("}");
    }

    private void PrintHub(DomainHub hub) {
        _sb.Append(hub.Name);
        _sb.Append(hub.Visibility switch { Visibility.Public => ": public hub \"", Visibility.Internal => ": internal hub \"", _ => ": hub \"" });
        _sb.Append(EscapeStringLiteral(hub.Path));
        _sb.Append('"');
        PrintHubRequires(hub.Requires);
        _sb.AppendLine(" {");
        foreach (var group in hub.Groups) {
            _sb.AppendLine($"  group {group.Name}({group.KeyField}: {PrintTypeName(group.KeyType)})");
        }
        foreach (var subscription in hub.Subscriptions) {
            _sb.Append(subscription.Subscribe ? "  subscribe " : "  unsubscribe ");
            _sb.Append(subscription.Name);
            _sb.Append('(');
            PrintHubFields(subscription.Parameters);
            _sb.Append($") on {subscription.GroupName}({subscription.KeyField})");
            PrintHubRequires(subscription.Requires);
            _sb.AppendLine();
        }
        foreach (var notice in hub.Notices) {
            _sb.Append("  notice ");
            _sb.Append(notice.Name);
            _sb.Append('(');
            PrintHubFields(notice.Fields);
            _sb.Append($") on {notice.GroupName}({notice.KeyField}) after {notice.AfterEntity}.{notice.AfterAction}");
            _sb.AppendLine();
        }
        if (hub.Presence is { } presence) {
            _sb.Append("  presence ");
            _sb.Append(presence.Name);
            _sb.Append('(');
            PrintHubFields(presence.Fields);
            _sb.Append($") on {presence.GroupName}({presence.KeyField})");
            PrintHubRequires(presence.Requires);
            _sb.AppendLine();
        }
        _sb.AppendLine("}");
    }

    private void PrintHubRequires(IReadOnlyList<QualifiedPolicyReference> requires) {
        if (requires.Count == 0)
            return;
        _sb.Append(" require ");
        for (var i = 0; i < requires.Count; i++) {
            if (i > 0)
                _sb.Append(", ");
            _sb.Append(requires[i].EntityName).Append('.').Append(requires[i].PolicyName);
        }
    }

    private void PrintSeed(DomainSeed seed) {
        _sb.Append(seed.Name);
        if (seed.Visibility != Visibility.Private)
            throw new FormatException($"Cannot print seed '{seed.Name}': seeds take no visibility mark.");
        _sb.AppendLine(": seed {");
        foreach (var record in seed.Records) {
            _sb.Append("  ");
            _sb.Append(record.Entity);
            _sb.Append(" natural ");
            _sb.Append(string.Join(", ", record.NaturalKey));
            _sb.AppendLine(" {");
            foreach (var field in record.Fields) {
                _sb.Append("    ");
                _sb.Append(field.Name);
                _sb.Append(": ");
                PrintSeedValue(field.Value);
                _sb.AppendLine();
            }
            _sb.AppendLine("  }");
        }
        _sb.AppendLine("}");
    }

    private void PrintSeedValue(SeedValue value) {
        if (value.Kind == SeedValueKind.Reference) {
            _sb.Append(value.ReferenceEntity);
            _sb.Append('(');
            var keys = value.ReferenceKey ?? [];
            for (var i = 0; i < keys.Count; i++) {
                if (i > 0) _sb.Append(", ");
                PrintSeedLiteral(keys[i]);
            }
            _sb.Append(')');
            return;
        }
        PrintSeedLiteral(value.Literal);
    }

    private void PrintSeedLiteral(object? value) {
        switch (value) {
            case string text:
                _sb.Append('"');
                _sb.Append(EscapeStringLiteral(text));
                _sb.Append('"');
                break;
            case bool flag:
                _sb.Append(flag ? "true" : "false");
                break;
            case null:
                throw new InvalidOperationException("A seed literal cannot be null.");
            default:
                if (DslNumberText.IsNumber(value))
                    _sb.Append(DslNumberText.Format(value));
                else
                    _sb.Append(value);
                break;
        }
    }

    private void PrintPort(DomainPort port) {
        _sb.Append(port.Name);
        _sb.AppendLine(port.Visibility switch { Visibility.Public => ": public port {", Visibility.Internal => ": internal port {", _ => ": port {" });
        foreach (var operation in port.Operations) {
            _sb.Append("  ");
            _sb.Append(operation.Name);
            _sb.Append(": ");
            _sb.Append(operation.Method);
            _sb.Append(" \"");
            _sb.Append(EscapeStringLiteral(operation.Path));
            _sb.Append("\" (");
            for (var i = 0; i < operation.Parameters.Count; i++) {
                if (i > 0) _sb.Append(", ");
                _sb.Append(operation.Parameters[i].Name);
                _sb.Append(": ");
                _sb.Append(PrintTypeName(operation.Parameters[i].Type));
            }
            _sb.Append(") -> ");
            _sb.AppendLine(PrintTypeName(operation.ResultType));
        }
        _sb.AppendLine("}");
    }

    private void PrintHubFields(IReadOnlyList<HubField> fields) {
        for (var i = 0; i < fields.Count; i++) {
            if (i > 0) _sb.Append(", ");
            _sb.Append(fields[i].Name);
            _sb.Append(": ");
            _sb.Append(PrintTypeName(fields[i].Type));
        }
    }

    private void PrintContract(ImportedContract contract) {
        var kind = contract.SourceKind == ContractSourceKind.ExternalProvider ? "external" : "internal";
        _sb.Append(contract.Name);
        _sb.Append(": contract ");
        _sb.Append(kind);
        _sb.Append(' ');
        _sb.Append(IdentifierOrStringLiteral(contract.SourceIdentifier));
        _sb.Append(' ');
        _sb.Append(IdentifierOrStringLiteral(contract.Version));
        _sb.AppendLine(" {");
        foreach (var vt in contract.Types) {
            _sb.Append("  ");
            _sb.Append(vt.Name);
            _sb.AppendLine(": value {");
            foreach (var prop in vt.Properties) {
                _sb.Append("    ");
                _sb.Append(prop.Name);
                _sb.Append(": ");
                _sb.Append(PrintTypeName(prop.Type));
                AppendPrintedConstraints(prop.DeclaredConstraints ?? prop.Constraints);
                _sb.AppendLine();
            }
            _sb.AppendLine("  }");
        }
        foreach (var ep in contract.Endpoints) {
            _sb.Append("  ");
            _sb.Append(ep.Name);
            _sb.Append(": ");
            _sb.Append(ep.Direction == ContractEndpointDirection.Inbound ? "inbound" : "outbound");
            _sb.Append(" operation ");
            _sb.Append(PrintTypeName(ep.PayloadType));
            _sb.AppendLine();
        }
        _sb.AppendLine("}");
    }

    private void PrintSubscription(StageSubscription sub, string indent) {
        _sb.Append(indent);
        _sb.Append("when ");
        // P4-1: emit quantifier keyword only when not the default (Each).
        if (sub.Quantifier != StageSubscriptionQuantifier.Each) {
            _sb.Append(sub.Quantifier.ToString().ToLowerInvariant());
            _sb.Append(' ');
        }
        _sb.Append(sub.RelationshipName);
        _sb.Append(' ');
        _sb.Append(string.Join(", ", sub.StageNames));
        if (!string.IsNullOrEmpty(sub.PeerBinding)) {
            _sb.Append(" as ");
            _sb.Append(sub.PeerBinding);
        }
        _sb.AppendLine(" {");

        foreach (var effect in sub.Effects) {
            _sb.Append(indent);
            _sb.Append("  ");
            PrintEffect(effect, indent + "  ");
        }

        _sb.Append(indent);
        _sb.AppendLine("}");
    }

    private void PrintPolicy(Policy policy) {
        _sb.Append(policy.Name);
        _sb.Append(": policy { ");
        _sb.Append(PrintExpression(policy.Expression));
        _sb.Append(" }");
        _sb.AppendLine(MessageTail(policy.Message));
    }
}