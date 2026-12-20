using Poly.AbstractSyntax;
using Poly.DomainModeling.Ontology;
using Poly.Grammar;

using TokenKind = Poly.Extensions.Dsl.DslTokenKind;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.Extensions.Dsl;

// DomainResolver (Effects) — action effect bodies (transition, assign, create, invoke, for, if) and property initializers.

public sealed partial class DomainResolver {
    /// <summary>An effect, with the location of its first token.</summary>
    private Effect ParseLocatedEffect() {
        var head = Current;
        var effect = ParseEffect();
        return effect.Location is null && head.Line > 0
            ? effect with { Location = new SourceLocation(head.Line, head.Col) }
            : effect;
    }

    private Effect ParseEffect() {
        var match = MatchRule("effect");
        if (match is null) {
            // F7: 'when' must stay rejected inside effect bodies (subscriptions
            // are stage-level; no 'when' pattern exists under "effect").
            if (Current.Kind == TokenKind.When) {
                throw Error("Unexpected 'when' inside action body (subscriptions are stage-level)");
            }

            if (Current.Kind == TokenKind.Identifier && _unsupportedKeywords.Contains(Current.Name())) {
                throw GrammarError.Error(
                    $"'{Shown(Current)}' is not supported in Phase 1a",
                    Current.Line, Current.Col);
            }

            // N4 (DX only): the head keyword matched but its tail pattern
            // failed — fold the tail expectation into the error.
            var tailHint = Current.Kind switch {
                TokenKind.Transition => " — expected 'to <stage>'",
                TokenKind.Assign => " — expected '<property> to'",
                TokenKind.Create => " — expected '<type> { … }' or 'in <relationship> { … }'",
                TokenKind.If => " — expected '(condition)'",
                TokenKind.Link => " — expected '<relationship> to <binder>'",
                TokenKind.Unlink => " — expected '<relationship> from <binder>'",
                _ => "",
            };
            throw Error($"Expected effect (transition, assign, create, link, unlink, invoke, for, if){tailHint}, got '{Shown(Current)}'");
        }

        // Each row below holds an Identifier value at the index read (DslGrammar "effect").
        switch (match.PatternName) {
            case "transition": {
                    var target = match.Tokens[2].Name();
                    Consume(match);
                    return new StageTransitionEffect(new StageReference(target));
                }

            case "assign": {
                    var propName = match.Tokens[1].Name();
                    Consume(match);
                    var expr = ParseExpression();
                    return new AssignEffect(DomainExpression.Property(propName), expr);
                }

            case "link": {
                    var relationshipName = match.Tokens[1].Name();
                    Consume(match);
                    return new LinkEffect(relationshipName, ParseExpression());
                }

            case "unlink": {
                    var relationshipName = match.Tokens[1].Name();
                    Consume(match);
                    return new UnlinkEffect(relationshipName, ParseExpression());
                }

            case "create-in": {
                    var relationshipName = match.Tokens[2].Name();
                    Consume(match);
                    Expect(TokenKind.LBrace);
                    var initializers = ParsePropertyInitializers();
                    return new CreateEntityInRelationshipEffect(relationshipName, initializers);
                }

            case "create": {
                    var entityTypeName = match.Tokens[1].Name();
                    Consume(match);
                    Expect(TokenKind.LBrace);
                    var initList = ParsePropertyInitializers();
                    return new CreateEntityInstance(
                        new DomainTypeReference(entityTypeName),
                        initList,
                        null);
                }

            case "invoke":
                Consume(match);
                return ParseInvokeEffectTail();

            case "for": {
                    if (_forBodyDepth > 0)
                        throw Error("A 'for' inside a 'for' body is not supported");
                    // The match starts at the cursor, so Current is its head keyword.
                    var entered = EnterStatement(Current);
                    try {
                        Consume(match);
                        return ParseForEffect();
                    }
                    finally {
                        _statementDepth = entered;
                    }
                }

            case "if": {
                    // Head is `if (` — the condition and then/else bodies are parsed
                    // by the handler (B1: the pattern never spans IR-bearing bodies).
                    var entered = EnterStatement(Current);
                    try {
                        Consume(match);
                        return ParseIfEffectCore();
                    }
                    finally {
                        // Every else-if rung entered one more level; all of them close here.
                        _statementDepth = entered;
                    }
                }

            default:
                throw Error($"Unhandled effect pattern '{match.PatternName}'");
        }
    }

    private int _statementDepth;

    /// <summary>
    /// Enters one statement level at <paramref name="head"/> (an <c>if</c> or <c>for</c> keyword) and returns the
    /// level before it, for the caller's <c>finally</c> to restore. A level past
    /// <see cref="DslLimits.MaxStatementDepth"/> is a positioned error on the head, built the way the
    /// expression parser builds its depth error.
    /// </summary>
    private int EnterStatement(DslToken head) {
        var entered = _statementDepth;
        if (entered >= DslLimits.MaxStatementDepth)
            throw new GrammarException(DslLimits.StatementDepthDetail, head.Line, head.Col, head.Start, head.Length);
        _statementDepth = entered + 1;
        return entered;
    }

