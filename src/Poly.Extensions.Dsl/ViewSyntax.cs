using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Grammar;

using TokenKind = Poly.Extensions.Dsl.DslTokenKind;

namespace Poly.Extensions.Dsl;

// DomainResolver (Views) — named read-only views: parameters, GET route, not-found code, sources and fields.

public sealed partial class DomainResolver {
    /// <summary>
    /// <c>Name: view (param: Type, …) { statements }</c>. A public <c>Name: view</c> reaches here
    /// after its <c>public</c> prefix; <c>public view Name</c> reaches <see cref="ParseViewAfterKind"/>.
    /// </summary>

    /// <summary><c>public view Name (…) { … }</c>, the keyword form of a public view.</summary>
    private void ParsePublicView(List<DomainChange> changes) {
        Advance(); // 'public'
        ExpectWord("view");
        var name = ExpectIdentifier(TokenKind.Identifier, "view name");
        ParseViewAfterKind(changes, name, Visibility.Public);
    }

    private void ParseView(List<DomainChange> changes, Visibility visibility) {
        var name = ExpectIdentifier(TokenKind.Identifier, "view name");
        Expect(TokenKind.Colon);
        ExpectWord("view");
        ParseViewAfterKind(changes, name, visibility);
    }

    private void ParseViewAfterKind(List<DomainChange> changes, string name, Visibility visibility) {
        var parameters = new List<ViewParameter>();
        ParseCommaList($"view '{name}' parameter list", () => {
            var parameterName = ExpectIdentifier(TokenKind.Identifier, "parameter name");
            Expect(TokenKind.Colon);
            var type = ParseTypeReference();
            if (Current.Kind == TokenKind.Optional || IsConstraint(Current.Kind) || IsPrefixedConstraint()) {
                throw Error($"View '{name}' parameter '{parameterName}' does not support constraints; " +
                            "slice 2 view parameters are unconstrained types.");
            }
            parameters.Add(new ViewParameter(parameterName, type));
        });

        Expect(TokenKind.LBrace);
        var sources = new List<ViewSource>();
        var fields = new List<ViewField>();
        var routePath = "";
        var hasRoute = false;
        string? notFoundNull = null;
        var hasNotFoundNull = false;
        var failures = new List<FailureContractEntry>();

        while (Current.Kind != TokenKind.RBrace && Current.Kind != TokenKind.EndOfFile) {
            if (Current.Kind != TokenKind.Identifier)
                throw Error($"Expected a view statement in view '{name}', got '{Shown(Current)}'");

            var statement = Current.Name();
            if (statement == "route") {
                Advance();
                var methodToken = Current;
                var method = ExpectIdentifier(TokenKind.Identifier, "route method");
                if (!string.Equals(method, "GET", StringComparison.Ordinal)) {
                    throw GrammarError.Error(
                        $"View '{name}' route method '{method}' is not supported; slice 2 views support only GET.",
                        methodToken.Line, methodToken.Col);
                }
                if (Current.Kind != TokenKind.StringLiteral)
                    throw Error($"Expected a quoted route path after 'route GET', got '{Shown(Current)}'");
                var pathToken = Current;
                var path = pathToken.Unescape();
                if (!path.StartsWith("/", StringComparison.Ordinal)) {
                    throw GrammarError.Error(
                        $"View '{name}' route path must start with '/', got \"{path}\".",
                        pathToken.Line, pathToken.Col);
                }
                Advance();
                if (hasRoute)
                    throw Error($"View '{name}' declares more than one route.");
                routePath = path;
                hasRoute = true;
                continue;
            }

            if (statement == "notFoundNull") {
                Advance();
                if (hasNotFoundNull)
                    throw Error($"View '{name}' declares more than one notFoundNull code.");
                if (Current.Kind == TokenKind.StringLiteral) {
                    notFoundNull = Current.Unescape();
                    Advance();
                }
                hasNotFoundNull = true;
                continue;
            }

            if (statement == "failure" && Peek(1).Kind != TokenKind.Colon) {
                failures.Add(ParseFailureContractEntry());
                continue;
            }

            var memberName = ExpectPropertyName();
            Expect(TokenKind.Colon);
            if (Current.Kind != TokenKind.Identifier)
                throw Error($"Expected a view source entity or source name after '{memberName}:', got '{Shown(Current)}'");

            if (Peek(1).Kind == TokenKind.Dot) {
                var sourceName = Current.Name();
                Advance(); // source name
                Advance(); // '.'
                if (Current.Kind == TokenKind.RBrace || Current.Kind == TokenKind.EndOfFile)
                    throw Error($"Expected a field name after '{memberName}: {sourceName}.'");
                var sourceField = ExpectPropertyName();
                if (Current.Kind == TokenKind.Dot) {
                    throw Error(
                        $"View '{name}' field '{memberName}' uses nested access '{sourceName}.{sourceField}.'; " +
                        "slice 2 views support only direct source member reads.");
                }
                fields.Add(new ViewField(memberName, sourceName, sourceField));
                continue;
            }

            var entity = ExpectIdentifier(TokenKind.Identifier, "source entity name");
            if (Current.Kind != TokenKind.Identifier || !Current.TextEquals("where"))
                throw Error($"Expected 'where' after view source '{memberName}: {entity}', got '{Shown(Current)}'");
            Advance(); // 'where'
            var keyField = ExpectPropertyName();
            if (Current.Kind != TokenKind.Eq)
                throw Error($"Expected '==' after view source key field '{entity}.{keyField}', got '{Shown(Current)}'");
            Advance(); // '=='
            var parameterName = ExpectIdentifier(TokenKind.Identifier, "source parameter name");
            sources.Add(new ViewSource(memberName, entity, keyField, parameterName));
        }

        Expect(TokenKind.RBrace);
        if (!hasRoute)
            throw Error($"View '{name}' must declare a 'route GET \"/…\"' statement.");

        changes.Add(new AddViewChange(new DomainView(
            name,
            parameters,
            sources,
            fields,
            routePath,
            notFoundNull,
            visibility,
            hasNotFoundNull,
            failures.Count == 0 ? null : failures)));
    }
}
