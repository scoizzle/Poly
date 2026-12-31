using Poly.Grammar;

namespace Poly.Extensions.Dsl;

/// <summary>Positioned parse errors for actor declarations (#1504).</summary>
internal static class ActorSyntax {
    public static void VisibilityNotAllowed(DslToken at, string actorName) =>
        throw GrammarError.Error(
            $"Actor '{actorName}' takes no visibility mark; actors are always host-internal.",
            at.Line, at.Col);

    public static void LeadingVisibilityNotAllowed(DslToken at, string actorName) =>
        throw GrammarError.Error(
            $"Actor '{actorName}' takes no visibility mark; actors are always host-internal.",
            at.Line, at.Col);

    public static void HeaderKeyNotAllowed(DslToken at, string actorName) =>
        throw GrammarError.Error(
            $"Actor '{actorName}' declares its key in the body: write '<Property>: Text key' instead of a header 'key(...)' clause.",
            at.Line, at.Col);

    public static void DuplicateKeyModifier(DslToken at, string actorName, string first, string property) =>
        throw GrammarError.Error(
            $"Actor '{actorName}' declares more than one key property ('{first}' and '{property}'); mark exactly one property 'key'.",
            at.Line, at.Col);

    public static void DuplicateClaimModifier(DslToken at, string actorName, string property) =>
        throw GrammarError.Error(
            $"Actor '{actorName}' marks property '{property}' 'claim' more than once.",
            at.Line, at.Col);
}
