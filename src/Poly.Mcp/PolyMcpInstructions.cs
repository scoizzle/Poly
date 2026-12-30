namespace Poly.Mcp;

/// <summary>
/// The server-level framing an MCP client injects before any tool call. It answers the
/// question the tool list cannot: what is Poly for, when should an agent reach for it,
/// and what is the shortest path from a task to a verified domain model.
/// </summary>
public static class PolyMcpInstructions {
    public const string Text = """
        Poly is an executable ontology tool. Use it to describe the domain you are working in —
        entities, properties, constraints, stages, actions, policies — prove the description
        with the constraint solver, then export or simulate from that one model.

        Loop:
        1. Read poly://guide (sections: poly://guide/{section}, poly://guide/http, poly://guide/simulate, poly://guide/analyze-codes).
        2. poly_define(poly: ...) — write one .poly document and apply it (the first call creates the implicit default workspace and returns its handle in state.workspace); edit changes it in place, apply:false dry-runs. Fix findings until valid.
        3. poly_check — proven, violated, or unknown; pass select or expression with bindings.
        4. poly_export (dsl, json-schema, csharp, markdown, html, json-ld, shacl) or poly_simulate; poly_inspect reads the model back.
        5. poly_export(format:"project", out:"/absolute/dir") writes <out>/<Domain>/ software you can run: with uses http and uses sqlite in the document, an HTTP app over SQLite; without them it writes a library (hasHost:false).

        Rules: poly_define replaces, or edits, the model and clears simulated instances; a rejected define changes nothing. Stateful calls take optional workspace (from state.workspace); omitting it uses the implicit default. Fix the model; never weaken a constraint to pass a diagnostic.
        """;
}