    /// <summary>
    /// Parses <c>if (cond) { … } [else if (cond) { … }]* [else { … }]</c>.
    /// Called with the cursor at the condition (the <c>if (</c> head already
    /// consumed and its level entered). The <c>else if</c> rungs are read in a
    /// loop, each one level deeper than the one before, then folded right to left
    /// into nested <see cref="ConditionalEffect"/> nodes: the innermost is built
    /// first, as the recursive reader built it, so the tree is unchanged.
    /// </summary>
    private Effect ParseIfEffectCore() {
        // Rungs before the last; a lone `if` (the common case) never allocates the list.
        List<(DomainExpression Condition, List<Effect> Then, SourceLocation? Location)>? outer = null;
        List<Effect>? elseEffects = null;
        // The first rung's location is its caller's (ParseLocatedEffect); each else-if rung keeps its own 'if'.
        SourceLocation? rungLocation = null;
        DomainExpression condition;
        List<Effect> thenEffects;
        while (true) {
            condition = ParseExpression();
            Expect(TokenKind.RParen);
            Expect(TokenKind.LBrace);
            thenEffects = new List<Effect>();
            while (Current.Kind != TokenKind.RBrace)
                thenEffects.Add(ParseLocatedEffect());
            Expect(TokenKind.RBrace);

            if (Current.Kind != TokenKind.Else)
                break;
            Advance(); // consume 'else'
            if (Current.Kind == TokenKind.If) {
                // else if → another ConditionalEffect as the sole else branch, one level deeper.
                // A malformed head is ParseEffect's error, reported where it always was.
                var rungHead = Current;
                var rung = MatchRule("effect");
                if (rung is not { PatternName: "if" }) {
                    elseEffects = [ParseLocatedEffect()];
                    break;
                }
                EnterStatement(Current);
                Consume(rung);
                (outer ??= []).Add((condition, thenEffects, rungLocation));
                rungLocation = new SourceLocation(rungHead.Line, rungHead.Col);
                continue;
            }

            Expect(TokenKind.LBrace);
            elseEffects = new List<Effect>();
            while (Current.Kind != TokenKind.RBrace)
                elseEffects.Add(ParseLocatedEffect());
            Expect(TokenKind.RBrace);
            break;
        }

        var folded = new ConditionalEffect(condition, thenEffects, elseEffects) { Location = rungLocation };
        for (var i = (outer?.Count ?? 0) - 1; i >= 0; i--)
            folded = new ConditionalEffect(outer![i].Condition, outer[i].Then, new List<Effect> { folded }) {
                Location = outer[i].Location,
            };
        return folded;
    }

    /// <summary>
    /// Parses the invoke tail after the <c>invoke</c> keyword:
    /// <c>[RelName.]ActionName(args)</c> (E3a/E3b). Singular cross-entity (OneToOne)
    /// only; OneToMany fan-out uses the <c>for</c> effect.
    /// </summary>
    private Effect ParseInvokeEffectTail() {
        var firstId = ExpectIdentifier(TokenKind.Identifier, "action or relationship name");

        string? targetRelationship = null;
        string actionName;

        if (Current.Kind == TokenKind.Dot) {
            // E3b: invoke RelName.ActionName(args)
            targetRelationship = firstId;
            Advance(); // consume '.'
            actionName = ExpectIdentifier(TokenKind.Identifier, "action name");
        }
        else {
            // E3a: invoke ActionName(args) — self-only
            actionName = firstId;
        }

        // Optional parameter bindings: (name: expr, ...)
        var bindings = new List<PropertyBinding>();
        if (Current.Kind == TokenKind.LParen) {
            Advance(); // consume '('
            while (Current.Kind != TokenKind.RParen) {
                var paramName = ExpectIdentifier(TokenKind.Identifier, "parameter name");
                Expect(TokenKind.Colon);
                var paramExpr = ParseExpression();
                bindings.Add(new PropertyBinding(paramName, paramExpr));
                if (Current.Kind == TokenKind.Comma)
                    Advance(); // consume ','
            }
            Expect(TokenKind.RParen);
        }

        return new InvokeActionEffect(actionName, bindings, targetRelationship);
    }

    private int _forBodyDepth;

