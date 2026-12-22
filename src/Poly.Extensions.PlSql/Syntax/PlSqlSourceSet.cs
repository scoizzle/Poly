using System.Collections.Immutable;

using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.Ingestion;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>A subprogram's declaration and the document that holds it.</summary>
internal sealed record PlSqlMemberDeclaration(PlSqlDocument Document, PlSqlSubprogram Subprogram);

/// <summary>
/// A subprogram of the source set: its declaration in the package specification, its body, or both. All names are folded;
/// <paramref name="Name"/> of a nested subprogram is <c>OUTER.INNER</c>.
/// </summary>
/// <param name="Package">The package with its schema when the source states one, or null for a standalone subprogram.</param>
/// <param name="IsPublic">True when code outside the package can call it: the specification declares it, or it stands alone.</param>
internal sealed record PlSqlMember(
    string? Package, string Name, bool IsPublic, PlSqlMemberDeclaration? Specification, PlSqlMemberDeclaration? Body) {
    /// <summary>The header callers compile against. The specification's, because it holds the defaults.</summary>
    public PlSqlSubprogramHeader Header => (Specification ?? Body ?? throw new UnreachableException("A member without a declaration.")).Subprogram.Header;
}

/// <summary>
/// Documents read together. Specifications and bodies are joined by name and parameters after every document is read, so
/// neither the order of the documents nor how the source is split between them matters.
/// </summary>
internal sealed class PlSqlSourceSet {
    private PlSqlSourceSet(ImmutableArray<PlSqlDocument> documents, ImmutableArray<PlSqlMember> members, CoverageLedger coverage) {
        Documents = documents;
        Members = members;
        Coverage = coverage;
    }

    /// <summary>In path order.</summary>
    public ImmutableArray<PlSqlDocument> Documents { get; }
    public ImmutableArray<PlSqlMember> Members { get; }
    public CoverageLedger Coverage { get; }

    public static PlSqlSourceSet Read(IEnumerable<(string Path, string Text)> documents) {
        ArgumentNullException.ThrowIfNull(documents);
        return ExecutionStack.RunOnParseStack(() =>
            Join([.. documents.OrderBy(static document => document.Path, StringComparer.Ordinal)
                .Select(static document => PlSqlReader.Read(document.Path, document.Text))]));
    }

    private sealed record Site(PlSqlDocument Document, PlSqlSubprogramSite Found) {
        public PlSqlMemberDeclaration Declaration => new(Document, Found.Subprogram);
        public bool HasBody => Found.Subprogram.Body is not null;
    }

    private static PlSqlSourceSet Join(ImmutableArray<PlSqlDocument> documents) {
        var members = ImmutableArray.CreateBuilder<PlSqlMember>();
        var entries = documents.SelectMany(static document => document.Entries).ToList();

        var packages = new List<(PlSqlDocument Document, PlSqlPackage Package)>();
        foreach (var document in documents) {
            foreach (var unit in document.Units) {
                if (unit is PlSqlPackage package)
                    packages.Add((document, package));
            }
            foreach (var site in document.Subprograms.Where(static site => site.Package is null))
                members.Add(new(null, site.Name, IsPublic: !site.IsNested, null, new(document, site.Subprogram)));
        }

        var bodies = packages.Where(static found => found.Package.IsBody).ToList();
        foreach (var (document, specification) in packages.Where(static found => !found.Package.IsBody)) {
            // A body without a specification is no entry: every member in it is still read, so nothing is left out.
            var at = bodies.FindIndex(body => IsSamePackage(specification, body.Package));
            JoinPackage(document, specification, at < 0 ? null : bodies[at].Document, at < 0 ? null : bodies[at].Package, members, entries);
            if (at >= 0)
                bodies.RemoveAt(at);
        }
        foreach (var (document, body) in bodies)
            JoinPackage(null, null, document, body, members, entries);
        return new(documents, members.ToImmutable(), new CoverageLedger(entries));
    }

    /// <summary>One side may leave the schema out.</summary>
    private static bool IsSamePackage(PlSqlPackage specification, PlSqlPackage body) =>
        specification.Name is { } left && body.Name is { } right && left.Parts[^1].Folded == right.Parts[^1].Folded
        && (left.Parts.Length == 1 || right.Parts.Length == 1 || left.Folded == right.Folded);

