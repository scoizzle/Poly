using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Grammar;

using TokenKind = Poly.Extensions.Dsl.DslTokenKind;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.Extensions.Dsl;

// DomainResolver (Actions) — action declarations, parameter lists, action bodies and entity policies.

public sealed partial class DomainResolver {
    private void ParseStandaloneAction(string name, List<DomainChange> changes) {
        // standalone action declared at entity level
        if (Current.Kind == TokenKind.Action)
            Advance(); // consume optional 'action'

        ParseActionBody(name, changes, stageName: null, preParsedParams: null, Visibility.Private);
    }

    /// <summary>
    /// Parses <c>(name: Type, ...)</c>. Canonical placement is after the kind:
    /// <c>Name: action (params)</c>. Also used by legacy <c>Name(params): action</c>.
    /// </summary>
    private List<Property> ParseActionParameterList() {
        var list = new List<Property>();
        ParseCommaList("action parameter list", () => {
            var paramName = ExpectIdentifier(TokenKind.Identifier, "parameter name");
            Expect(TokenKind.Colon);
            var paramType = ParseTypeReference();
            var constraints = Array.Empty<Constraint>();
            if (IsConstraint(Current.Kind) || IsPrefixedConstraint()) {
                if (!IsNamedOrReferenceType(paramType))
                    throw Error(
                        $"Action parameter '{paramName}' cannot carry a constraint " +
                        $"('{Shown(Current)}'). Constrain the target property, or guard the assign, instead.");
                var hint = TypeHint(paramType);
                var authored = new List<Constraint>();
                while (IsConstraint(Current.Kind) || IsPrefixedConstraint()) {
                    var constraint = ParseConstraint(hint);
                    if (constraint is not null)
                        authored.Add(constraint);
                }
                constraints = authored.ToArray();
            }
            list.Add(new Property(paramName, paramType, constraints));
        });
        return list;
    }

    private bool IsNamedOrReferenceType(DomainTypeReference type) =>
        type.ReferenceOwner is not null
        || _namedTypeNames.Contains(type.TypeName)
        || _namedTypeBaseNames.ContainsKey(type.TypeName);

