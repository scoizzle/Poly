using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Grammar;

using TokenKind = Poly.Extensions.Dsl.DslTokenKind;

namespace Poly.Extensions.Dsl;

// DomainResolver (Ports) — in-process port declarations: method/path operations over local value types.

public sealed partial class DomainResolver {
    /// <summary><c>public port Name { … }</c>, the keyword form of a public port.</summary>
    private void ParsePublicPort(List<DomainChange> changes) {
        Advance(); // 'public'
        ExpectWord("port");
        var name = ExpectIdentifier(TokenKind.Identifier, "port name");
        ParsePortAfterKind(changes, name, Visibility.Public);
    }

    private void ParsePort(List<DomainChange> changes, Visibility visibility) {
        var name = ExpectIdentifier(TokenKind.Identifier, "port name");
        Expect(TokenKind.Colon);
        ExpectWord("port");
        ParsePortAfterKind(changes, name, visibility);
    }

    private void ParsePortAfterKind(List<DomainChange> changes, string name, Visibility visibility) {
        var operations = new List<PortOperation>();
        Expect(TokenKind.LBrace);
        while (Current.Kind != TokenKind.RBrace && Current.Kind != TokenKind.EndOfFile) {
            var operationName = ExpectIdentifier(TokenKind.Identifier, "port operation name");
            Expect(TokenKind.Colon);
            var methodToken = Current;
            var method = ExpectIdentifier(TokenKind.Identifier, "port operation HTTP method");
            if (!string.Equals(method, "POST", StringComparison.Ordinal)
                && !string.Equals(method, "PUT", StringComparison.Ordinal)
                && !string.Equals(method, "PATCH", StringComparison.Ordinal)) {
                throw GrammarError.Error(
                    $"Port operation '{operationName}' method '{method}' is not supported; port operations support POST, PUT and PATCH.",
                    methodToken.Line, methodToken.Col);
            }
            if (Current.Kind != TokenKind.StringLiteral)
                throw Error($"Expected a quoted route path after '{operationName}: {method}', got '{Shown(Current)}'");
            var pathToken = Current;
            var path = pathToken.Unescape();
            if (!path.StartsWith("/", StringComparison.Ordinal)) {
                throw GrammarError.Error(
                    $"Port operation '{operationName}' route path must start with '/', got \"{path}\".",
                    pathToken.Line, pathToken.Col);
            }
            Advance();

            var parameters = new List<PortParameter>();
            if (Current.Kind == TokenKind.LParen) {
                ParseCommaList($"port operation '{operationName}' parameter list", () => {
                    var parameterName = ExpectIdentifier(TokenKind.Identifier, "port operation parameter name");
                    Expect(TokenKind.Colon);
                    var type = ParseTypeReference();
                    if (Current.Kind == TokenKind.Optional || IsConstraint(Current.Kind) || IsPrefixedConstraint()) {
                        throw Error(
                            $"Port operation '{operationName}' parameter '{parameterName}' does not support constraints; " +
                            "model value bounds on the request value type.");
                    }
                    parameters.Add(new PortParameter(parameterName, type));
                });
            }
            if (Current.Kind != TokenKind.Arrow)
                throw Error($"Expected '->' after port operation '{operationName}' parameters, got '{Shown(Current)}'");
            Advance();
            var resultType = ParseTypeReference();
            operations.Add(new PortOperation(operationName, method, path, parameters, resultType));
        }
        Expect(TokenKind.RBrace);
        changes.Add(new AddPortChange(new DomainPort(name, operations, visibility)));
    }
}