    private static void JoinPackage(
        PlSqlDocument? specificationDocument, PlSqlPackage? specification, PlSqlDocument? bodyDocument, PlSqlPackage? body,
        ImmutableArray<PlSqlMember>.Builder members, List<CoverageLedgerEntry> entries) {
        var package = specification?.Name is { } stated && (body?.Name is not { } other || stated.Parts.Length >= other.Parts.Length)
            ? stated.Folded : body?.Name?.Folded;
        var declared = SitesOf(specificationDocument, specification);
        var defined = SitesOf(bodyDocument, body);

        // A forward declaration in the body is the same member as its definition.
        var forward = defined.Where(static site => !site.HasBody).ToList();
        var bodies = defined.Where(static site => site.HasBody).ToList();
        foreach (var site in forward) {
            if (!bodies.Exists(candidate => IsSameMember(site, candidate, exactly: true)) && !bodies.Exists(candidate => IsSameMember(site, candidate, exactly: false))) {
                members.Add(new(package, site.Found.Name, IsPublic: false, null, site.Declaration));
                AddMissingBody(site);
            }
        }

        // Exact pairs first, so a header that was not read cannot take another overload's body.
        var pairs = new Dictionary<Site, Site>(ReferenceEqualityComparer.Instance);
        foreach (var exactly in new[] { true, false }) {
            foreach (var site in declared.Where(site => !site.HasBody && !pairs.ContainsKey(site))) {
                var at = bodies.FindIndex(candidate => IsSameMember(site, candidate, exactly));
                if (at >= 0) {
                    pairs.Add(site, bodies[at]);
                    bodies.RemoveAt(at);
                }
            }
        }
        foreach (var site in declared) {
            members.Add(new(package, site.Found.Name, IsPublic: !site.Found.IsNested, site.Declaration, pairs.TryGetValue(site, out var pair) ? pair.Declaration : null));
            if (pair is null && !site.HasBody && body is not null
                // The body's own entry already names a member whose declaration was not read.
                && !body.Body.Declarations.Any(declaration => declaration is PlSqlUnreadDeclaration { Name: { } name } && name.Folded == site.Found.Name))
                AddMissingBody(site);
        }
        foreach (var site in bodies)
            members.Add(new(package, site.Found.Name, IsPublic: false, null, site.Declaration));

        void AddMissingBody(Site site) =>
            entries.Add(new(PlSqlReason.MissingBody.Kind, PlSqlReason.MissingBody.Construct, PlSqlReason.MissingBody.Code, site.Document.Path,
                site.Document.SpanOf(site.Found.Subprogram.Range), package is null ? site.Found.Name : $"{package}.{site.Found.Name}"));
    }

    private static List<Site> SitesOf(PlSqlDocument? document, PlSqlPackage? package) =>
        document is null ? [] : [.. document.Subprograms.Where(site => ReferenceEquals(site.Package, package)).Select(site => new Site(document, site))];

    /// <summary>The same name and the same written parameters; when not <paramref name="exactly"/>, one header may be unread.</summary>
    private static bool IsSameMember(Site left, Site right, bool exactly) {
        var (a, b) = (left.Found.Subprogram.Header, right.Found.Subprogram.Header);
        if (left.Found.Name != right.Found.Name || a.IsFunction != b.IsFunction)
            return false;
        if (!a.IsRead || !b.IsRead)
            return !exactly;
        return exactly && a.Parameters.Length == b.Parameters.Length
            && a.Parameters.Zip(b.Parameters).All(pair => pair.First.Name.Folded == pair.Second.Name.Folded && pair.First.Mode == pair.Second.Mode
                && HasSameTokens(left.Document, pair.First.Type.Range, right.Document, pair.Second.Type.Range));
    }

    private static bool HasSameTokens(PlSqlDocument left, TokenRange a, PlSqlDocument right, TokenRange b) {
        if (a.Length != b.Length)
            return false;
        for (var i = 0; i < a.Length; i++) {
            var (first, second) = (left.Tokens[a.Start + i], right.Tokens[b.Start + i]);
            var isName = first.IsName && second.IsName;
            if (isName ? first.Folded() != second.Folded() : first.Kind != second.Kind || !first.Text.Equals(second.Text, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