    private void ParseActionBody(
        string actionName,
        List<DomainChange> changes,
        string? stageName,
        List<Property>? preParsedParams,
        Visibility visibility = Visibility.Private) {
        // Optional 'action' keyword. The marked form already consumed it.
        if (Current.Kind == TokenKind.Action)
            Advance();

        // Canonical: Name: action (params) -> RetType [require …] { … }
        // Params immediately after the kind keep Name: kind uniform.
        var paramList = preParsedParams;
        if (paramList is null && Current.Kind == TokenKind.LParen)
            paramList = ParseActionParameterList();

        // Optional return type: -> TypeName
        InvocationResult? actionResult = null;
        if (Current.Kind == TokenKind.Arrow) {
            Advance(); // consume ->
            var returnType = ParseTypeReference();
            actionResult = new InvocationResult([
                new InvocationResult.Member("Result", returnType, [])
            ]);
        }

        ActionRoute? route = null;
        // Stage gates, route metadata and require policies (collected — resolved after entity body)
        while (Current.Kind == TokenKind.When || Current.Kind == TokenKind.Require
            || (Current.Kind == TokenKind.Identifier && Current.TextEquals("route"))) {
            if (Current.Kind == TokenKind.Identifier && Current.TextEquals("route")) {
                if (route is not null)
                    throw Error($"Action '{actionName}' declares more than one route in its header.");
                route = ParseActionRoute(actionName);
                continue;
            }
            if (Current.Kind == TokenKind.When)
                // #492 (G-05): the guide lists `action when Stage` as unsupported, and dropping the
                // clause silently registers an action that runs in every stage.
                throw Error(
                    $"'action when Stage' is not supported: an action's stage is its placement. " +
                    $"Put '{actionName}' inside the stage body, as in 'Stage: stage {{ {actionName}: action {{ … }} }}'.");
            var requireToken = Current;
            Advance(); // consume 'require'
            bool negated = false;
            if (Current.Kind == TokenKind.Not && IsNegatedPolicyRequireStart(paramList)) {
                negated = true;
                Advance();
            }
            if (IsNamedInlineGuardStart()) {
                // Named action-local guard: `require StaleDraft: <expression>` in the DSL's
                // `noun: statement` style. The name is the stable failure-code id.
                var guardName = ExpectIdentifier(TokenKind.Identifier, "guard name");
                Expect(TokenKind.Colon);
                var guard = ParseGuardExpression();
                _pendingRequires.Add(new PendingRequire(
                    actionName, stageName, guardName, negated, requireToken, guard, paramList,
                    HasAuthoredName: true, Message: TryParseMessageTail()));
            }
            else if (IsPolicyRequireListStart(paramList)) {
                var items = ParseIdentifierList();
                var message = TryParsePolicyListMessageTail(items.Count, requireToken);
                foreach (var item in items) {
                    var dot = item.IndexOf('.');
                    var qualifiedEntity = dot < 0 ? null : item[..dot];
                    var policyName = dot < 0 ? item : item[(dot + 1)..];
                    _pendingRequires.Add(new PendingRequire(actionName, stageName, policyName, negated, requireToken,
                        Parameters: paramList, QualifiedEntity: qualifiedEntity, Message: message));
                }
            }
            else {
                // Action-local guard: `require <expression>` over the action's parameters and entity state.
                var guard = ParseGuardExpression();
                _pendingRequires.Add(new PendingRequire(
                    actionName, stageName, "", negated, requireToken, guard, paramList, Message: TryParseMessageTail()));
            }
        }

        // Create the action BEFORE parameters or effects
        // (AddParameterToActionChange references the action by name, so it must exist first)
        if (stageName is not null) {
            changes.Add(new AddActionToStageChange(_currentEntityName, stageName, actionName, visibility));
        }
        else {
            changes.Add(new AddActionChange(_currentEntityName, actionName, visibility));
        }

        if (paramList is not null) {
            foreach (var parameter in paramList) {
                changes.Add(new AddParameterToActionChange(
                    _currentEntityName, actionName, parameter, StageName: stageName));
            }
        }

        if (actionResult is not null) {
            changes.Add(new SetActionResultChange(
                _currentEntityName, actionName, actionResult, StageName: stageName));
        }

        Expect(TokenKind.LBrace);

        // Parse route metadata, modeled failure mappings and effects
        List<FailureContractEntry>? failures = null;
        var effects = new List<Effect>();
        while (Current.Kind != TokenKind.RBrace && Current.Kind != TokenKind.EndOfFile) {
            if (Current.Kind == TokenKind.Identifier && Current.TextEquals("route")) {
                if (route is not null)
                    throw Error($"Action '{actionName}' declares more than one route in its body.");
                route = ParseActionRoute(actionName);
                continue;
            }
            if (Current.Kind == TokenKind.Identifier && Current.TextEquals("failure")) {
                (failures ??= []).Add(ParseFailureContractEntry());
                continue;
            }
            effects.Add(ParseLocatedEffect());
        }
        if (failures is not null) {
            if (route is null)
                throw Error($"Action '{actionName}' declares a failure mapping without a route.");
            route = route with { Failures = failures };
        }

        foreach (var e in effects) {
            changes.Add(new AddEffectToActionChange(_currentEntityName, actionName, e, StageName: stageName));
        }
        if (route is not null)
            changes.Add(new SetActionRouteChange(_currentEntityName, actionName, route, StageName: stageName));

        Expect(TokenKind.RBrace);
    }

    private static readonly HashSet<string> ActionRouteMethods = new(StringComparer.Ordinal) {
        "GET", "POST", "PUT", "PATCH", "DELETE",
    };

    /// <summary><c>route METHOD "/path"</c> inside an action body.</summary>
    private ActionRoute ParseActionRoute(string actionName) {
        Advance(); // 'route'
        var methodToken = Current;
        var method = ExpectIdentifier(TokenKind.Identifier, "route method");
        if (!ActionRouteMethods.Contains(method)) {
            throw GrammarError.Error(
                $"Action '{actionName}' route method '{method}' is not a supported HTTP method.",
                methodToken.Line, methodToken.Col);
        }
        if (Current.Kind != TokenKind.StringLiteral)
            throw Error($"Expected a quoted route path after 'route {method}', got '{Shown(Current)}'");
        var pathToken = Current;
        var path = pathToken.Unescape();
        if (!path.StartsWith("/", StringComparison.Ordinal)) {
            throw GrammarError.Error(
                $"Action '{actionName}' route path must start with '/', got \"{path}\".",
                pathToken.Line, pathToken.Col);
        }
        Advance();
        return new ActionRoute(method, path);
    }