    /// <summary>
    /// Parses the general <c>for x in Rel [where cond] { effects }</c> (#409), with the cursor
    /// at the binder. The collection is a relationship name; the optional <c>where</c> is an
    /// inline expression; the body is any effects. A nested <c>for</c> is rejected (no bound
    /// story for nested fan-out yet).
    /// </summary>
    private Effect ParseGeneralForEffect() {
        var binderName = ExpectIdentifier(TokenKind.Identifier, "binder name");
        Expect(TokenKind.In);
        if (Current.Kind == TokenKind.Identifier &&
            Current.TextEquals("where", StringComparison.OrdinalIgnoreCase))
            throw Error($"Expected relationship name after 'for {binderName} in', got 'where'");
        var relName = ExpectIdentifier(TokenKind.Identifier, "relationship name");

        DomainExpression? where = null;
        if (Current.Kind == TokenKind.Identifier &&
            Current.TextEquals("where", StringComparison.OrdinalIgnoreCase)) {
            Advance(); // consume 'where'
            where = ParseExpression();
        }

        if (Current.Kind != TokenKind.LBrace)
            throw Error($"Expected '{{' to open the 'for' body, got '{Shown(Current)}'");
        Advance();

        var body = new List<Effect>();
        _forBodyDepth++;
        try {
            while (Current.Kind != TokenKind.RBrace)
                body.Add(ParseLocatedEffect());
        }
        finally {
            _forBodyDepth--;
        }
        Expect(TokenKind.RBrace);

        return new ForEachEffect(binderName, relName, where, body);
    }

    /// <summary>
    /// Parses the <c>for</c> effect:
    /// <c>for Rel as name [where name.Policy | where name in Stage] invoke name.Action(args)</c>.
    /// Iterates every record reachable via the OneToMany relationship and invokes the action
    /// on each (fail-fast, zero-matches fail). The predicate is a named policy or stage
    /// membership on the target entity — never an inline expression.
    /// </summary>
    private Effect ParseForEffect() {
        if (Current.Kind == TokenKind.Identifier) {
            var next = Peek(1).Kind;
            if (next == TokenKind.In)
                return ParseGeneralForEffect();
            if (next != TokenKind.As) {
                Advance();
                throw Error(
                    "Expected 'in' (for x in Rel { … }) or 'as' (for Rel as x invoke …) after the 'for' name, " +
                    $"got '{Shown(Current)}'");
            }
        }

        var relName = ExpectIdentifier(TokenKind.Identifier, "relationship name");
        Expect(TokenKind.As);
        var binderName = ExpectIdentifier(TokenKind.Identifier, "binder name (as name)");

        ForEachPredicate? predicate = null;
        if (Current.Kind == TokenKind.Identifier &&
            Current.TextEquals("where", StringComparison.OrdinalIgnoreCase)) {
            Advance(); // consume 'where'
            var subject = ExpectIdentifier(TokenKind.Identifier, "binder name in predicate");
            if (!string.Equals(subject, binderName, StringComparison.Ordinal))
                throw Error($"'for' predicate subject must be the binder '{binderName}', got '{subject}'");
            // Space-separated path-prefix convention (like `order Code`): `line IsPaid`
            // = named policy on the target; `line in Active` = stage membership.
            if (Current.Kind == TokenKind.In) {
                Advance();
                var stageName = ExpectIdentifier(TokenKind.Identifier, "stage name");
                predicate = new ForEachStageMembership(stageName);
            }
            else if (Current.Kind == TokenKind.Identifier) {
                var policyName = Current.Name();
                Advance();
                predicate = new ForEachNamedPolicy(policyName);
            }
            else {
                throw Error("'where' in a 'for' must be a named policy (name Policy) or stage membership (name in Stage)");
            }
        }

        Expect(TokenKind.Invoke);
        var target = ExpectIdentifier(TokenKind.Identifier, "binder name");
        if (!string.Equals(target, binderName, StringComparison.Ordinal))
            throw Error($"'for' invoke target must be the binder '{binderName}', got '{target}'");
        Expect(TokenKind.Dot);
        var actionName = ExpectIdentifier(TokenKind.Identifier, "action name");

        var bindings = new List<PropertyBinding>();
        if (Current.Kind == TokenKind.LParen) {
            Advance(); // consume '('
            while (Current.Kind != TokenKind.RParen) {
                var paramName = ExpectIdentifier(TokenKind.Identifier, "parameter name");
                Expect(TokenKind.Colon);
                var paramExpr = ParseExpression();
                bindings.Add(new PropertyBinding(paramName, paramExpr));
                if (Current.Kind == TokenKind.Comma)
                    Advance(); // consume ','
            }
            Expect(TokenKind.RParen);
        }

        return new ForEachInvokeEffect(relName, binderName, predicate, actionName, bindings);
    }

    private List<PropertyBinding> ParsePropertyInitializers() {
        var initializers = new List<PropertyBinding>();
        while (Current.Kind != TokenKind.RBrace) {
            var propName = ExpectPropertyName();
            Expect(TokenKind.Colon);
            // A bare-identifier value followed by the next initializer (`Name: newName
            // Content: ...`) must not be consumed as a path-prefix — the expression
            // parser stops path continuation at an `Identifier :` boundary in this mode.
            InPropertyInitializerValue = true;
            DomainExpression expr;
            try {
                expr = ParseExpression();
            }
            finally {
                InPropertyInitializerValue = false;
            }
            initializers.Add(new PropertyBinding(propName, expr));
        }
        Expect(TokenKind.RBrace);
        return initializers;
    }
}