    /// <summary>
    /// True when the tokens after <c>require</c> (or <c>require not</c>) are a policy reference list rather than an
    /// inline guard expression: a bare identifier followed by another list item, the header's opening brace, or
    /// the next header clause.
    /// </summary>
    private bool IsPolicyRequireListStart(List<Property>? parameters) => IsPolicyReferenceStartAt(0, parameters);

    private bool IsPolicyReferenceStartAt(int offset, List<Property>? parameters) {
        if (Peek(offset).Kind != TokenKind.Identifier)
            return false;
        var next = Peek(offset + 1);
        if (next.Kind == TokenKind.Dot)
            return Peek(offset + 2).Kind == TokenKind.Identifier
                && (IsPolicyRequireTerminator(Peek(offset + 3).Kind) || IsMessageTailStartAt(offset + 3))
                && IsQualifiedPolicyReferenceStart(offset, parameters);
        return IsPolicyRequireTerminator(next.Kind) || IsMessageTailStartAt(offset + 1);
    }

    /// <summary>
    /// Distinguishes a qualified actor policy reference <c>Actor.Policy</c> from an existing dotted
    /// guard expression such as a cross-domain reference parameter policy <c>i.Ok</c> or a to-one
    /// navigation guard <c>customer.Verified</c> (#1504 slice 5). A declared actor always qualifies;
    /// a parameter/navigation/member name, an undeclared lowercase root and a member-access receiver
    /// stay an expression. A declared non-actor entity or an unknown uppercase entity name still
    /// parses as a qualified reference so analysis can report the positioned target error.
    /// </summary>
    private bool IsQualifiedPolicyReferenceStart(int offset, List<Property>? parameters) {
        var name = Peek(offset).Name();
        if (_actorNames?.Contains(name) == true)
            return true;
        if (parameters is not null) {
            foreach (var parameter in parameters)
                if (string.Equals(parameter.Name, name, StringComparison.Ordinal))
                    return false;
        }
        foreach (var member in _entityMembers)
            if (member.Kind is EntityMemberKind.Property or EntityMemberKind.Navigation
                && string.Equals(member.Name, name, StringComparison.Ordinal))
                return false;
        if (_entityNames.Contains(name))
            return true;
        return name.Length > 0 && char.IsUpper(name[0]);
    }

    private static bool IsPolicyRequireTerminator(TokenKind kind) =>
        kind is TokenKind.Comma or TokenKind.LBrace or TokenKind.Require or TokenKind.When or TokenKind.EndOfFile;

    /// <summary>
    /// True when <c>not</c> after <c>require</c> negates a named policy/guard (<c>require not P</c>) rather than
    /// starting an inline guard expression (<c>require not A or B</c>, <c>require not A and B</c>). The lookahead
    /// keeps the expression parser the one owner of operator precedence (#1526).
    /// </summary>
    private bool IsNegatedPolicyRequireStart(List<Property>? parameters) =>
        Peek(1).Kind == TokenKind.Identifier
        && (IsPolicyReferenceStartAt(1, parameters) || Peek(2).Kind == TokenKind.Colon);

    /// <summary>True at a named inline guard: <c>require Name: expression</c>.</summary>
    private bool IsNamedInlineGuardStart() =>
        Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Colon;

    private void ParsePolicy(string name, List<DomainChange> changes) {
        Advance(); // consume 'policy'
        // `policy external` has no body of its own; name it instead of reporting the body's missing '{' (#522).
        if (Current.Kind != TokenKind.LBrace) {
            throw Error(Current.Kind == TokenKind.Identifier && Current.TextEquals("external")
                ? "'policy external' is not supported. Write the policy body inline: P: policy { <expression> }."
                : $"Expected LBrace, got '{Shown(Current)}' ({Current.Kind})");
        }
        Advance(); // consume '{'
        var expr = ParseExpression();
        _entityPolicies[name] = expr;
        Expect(TokenKind.RBrace);
        changes.Add(new AddPolicyToEntityChange(_currentEntityName, new Policy(name, expr) { Message = TryParseMessageTail() }));
    }
}